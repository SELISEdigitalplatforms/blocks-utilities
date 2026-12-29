using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using Payment.DomainService.Utilities;
using Subscription.DomainService.Entities;
using Subscription.DomainService.Enums;
using Subscription.DomainService.Repositories;
using Subscription.DomainService.Scheduling;
using Subscription.DomainService.Utilities;

namespace Subscription.DomainService.Services;

/// <inheritdoc cref="IUsageProjectionPublisher"/>
public sealed class UsageProjectionPublisher : IUsageProjectionPublisher
{
    private readonly ISubscriptionUsageCurrentRepository _current;
    private readonly ISubscriptionUsageRepository _usage;
    private readonly IMeterAllowanceResolver _allowances;
    private readonly ISubscriptionWorkScheduler _scheduler;
    private readonly UsageProjectionMetrics _metrics;
    private readonly IOptionsMonitor<SubscriptionOptions> _options;
    private readonly ILogger<UsageProjectionPublisher> _logger;
    private readonly TimeProvider _time;
    private readonly ISubscriptionEntitlementsCurrentRepository? _entitlements;
    private readonly ISubscriptionAssignmentRepository? _assignments;

    public UsageProjectionPublisher(
        ISubscriptionUsageCurrentRepository current,
        ISubscriptionUsageRepository usage,
        IMeterAllowanceResolver allowances,
        ISubscriptionWorkScheduler scheduler,
        IOptionsMonitor<SubscriptionOptions> options,
        ILogger<UsageProjectionPublisher> logger,
        TimeProvider? time = null,
        UsageProjectionMetrics? metrics = null,
        // Optional, like every collaborator threaded through this class: a caller or test that
        // constructs this publisher unaware the entitlements projection exists must keep compiling
        // and keep behaving as before.
        ISubscriptionEntitlementsCurrentRepository? entitlements = null,
        // Optional too: without it a user-wise plan's place rows are repaired, but a held place
        // nobody has used yet gets no row and none names its holder.
        ISubscriptionAssignmentRepository? assignments = null)
    {
        _current = current;
        _usage = usage;
        _allowances = allowances;
        _scheduler = scheduler;
        _options = options;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _metrics = metrics ?? UsageProjectionMetrics.Shared;
        _entitlements = entitlements;
        _assignments = assignments;
    }

    public async Task<UsageProjectionOutcome> PublishAsync(
        SubscriptionDetail subscription,
        PlanMeter meter,
        BillingPeriod period,
        SubscriptionUsageCounter counter,
        decimal allowance,
        string correlationId,
        CancellationToken cancellationToken,
        string? holderUserId = null,
        IReadOnlyList<SubscriptionUsageCurrentSubLimit>? subLimits = null)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        ArgumentNullException.ThrowIfNull(meter);
        ArgumentNullException.ThrowIfNull(counter);

        var document = Describe(subscription, meter, period, counter, allowance);

        // Only a place's row names a holder; the aggregate row stays the empty sentinel every
        // reader of it already filters on.
        if (counter.SeatNumber is not null)
        {
            document.UserId = holderUserId ?? string.Empty;
        }

        document.SubLimits = subLimits is null ? null : [.. subLimits];

        var started = _time.GetTimestamp();

