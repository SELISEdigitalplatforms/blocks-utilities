using FluentValidation;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Payment.DomainService.Enums;
using Payment.DomainService.Utilities;
using Subscription.DomainService.Entities;
using Subscription.DomainService.Enums;
using Subscription.DomainService.Repositories;
using Subscription.DomainService.Scheduling;
using Subscription.DomainService.Requests;
using Subscription.DomainService.Responses;
using Subscription.DomainService.Utilities;

namespace Subscription.DomainService.Services;

/// <summary>
/// Recording what an organization used.
/// </summary>
/// <remarks>
/// The ledger is written before the counter, deliberately. A crash between the two leaves the
/// counter under-counting, which the repair sweep can correct from the ledger; the other order
/// would over-count with nothing left to prove it, and the customer would be billed for it.
/// </remarks>
public sealed class UsageRecordingService : IUsageRecordingService
{
    private readonly CreditLedger? _credits;
    private readonly IPerSeatAllowanceRaiser? _seatRaiser;
    private readonly ISubscriptionRepository _subscriptions;
    private readonly ISubscriberSubscriptionResolver? _resolver;
    private readonly ISubscriptionUsageRepository _usage;
    private readonly IUsagePeriodClosureRepository _closures;
    private readonly IMeterAllowanceResolver _allowances;
    private readonly ISubscriptionContextResolver _contextResolver;
    private readonly IUsageThresholdEvaluator _thresholds;
    private readonly IUsageProjectionPublisher _projection;
    private readonly ISubscriptionUsageCurrentRepository _current;
    private readonly ISubscriptionWorkScheduler _scheduler;
    private readonly UsageProjectionMetrics _metrics;
    private readonly IValidator<RecordUsageRequest> _validator;
    private readonly IOptionsMonitor<SubscriptionOptions> _options;
    private readonly ILogger<UsageRecordingService> _logger;
    private readonly TimeProvider _time;