        try
        {
            var published = await WithTransientRetryAsync(
                () => _current.TryPublishAsync(document, cancellationToken),
                cancellationToken);

            LogPublished(subscription, meter, document, started, published, correlationId);

            var outcome = published
                ? UsageProjectionOutcome.Published
                : UsageProjectionOutcome.Superseded;

            _metrics.RecordPublish(outcome, _time.GetElapsedTime(started));

            return outcome;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // The usage is already committed. Swallowing it here and scheduling a repair is the
            // whole point: this is a read model, and letting it throw would turn a display problem
            // into a failed billing write.
            _logger.LogError(
                exception,
                "Usage projection publication failed after the usage committed; scheduling a repair " +
                "TenantId={TenantId} SubscriptionId={SubscriptionId} Meter={Meter} " +
                "Period={Period} CounterVersion={CounterVersion} CorrelationId={CorrelationId}",
                PaymentLogValue.Id(subscription.TenantId),
                PaymentLogValue.Id(subscription.ItemId),
                PaymentLogValue.Label(meter.MeterKey),
                PaymentLogValue.Label(period.Key),
                document.CounterVersion,
                correlationId);

            _metrics.RecordPublish(
                UsageProjectionOutcome.RepairScheduled,
                _time.GetElapsedTime(started));

            await ScheduleRepairAsync(subscription, correlationId, cancellationToken);

            return UsageProjectionOutcome.RepairScheduled;
        }
    }

    public async Task<UsageProjectionOutcome> PublishUserDeltaAsync(
        SubscriptionDetail subscription,
        PlanMeter meter,
        BillingPeriod period,
        string? userId,
        decimal delta,
        decimal allowance,
        string correlationId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        ArgumentNullException.ThrowIfNull(meter);

        // A user-wise plan's place row is already this person's row — it carries their allowance
        // and names them as its holder — so a second one would repeat the window under another key.
        if (string.IsNullOrEmpty(userId) ||
            subscription.Plan.SubscriberScope == SubscriberScope.User)
        {
            return UsageProjectionOutcome.Published;
        }

        var seed = DescribeUserSeed(subscription, meter, period, userId, allowance);
        var started = _time.GetTimestamp();

        try
        {
            await WithTransientRetryAsync(
                () => _current.ApplyUserDeltaAsync(seed, delta, cancellationToken),
                cancellationToken);

            _metrics.RecordPublish(UsageProjectionOutcome.Published, _time.GetElapsedTime(started));

            return UsageProjectionOutcome.Published;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Per-user usage projection write failed after the usage committed; repairing from the " +
                "ledger TenantId={TenantId} SubscriptionId={SubscriptionId} Meter={Meter} " +
                "Period={Period} CorrelationId={CorrelationId}",
                PaymentLogValue.Id(subscription.TenantId),
                PaymentLogValue.Id(subscription.ItemId),
                PaymentLogValue.Label(meter.MeterKey),
                PaymentLogValue.Label(period.Key),
                correlationId);

            return await RepairUserRowFromLedgerAsync(
                subscription, meter, period, userId, seed, started, correlationId, cancellationToken);
        }
    }

    /// <summary>
    /// The immediate self-heal for a failed per-user write: the ledger entry that caused it is already
    /// committed, so its own truth is read straight back and set, rather than only queuing a repair
    /// and leaving the row wrong until that repair runs.
    /// </summary>
    /// <remarks>
    /// Only if this second write also fails does it fall back to the same queued repair the aggregate
    /// row uses — <see cref="RefreshAsync"/> re-derives every current-window user row from the ledger
    /// too, so a subscription-level repair still reaches this specific row eventually.
    /// </remarks>
    private async Task<UsageProjectionOutcome> RepairUserRowFromLedgerAsync(
        SubscriptionDetail subscription,
        PlanMeter meter,
        BillingPeriod period,
        string userId,
        SubscriptionUsageCurrent seed,
        long started,
        string correlationId,
        CancellationToken cancellationToken)
    {
        try
        {
            var (used, recordCount) = await _usage.SummariseLedgerByUserAsync(
                subscription.TenantId,
                subscription.ItemId,
                meter.MeterKey,
                period.Key,
                userId,
                cancellationToken);

            await _current.TryRepairUserRowAsync(
                subscription.TenantId, seed, used, recordCount, cancellationToken);

            _metrics.RecordPublish(UsageProjectionOutcome.Published, _time.GetElapsedTime(started));

            return UsageProjectionOutcome.Published;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "Per-user usage projection repair from the ledger also failed; scheduling a " +
                "subscription-wide repair TenantId={TenantId} SubscriptionId={SubscriptionId} " +
                "Meter={Meter} Period={Period} CorrelationId={CorrelationId}",
                PaymentLogValue.Id(subscription.TenantId),
                PaymentLogValue.Id(subscription.ItemId),
                PaymentLogValue.Label(meter.MeterKey),
                PaymentLogValue.Label(period.Key),
                correlationId);

            _metrics.RecordPublish(UsageProjectionOutcome.RepairScheduled, _time.GetElapsedTime(started));

            await ScheduleRepairAsync(subscription, correlationId, cancellationToken);

            return UsageProjectionOutcome.RepairScheduled;
        }
    }

    private SubscriptionUsageCurrent DescribeUserSeed(
        SubscriptionDetail subscription,
        PlanMeter meter,
        BillingPeriod period,
        string userId,
        decimal allowance) => new()
    {
        ItemId = SubscriptionUsageCurrent.CreateId(
            subscription.ItemId,
            meter.MeterKey,
            period.Key,
            userId),
        TenantId = subscription.TenantId,
        OrganizationId = subscription.OrganizationId,
        SubscriptionId = subscription.ItemId,
        UserId = userId,
        SubscriptionStatus = subscription.Status,
        CancelAtPeriodEnd = subscription.CancelAtPeriodEnd,
        CurrentPeriodEndUtc = subscription.CurrentPeriodEndUtc,
        PlanId = subscription.Plan.PlanId,
        PlanCode = subscription.Plan.Code,
        MeterKey = meter.MeterKey,
        UnitLabel = meter.UnitLabel,
        QuantityScale = meter.QuantityScale,
        PeriodKey = period.Key,
        PeriodStartUtc = period.StartUtc,
        PeriodEndUtc = period.EndUtc,
        Included = allowance,
        OverageAllowed = meter.OverageAllowed,
        Unlimited = meter.Unlimited,
        SchemaVersion = SubscriptionUsageCurrent.CurrentSchemaVersion,
        UpdatedAtUtc = _time.GetUtcNow().UtcDateTime,
        ExpiresAtUtc = meter.ResetPolicy == MeterResetPolicy.Never
            ? DateTime.MaxValue
            : period.EndUtc.AddDays(Math.Max(1, _options.CurrentValue.CounterRetentionDays))
    };

    public async Task<int> SeedCurrentAsync(
        SubscriptionDetail subscription,
        DateTime asOfUtc,
        string correlationId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subscription);

        // A user-wise plan has no subscription-wide allowance to seed. Its allowance belongs to
        // each seat, so a zero-usage row for the subscription as a whole would advertise an
        // included quantity nobody is able to spend — and whoever read it would see a balance that
        // never moves however much the members actually use.
        if (subscription.Plan.SubscriberScope == SubscriberScope.User)
        {
            return 0;
        }

        var seeded = 0;

        foreach (var (meter, period) in CurrentWindows(subscription, asOfUtc))
        {
            // The opening allowance rather than the effective one: there is no counter yet, so there
            // is nothing whose snapshot could differ from it.
            var allowance = await _allowances.OpeningAllowanceAsync(
                subscription,
                meter,
                period,
                cancellationToken);

            var document = Describe(
                subscription,
                meter,
                period,
                counter: null,
                balance: 0,
                counterVersion: 0,
                allowance);

            try
            {
                if (await WithTransientRetryAsync(
                        () => _current.TrySeedAsync(document, cancellationToken),
                        cancellationToken))
                {
                    seeded++;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                // A missing zero-usage document is a discovery gap, not lost usage: the first
                // recording publishes the meter anyway. Scheduled for repair and not propagated,
                // because the caller of this is an activation or a rollover that has already
                // committed something more important.
                _logger.LogWarning(
                    exception,
                    "Could not seed a zero-usage projection; scheduling a repair " +
                    "TenantId={TenantId} SubscriptionId={SubscriptionId} Meter={Meter} " +
                    "CorrelationId={CorrelationId}",
                    PaymentLogValue.Id(subscription.TenantId),
                    PaymentLogValue.Id(subscription.ItemId),
                    PaymentLogValue.Label(meter.MeterKey),
                    correlationId);

                await ScheduleRepairAsync(subscription, correlationId, cancellationToken);
            }
        }

        return seeded;
    }

    public async Task<int> RefreshAsync(
        SubscriptionDetail subscription,
        DateTime asOfUtc,
        string correlationId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subscription);

        var windows = CurrentWindows(subscription, asOfUtc).ToList();

        var published = 0;

        // The same reason the seed skips one: on a user-wise plan the allowance belongs to each
        // seat, so neither a subscription-wide row nor a per-user one has an included quantity it
        // can honestly report — both would name an allowance whose owner is somebody else. Its
        // rows are each place's own, repaired place by place below.
        var seated = subscription.Plan.SubscriberScope == SubscriberScope.User;

        if (seated)
        {
            // Every row of a user-wise subscription is a place's. Recordings before the counter
            // stored its seat wrote one under the subscription's own id instead, and per-user rows
            // were written beside the places until they became the only row — both are removed.
            published += (int)await _current.DeleteSeatlessRowsAsync(
                subscription.TenantId, subscription.ItemId, cancellationToken);

            if (windows.Count > 0)
            {
                published += await RefreshPlaceRowsAsync(subscription, windows, cancellationToken);
            }
        }

        if (windows.Count > 0 && !seated)
        {
            // One batch for every meter, which matters here as much as on the read path: a repair
            // over a subscription with a dozen meters would otherwise be a dozen round trips.
            var counters = await _usage.GetCountersAsync(
                subscription.TenantId,
                windows
                    .Select(window => SubscriptionUsageCounter.CreateId(
                        subscription.ItemId,
                        window.Meter.MeterKey,
                        window.Period.Key))
                    .ToList(),
                cancellationToken);

            foreach (var (meter, period) in windows)
            {
                counters.TryGetValue(
                    SubscriptionUsageCounter.CreateId(subscription.ItemId, meter.MeterKey, period.Key),
                    out var counter);

                var allowance = await _allowances.EffectiveAsync(
                    subscription,
                    meter,
                    period,
                    counter,
                    cancellationToken);

                SubscriptionUsageCurrent document;

                if (counter is null)
                {
                    // No counter means nothing has been recorded in this window, so the balance is
                    // zero and the counter version is zero.
                    document = Describe(
                        subscription, meter, period, counter: null, balance: 0, counterVersion: 0,
                        allowance);

                    // Seed first, which creates it if it is missing and refuses to touch it if it is
                    // not. Then publish, which is what carries a changed allowance onto a window that
                    // already has a zero-usage document.
                    //
                    // Both, rather than one: the seed cannot update, and the publish cannot insert
                    // past a zero counter version against a document holding real usage. Together
                    // they cover the two cases without either being able to discard a balance — the
                    // publish is still ordered, so against a document with any recorded usage its
                    // counter version of zero loses, and against a zero-usage document it wins only
                    // on a newer subscription version.
                    if (await _current.TrySeedAsync(document, cancellationToken) ||
                        await _current.TryPublishAsync(document, cancellationToken))
                    {
                        published++;
                    }

                    continue;
                }

                document = Describe(subscription, meter, period, counter, allowance);

                if (await _current.TryPublishAsync(document, cancellationToken))
                {
                    published++;
                }
            }

            // The per-user counterpart of everything above: every current window's rows re-derived
            // from the ledger, which both catches drift in a row that exists and discovers one that
            // was never written at all. Run from the same subscription-level repair every lifecycle
            // change and publish-failure already schedules, so a user row heals on the same trigger
            // the aggregate row's own "never published" case relies on.
            published += await RefreshUserRowsAsync(subscription, windows, counters, cancellationToken);
        }

        // Plan-derived windows are what a busy meter republishes; stored rows are what is actually
        // in the collection. The two drift apart on a plan change (superseded rows the new window
        // never touches) and on a meter leaving the plan entirely (orphaned rows no window can ever
        // name again), so both must be reconciled for a refresh to be a refresh of what exists rather
        // than only of what the plan currently implies.
        published += await ReconcileStoredRowsAsync(subscription, windows, correlationId, cancellationToken);

        // Unconditional on windows.Count: a plan with no metered entitlement at all has no window
        // to piggyback this on, and would otherwise never get an entitlements row published.
        await PublishEntitlementsAsync(subscription, correlationId, cancellationToken);

        if (windows.Count == 0 && published == 0)
        {
            return 0;
        }

        // Debug when nothing was written: the backfill refreshes every subscription on every pass,
        // and an unchanged projection is the normal case, not an event in a subscription's history.
        _logger.Log(
            published > 0 ? LogLevel.Information : LogLevel.Debug,
            "Usage projection refreshed TenantId={TenantId} SubscriptionId={SubscriptionId} " +
            "Windows={Windows} Written={Written} CorrelationId={CorrelationId}",
            PaymentLogValue.Id(subscription.TenantId),
            PaymentLogValue.Id(subscription.ItemId),
            windows.Count,
            published,
            correlationId);

        return published;
    }

    /// <summary>
    /// Re-derives each place's row for the given windows from its own counter, naming its holder.
    /// </summary>
    /// <remarks>
    /// The places are those held now and those with a row already, so a place used and then
    /// released is still repaired. A held place nobody has used yet is seeded at zero, which is
    /// what lets a reader see every person's allowance before they first spend it. Pace figures
    /// are left as stored: only a recording counts them.
    /// </remarks>
    private async Task<int> RefreshPlaceRowsAsync(
        SubscriptionDetail subscription,
        IReadOnlyList<(PlanMeter Meter, BillingPeriod Period)> windows,
        CancellationToken cancellationToken)
    {
        var holders = _assignments is null
            ? []
            : await _assignments.ListActiveAsync(
                subscription.TenantId, subscription.ItemId, cancellationToken);

        var holderBySeat = holders.ToDictionary(holder => holder.SeatNumber, holder => holder.UserId);

        var stored = await _current.ListBySubscriptionAsync(
            subscription.TenantId, subscription.ItemId, cancellationToken);

        var seats = holderBySeat.Keys
            .Concat(stored
                .Where(row => row.SeatNumber is not null)
                .Select(row => row.SeatNumber!.Value))
            .Distinct()
            .ToList();

        if (seats.Count == 0)
        {
            return 0;
        }

        var counters = await _usage.GetCountersAsync(
            subscription.TenantId,
            [.. windows.SelectMany(window => seats.Select(seat => SubscriptionUsageCounter.CreateId(
                subscription.ItemId, window.Meter.MeterKey, window.Period.Key, seat)))],
            cancellationToken);

        var published = 0;

        foreach (var (meter, period) in windows)
        {
            foreach (var seat in seats)
            {
                counters.TryGetValue(
                    SubscriptionUsageCounter.CreateId(
                        subscription.ItemId, meter.MeterKey, period.Key, seat),
                    out var counter);

                var held = holderBySeat.TryGetValue(seat, out var holder);

                // Unused and unheld: nothing to say about it.
                if (counter is null && !held)
                {
                    continue;
                }

                var allowance = await _allowances.EffectiveAsync(
                    subscription, meter, period, counter, cancellationToken, seat);

                var document = counter is null
                    ? Describe(
                        subscription, meter, period, counter: null, balance: 0, counterVersion: 0,
                        allowance)
                    : Describe(subscription, meter, period, counter, allowance);

                document.ItemId = SubscriptionUsageCurrent.CreateId(
                    subscription.ItemId, meter.MeterKey, period.Key, seat);
                document.SeatNumber = seat;
                document.UserId = holder ?? string.Empty;

                // Seed-then-publish for an unused place, exactly as the subscription-wide row is:
                // the seed creates it, the publish carries a changed allowance onto one that exists.
                if (counter is null
                        ? await _current.TrySeedAsync(document, cancellationToken) ||
                          await _current.TryPublishAsync(document, cancellationToken)
                        : await _current.TryPublishAsync(document, cancellationToken))
                {
                    published++;
                }
            }
        }

        return published;
    }

    /// <summary>
    /// Re-derives every user's row for the given windows from the ledger, for whichever user has any
    /// entry in each — which is what finds a row that was never written at all, not only one that
    /// drifted.
    /// </summary>
    /// <remarks>
    /// One allowance resolution and one ledger summary per user per window, so this scales with how
    /// many distinct people used a meter rather than with how much they used it. Affordable here
    /// because, unlike the aggregate republish above, this only ever runs from a targeted repair or
    /// from the backfill's own rotation — never on the request path a usage recording waits on.
    /// </remarks>
    private async Task<int> RefreshUserRowsAsync(
        SubscriptionDetail subscription,
        IReadOnlyList<(PlanMeter Meter, BillingPeriod Period)> windows,
        IReadOnlyDictionary<string, SubscriptionUsageCounter> counters,
        CancellationToken cancellationToken)
    {
        var repaired = 0;

        foreach (var (meter, period) in windows)
        {
            var userIds = await _usage.ListDistinctUsersAsync(
                subscription.TenantId,
                subscription.ItemId,
                meter.MeterKey,
                period.Key,
                cancellationToken);

            if (userIds.Count == 0)
            {
                continue;
            }

            counters.TryGetValue(
                SubscriptionUsageCounter.CreateId(subscription.ItemId, meter.MeterKey, period.Key),
                out var counter);

            var allowance = await _allowances.EffectiveAsync(
                subscription, meter, period, counter, cancellationToken);

            foreach (var userId in userIds)
            {
                var (used, recordCount) = await _usage.SummariseLedgerByUserAsync(
                    subscription.TenantId,
                    subscription.ItemId,
                    meter.MeterKey,
                    period.Key,
                    userId,
                    cancellationToken);

                var seed = DescribeUserSeed(subscription, meter, period, userId, allowance);

                if (await _current.TryRepairUserRowAsync(
                        subscription.TenantId, seed, used, recordCount, cancellationToken))
                {
                    repaired++;
                }
            }
        }

        return repaired;
    }

    /// <summary>
    /// Republishes and, where it overlaps, retires every stored row a plan-derived window no longer
    /// covers.
    /// </summary>
    /// <remarks>
    /// Two independent actions, not two alternative shapes — a row that is both superseded and still
    /// on the plan needs both, or its status and plan go stale for as long as
    /// <c>CounterRetentionDays</c> keeps the retired row alive:
    /// <list type="bullet">
    /// <item>Every row no current window describes is republished with this subscription's own
    /// status, plan and version, whether its meter left the plan entirely or is merely between
    /// windows. A reader filtering on <c>SubscriptionStatus</c> alone — with no window predicate to
    /// protect it — must not see a status this subscription no longer holds for as long as a
    /// superseded row survives.</item>
    /// <item>Additionally, a row whose meter is still on the plan and that the current window
    /// genuinely precedes — starts before it, and extends past its start — is retired at the
    /// current window's start. That is what keeps one meter from ever answering with two live rows;
    /// it is not a substitute for the republish above, which is what keeps a stale status from
    /// surviving under a query that never looks at the window at all.</item>
    /// </list>
    /// Publish before retire, deliberately: <c>PeriodEndUtc</c> sits in the merge pipeline's
    /// unconditional identity group, so a publish carrying this row's own (not yet clamped)
    /// <c>PeriodEndUtc</c> after a retire had already shrunk it would write the old, wider window
    /// straight back.
    /// </remarks>
    private async Task<int> ReconcileStoredRowsAsync(
        SubscriptionDetail subscription,
        IReadOnlyList<(PlanMeter Meter, BillingPeriod Period)> windows,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var stored = await _current.ListBySubscriptionAsync(
            subscription.TenantId,
            subscription.ItemId,
            cancellationToken);

        if (stored.Count == 0)
        {
            return 0;
        }

        var currentIds = new HashSet<string>(
            windows.Select(window => SubscriptionUsageCurrent.CreateId(
                subscription.ItemId,
                window.Meter.MeterKey,
                window.Period.Key)),
            StringComparer.Ordinal);

        var currentStartByMeter = new Dictionary<string, DateTime>(StringComparer.Ordinal);

        foreach (var window in windows)
        {
            currentStartByMeter[window.Meter.MeterKey] = window.Period.StartUtc;
        }

        var reconciled = 0;

        foreach (var row in stored)
        {
            if (currentIds.Contains(row.ItemId))
            {
                continue;
            }

            var changed = false;

            // Only when the subscription's own version has moved past what this row already
            // carries: a republish that changes nothing still runs the merge's insert fallback
            // into a guaranteed duplicate-key exception, on every pass, forever.
            if (subscription.Version > row.SubscriptionVersion &&
                await _current.TryPublishAsync(StoredRowDocument(subscription, row), cancellationToken))
            {
                changed = true;
            }

            // Superseded, not merely later: the row must actually precede the current window, or a
            // window that opens before every stored row (a meter's ResetPolicy moving to Never opens
            // a lifetime window starting at the subscription's own creation) would retire rows that
            // are not superseded at all — inverting PeriodStartUtc past PeriodEndUtc and handing the
            // TTL index a still-live row to delete.
            if (currentStartByMeter.TryGetValue(row.MeterKey, out var currentStart) &&
                row.PeriodStartUtc < currentStart &&
                currentStart < row.PeriodEndUtc &&
                await _current.TryRetireAsync(
                    subscription.TenantId,
                    row.ItemId,
                    currentStart,
                    currentStart.AddDays(Math.Max(1, _options.CurrentValue.CounterRetentionDays)),
                    cancellationToken))
            {
                changed = true;
            }

            if (changed)
            {
                reconciled++;
            }
        }

        if (reconciled > 0)
        {
            _logger.LogInformation(
                "Usage projection reconciled stale stored rows TenantId={TenantId} " +
                "SubscriptionId={SubscriptionId} StoredRows={StoredRows} Reconciled={Reconciled} " +
                "CorrelationId={CorrelationId}",
                PaymentLogValue.Id(subscription.TenantId),
                PaymentLogValue.Id(subscription.ItemId),
                stored.Count,
                reconciled,
                correlationId);
        }

        return reconciled;
    }

    /// <summary>
    /// Republishes a stored row this subscription's own status, plan and version have moved past,
    /// carrying its balance across untouched.
    /// </summary>
    /// <remarks>
    /// Built from the stored row rather than from <see cref="Describe"/>, which needs a
    /// <see cref="PlanMeter"/> a row whose meter left the plan no longer has one of — and for a row
    /// whose meter is still on the plan, this runs before <see cref="ReconcileStoredRowsAsync"/>'s
    /// own retire step, so its window fields are exactly as valid either way. Only the fields the
    /// subscription's own version owns are overwritten; the merge pipeline in
    /// <c>SubscriptionUsageCurrentRepository</c> decides the rest by comparing versions the same way
    /// it does for every other publish, so a stale republish here can still lose to a newer one.
    /// </remarks>
    private SubscriptionUsageCurrent StoredRowDocument(
        SubscriptionDetail subscription,
        SubscriptionUsageCurrent row) => new()
    {
        ItemId = row.ItemId,
        TenantId = row.TenantId,
        OrganizationId = row.OrganizationId,
        SubscriptionId = row.SubscriptionId,
        // Carried across, never defaulted: the merge writes UserId unconditionally, so leaving it
        // out would strip a per-user row of its user and a place's row of its holder.
        UserId = row.UserId,
        SeatNumber = row.SeatNumber,
        SubscriptionStatus = subscription.Status,
        CancelAtPeriodEnd = subscription.CancelAtPeriodEnd,
        CurrentPeriodEndUtc = subscription.CurrentPeriodEndUtc,
        PlanId = subscription.Plan.PlanId,
        PlanCode = subscription.Plan.Code,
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
        OverageAllowed = row.OverageAllowed,
        Unlimited = row.Unlimited,
        CounterVersion = row.CounterVersion,
        SubscriptionVersion = subscription.Version,
        SchemaVersion = SubscriptionUsageCurrent.CurrentSchemaVersion,
        UpdatedAtUtc = _time.GetUtcNow().UtcDateTime,
        ExpiresAtUtc = row.ExpiresAtUtc
    };

    /// <summary>
    /// Publishes this subscription's entitlement terms, so a direct-Mongo reader can see them
    /// without an API call. Best-effort: this is a read model derived entirely from the
    /// subscription already in hand, so a write failure here must not fail the refresh that is
    /// keeping the usage projection itself current.
    /// </summary>
    private async Task PublishEntitlementsAsync(
        SubscriptionDetail subscription,
        string correlationId,
        CancellationToken cancellationToken)
    {
        if (_entitlements is null)
        {
            return;
        }

        var now = _time.GetUtcNow().UtcDateTime;

        var document = new SubscriptionEntitlementsCurrent
        {
            ItemId = subscription.ItemId,
            TenantId = subscription.TenantId,
            OrganizationId = subscription.OrganizationId,
            SubscriptionId = subscription.ItemId,
            SubscriptionStatus = subscription.Status,
            CancelAtPeriodEnd = subscription.CancelAtPeriodEnd,
            CurrentPeriodEndUtc = subscription.CurrentPeriodEndUtc,
            PlanId = subscription.Plan.PlanId,
            PlanCode = subscription.Plan.Code,
            FeaturesJson = subscription.Plan.FeaturesJson,
            Entitlements = subscription.Plan.Entitlements
                .Select(entitlement => new SubscriptionEntitlementCurrentItem
                {
                    Key = entitlement.Key,
                    LimitKind = entitlement.LimitKind,
                    // The limit the entitlements API enforces -- a trial's grant or a free-period
                    // campaign's cap -- not the plan's raw figure. A limitless entitlement stays
                    // null rather than becoming LimitFor's zero.
                    Limit = entitlement.Limit is null
                        ? null
                        : EntitlementService.LimitFor(subscription, entitlement, now),
                    MeterKey = entitlement.MeterKey,
                    UnitLabel = entitlement.UnitLabel
                })
                .ToList(),
            SubscriptionVersion = subscription.Version,
            SchemaVersion = SubscriptionEntitlementsCurrent.CurrentSchemaVersion,
            UpdatedAtUtc = now
        };

        try
        {
            await WithTransientRetryAsync(
                () => _entitlements.TryPublishAsync(document, cancellationToken),
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Failed to publish the entitlements projection; the next refresh will retry " +
                "TenantId={TenantId} SubscriptionId={SubscriptionId} CorrelationId={CorrelationId}",
                PaymentLogValue.Id(subscription.TenantId),
                PaymentLogValue.Id(subscription.ItemId),
                correlationId);
        }
    }

    /// <summary>
    /// Every meter's window containing <paramref name="asOfUtc"/>.
    /// </summary>
    /// <remarks>
    /// A meter whose period cannot be resolved is skipped rather than failing the whole refresh. That
    /// happens when a schedule is unavailable, which is a condition the authoritative endpoint reports
    /// as an error in its own right; dropping the projection for every other meter as well would turn
    /// one unresolvable meter into a subscription with no visible usage at all.
    /// </remarks>
    private static IEnumerable<(PlanMeter Meter, BillingPeriod Period)> CurrentWindows(
        SubscriptionDetail subscription,
        DateTime asOfUtc)
    {
        foreach (var meter in subscription.Plan.Meters)
        {
            if (MeterPeriodResolver.TryGetPeriod(subscription, meter, asOfUtc, out var period))
            {
                yield return (meter, period);
            }
        }
    }

    private SubscriptionUsageCurrent Describe(
        SubscriptionDetail subscription,
        PlanMeter meter,
        BillingPeriod period,
        SubscriptionUsageCounter counter,
        decimal allowance) =>
        Describe(
            subscription,
            meter,
            period,
            counter,
            counter.Balance,
            counter.AppliedRecordCount,
            allowance);

    private SubscriptionUsageCurrent Describe(
        SubscriptionDetail subscription,
        PlanMeter meter,
        BillingPeriod period,
        SubscriptionUsageCounter? counter,
        decimal balance,
        long counterVersion,
        decimal allowance) => new()
    {
        ItemId = SubscriptionUsageCurrent.CreateId(
            subscription.ItemId,
            meter.MeterKey,
            period.Key,
            counter?.SeatNumber),
        TenantId = subscription.TenantId,
        OrganizationId = subscription.OrganizationId,
        SubscriptionId = subscription.ItemId,
        SeatNumber = counter?.SeatNumber,
        SubscriptionStatus = subscription.Status,
        CancelAtPeriodEnd = subscription.CancelAtPeriodEnd,
        CurrentPeriodEndUtc = subscription.CurrentPeriodEndUtc,
        PlanId = subscription.Plan.PlanId,
        PlanCode = subscription.Plan.Code,
        MeterKey = meter.MeterKey,
        UnitLabel = meter.UnitLabel,
        QuantityScale = meter.QuantityScale,
        PeriodKey = period.Key,
        PeriodStartUtc = period.StartUtc,
        PeriodEndUtc = period.EndUtc,
        Included = allowance,
        Used = balance,
        // The same arithmetic the authoritative response reports, in one place, so the two cannot
        // describe the same balance differently. Derived from the figures above and never from a
        // previous value of this document.
        Remaining = Math.Max(0, allowance - balance),
        Overage = meter.Unlimited ? 0 : Math.Max(0, balance - allowance),
        OverageAllowed = meter.OverageAllowed,
        Unlimited = meter.Unlimited,
        IncludedPerSeat = MeterAllowance.Breakdown(
            meter, MeterAllowance.WindowSeats(subscription, meter, counter), allowance).PerSeat,
        Seats = MeterAllowance.Breakdown(
            meter, MeterAllowance.WindowSeats(subscription, meter, counter), allowance).Seats,
        CounterVersion = counterVersion,
        SubscriptionVersion = subscription.Version,
        SchemaVersion = SubscriptionUsageCurrent.CurrentSchemaVersion,
        UpdatedAtUtc = _time.GetUtcNow().UtcDateTime,
        // The counter's own expiry when there is one, so the projection never outlives what it
        // projects. Without a counter the window's end plus the same retention, which is what the
        // counter would have been given.
        ExpiresAtUtc = counter?.ExpiresAtUtc ?? (
            meter.ResetPolicy == MeterResetPolicy.Never
                ? DateTime.MaxValue
                : period.EndUtc.AddDays(Math.Max(1, _options.CurrentValue.CounterRetentionDays)))
    };

    /// <summary>
    /// One line per publish, at debug unless it took long enough to matter.
    /// </summary>
    /// <remarks>
    /// Sampled down deliberately: this runs on every metered usage call, so logging each one at
    /// information would make the projection the loudest thing in the log and bury the failures that
    /// matter. Slow publishes are always logged, because a slow publish is latency added to a
    /// customer-facing billing call.
    /// </remarks>
    private void LogPublished(
        SubscriptionDetail subscription,
        PlanMeter meter,
        SubscriptionUsageCurrent document,
        long startedAt,
        bool written,
        string correlationId)
    {
        var duration = _time.GetElapsedTime(startedAt);

        if (duration.TotalMilliseconds >= _options.CurrentValue.UsageReadSlowMilliseconds)
        {
            _logger.LogWarning(
                "Usage projection publish was slow TenantId={TenantId} " +
                "SubscriptionId={SubscriptionId} Meter={Meter} DurationMs={DurationMs} " +
                "Written={Written} CounterVersion={CounterVersion} CorrelationId={CorrelationId}",
                PaymentLogValue.Id(subscription.TenantId),
                PaymentLogValue.Id(subscription.ItemId),
                PaymentLogValue.Label(meter.MeterKey),
                duration.TotalMilliseconds,
                written,
                document.CounterVersion,
                correlationId);

            return;
        }

        _logger.LogDebug(
            "Usage projection published TenantId={TenantId} SubscriptionId={SubscriptionId} " +
            "Meter={Meter} DurationMs={DurationMs} Written={Written} " +
            "CounterVersion={CounterVersion} CorrelationId={CorrelationId}",
            PaymentLogValue.Id(subscription.TenantId),
            PaymentLogValue.Id(subscription.ItemId),
            PaymentLogValue.Label(meter.MeterKey),
            duration.TotalMilliseconds,
            written,
            document.CounterVersion,
            correlationId);
    }

    private Task ScheduleRepairAsync(
        SubscriptionDetail subscription,
        string correlationId,
        CancellationToken cancellationToken)
    {
        _metrics.RecordRepairScheduled("publish-failure");

        return _scheduler.ScheduleUsageProjectionRefreshAsync(
            subscription.TenantId,
            subscription.OrganizationId,
            subscription.ItemId,
            correlationId,
            cancellationToken);
    }

    /// <summary>
    /// Retries a projection write a couple of times for the errors that are worth retrying.
    /// </summary>
    /// <remarks>
    /// Brief and bounded, because this runs inside a request that has already committed its usage:
    /// the caller is waiting, and a long retry would make a slow projection look like a slow billing
    /// API. Two extra attempts with a short pause covers a primary stepping down or a connection
    /// dropping; anything longer-lived is the repair job's problem, which is not holding a request
    /// open.
    /// <para>
    /// Only transient errors. A duplicate-key or a serialization fault would fail identically on
    /// every attempt, so retrying it just spends the caller's time before reaching the same repair.
    /// </para>
    /// </remarks>
    private async Task<T> WithTransientRetryAsync<T>(
        Func<Task<T>> write,
        CancellationToken cancellationToken)
    {
        const int attempts = 3;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await write();
            }
            catch (Exception exception)
                when (attempt < attempts && IsTransient(exception) &&
                      !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50 * attempt), cancellationToken);
            }
        }
    }

    private static bool IsTransient(Exception exception) => exception switch
    {
        MongoConnectionException => true,
        MongoNotPrimaryException => true,
        MongoNodeIsRecoveringException => true,
        MongoExecutionTimeoutException => true,
        TimeoutException => true,
        MongoCommandException command => command.Code is 11600 or 11602 or 189 or 91,
        _ => false
    };
}