    public UsageRecordingService(
        ISubscriptionRepository subscriptions,
        ISubscriptionUsageRepository usage,
        IUsagePeriodClosureRepository closures,
        IMeterAllowanceResolver allowances,
        ISubscriptionContextResolver contextResolver,
        IUsageThresholdEvaluator thresholds,
        IUsageProjectionPublisher projection,
        ISubscriptionUsageCurrentRepository current,
        ISubscriptionWorkScheduler scheduler,
        IValidator<RecordUsageRequest> validator,
        IOptionsMonitor<SubscriptionOptions> options,
        ILogger<UsageRecordingService> logger,
        TimeProvider? time = null,
        // Optional so an existing caller or test that builds this service by hand keeps compiling.
        // Falls back to the shared instrument set, which is what the running process uses anyway.
        UsageProjectionMetrics? metrics = null,
        // Optional for the same reason, and the fallback is what every caller had
        // before seats existed: the organization's own subscription.
        ISubscriberSubscriptionResolver? resolver = null,
        // Optional like the two above. Without it no recording spends credits, which is exactly
        // how every meter behaved before credits existed.
        CreditLedger? credits = null,
        // Optional; without it a raise lost after a seat increase is not caught up here (spec 013).
        IPerSeatAllowanceRaiser? seatRaiser = null)
    {
        _credits = credits;
        _seatRaiser = seatRaiser;
        _subscriptions = subscriptions;
        _resolver = resolver;
        _usage = usage;
        _closures = closures;
        _allowances = allowances;
        _contextResolver = contextResolver;
        _thresholds = thresholds;
        _projection = projection;
        _current = current;
        _scheduler = scheduler;
        _metrics = metrics ?? UsageProjectionMetrics.Shared;
        _validator = validator;
        _options = options;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public async Task<SubscriptionOperationResult<UsageResponse>> RecordAsync(
        RecordUsageRequest request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var resolution = await _contextResolver.ResolveAsync(
            correlationId,
            request.OrganizationId,
            cancellationToken).ConfigureAwait(false);

        if (!resolution.IsSuccess)
        {
            return resolution.ToFailure<UsageResponse>(correlationId);
        }

        var invalid = await SubscriptionValidation.CheckAsync<RecordUsageRequest, UsageResponse>(
            _validator,
            request,
            "subscription_usage_invalid",
            "The usage record is invalid.",
            correlationId,
            cancellationToken).ConfigureAwait(false);

        if (invalid is not null)
        {
            return invalid;
        }

        var context = resolution.Context!;
        var readAt = _time.GetUtcNow().UtcDateTime;

        // Taken from the body only when the token names nobody. A client-credentials caller acts
        // for no person of its own, so the body is the only place its user can come from; a
        // signed-in caller's token is the stronger claim and the body loses, as OrganizationId's does.
        var namedUserId = context.UserId is null && !string.IsNullOrWhiteSpace(request.UserId)
            ? request.UserId.Trim()
            : null;

        var lookup = namedUserId is null ? context : context with { UserId = namedUserId };

        // Chosen by the meter being recorded rather than by taking whatever the organization
        // holds. Somebody on an allowance plan of their own spends theirs; a meter their plan says
        // nothing about still records against the organization's, which is what it pays for.
        var drawnOn = await ResolveForMeterAsync(
            lookup, request.MeterKey, readAt, cancellationToken).ConfigureAwait(false);

        // A caller that named a person meant that person's place. Where the meter is sold per person
        // and they hold none, charging the organization instead would turn a mistyped or unassigned
        // id into a successful call against the shared pool.
        if (namedUserId is not null &&
            !IsSpentFromAPlace(drawnOn, request.MeterKey) &&
            await IsSoldPerPersonAsync(context, request.MeterKey, readAt, cancellationToken).ConfigureAwait(false))
        {
            return Failure(
                PaymentFailureKind.NotFound,
                "subscription_member_seat_not_found",
                "This user holds no place on the plan that meters this key.",
                correlationId);
        }

        var subscription = drawnOn?.Subscription;
        var seat = drawnOn?.SeatNumber;

        if (subscription is null)
        {
            // An organization with no subscription may still hold standalone credits (spec 005).
            return await RecordAgainstOrganizationAsync(request, context, readAt, correlationId, cancellationToken).ConfigureAwait(false);
        }

        var meter = FindMeter(subscription, request.MeterKey);

        if (meter is null)
        {
            return Failure(
                PaymentFailureKind.NotFound,
                "subscription_meter_not_found",
                "The plan does not define this meter.",
                correlationId);
        }

        if (meter.Aggregation != MeterAggregation.Sum)
        {
            // Defined in the enum so it need not widen later, but refused explicitly rather
            // than silently treated as a sum, which would bill the wrong figure.
            return Failure(
                PaymentFailureKind.Validation,
                "subscription_meter_aggregation_unsupported",
                "Only summed meters can be recorded in this release.",
                correlationId);
        }

        // Against the meter this subscription was sold, never the catalogue's current terms — the
        // snapshot is what its allowance and its rating are measured by, so it has to be what its
        // granularity is measured by too. A meter that never declared a scale reads zero and
        // refuses any fraction, which is how every meter behaved before fractions existed.
        if (!MeterQuantity.IsWithinScale(request.Quantity, meter.QuantityScale) ||
            !MeterQuantity.IsWithinMagnitude(request.Quantity))
        {
            return Failure(
                PaymentFailureKind.Validation,
                "subscription_usage_quantity_scale_invalid",
                meter.QuantityScale == 0
                    ? "This meter takes whole numbers only."
                    : $"This meter allows at most {meter.QuantityScale} decimal places.",
                correlationId);
        }

        if (request.Quantity < 0 && meter.ResetPolicy != MeterResetPolicy.Never)
        {
            return Failure(
                PaymentFailureKind.Validation,
                "subscription_usage_reduction_not_allowed",
                "Only a never-reset capacity meter accepts negative usage adjustments.",
                correlationId);
        }

        var occurredAt = request.OccurredAtUtc ?? _time.GetUtcNow().UtcDateTime;

        if (!MeterPeriodResolver.TryGetPeriod(
                subscription,
                meter,
                occurredAt,
                out var period))
        {
            return Failure(
                PaymentFailureKind.Unavailable,
                "subscription_schedule_unavailable",
                "The usage period could not be determined.",
                correlationId);
        }

        // Whose usage this is, as far as everything downstream is concerned: the ledger's
        // RecordedByUserId, the counter's holder and the per-user projection row all read it from
        // the context ApplyAsync is given. The named user owns it only when a place of theirs is
        // what it spends — keyed off the seat rather than the plan's scope, because the seat is what
        // picks the counter, and a person's name on the shared pool's entry would give them a usage
        // row for an allowance they do not hold. A signed-in caller's lookup is its own context, so
        // this changes nothing for them.
        var recordedAs = seat is not null ? lookup : context;

        return await ApplyAsync(
            request,
            recordedAs,
            subscription,
            seat,
            meter,
            period,
            occurredAt,
            correlationId,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<SubscriptionOperationResult<UsageResponse>> ReleaseAsync(
        ReleaseUsageRequest request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var resolution = await _contextResolver.ResolveAsync(
            correlationId,
            request.OrganizationId,
            cancellationToken).ConfigureAwait(false);

        if (!resolution.IsSuccess)
        {
            return resolution.ToFailure<UsageResponse>(correlationId);
        }

        // The bounds RecordUsageRequestValidator puts on the same fields.
        if (string.IsNullOrWhiteSpace(request.MeterKey) || request.MeterKey.Length > 64 ||
            string.IsNullOrWhiteSpace(request.IdempotencyKey) || request.IdempotencyKey.Length > 128 ||
            request.UserId?.Length > 128)
        {
            return Failure(
                PaymentFailureKind.Validation,
                "subscription_usage_invalid",
                "A release names the meter and the idempotency key the use was recorded under.",
                correlationId);
        }

        var context = resolution.Context!;

        // Resolved exactly as RecordAsync resolves it, so the same request finds the same
        // subscription and seat the use was counted against.
        var namedUserId = context.UserId is null && !string.IsNullOrWhiteSpace(request.UserId)
            ? request.UserId.Trim()
            : null;
        var lookup = namedUserId is null ? context : context with { UserId = namedUserId };
        var drawnOn = await ResolveForMeterAsync(
            lookup, request.MeterKey, _time.GetUtcNow().UtcDateTime, cancellationToken).ConfigureAwait(false);

        var record = await _usage.FindRecordByKeyAsync(
            context.TenantId,
            drawnOn?.Subscription.ItemId ?? string.Empty,
            request.IdempotencyKey,
            cancellationToken).ConfigureAwait(false);

        // The organization is checked, not only the key: uses without a subscription share one
        // key namespace across every organization in the tenant.
        if (record is null ||
            !string.Equals(record.OrganizationId, context.OrganizationId, StringComparison.Ordinal) ||
            !string.Equals(record.MeterKey, request.MeterKey, StringComparison.Ordinal) ||
            record.SeatNumber != drawnOn?.SeatNumber)
        {
            return Failure(
                PaymentFailureKind.NotFound,
                "subscription_usage_record_not_found",
                "No use of this meter was recorded under this idempotency key.",
                correlationId);
        }

        if (record.EntryType != UsageEntryType.Consumption || record.Delta <= 0)
        {
            return Failure(
                PaymentFailureKind.Validation,
                "subscription_usage_release_not_allowed",
                "Only a recorded use can be released, not a reversal or a negative adjustment.",
                correlationId);
        }

        return drawnOn is null
            ? await ReleaseOrganizationUseAsync(record, context, correlationId).ConfigureAwait(false)
            : await ReleaseSubscriptionUseAsync(
                record, context, drawnOn.Subscription, correlationId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Undoes everything <see cref="ApplyAsync"/> did for one kept use: the counter, every pace
    /// window, the credits it drew and the user's row.
    /// </summary>
    private async Task<SubscriptionOperationResult<UsageResponse>> ReleaseSubscriptionUseAsync(
        SubscriptionUsageRecord record,
        SubscriptionContext caller,
        SubscriptionDetail subscription,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var meter = FindMeter(subscription, record.MeterKey);

        // A plan or schedule change since the use can put its moment in a different window, and
        // reversing against that one would give back usage the use never spent there.
        if (meter is null ||
            !MeterPeriodResolver.TryGetPeriod(subscription, meter, record.OccurredAtUtc, out var period) ||
            !string.Equals(period.Key, record.PeriodKey, StringComparison.Ordinal))
        {
            return ReleasePeriodClosed(correlationId);
        }

        // A booking still being written is refused, not raced: its own refusal would reverse it a
        // second time, and credits it is about to draw would never be returned.
        if (await _closures.IsClaimActiveAsync(
                record.TenantId, subscription.ItemId, period.Key, record.IdempotencyKey, cancellationToken)
            .ConfigureAwait(false))
        {
            return ReleaseInProgress(correlationId);
        }

        var reversal = ReversalOf(record, correlationId);

        // The same hold a recording takes, so rating cannot price this period mid-release.
        var claim = await _closures.TryAcquireClaimAsync(
            record.TenantId,
            subscription.ItemId,
            period.Key,
            reversal.IdempotencyKey,
            record.OccurredAtUtc,
            cancellationToken).ConfigureAwait(false);

        if (claim == UsageClaimOutcome.Rejected)
        {
            return ReleasePeriodClosed(correlationId);
        }

        try
        {
            var opening = await _allowances.OpeningAllowanceAsync(
                subscription, meter, period, cancellationToken, record.SeatNumber).ConfigureAwait(false);

            if (!await _usage.TryAppendRecordAsync(reversal, cancellationToken).ConfigureAwait(false))
            {
                // Released already, or refused when it was recorded: nothing is left to give back.
                return await ReplayAsync(
                    subscription, record.SeatNumber, record.RecordedByUserId, meter, period, opening,
                    correlationId, cancellationToken).ConfigureAwait(false);
            }

            // Written, so settled regardless of the caller going away, as in ApplyAsync.
            var write = CancellationToken.None;

            // The recording's own user: the counter's holder and the per-user row are theirs.
            var context = caller with { UserId = record.RecordedByUserId };

            var counter = await _usage.ApplyDeltaAsync(
                SeedFor(context, subscription, record.SeatNumber, meter, period, opening),
                -record.Delta,
                write).ConfigureAwait(false);

            foreach (var limit in meter.EffectiveSubLimits())
            {
                await ReversePaceAsync(
                    context, subscription, record.SeatNumber, meter, limit, record.OccurredAtUtc, record.Delta,
                    write).ConfigureAwait(false);
            }

            if (record.CreditTakes is { Count: > 0 } takes)
            {
                counter = await ReturnCreditsAsync(subscription, counter, DrawOf(takes), write).ConfigureAwait(false);
            }

            var allowance = MeterAllowance.Effective(counter, opening);

            var projection = await _projection.PublishAsync(
                subscription,
                meter,
                period,
                counter,
                allowance,
                correlationId,
                write,
                holderUserId: context.UserId).ConfigureAwait(false);

            await _projection.PublishUserDeltaAsync(
                subscription, meter, period, context.UserId, -record.Delta, allowance, correlationId,
                write).ConfigureAwait(false);

            _logger.LogInformation(
                "Usage released TenantId={TenantId} SubscriptionId={SubscriptionId} Meter={Meter} " +
                "Released={Released} Balance={Balance} CorrelationId={CorrelationId}",
                PaymentLogValue.Id(record.TenantId),
                PaymentLogValue.Id(subscription.ItemId),
                PaymentLogValue.Label(meter.MeterKey),
                record.Delta,
                counter.Balance,
                correlationId);

            return SubscriptionOperationResult<UsageResponse>.Success(
                Describe(
                    meter,
                    period,
                    counter.Balance,
                    allowance,
                    allowed: true,
                    replayed: false,
                    projection,
                    purchasedConsumed: counter.PurchasedConsumed,
                    organizationCreditsConsumed: counter.OrganizationCreditsConsumed),
                correlationId);
        }
        finally
        {
            if (claim == UsageClaimOutcome.Acquired)
            {
                await _closures.ReleaseClaimAsync(
                    record.TenantId,
                    subscription.ItemId,
                    period.Key,
                    reversal.IdempotencyKey,
                    CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Gives a use paid for by standalone credits (spec 005) back to the grants it drew from.
    /// </summary>
    private async Task<SubscriptionOperationResult<UsageResponse>> ReleaseOrganizationUseAsync(
        SubscriptionUsageRecord record,
        SubscriptionContext context,
        string correlationId)
    {
        var write = CancellationToken.None;

        if (record.CreditTakes is not { Count: > 0 } takes || _credits is null)
        {
            // Every use kept on this path drew its whole quantity, so one with no draw saved was
            // either refused, and reversed then, or is still being written.
            if (await _usage.FindRecordByKeyAsync(
                    record.TenantId, record.SubscriptionId, ReversalOf(record, correlationId).IdempotencyKey, write)
                .ConfigureAwait(false) is null)
            {
                return ReleaseInProgress(correlationId);
            }

            return SubscriptionOperationResult<UsageResponse>.Success(
                DescribeOrganizationUse(
                    record.MeterKey, 0,
                    await OrganizationCreditsAsync(context, record.MeterKey, write).ConfigureAwait(false) ?? 0,
                    allowed: true, replayed: true),
                correlationId);
        }

        // Ledger first: a crash before the grants are restored leaves the customer short, never
        // paid twice. shortcut: no sweep repairs that gap; add one if crashes here are ever seen.
        var released = await _usage.TryAppendRecordAsync(ReversalOf(record, correlationId), write)
            .ConfigureAwait(false);

        if (released)
        {
            await _credits.RestoreAsync(record.TenantId, DrawOf(takes), _time.GetUtcNow().UtcDateTime, write)
                .ConfigureAwait(false);
        }

        return SubscriptionOperationResult<UsageResponse>.Success(
            DescribeOrganizationUse(
                record.MeterKey, 0,
                await OrganizationCreditsAsync(context, record.MeterKey, write).ConfigureAwait(false) ?? 0,
                allowed: true, replayed: !released),
            correlationId);
    }

    /// <summary>
    /// The entry that cancels <paramref name="record"/>. One key for a refusal and a release
    /// alike, so a use can only ever be reversed once.
    /// </summary>
    private static SubscriptionUsageRecord ReversalOf(SubscriptionUsageRecord record, string correlationId) => new()
    {
        TenantId = record.TenantId,
        OrganizationId = record.OrganizationId,
        SubscriptionId = record.SubscriptionId,
        MeterKey = record.MeterKey,
        PeriodKey = record.PeriodKey,
        EntryType = UsageEntryType.Reversal,
        Delta = -record.Delta,
        IdempotencyKey = $"{record.IdempotencyKey}:reversal",
        CompensatesRecordId = record.ItemId,
        SeatNumber = record.SeatNumber,
        OccurredAtUtc = record.OccurredAtUtc,
        RecordedByUserId = record.RecordedByUserId,
        CorrelationId = correlationId
    };

    private static List<UsageCreditTake> TakesOf(CreditDraw draw) =>
    [
        .. draw.Taken.Select(take => new UsageCreditTake
        {
            GrantId = take.Grant.ItemId,
            SubscriptionId = take.Grant.SubscriptionId,
            Amount = take.Amount
        })
    ];

    /// <summary>
    /// A saved draw, rebuilt for <see cref="ReturnCreditsAsync"/>. Only the grant's id and owner
    /// are read back: the restore addresses a grant by id, and the owner splits off the
    /// organization's share.
    /// </summary>
    private static CreditDraw DrawOf(IReadOnlyList<UsageCreditTake> takes) =>
        new(
            takes.Sum(take => take.Amount),
            [
                .. takes.Select(take => new CreditTake(
                    new SubscriptionCreditGrant { ItemId = take.GrantId, SubscriptionId = take.SubscriptionId },
                    take.Amount))
            ]);

    private static SubscriptionOperationResult<UsageResponse> ReleaseInProgress(string correlationId) =>
        Failure(
            PaymentFailureKind.Conflict,
            "subscription_usage_release_in_progress",
            "This use is still being recorded. Retry the release once the recording call has returned.",
            correlationId);

    private static SubscriptionOperationResult<UsageResponse> ReleasePeriodClosed(string correlationId) =>
        Failure(
            PaymentFailureKind.Conflict,
            "subscription_usage_release_period_closed",
            "The period this use was counted in has closed for billing; correct it with a credit note instead.",
            correlationId);

    /// <summary>
    /// Whether this meter lands on a place the resolved caller holds.
    /// </summary>
    private static bool IsSpentFromAPlace(ResolvedSubscription? drawnOn, string meterKey) =>
        drawnOn is { SeatNumber: not null } &&
        FindMeter(drawnOn.Subscription, meterKey) is not null;

    /// <summary>
    /// Whether any plan the organization sells per person meters this key.
    /// </summary>
    /// <remarks>
    /// Includes a subscription still awaiting its first payment, which the repository returns
    /// alongside the live ones. A named user refused while that checkout is pending is refused for
    /// the right reason: the plan they are meant to spend exists, they just hold no place on it yet.
    /// </remarks>
    private async Task<bool> IsSoldPerPersonAsync(
        SubscriptionContext context,
        string meterKey,
        DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        var memberBased = await _subscriptions.ListLiveMemberBasedAsync(
            context.TenantId, context.OrganizationId, nowUtc, cancellationToken).ConfigureAwait(false);

        return memberBased.Any(subscription => FindMeter(subscription, meterKey) is not null);
    }

    public async Task<SubscriptionOperationResult<IReadOnlyList<UsageResponse>>> GetCurrentUsageAsync(
        string? organizationId,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var read = await ReadCurrentAsync(
            organizationId,
            UsageReadMode.Authoritative,
            correlationId,
            cancellationToken).ConfigureAwait(false);

        return read.IsSuccess
            ? SubscriptionOperationResult<IReadOnlyList<UsageResponse>>.Success(
                read.Value!.Items,
                correlationId)
            : SubscriptionOperationResult<IReadOnlyList<UsageResponse>>.Failure(
                read.FailureKind,
                read.ErrorCode!,
                read.ErrorMessage!,
                correlationId);
    }

    public async Task<SubscriptionOperationResult<IReadOnlyList<UsageResponse>>> ReadMineAsync(
        string? organizationId,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var resolution = await _contextResolver.ResolveAsync(
            correlationId,
            organizationId,
            cancellationToken).ConfigureAwait(false);

        if (!resolution.IsSuccess)
        {
            return resolution.ToFailure<IReadOnlyList<UsageResponse>>(correlationId);
        }

        var context = resolution.Context!;
        var now = _time.GetUtcNow().UtcDateTime;

        var resolved = await ResolveAllAsync(context, now, cancellationToken).ConfigureAwait(false);

        if (resolved.Count == 0)
        {
            return SubscriptionOperationResult<IReadOnlyList<UsageResponse>>.Failure(
                PaymentFailureKind.NotFound,
                "subscription_not_found",
                "This caller has no active subscription.",
                correlationId);
        }

        var items = new List<UsageResponse>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // In resolution order, which is seats before the organization: the first plan to meter a
        // key is the one a recording would spend, so it is the one whose balance to report. A later
        // plan metering the same key is passed over rather than added, because two rows for one
        // meter leave a reader no way to tell which of them they are about to draw down.
        foreach (var candidate in resolved)
        {
            var read = await ReadAuthoritativeAsync(
                context,
                candidate.Subscription,
                now,
                correlationId,
                cancellationToken,
                candidate.SeatNumber).ConfigureAwait(false);

            if (!read.IsSuccess)
            {
                return SubscriptionOperationResult<IReadOnlyList<UsageResponse>>.Failure(
                    read.FailureKind,
                    read.ErrorCode!,
                    read.ErrorMessage!,
                    correlationId);
            }

            foreach (var item in read.Value!)
            {
                if (seen.Add(item.MeterKey))
                {
                    items.Add(item);
                }
            }
        }

        return SubscriptionOperationResult<IReadOnlyList<UsageResponse>>.Success(
            items,
            correlationId);
    }

    /// <summary>
    /// Everything this caller may draw on, seats first, or the organization's own alone when seats
    /// are not wired up.
    /// </summary>
    private async Task<IReadOnlyList<ResolvedSubscription>> ResolveAllAsync(
        SubscriptionContext context,
        DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        if (_resolver is not null)
        {
            return await _resolver.ResolveAsync(context, nowUtc, cancellationToken).ConfigureAwait(false);
        }

        var organization = await _subscriptions.GetLiveAsync(
            context.TenantId, context.OrganizationId, nowUtc, cancellationToken).ConfigureAwait(false);

        return organization is null
            ? []
            : [new ResolvedSubscription(organization, SeatNumber: null)];
    }

    public async Task<SubscriptionOperationResult<UsageCurrentRead>> ReadCurrentAsync(
        string? organizationId,
        UsageReadMode readMode,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var startedAt = _time.GetTimestamp();

        var resolution = await _contextResolver.ResolveAsync(
            correlationId,
            organizationId,
            cancellationToken).ConfigureAwait(false);

        if (!resolution.IsSuccess)
        {
            return resolution.ToFailure<UsageCurrentRead>(correlationId);
        }

        var context = resolution.Context!;
        var now = _time.GetUtcNow().UtcDateTime;

        // Deliberately the organization's own subscription, unchanged. This read answers for every
        // meter at once and is built around one subscription throughout — it counts how many
        // meter-windows the plan should have and refuses a projection that holds fewer, which is a
        // judgement that has no meaning spread across two plans. Reading a caller's own seat
        // allowance belongs with the per-seat counters, where the projection learns about seats.
        var subscription = await _subscriptions.GetLiveAsync(
            context.TenantId,
            context.OrganizationId,
            now,
            cancellationToken).ConfigureAwait(false);

        if (subscription is null)
        {
            return await ReadOrganizationCreditsAsync(context, readMode, startedAt, now, correlationId, cancellationToken).ConfigureAwait(false);
        }

        // Fetched once regardless of readMode: there is no authoritative per-user counter to choose
        // between, so a per-user breakdown always comes from the projection collection, the same
        // source the "projection" readMode uses for the aggregate.
        var userItems = await ListUserItemsAsync(context, subscription, now, cancellationToken).ConfigureAwait(false);

        var fallback = UsageReadFallback.None;

        if (readMode == UsageReadMode.Projection)
        {
            var projected = await ReadProjectionAsync(context, subscription, now, cancellationToken).ConfigureAwait(false);

            // How many meter-windows the plan says this subscription has right now. The projection is
            // only allowed to answer if it holds all of them.
            var expected = CountCurrentWindows(subscription, now);

            if (projected.Count == expected && expected > 0)
            {
                return ReadOf(
                    projected,
                    userItems,
                    readMode,
                    UsageReadMode.Projection,
                    UsageReadFallback.None,
                    startedAt,
                    now,
                    context,
                    subscription,
                    correlationId);
            }

            // Two different situations, reported as two different fallbacks.
            //
            // Nothing published is a subscription the projection has never covered - activated before
            // the collection existed, or a seed that has not run. Some published is worse: a publish
            // or a seed was lost for a subscription it does cover.
            //
            // Either way the counters answer the WHOLE request, not just the missing part. Returning
            // the published subset would omit meters the plan defines, with nothing in the body to
            // say so, and a caller drawing a usage screen from it would show fewer meters than the
            // subscription has. The two modes must return equivalent data, and a subset is not
            // equivalent.
            fallback = projected.Count == 0
                ? UsageReadFallback.ProjectionEmpty
                : UsageReadFallback.ProjectionPartial;

            // A partial projection is a lost write, so it is repaired rather than merely reported.
            // Best effort: the read has an answer either way, and it must not fail because a repair
            // could not be scheduled.
            if (fallback == UsageReadFallback.ProjectionPartial)
            {
                _logger.LogWarning(
                    "Usage projection is incomplete for this subscription; falling back to counters " +
                    "and scheduling a repair TenantId={TenantId} " +
                    "OrganizationHash={OrganizationHash} SubscriptionId={SubscriptionId} " +
                    "Published={Published} Expected={Expected} CorrelationId={CorrelationId}",
                    PaymentLogValue.Id(context.TenantId),
                    PaymentLogValue.Hash(context.OrganizationId),
                    PaymentLogValue.Id(subscription.ItemId),
                    projected.Count,
                    expected,
                    correlationId);

                await _scheduler.ScheduleUsageProjectionRefreshAsync(
                    context.TenantId,
                    context.OrganizationId,
                    subscription.ItemId,
                    correlationId,
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                _logger.LogInformation(
                    "Usage projection holds nothing for this subscription; falling back to counters " +
                    "TenantId={TenantId} OrganizationHash={OrganizationHash} " +
                    "SubscriptionId={SubscriptionId} CorrelationId={CorrelationId}",
                    PaymentLogValue.Id(context.TenantId),
                    PaymentLogValue.Hash(context.OrganizationId),
                    PaymentLogValue.Id(subscription.ItemId),
                    correlationId);
            }
        }

        var authoritative = await ReadAuthoritativeAsync(
            context,
            subscription,
            now,
            correlationId,
            cancellationToken).ConfigureAwait(false);

        return authoritative.IsSuccess
            ? ReadOf(
                authoritative.Value!,
                userItems,
                readMode,
                UsageReadMode.Authoritative,
                fallback,
                startedAt,
                newestAgeSeconds: null,
                stale: false,
                context,
                subscription,
                correlationId)
            : SubscriptionOperationResult<UsageCurrentRead>.Failure(
                authoritative.FailureKind,
                authoritative.ErrorCode!,
                authoritative.ErrorMessage!,
                correlationId);
    }

    /// <summary>
    /// How many meter-windows the plan says are current, which is what a complete projection holds.
    /// </summary>
    /// <remarks>
    /// A meter whose period cannot be resolved is not counted. Its absence from the projection is
    /// then not treated as incompleteness, which matters because the authoritative read refuses the
    /// whole request for such a meter — counting it here would make every projection read of an
    /// unresolvable subscription report a partial fallback on the way to that refusal.
    /// </remarks>
    /// <summary>
    /// The subscription this caller's usage of one meter belongs to.
    /// </summary>
    /// <remarks>
    /// Falls back to the organization's own subscription when no resolver is supplied, which is
    /// what every caller had before seats existed and what every test constructing this service
    /// without one still gets.
    /// <para>
    /// When a resolver is there but nothing it returned meters this key, the first resolved
    /// subscription is handed back anyway so the caller is told "that plan has no such meter"
    /// rather than "you have no subscription" — two different problems that send a support
    /// engineer to two different places.
    /// </para>
    /// </remarks>
    private async Task<ResolvedSubscription?> ResolveForMeterAsync(
        SubscriptionContext context,
        string meterKey,
        DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        var resolved = await ResolveAllAsync(context, nowUtc, cancellationToken).ConfigureAwait(false);

        return SubscriberSubscriptionSelection.ForMeter(resolved, meterKey)
            ?? resolved.FirstOrDefault();
    }

    private static int CountCurrentWindows(SubscriptionDetail subscription, DateTime asOfUtc)
    {
        var windows = 0;

        foreach (var meter in subscription.Plan.Meters)
        {
            if (MeterPeriodResolver.TryGetPeriod(subscription, meter, asOfUtc, out _))
            {
                windows++;
            }
        }

        return windows;
    }

    /// <summary>
    /// Current usage from the authoritative counters, in one round trip rather than one per meter.
    /// </summary>
    /// <remarks>
    /// Batched by composed counter id, not by period key. The meters of one subscription do not share
    /// a period: a never-reset capacity meter lives under
    /// <c>MeterPeriodResolver.LifetimePeriodKey</c> while its periodic neighbours use the billing
    /// schedule's key. A batch filtered by any single period would quietly have returned nothing for
    /// the others and reported them as unused.
    /// </remarks>
    private async Task<SubscriptionOperationResult<List<UsageResponse>>> ReadAuthoritativeAsync(
        SubscriptionContext context,
        SubscriptionDetail subscription,
        DateTime now,
        string correlationId,
        CancellationToken cancellationToken,
        int? seat = null)
    {
        var windows = new List<(PlanMeter Meter, BillingPeriod Period)>();

        foreach (var meter in subscription.Plan.Meters)
        {
            if (!MeterPeriodResolver.TryGetPeriod(subscription, meter, now, out var period))
            {
                return SubscriptionOperationResult<List<UsageResponse>>.Failure(
                    PaymentFailureKind.Unavailable,
                    "subscription_schedule_unavailable",
                    "The usage period could not be determined.",
                    correlationId);
            }

            windows.Add((meter, period));
        }

        var counters = await _usage.GetCountersAsync(
            context.TenantId,
            windows
                .Select(window => SubscriptionUsageCounter.CreateId(
                    subscription.ItemId,
                    window.Meter.MeterKey,
                    window.Period.Key,
                    seat))
                .ToList(),
            cancellationToken).ConfigureAwait(false);

        var responses = new List<UsageResponse>(windows.Count);

        foreach (var (meter, period) in windows)
        {
            counters.TryGetValue(
                SubscriptionUsageCounter.CreateId(
                    subscription.ItemId, meter.MeterKey, period.Key, seat),
                out var counter);

            // The credits too, as a recording reports them: what credits already paid for this
            // window, and what this caller could still spend once the allowance runs out. Without
            // them a subscriber who bought credits sees only the plan's figure and no sign of them.
            responses.Add(Describe(
                meter,
                period,
                counter?.Balance ?? 0,
                await _allowances.EffectiveAsync(
                    subscription, meter, period, counter, cancellationToken, seat).ConfigureAwait(false),
                allowed: true,
                replayed: false,
                purchasedConsumed: counter?.PurchasedConsumed ?? 0,
                purchasedRemaining: await LiveCreditsAsync(subscription, meter, seat, cancellationToken).ConfigureAwait(false),
                organizationCreditsConsumed: counter?.OrganizationCreditsConsumed ?? 0,
                organizationCreditsRemaining: await OrganizationCreditsAsync(context, meter.MeterKey, cancellationToken).ConfigureAwait(false),
                // A place on a user-wise plan is never per seat.
                seats: seat is null ? MeterAllowance.WindowSeats(subscription, meter, counter) : null));
        }

        return SubscriptionOperationResult<List<UsageResponse>>.Success(responses, correlationId);
    }

    /// <summary>
    /// Current usage from the projection, in one indexed query for the whole subscription.
    /// </summary>
    /// <remarks>
    /// Returns only meters the plan still defines. A projected document outlives a plan change until
    /// its refresh runs, and showing a reader an allowance for a meter the current plan no longer has
    /// would be an allowance nothing can be recorded against.
    /// </remarks>
    private async Task<List<(UsageResponse Response, DateTime UpdatedAtUtc)>> ReadProjectionAsync(
        SubscriptionContext context,
        SubscriptionDetail subscription,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var documents = await _current.ListCurrentAsync(
            context.TenantId,
            context.OrganizationId,
            subscription.ItemId,
            now,
            cancellationToken).ConfigureAwait(false);

        var meters = new HashSet<string>(
            subscription.Plan.Meters.Select(meter => meter.MeterKey),
            StringComparer.Ordinal);

        // A structurally sound read model can still hold two live rows for one meter — a plan
        // change that re-anchors the window before the reconciliation sweep retires the row it
        // superseded. Highest SubscriptionVersion wins, mirroring the merge pipeline's own tie
        // break, so a stale duplicate never outranks the row that superseded it.
        var deduped = documents
            .Where(document => meters.Contains(document.MeterKey))
            .GroupBy(document => document.MeterKey, StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(document => document.SubscriptionVersion).First());

        var results = new List<(UsageResponse, DateTime)>(documents.Count);

        foreach (var document in deduped)
        {
            // ponytail: the projection does not store PurchasedConsumed, so this mode reports what
            // is left to spend but not what credits already paid for (Included already counts it).
            // Store it on SubscriptionUsageCurrent when publishing if a projection reader needs it.
            var purchasedRemaining = FindMeter(subscription, document.MeterKey) is { } plannedMeter
                ? await LiveCreditsAsync(subscription, plannedMeter, null, cancellationToken).ConfigureAwait(false)
                : null;
            var organizationRemaining = await OrganizationCreditsAsync(context, document.MeterKey, cancellationToken).ConfigureAwait(false);

            results.Add((
                new UsageResponse
                {
                    // True because this is a report, not a claim. Whether the next unit may be used
                    // is answered by POST with enforce, and only there.
                    Allowed = true,
                    MeterKey = document.MeterKey,
                    UnitLabel = document.UnitLabel,
                    QuantityScale = document.QuantityScale,
                    PeriodKey = document.PeriodKey,
                    PeriodStartUtc = document.PeriodStartUtc,
                    PeriodEndUtc = document.PeriodEndUtc,
                    Included = document.Included,
                    IncludedPerSeat = document.IncludedPerSeat,
                    Seats = document.Seats,
                    Used = document.Used,
                    Remaining = document.Remaining,
                    Overage = document.Overage,
                    PurchasedRemaining = purchasedRemaining,
                    OrganizationCreditsRemaining = organizationRemaining,
                    Replayed = false
                },
                document.UpdatedAtUtc));
        }

        return results;
    }

    /// <summary>
    /// Every user's own row for the subscription's current windows, mapped to the same response shape
    /// as the aggregate.
    /// </summary>
    /// <remarks>
    /// Best-effort like every other read of this collection: <see cref="UserId"/> being empty on
    /// every entry here would just mean no user has recorded usage yet, not that something is wrong.
    /// </remarks>
    private async Task<List<UsageResponse>> ListUserItemsAsync(
        SubscriptionContext context,
        SubscriptionDetail subscription,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var rows = await _current.ListUserRowsAsync(
            context.TenantId,
            context.OrganizationId,
            subscription.ItemId,
            now,
            cancellationToken).ConfigureAwait(false);

        return rows.Select(row => new UsageResponse
        {
            Allowed = true,
            UserId = row.UserId,
            MeterKey = row.MeterKey,
            UnitLabel = row.UnitLabel,
            QuantityScale = row.QuantityScale,
            PeriodKey = row.PeriodKey,
            PeriodStartUtc = row.PeriodStartUtc,
            PeriodEndUtc = row.PeriodEndUtc,
            Included = row.Included,
            Used = row.Used,
            Remaining = row.Remaining,
            Overage = row.Overage,
            Replayed = false
        }).ToList();
    }

    private SubscriptionOperationResult<UsageCurrentRead> ReadOf(
        List<(UsageResponse Response, DateTime UpdatedAtUtc)> projected,
        List<UsageResponse> userItems,
        UsageReadMode requested,
        UsageReadMode actual,
        UsageReadFallback fallback,
        long startedAt,
        DateTime now,
        SubscriptionContext context,
        SubscriptionDetail subscription,
        string correlationId)
    {
        var threshold = TimeSpan.FromSeconds(
            Math.Max(1, _options.CurrentValue.UsageProjectionStalenessSeconds));

        var newest = projected.Max(entry => entry.UpdatedAtUtc);

        return ReadOf(
            projected.ConvertAll(entry => entry.Response),
            userItems,
            requested,
            actual,
            fallback,
            startedAt,
            (now - newest).TotalSeconds,
            projected.Exists(entry => now - entry.UpdatedAtUtc > threshold),
            context,
            subscription,
            correlationId);
    }

    private SubscriptionOperationResult<UsageCurrentRead> ReadOf(
        List<UsageResponse> items,
        List<UsageResponse> userItems,
        UsageReadMode requested,
        UsageReadMode actual,
        UsageReadFallback fallback,
        long startedAt,
        double? newestAgeSeconds,
        bool stale,
        SubscriptionContext context,
        SubscriptionDetail subscription,
        string correlationId)
    {
        var duration = _time.GetElapsedTime(startedAt);

        // Diagnostics describe the aggregate windows this read mode actually chose between — a
        // per-user row is never what readMode or the staleness threshold are evaluated against, so
        // it is appended after, not folded into DocumentCount or the fallback/staleness figures.
        var diagnostics = new UsageReadDiagnostics
        {
            RequestedMode = requested,
            ActualMode = actual,
            Fallback = fallback,
            DurationMs = duration.TotalMilliseconds,
            DocumentCount = items.Count,
            NewestProjectionAgeSeconds = newestAgeSeconds,
            Stale = stale
        };

        _metrics.RecordRead(requested, actual, fallback, duration, newestAgeSeconds, stale);

        // Slow, stale and fallen-back reads are always logged; an ordinary read is sampled down to
        // debug, because this is one line per call of a dashboard endpoint.
        //
        // Every line names the tenant, organization and subscription. Without them "a read was slow"
        // cannot be turned into "which customer saw it", which is the first question anybody asks.
        // Hashed rather than raw, following PaymentLogValue everywhere else in this module: enough to
        // group and correlate, not enough to identify a subscriber from the log alone. These belong
        // in logs and traces and NOT in metric labels, where a per-tenant dimension would multiply
        // every series by the tenant count.
        if (stale ||
            fallback != UsageReadFallback.None ||
            duration.TotalMilliseconds >= _options.CurrentValue.UsageReadSlowMilliseconds)
        {
            _logger.LogWarning(
                "Current usage read was slow, stale or fell back Mode={Mode} " +
                "ActualMode={ActualMode} Fallback={Fallback} DurationMs={DurationMs} " +
                "Documents={Documents} NewestProjectionAgeSeconds={NewestProjectionAgeSeconds} " +
                "Stale={Stale} TenantId={TenantId} OrganizationHash={OrganizationHash} " +
                "SubscriptionId={SubscriptionId} CorrelationId={CorrelationId} " +
                "TraceId={TraceId}",
                requested,
                actual,
                fallback,
                duration.TotalMilliseconds,
                items.Count,
                newestAgeSeconds,
                stale,
                PaymentLogValue.Id(context.TenantId),
                PaymentLogValue.Hash(context.OrganizationId),
                PaymentLogValue.Id(subscription.ItemId),
                correlationId,
                System.Diagnostics.Activity.Current?.TraceId.ToString());
        }
        else
        {
            _logger.LogDebug(
                "Current usage read Mode={Mode} ActualMode={ActualMode} DurationMs={DurationMs} " +
                "Documents={Documents} TenantId={TenantId} " +
                "OrganizationHash={OrganizationHash} SubscriptionId={SubscriptionId} " +
                "CorrelationId={CorrelationId} TraceId={TraceId}",
                requested,
                actual,
                duration.TotalMilliseconds,
                items.Count,
                PaymentLogValue.Id(context.TenantId),
                PaymentLogValue.Hash(context.OrganizationId),
                PaymentLogValue.Id(subscription.ItemId),
                correlationId,
                System.Diagnostics.Activity.Current?.TraceId.ToString());
        }

        // The same identifiers on the trace span, so a slow read can be found from a trace rather
        // than only by grepping logs for a correlation id.
        var span = System.Diagnostics.Activity.Current;

        if (span is not null)
        {
            span.SetTag("subscription.usage.read_mode", requested.ToString());
            span.SetTag("subscription.usage.read_source", actual.ToString());
            span.SetTag("subscription.usage.fallback", fallback.ToString());
            span.SetTag("subscription.usage.duration_ms", duration.TotalMilliseconds);
            span.SetTag("subscription.usage.documents", items.Count);
            span.SetTag("subscription.usage.stale", stale);
            span.SetTag("subscription.tenant_hash", PaymentLogValue.Id(context.TenantId));
            span.SetTag(
                "subscription.organization_hash",
                PaymentLogValue.Hash(context.OrganizationId));
            span.SetTag("subscription.subscription_hash", PaymentLogValue.Id(subscription.ItemId));
            span.SetTag("subscription.correlation_id", correlationId);
        }

        var allItems = userItems.Count == 0 ? items : items.Concat(userItems).ToList();

        return SubscriptionOperationResult<UsageCurrentRead>.Success(
            new UsageCurrentRead { Items = allItems, Diagnostics = diagnostics },
            correlationId);
    }

    private async Task<SubscriptionOperationResult<UsageResponse>> ApplyAsync(
        RecordUsageRequest request,
        SubscriptionContext context,
        SubscriptionDetail subscription,
        int? seat,
        PlanMeter meter,
        BillingPeriod period,
        DateTime occurredAt,
        string correlationId,
        CancellationToken cancellationToken)
    {
        // A hold against this exact period, taken out atomically against its closure state —
        // Open, and before its boundary if one is set. Nothing about the subscription document
        // itself is re-read here: a period stops admitting claims because SOMETHING marked its
        // closure record Closing (SubscriptionCancellationService.EndNowAsync, or
        // SubscriptionCancellationEffectiveProcessor.TryFinalizeAsync), independent of whichever
        // "now" this request's own earlier GetLiveAsync call happened to read. Rating waits for
        // every outstanding claim to release before it prices this same period — see
        // SubscriptionUsageRatingProcessor — so a claim held here is what makes it impossible for
        // an invoice to be generated while this call could still change the balance it prices.
        var claim = await _closures.TryAcquireClaimAsync(
            context.TenantId,
            subscription.ItemId,
            period.Key,
            request.IdempotencyKey,
            occurredAt,
            cancellationToken).ConfigureAwait(false);

        if (claim == UsageClaimOutcome.Rejected)
        {
            return Failure(
                PaymentFailureKind.NotFound,
                "subscription_not_found",
                "This organization has no active subscription.",
                correlationId);
        }

        try
        {
            // The seat's own opening figure. On a carry-forward meter this is what its previous
            // window left behind — one person's leftovers, not everybody's.
            var opening = await _allowances.OpeningAllowanceAsync(
                subscription,
                meter,
                period,
                cancellationToken,
                seat).ConfigureAwait(false);

            var record = new SubscriptionUsageRecord
            {
                TenantId = context.TenantId,
                OrganizationId = context.OrganizationId,
                SubscriptionId = subscription.ItemId,
                MeterKey = meter.MeterKey,
                PeriodKey = period.Key,
                EntryType = UsageEntryType.Consumption,
                Delta = request.Quantity,
                IdempotencyKey = request.IdempotencyKey,
                OccurredAtUtc = occurredAt,
                Metadata = request.Metadata,
                RecordedByUserId = context.UserId,
                SeatNumber = seat,
                CorrelationId = correlationId
            };

            if (!await _usage.TryAppendRecordAsync(record, cancellationToken).ConfigureAwait(false))
            {
                return await ReplayAsync(
                    subscription,
                    seat,
                    context.UserId,
                    meter,
                    period,
                    opening,
                    correlationId,
                    cancellationToken).ConfigureAwait(false);
            }

            // The record is written, so this use now has to be settled one way or the other: the
            // counter moved, credits drawn, or a refusal reversed. None of that listens for the
            // caller going away. A refusal whose reversal stopped halfway would leave a use
            // nobody was allowed to make counted and billed.
            var write = CancellationToken.None;

            var counter = await _usage.ApplyDeltaAsync(
                SeedFor(context, subscription, seat, meter, period, opening),
                request.Quantity,
                write).ConfigureAwait(false);

            // A seat increase whose raise was lost is caught up before this use is judged, so it is
            // measured against the seats actually bought (spec 013, Amendment 1).
            if (_seatRaiser is not null)
            {
                counter = await _seatRaiser.CatchUpAsync(subscription, meter, counter, write).ConfigureAwait(false);
            }

            // The window's own snapshot, not the figure just computed: it was frozen when the
            // window opened, so a carried-forward allowance cannot shift mid-window because the
            // previous window's counter was repaired or the plan was edited underneath this
            // caller.
            var allowance = MeterAllowance.Effective(counter, opening);

            // Credits are spent only for what the plan's allowance could not cover, and only after
            // the increment above has settled who is past it: the counter is still the one
            // authority, and two recordings at the boundary each draw only their own share of the
            // excess. A recording inside the allowance never reads a grant at all.
            var (drawnCounter, draw) = await DrawCreditsAsync(
                subscription, meter, seat, counter, allowance, request.Quantity, write).ConfigureAwait(false);

            // Judged on this call's own increment plus what it drew, never on the counter read back
            // after the draw: that read can already hold a concurrent recording's increment without
            // the credits it is about to draw, and would refuse a use its own credits paid for.
            var withinAllowance = counter.Balance <= allowance + (draw?.Drawn ?? 0);

            counter = drawnCounter;
            allowance = MeterAllowance.Effective(counter, opening);

            if (counter.Balance < 0)
            {
                return await RefuseAsync(
                    record,
                    context,
                    subscription,
                    seat,
                    meter,
                    period,
                    allowance,
                    correlationId,
                    write).ConfigureAwait(false);
            }

            if (request.Enforce && !withinAllowance && !meter.PermitsBeyondAllowance)
            {
                // Refused whole, so whatever credits it drew go back first. Partly paid for is
                // still not allowed, and a refused call must change nothing.
                counter = await ReturnCreditsAsync(subscription, counter, draw, write).ConfigureAwait(false);
                allowance = MeterAllowance.Effective(counter, opening);

                return await RefuseAsync(
                    record,
                    context,
                    subscription,
                    seat,
                    meter,
                    period,
                    allowance,
                    correlationId,
                    write).ConfigureAwait(false);
            }

            // Every pace, checked after the amount. A use the period already refused never
            // reaches here, so a refused call consumes none of the short windows either. All are
            // counted before any is judged: the answer names every limit this use went past, not
            // only the first one found.
            var limits = meter.EffectiveSubLimits();
            var exceeded = new List<PlanMeterSubLimit>();
            var paces = new List<(PlanMeterSubLimit Limit, decimal Used)>();

            foreach (var limit in limits)
            {
                var pace = await ApplyPaceAsync(
                    context, subscription, seat, meter, limit, occurredAt, request.Quantity,
                    write).ConfigureAwait(false);

                paces.Add((limit, pace.Balance));

                if (pace.Exceeded)
                {
                    exceeded.Add(limit);
                }
            }

            if (request.Enforce &&
                exceeded.Exists(limit => limit.Behaviour == MeterSubLimitBehaviour.Refuse))
            {
                // Every window is put back, not only the one that refused. A limit left holding a
                // use nobody was allowed to make would open its next window already spent - and
                // with several limits, the one that refused is rarely the only one counted.
                foreach (var limit in limits)
                {
                    await ReversePaceAsync(
                        context, subscription, seat, meter, limit, occurredAt, request.Quantity,
                        write).ConfigureAwait(false);
                }

                counter = await ReturnCreditsAsync(subscription, counter, draw, write).ConfigureAwait(false);
                allowance = MeterAllowance.Effective(counter, opening);

                return await RefuseAsync(
                    record,
                    context,
                    subscription,
                    seat,
                    meter,
                    period,
                    allowance,
                    correlationId,
                    write,
                    exceeded,
                    // What the windows hold once this refused use is put back.
                    [.. paces.Select(pace => PaceStateOf(
                        pace.Limit, pace.Used - request.Quantity, occurredAt))]).ConfigureAwait(false);
            }

            // Only once the use is kept: a refused one already gave its credits back. Saved before
            // the claim is released, which is what tells a release this use has settled.
            if (draw is not null)
            {
                await _usage.SetCreditTakesAsync(record.TenantId, record.ItemId, TakesOf(draw), write).ConfigureAwait(false);
            }

            var liveCredits = await LiveCreditsAsync(subscription, meter, seat, write).ConfigureAwait(false);
            var organizationCredits = await OrganizationCreditsAsync(context, meter.MeterKey, write).ConfigureAwait(false);

            await _thresholds.EvaluateAsync(
                subscription,
                counter,
                correlationId,
                write,
                (liveCredits ?? 0) + (organizationCredits ?? 0)).ConfigureAwait(false);

            if (draw is not null && _credits is not null)
            {
                var announcedAt = _time.GetUtcNow().UtcDateTime;
                await _credits.AnnounceExhaustedAsync(subscription, draw, announcedAt, correlationId, write).ConfigureAwait(false);
                await _credits.AnnounceOrganizationExhaustedAsync(draw, announcedAt, correlationId, write).ConfigureAwait(false);
            }

            // Published from the final counter state, synchronously, before this call reports
            // success. Placed after every branch that could still reverse the balance, so what a
            // direct reader sees is the figure this response carries and never the momentary one an
            // enforced refusal passes through on its way to being undone.
            var projection = await _projection.PublishAsync(
                subscription,
                meter,
                period,
                counter,
                allowance,
                correlationId,
                write,
                holderUserId: context.UserId,
                subLimits: paces.Count == 0
                    ? null
                    : [.. paces.Select(pace => PaceStateOf(pace.Limit, pace.Used, occurredAt))]).ConfigureAwait(false);

            // Only on the path that actually changed a balance, never on a replay — a retried
            // idempotent request must not add this user's contribution a second time, even though
            // the aggregate publish above is harmless to repeat.
            await _projection.PublishUserDeltaAsync(
                subscription,
                meter,
                period,
                context.UserId,
                request.Quantity,
                allowance,
                correlationId,
                write).ConfigureAwait(false);

            _logger.LogInformation(
                "Usage recorded TenantId={TenantId} OrganizationHash={OrganizationHash} " +
                "SubscriptionId={SubscriptionId} Meter={Meter} Balance={Balance} " +
                "Included={Included} CorrelationId={CorrelationId}",
                PaymentLogValue.Id(context.TenantId),
                PaymentLogValue.Hash(context.OrganizationId),
                PaymentLogValue.Id(subscription.ItemId),
                PaymentLogValue.Label(meter.MeterKey),
                counter.Balance,
                allowance,
                correlationId);

            return SubscriptionOperationResult<UsageResponse>.Success(
                Describe(
                    meter,
                    period,
                    counter.Balance,
                    allowance,
                    allowed: withinAllowance || meter.PermitsBeyondAllowance,
                    replayed: false,
                    projection,
                    // The only way the pace reaches the caller. A cap that reports instead of
                    // refusing and then says nothing has capped nothing at all — the consumer is
                    // the one that can slow down, and it can only do so on being told.
                    subLimitExceeded: exceeded.Count > 0,
                    exceeded: exceeded,
                    purchasedConsumed: counter.PurchasedConsumed,
                    purchasedRemaining: liveCredits,
                    organizationCreditsConsumed: counter.OrganizationCreditsConsumed,
                    organizationCreditsRemaining: organizationCredits),
                correlationId);
        }
        finally
        {
            // Released only by whichever call actually acquired the claim fresh. A concurrent
            // duplicate that saw AlreadyClaimed must not release it here: the call that is still
            // holding it — genuinely in flight, mid-write — has not finished yet, and releasing
            // on its behalf would let rating proceed while that write is still outstanding. A
            // sequential retry after the original call already completed and released needs no
            // release of its own either, since there is nothing left to reverse.
            if (claim == UsageClaimOutcome.Acquired)
            {
                await _closures.ReleaseClaimAsync(
                    context.TenantId,
                    subscription.ItemId,
                    period.Key,
                    request.IdempotencyKey,
                    // Always released, or rating waits on a claim nobody is holding any more.
                    CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Undoes a recording that took an enforced meter past its allowance.
    /// </summary>
    /// <remarks>
    /// A compensating entry rather than a deletion: the ledger is append-only, so the refusal
    /// and what caused it both stay visible. The counter is decremented by the same amount, so
    /// a refused call leaves the balance exactly where it was.
    /// </remarks>
    /// <remarks>
    /// <paramref name="seat"/> is the seat the use was applied to, and it has to be the same one:
    /// the reversal decrements whatever counter the original increment landed on, and reversing
    /// against a different one would leave the refused use still spent.
    /// </remarks>
    private async Task<SubscriptionOperationResult<UsageResponse>> RefuseAsync(
        SubscriptionUsageRecord record,
        SubscriptionContext context,
        SubscriptionDetail subscription,
        int? seat,
        PlanMeter meter,
        BillingPeriod period,
        decimal allowance,
        string correlationId,
        CancellationToken cancellationToken,
        IReadOnlyList<PlanMeterSubLimit>? exceeded = null,
        IReadOnlyList<SubscriptionUsageCurrentSubLimit>? paces = null)
    {
        await _usage.TryAppendRecordAsync(ReversalOf(record, correlationId), cancellationToken).ConfigureAwait(false);

        var counter = await _usage.ApplyDeltaAsync(
            SeedFor(context, subscription, seat, meter, period, allowance),
            -record.Delta,
            cancellationToken).ConfigureAwait(false);

        // The post-reversal counter, which is the balance the caller is about to be shown and the
        // only one a reader should ever see. The exceeded balance existed for the duration of two
        // Mongo calls and was never a state anybody was entitled to.
        var projection = await _projection.PublishAsync(
            subscription,
            meter,
            period,
            counter,
            allowance,
            correlationId,
            cancellationToken,
            holderUserId: context.UserId,
            subLimits: paces).ConfigureAwait(false);

        // No user delta here: this user's row is only incremented on the success path, after every
        // refusal branch, so a refused call never touched it and has nothing to compensate.
        // Decrementing it would push the row below what this user actually used.

        _logger.LogInformation(
            "Usage refused because the resulting balance is outside its allowed range TenantId={TenantId} " +
            "SubscriptionId={SubscriptionId} Meter={Meter} Balance={Balance} " +
            "Included={Included} CorrelationId={CorrelationId}",
            PaymentLogValue.Id(context.TenantId),
            PaymentLogValue.Id(subscription.ItemId),
            PaymentLogValue.Label(meter.MeterKey),
            counter.Balance,
            allowance,
            correlationId);

        return SubscriptionOperationResult<UsageResponse>.Success(
            Describe(
                meter,
                period,
                counter.Balance,
                allowance,
                allowed: false,
                replayed: false,
                projection,
                exceeded: exceeded),
            correlationId);
    }

    /// <summary>
    /// Answers a repeated call with the same outcome as the first, without counting it again.
    /// </summary>
    private async Task<SubscriptionOperationResult<UsageResponse>> ReplayAsync(
        SubscriptionDetail subscription,
        int? seat,
        string? holderUserId,
        PlanMeter meter,
        BillingPeriod period,
        decimal allowance,
        string correlationId,
        CancellationToken cancellationToken)
    {
        // The counter the first call applied to — the place's own where it drew on one. Read by
        // the subscription's id alone, a place's replay answered with a balance that was not its.
        var counter = await _usage.GetCounterAsync(
            subscription.TenantId,
            SubscriptionUsageCounter.CreateId(
                subscription.ItemId,
                meter.MeterKey,
                period.Key,
                seat),
            cancellationToken).ConfigureAwait(false);

        if (counter is not null)
        {
            // A counter last written before the seat was stored on it.
            counter.SeatNumber ??= seat;
        }

        var balance = counter?.Balance ?? 0;

        // A replay counts nothing again, but it is also the retry a caller was told to make when a
        // publish failed — so it republishes. The version condition makes that free when the
        // projection is already current: the write matches nothing and changes nothing.
        var projection = UsageProjectionState.Published;

        if (counter is not null)
        {
            projection = ToState(await _projection.PublishAsync(
                subscription,
                meter,
                period,
                counter,
                allowance,
                correlationId,
                cancellationToken,
                holderUserId: holderUserId).ConfigureAwait(false));
        }

        return SubscriptionOperationResult<UsageResponse>.Success(
            Describe(
                meter,
                period,
                balance,
                allowance,
                allowed: balance <= allowance || meter.PermitsBeyondAllowance,
                replayed: true,
                projection),
            correlationId);
    }

    /// <summary>
    /// The counter a use is applied to, seeded with what its window opened holding.
    /// </summary>
    /// <remarks>
    /// <paramref name="seat"/> is what separates one person's allowance from another's on the same
    /// subscription. Null for an organization's own plan, which composes exactly the identity every
    /// counter already stored uses, so no balance moves and nothing needs migrating.
    /// <para>
    /// The allowance is the plan's included quantity either way, and that is the whole of the
    /// per-seat model: five seats on a plan including ten million is ten million each, because each
    /// counts separately against the same figure.
    /// </para>
    /// </remarks>
    /// <summary>
    /// Counts a use against the meter's short window, and says whether it went past its cap.
    /// </summary>
    /// <remarks>
    /// Its own counter on its own window, addressed exactly as a period's is — the short window's
    /// key comes from a separate keyspace, so a meter billed daily with a daily cap still counts
    /// two different things rather than one.
    /// <para>
    /// A meter with no cap does nothing here and costs nothing: no counter is written, and none is
    /// read.
    /// </para>
    /// </remarks>
    private async Task<(bool Exceeded, decimal Balance)> ApplyPaceAsync(
        SubscriptionContext context,
        SubscriptionDetail subscription,
        int? seat,
        PlanMeter meter,
        PlanMeterSubLimit limit,
        DateTime occurredAt,
        decimal quantity,
        CancellationToken cancellationToken)
    {
        if (limit.Rolling)
        {
            return await ApplyRollingPaceAsync(
                context, subscription, seat, meter, limit, occurredAt, quantity,
                cancellationToken).ConfigureAwait(false);
        }

        var counter = await _usage.ApplyDeltaAsync(
            PaceSeedFor(context, subscription, seat, meter, limit, occurredAt),
            quantity,
            cancellationToken).ConfigureAwait(false);

        return (counter.Balance > limit.Quantity, counter.Balance);
    }

    /// <summary>
    /// The same question against a window that ends now rather than one on the clock.
    /// </summary>
    /// <remarks>
    /// One write, as the fixed window is, and for the same reason: the minute's bucket is
    /// incremented atomically and the document comes back already holding this caller's own use, so
    /// the sum computed from it is the sum including them. A rolling limit read from the ledger
    /// instead would be a check two callers could both pass on their way past the cap.
    /// </remarks>
    private async Task<(bool Exceeded, decimal Balance)> ApplyRollingPaceAsync(
        SubscriptionContext context,
        SubscriptionDetail subscription,
        int? seat,
        PlanMeter meter,
        PlanMeterSubLimit limit,
        DateTime occurredAt,
        decimal quantity,
        CancellationToken cancellationToken)
    {
        var span = RollingWindowKey.SpanOf(limit.Window, CountOf(limit));
        var seed = RollingPaceSeedFor(context, subscription, seat, meter, limit, occurredAt);

        // Read from a separate query rather than from the seed: what a previous write left behind
        // is what this one prunes, so the map never carries more than two spans of history.
        var stale = RollingWindowKey.Expired(
            await CurrentBucketsAsync(context, seed, cancellationToken).ConfigureAwait(false), span, occurredAt);

        var counter = await _usage.ApplyBucketDeltaAsync(
            seed,
            RollingWindowKey.BucketFor(occurredAt),
            quantity,
            stale,
            cancellationToken).ConfigureAwait(false);

        var spent = RollingWindowKey.SumWithin(counter.Buckets, span, occurredAt);

        return (spent > limit.Quantity, spent);
    }

    /// <summary>
    /// The buckets a rolling counter already holds, or none when it has never been written.
    /// </summary>
    /// <remarks>
    /// Only ever used to decide what to prune, never to decide whether the cap is exceeded — that
    /// is answered from the document the increment itself returns. A stale read here costs a
    /// pruning pass, not a wrong answer.
    /// </remarks>
    private async Task<IReadOnlyDictionary<string, decimal>?> CurrentBucketsAsync(
        SubscriptionContext context,
        SubscriptionUsageCounter seed,
        CancellationToken cancellationToken) =>
        (await _usage.GetCounterAsync(context.TenantId, seed.ItemId, cancellationToken).ConfigureAwait(false))?.Buckets;

    /// <summary>
    /// One, unless the plan asked for a longer span. Guards a stored zero or a negative, which
    /// would otherwise ask for a window of no length and refuse every use ever made.
    /// </summary>
    private static int CountOf(PlanMeterSubLimit limit) => Math.Max(1, limit.WindowCount);

    /// <summary>One pace as a direct reader of the projection is shown it.</summary>
    private static SubscriptionUsageCurrentSubLimit PaceStateOf(
        PlanMeterSubLimit limit,
        decimal used,
        DateTime occurredAt)
    {
        var count = CountOf(limit);

        return new SubscriptionUsageCurrentSubLimit
        {
            Window = limit.Window,
            WindowCount = count,
            Rolling = limit.Rolling,
            Behaviour = limit.Behaviour,
            Quantity = limit.Quantity,
            Used = used,
            Remaining = Math.Max(0, limit.Quantity - used),
            Exceeded = used > limit.Quantity,
            WindowStartUtc = limit.Rolling
                ? occurredAt - RollingWindowKey.SpanOf(limit.Window, count)
                : UsageWindowKey.StartOf(limit.Window, occurredAt, count),
            WindowEndUtc = limit.Rolling
                ? null
                : UsageWindowKey.EndOf(limit.Window, occurredAt, count)
        };
    }

    /// <summary>Puts back what <see cref="ApplyPaceAsync"/> counted, for a use that was refused.</summary>
    private async Task ReversePaceAsync(
        SubscriptionContext context,
        SubscriptionDetail subscription,
        int? seat,
        PlanMeter meter,
        PlanMeterSubLimit limit,
        DateTime occurredAt,
        decimal quantity,
        CancellationToken cancellationToken)
    {
        if (limit.Rolling)
        {
            await _usage.ApplyBucketDeltaAsync(
                RollingPaceSeedFor(context, subscription, seat, meter, limit, occurredAt),
                RollingWindowKey.BucketFor(occurredAt),
                -quantity,
                [],
                cancellationToken).ConfigureAwait(false);

            return;
        }

        await _usage.ApplyDeltaAsync(
            PaceSeedFor(context, subscription, seat, meter, limit, occurredAt),
            -quantity,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The counter one short window uses, seeded with the cap it is measured against.
    /// </summary>
    /// <remarks>
    /// Kept only as long as the window it counts plus the usual retention, because a short window
    /// produces a counter per hour or per day and they are of no interest once the period they sit
    /// inside has been rated.
    /// </remarks>
    /// <remarks>
    /// Addressed by the count as well as the window: a plan authored with one window per block
    /// uses the identity every counter already stored has, because <see
    /// cref="UsageWindowKey.Create(UsageWindow, DateTime, int)"/> reduces to the same three
    /// overload for a count of one. A plan spanning several windows in one block gets a
    /// correspondingly wider counter — that width is the whole reason this overload exists rather
    /// than one that only ever sees a single window, which is what let a plan authored for six
    /// hours enforce one silently instead.
    /// </remarks>
    private SubscriptionUsageCounter PaceSeedFor(
        SubscriptionContext context,
        SubscriptionDetail subscription,
        int? seat,
        PlanMeter meter,
        PlanMeterSubLimit limit,
        DateTime occurredAt)
    {
        var window = limit.Window;
        var cap = limit.Quantity;
        var count = CountOf(limit);
        var key = UsageWindowKey.Create(window, occurredAt, count);

        return new SubscriptionUsageCounter
        {
            ItemId = SubscriptionUsageCounter.CreateId(
                subscription.ItemId, meter.MeterKey, key, seat),
            SeatNumber = seat,
            TenantId = context.TenantId,
            OrganizationId = context.OrganizationId,
            SubscriptionId = subscription.ItemId,
            MeterKey = meter.MeterKey,
            PeriodKey = key,
            LimitSnapshot = cap,
            PeriodStartUtc = UsageWindowKey.StartOf(window, occurredAt, count),
            PeriodEndUtc = UsageWindowKey.EndOf(window, occurredAt, count),
            ExpiresAtUtc = UsageWindowKey.EndOf(window, occurredAt, count)
                .AddDays(Math.Max(1, _options.CurrentValue.CounterRetentionDays))
        };
    }

    /// <summary>
    /// The counter a rolling rule spends against, named for the rule rather than for any instant.
    /// </summary>
    /// <remarks>
    /// One counter for the whole rule, not one per window: a rolling window has no start of its own
    /// to be named after. Its life is measured from the last use it saw, because nothing else will
    /// ever retire it.
    /// </remarks>
    private SubscriptionUsageCounter RollingPaceSeedFor(
        SubscriptionContext context,
        SubscriptionDetail subscription,
        int? seat,
        PlanMeter meter,
        PlanMeterSubLimit limit,
        DateTime occurredAt)
    {
        var cap = limit.Quantity;
        var key = RollingWindowKey.Create(limit.Window, CountOf(limit));
        var span = RollingWindowKey.SpanOf(limit.Window, CountOf(limit));

        return new SubscriptionUsageCounter
        {
            ItemId = SubscriptionUsageCounter.CreateId(
                subscription.ItemId, meter.MeterKey, key, seat),
            SeatNumber = seat,
            TenantId = context.TenantId,
            OrganizationId = context.OrganizationId,
            SubscriptionId = subscription.ItemId,
            MeterKey = meter.MeterKey,
            PeriodKey = key,
            LimitSnapshot = cap,
            PeriodStartUtc = occurredAt - span,
            PeriodEndUtc = occurredAt,
            ExpiresAtUtc = occurredAt
                .Add(span)
                .AddDays(Math.Max(1, _options.CurrentValue.CounterRetentionDays))
        };
    }

    /// <summary>
    /// Pays for the part of this recording the plan's allowance did not cover from credit grants,
    /// and records on the counter how much was paid for that way.
    /// </summary>
    /// <remarks>
    /// Only a positive recording draws. ponytail: a negative correction never gives credits back,
    /// even one that takes the balance back under what credits paid for; refund through a grant if
    /// that ever matters.
    /// <para>
    /// The counter is raised before any grant is touched and lowered by whatever the grants could
    /// not cover, and none of these writes stop for the caller's cancellation: the counter has
    /// already moved. A crash part way therefore leaves the counter claiming more was paid for
    /// than the grants gave, which costs the customer nothing. The other order would leave credits
    /// spent that rating then bills a second time as overage, with no record to repair it from.
    /// </para>
    /// </remarks>
    /// <remarks>
    /// Three sources, in the order the offer's spend order puts them (spec 005). Every credit drawn,
    /// from whichever source, raises <c>PurchasedConsumed</c>, which is what lifts the window's
    /// effective allowance; the organization's share is counted beside it for reporting.
    /// <para>
    /// <see cref="CreditSpendOrder.OrganizationCreditsFirst"/> spends the organization's credits for
    /// this recording before the allowance is consulted at all, so the allowance is left for later;
    /// <see cref="CreditSpendOrder.SubscriptionFirst"/> reaches them only after the allowance and
    /// the subscription's own grants are exhausted, and before any overage would be recorded.
    /// </para>
    /// </remarks>
    private async Task<(SubscriptionUsageCounter Counter, CreditDraw? Draw)> DrawCreditsAsync(
        SubscriptionDetail subscription,
        PlanMeter meter,
        int? seat,
        SubscriptionUsageCounter counter,
        decimal allowance,
        decimal quantity,
        CancellationToken cancellationToken)
    {
        if (_credits is null || quantity <= 0)
        {
            return (counter, null);
        }

        var spendOrder = await _credits.SpendOrderAsync(
            subscription.TenantId, subscription.OrganizationId, meter.MeterKey, CancellationToken.None).ConfigureAwait(false);

        if (meter.TopUp is null && spendOrder is null)
        {
            return (counter, null);
        }

        var now = _time.GetUtcNow().UtcDateTime;
        var draws = new List<CreditDraw>(3);

        if (spendOrder == CreditSpendOrder.OrganizationCreditsFirst)
        {
            var first = await _credits.DrawFromOrganizationAsync(
                subscription.TenantId, subscription.OrganizationId, meter.MeterKey, quantity, now, CancellationToken.None).ConfigureAwait(false);

            if (first.Drawn > 0)
            {
                counter = await RaiseConsumedAsync(subscription, counter, first.Drawn, organizationShare: first.Drawn).ConfigureAwait(false);
                draws.Add(first);
            }
        }

        // This recording's own share of the excess, never more: the excess also contains whatever
        // a concurrent recording past the boundary is drawing for itself. What the organization
        // already paid for above is out of both figures.
        var covered = draws.Sum(draw => draw.Drawn);
        var uncovered = Math.Min(quantity - covered, counter.Balance - (allowance + covered));

        if (uncovered > 0)
        {
            counter = await RaiseConsumedAsync(subscription, counter, uncovered, organizationShare: 0).ConfigureAwait(false);

            var own = meter.TopUp is null
                ? new CreditDraw(0, [])
                : await _credits.DrawAsync(subscription, meter.MeterKey, seat, uncovered, now, CancellationToken.None).ConfigureAwait(false);

            if (own.Drawn > 0)
            {
                draws.Add(own);
            }

            var shortfall = uncovered - own.Drawn;

            if (shortfall > 0 && spendOrder == CreditSpendOrder.SubscriptionFirst)
            {
                var last = await _credits.DrawFromOrganizationAsync(
                    subscription.TenantId, subscription.OrganizationId, meter.MeterKey, shortfall, now, CancellationToken.None).ConfigureAwait(false);

                if (last.Drawn > 0)
                {
                    counter = await RaiseConsumedAsync(subscription, counter, 0, organizationShare: last.Drawn).ConfigureAwait(false);
                    draws.Add(last);
                    shortfall -= last.Drawn;
                }
            }

            if (shortfall > 0)
            {
                counter = await RaiseConsumedAsync(subscription, counter, -shortfall, organizationShare: 0).ConfigureAwait(false);
            }
        }

        return draws.Count == 0
            ? (counter, null)
            : (counter, new CreditDraw(draws.Sum(draw => draw.Drawn), [.. draws.SelectMany(draw => draw.Taken)]));
    }

    /// <summary>
    /// Moves the window's credit-paid figure, and the organization's share of it, and returns the
    /// counter afterwards. Not stopped by the caller's cancellation: a use that is written has to
    /// be settled, see ApplyAsync.
    /// </summary>
    private async Task<SubscriptionUsageCounter> RaiseConsumedAsync(
        SubscriptionDetail subscription,
        SubscriptionUsageCounter counter,
        decimal total,
        decimal organizationShare)
    {
        var after = total == 0
            ? counter
            : await _usage.AddPurchasedConsumedAsync(subscription.TenantId, counter.ItemId, total, CancellationToken.None).ConfigureAwait(false) ?? counter;

        if (organizationShare != 0)
        {
            after = await _usage.AddOrganizationCreditsConsumedAsync(
                subscription.TenantId, counter.ItemId, organizationShare, CancellationToken.None).ConfigureAwait(false) ?? after;
        }

        return after;
    }

    /// <summary>Puts back what <see cref="DrawCreditsAsync"/> took, for a recording that is refused.</summary>
    private async Task<SubscriptionUsageCounter> ReturnCreditsAsync(
        SubscriptionDetail subscription,
        SubscriptionUsageCounter counter,
        CreditDraw? draw,
        CancellationToken cancellationToken)
    {
        if (draw is null || _credits is null)
        {
            return counter;
        }

        // Not stopped by the caller's cancellation, for the reason given on DrawCreditsAsync. Grants
        // first: a crash between the two leaves the counter generous, never the customer short.
        await _credits.RestoreAsync(
            subscription.TenantId, draw, _time.GetUtcNow().UtcDateTime, CancellationToken.None).ConfigureAwait(false);

        var organizationShare = draw.Taken
            .Where(take => take.Grant.IsOrganizationOwned)
            .Sum(take => take.Amount);

        return await RaiseConsumedAsync(subscription, counter, -draw.Drawn, -organizationShare).ConfigureAwait(false);
    }

    /// <summary>
    /// What the organization could still spend from its standalone credits for a meter, or null
    /// when no offer sells any (spec 005).
    /// </summary>
    private async Task<decimal?> OrganizationCreditsAsync(
        SubscriptionContext context,
        string meterKey,
        CancellationToken cancellationToken) =>
        _credits is null ||
        await _credits.SpendOrderAsync(context.TenantId, context.OrganizationId, meterKey, cancellationToken).ConfigureAwait(false) is null
            ? null
            : await _credits.OrganizationRemainingAsync(
                context.TenantId, context.OrganizationId, meterKey, _time.GetUtcNow().UtcDateTime, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// A use by an organization with no subscription, paid for by its standalone credits alone
    /// (spec 005). Refused outright when they run out: there is no allowance to fall back on and
    /// nothing to bill overage to, so <c>Enforce</c> does not come into it.
    /// </summary>
    private async Task<SubscriptionOperationResult<UsageResponse>> RecordAgainstOrganizationAsync(
        RecordUsageRequest request,
        SubscriptionContext context,
        DateTime now,
        string correlationId,
        CancellationToken cancellationToken)
    {
        if (_credits is null ||
            await _credits.SpendOrderAsync(context.TenantId, context.OrganizationId, request.MeterKey, cancellationToken).ConfigureAwait(false) is null)
        {
            // Neither a plan nor an offer names this meter, which is the failure every caller before
            // standalone credits received: nothing for the organization to record against.
            return Failure(
                PaymentFailureKind.NotFound,
                "subscription_not_found",
                "This organization has no active subscription, and no credit offer defines this meter.",
                correlationId);
        }

        if (request.Quantity <= 0 || !MeterQuantity.IsWithinMagnitude(request.Quantity))
        {
            return Failure(
                PaymentFailureKind.Validation,
                "subscription_usage_reduction_not_allowed",
                "Without a subscription, only a positive use can be recorded against credits.",
                correlationId);
        }

        var record = new SubscriptionUsageRecord
        {
            TenantId = context.TenantId,
            OrganizationId = context.OrganizationId,
            // No subscription: the empty id is its own idempotency namespace in the unique index.
            SubscriptionId = string.Empty,
            MeterKey = request.MeterKey,
            PeriodKey = OrganizationPeriodKey,
            EntryType = UsageEntryType.Consumption,
            Delta = request.Quantity,
            IdempotencyKey = request.IdempotencyKey,
            OccurredAtUtc = request.OccurredAtUtc ?? now,
            Metadata = request.Metadata,
            RecordedByUserId = context.UserId,
            CorrelationId = correlationId
        };

        var remaining = await _credits.OrganizationRemainingAsync(
            context.TenantId, context.OrganizationId, request.MeterKey, now, cancellationToken).ConfigureAwait(false);

        if (!await _usage.TryAppendRecordAsync(record, cancellationToken).ConfigureAwait(false))
        {
            return SubscriptionOperationResult<UsageResponse>.Success(
                DescribeOrganizationUse(request.MeterKey, request.Quantity, remaining, allowed: true, replayed: true),
                correlationId);
        }

        // Written, so settled one way or the other regardless of the caller going away.
        var write = CancellationToken.None;
        var draw = await _credits.DrawFromOrganizationAsync(
            context.TenantId, context.OrganizationId, request.MeterKey, request.Quantity, now, write).ConfigureAwait(false);

        if (draw.Drawn < request.Quantity)
        {
            // Refused whole: partly paid for is still not allowed. The grants go back first, and
            // the ledger keeps both entries so the refusal stays visible.
            await _credits.RestoreAsync(context.TenantId, draw, now, write).ConfigureAwait(false);
            await _usage.TryAppendRecordAsync(ReversalOf(record, correlationId), write).ConfigureAwait(false);

            return Failure(
                PaymentFailureKind.Conflict,
                "subscription_credits_exhausted",
                "No credits left for this meter. Buy more to continue.",
                correlationId);
        }

        // What marks this use settled for a release, which has no claim to watch on this path.
        await _usage.SetCreditTakesAsync(record.TenantId, record.ItemId, TakesOf(draw), write).ConfigureAwait(false);
        await _credits.AnnounceOrganizationExhaustedAsync(draw, now, correlationId, write).ConfigureAwait(false);

        _logger.LogInformation(
            "Usage recorded against standalone credits TenantId={TenantId} OrganizationHash={OrganizationHash} " +
            "Meter={Meter} Drawn={Drawn} CorrelationId={CorrelationId}",
            PaymentLogValue.Id(context.TenantId),
            PaymentLogValue.Hash(context.OrganizationId),
            PaymentLogValue.Label(request.MeterKey),
            draw.Drawn,
            correlationId);

        return SubscriptionOperationResult<UsageResponse>.Success(
            DescribeOrganizationUse(
                request.MeterKey, draw.Drawn, Math.Max(0, remaining - draw.Drawn), allowed: true, replayed: false),
            correlationId);
    }

    /// <summary>
    /// Current usage for an organization with no subscription: one row per meter it holds
    /// standalone credits for, or the refusal every caller before spec 005 received when it holds none.
    /// </summary>
    private async Task<SubscriptionOperationResult<UsageCurrentRead>> ReadOrganizationCreditsAsync(
        SubscriptionContext context,
        UsageReadMode readMode,
        long startedAt,
        DateTime now,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var byMeter = _credits is null
            ? new Dictionary<string, decimal>(StringComparer.Ordinal)
            : await _credits.OrganizationRemainingByMeterAsync(context.TenantId, context.OrganizationId, now, cancellationToken).ConfigureAwait(false);

        if (byMeter.Count == 0)
        {
            return SubscriptionOperationResult<UsageCurrentRead>.Failure(
                PaymentFailureKind.NotFound,
                "subscription_not_found",
                "This organization has no active subscription.",
                correlationId);
        }

        var items = byMeter
            .OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry => DescribeOrganizationUse(entry.Key, 0, entry.Value, allowed: entry.Value > 0, replayed: false))
            .ToList();

        return SubscriptionOperationResult<UsageCurrentRead>.Success(
            new UsageCurrentRead
            {
                Items = items,
                Diagnostics = new UsageReadDiagnostics
                {
                    RequestedMode = readMode,
                    ActualMode = UsageReadMode.Authoritative,
                    Fallback = UsageReadFallback.None,
                    DurationMs = _time.GetElapsedTime(startedAt).TotalMilliseconds,
                    DocumentCount = items.Count
                }
            },
            correlationId);
    }

    /// <summary>The period key a subscription-less use is recorded under: there is no window.</summary>
    private const string OrganizationPeriodKey = "organization";

    private static UsageResponse DescribeOrganizationUse(
        string meterKey,
        decimal consumed,
        decimal remaining,
        bool allowed,
        bool replayed) => new()
        {
            Allowed = allowed,
            MeterKey = meterKey,
            PeriodKey = OrganizationPeriodKey,
            Used = consumed,
            OrganizationCreditsConsumed = consumed,
            OrganizationCreditsRemaining = remaining,
            Replayed = replayed
        };

    /// <summary>
    /// What this recorder could still spend from credits, or null for a meter whose credits are
    /// not part of its terms, which then costs nothing extra to record against.
    /// </summary>
    private async Task<decimal?> LiveCreditsAsync(
        SubscriptionDetail subscription,
        PlanMeter meter,
        int? seat,
        CancellationToken cancellationToken) =>
        _credits is null || meter.TopUp is null
            ? null
            : await _credits.RemainingAsync(
                subscription, meter.MeterKey, seat, _time.GetUtcNow().UtcDateTime, cancellationToken).ConfigureAwait(false);

    private SubscriptionUsageCounter SeedFor(
        SubscriptionContext context,
        SubscriptionDetail subscription,
        int? seat,
        PlanMeter meter,
        BillingPeriod period,
        decimal allowance) => new()
        {
            ItemId = SubscriptionUsageCounter.CreateId(
            subscription.ItemId,
            meter.MeterKey,
            period.Key,
            seat),
            SeatNumber = seat,
            TenantId = context.TenantId,
            OrganizationId = context.OrganizationId,
            SubscriptionId = subscription.ItemId,
            MeterKey = meter.MeterKey,
            PeriodKey = period.Key,
            // Captured when the period opens so a mid-period plan edit cannot re-fire thresholds
            // that have already been reported.
            LimitSnapshot = allowance,
            // Only on the subscription's own window: a seat's counter on a user-wise plan is never
            // per seat (refused by the validator), so this is null there anyway.
            SeatsSnapshot = MeterAllowance.SeatsBehind(subscription, meter),
            PeriodStartUtc = period.StartUtc,
            PeriodEndUtc = period.EndUtc,
            ExpiresAtUtc = meter.ResetPolicy == MeterResetPolicy.Never
            ? DateTime.MaxValue
            : period.EndUtc.AddDays(Math.Max(1, _options.CurrentValue.CounterRetentionDays))
        };

    private static PlanMeter? FindMeter(SubscriptionDetail subscription, string meterKey) =>
        subscription.Plan.Meters.Find(meter =>
            string.Equals(meter.MeterKey, meterKey, StringComparison.Ordinal));

    private static UsageResponse Describe(
        PlanMeter meter,
        BillingPeriod period,
        decimal balance,
        decimal allowance,
        bool allowed,
        bool replayed,
        UsageProjectionOutcome projection,
        bool subLimitExceeded = false,
        IReadOnlyList<PlanMeterSubLimit>? exceeded = null,
        decimal purchasedConsumed = 0,
        decimal? purchasedRemaining = null,
        decimal organizationCreditsConsumed = 0,
        decimal? organizationCreditsRemaining = null) =>
        Describe(
            meter, period, balance, allowance, allowed, replayed, ToState(projection),
            subLimitExceeded, exceeded, purchasedConsumed, purchasedRemaining,
            organizationCreditsConsumed, organizationCreditsRemaining);

    private static UsageResponse Describe(
        PlanMeter meter,
        BillingPeriod period,
        decimal balance,
        decimal allowance,
        bool allowed,
        bool replayed,
        UsageProjectionState projection = UsageProjectionState.Published,
        bool subLimitExceeded = false,
        IReadOnlyList<PlanMeterSubLimit>? exceeded = null,
        decimal purchasedConsumed = 0,
        decimal? purchasedRemaining = null,
        decimal organizationCreditsConsumed = 0,
        decimal? organizationCreditsRemaining = null,
        long? seats = null) => new()
        {
            IncludedPerSeat = MeterAllowance.Breakdown(meter, seats, allowance).PerSeat,
            Seats = MeterAllowance.Breakdown(meter, seats, allowance).Seats,
            PurchasedConsumed = purchasedConsumed,
            PurchasedRemaining = purchasedRemaining,
            OrganizationCreditsConsumed = organizationCreditsConsumed,
            OrganizationCreditsRemaining = organizationCreditsRemaining,
            Allowed = allowed,
            SubLimitExceeded = subLimitExceeded,
            ExceededSubLimits = [.. (exceeded ?? []).Select(PlanResponseMapper.DescribeSubLimit)],
            MeterKey = meter.MeterKey,
            UnitLabel = meter.UnitLabel,
            QuantityScale = meter.QuantityScale,
            PeriodKey = period.Key,
            PeriodStartUtc = period.StartUtc,
            PeriodEndUtc = period.EndUtc,
            Included = allowance,
            Used = balance,
            Remaining = Math.Max(0, allowance - balance),
            Overage = meter.Unlimited ? 0 : Math.Max(0, balance - allowance),
            Replayed = replayed,
            Projection = projection
        };

    /// <summary>
    /// Superseded is reported as published, deliberately: it means a later recording against this
    /// meter published a newer figure first, so the projection is ahead of this caller rather than
    /// missing. Only a write that did not happen is pending.
    /// </summary>
    private static UsageProjectionState ToState(UsageProjectionOutcome outcome) =>
        outcome == UsageProjectionOutcome.RepairScheduled
            ? UsageProjectionState.Pending
            : UsageProjectionState.Published;

    private static SubscriptionOperationResult<UsageResponse> Failure(
        PaymentFailureKind kind,
        string errorCode,
        string errorMessage,
        string correlationId) =>
        SubscriptionOperationResult<UsageResponse>.Failure(
            kind,
            errorCode,
            errorMessage,
            correlationId);
}
