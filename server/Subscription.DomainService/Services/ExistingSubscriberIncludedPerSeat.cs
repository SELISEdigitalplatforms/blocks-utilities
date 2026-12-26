using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Payment.DomainService.Utilities;
using Subscription.DomainService.Entities;
using Subscription.DomainService.Enums;
using Subscription.DomainService.Repositories;
using Subscription.DomainService.Utilities;

namespace Subscription.DomainService.Services;

/// <summary>
/// Gives subscribers already on a plan a meter's current "included per seat" setting (spec 013).
/// </summary>
/// <remarks>
/// From each subscriber's next window (decision 5). A window that already recorded usage froze its
/// allowance when it opened and is never raised, because its counter carries no seats. A window
/// with nothing recorded yet is opened here first, at the allowance it would have had, so it does
/// not open at the new figure the moment the flag lands.
/// </remarks>
public sealed class ExistingSubscriberIncludedPerSeat
{
    private const int PageSize = 200;

    private readonly ISubscriptionRepository _subscriptions;
    private readonly ISubscriptionUsageRepository _usage;
    private readonly IMeterAllowanceResolver _allowances;
    private readonly IOptionsMonitor<SubscriptionOptions> _options;
    private readonly TimeProvider _time;
    private readonly ILogger<ExistingSubscriberIncludedPerSeat> _logger;
    private readonly ISubscriptionAuditTrail? _audit;

    public ExistingSubscriberIncludedPerSeat(
        ISubscriptionRepository subscriptions,
        ISubscriptionUsageRepository usage,
        IMeterAllowanceResolver allowances,
        IOptionsMonitor<SubscriptionOptions> options,
        TimeProvider time,
        ILogger<ExistingSubscriberIncludedPerSeat> logger,
        ISubscriptionAuditTrail? audit = null)
    {
        _subscriptions = subscriptions;
        _usage = usage;
        _allowances = allowances;
        _options = options;
        _time = time;
        _logger = logger;
        _audit = audit;
    }

    /// <summary>Pushes <paramref name="meterKey"/>'s setting as it stands on <paramref name="plan"/>.</summary>
    public async Task<PriceTermsExtension> ApplyAsync(
        Plan plan,
        string meterKey,
        string? actorId,
        string? userId,
        string correlationId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);

        var meter = plan.Meters.Find(candidate =>
            string.Equals(candidate.MeterKey, meterKey, StringComparison.Ordinal));

        if (meter is null)
        {
            return default;
        }

        var marked = plan.QuantityItems.Where(item => item.CountsMembers).ToList();
        var seatItemKey = marked.Count == 1 ? marked[0].ItemKey : null;

        var extension = new PriceTermsExtension();
        string? afterId = null;

        while (true)
        {
            var page = await _subscriptions.ListRenewableOnPlanAsync(
                plan.TenantId, plan.ItemId, afterId, PageSize, cancellationToken);

            foreach (var subscription in page)
            {
                extension = extension.Add(await ApplyToAsync(
                    subscription, plan.ItemId, meterKey, meter.IncludedPerSeat, seatItemKey,
                    actorId, userId, correlationId, cancellationToken));
            }

            if (page.Count < PageSize)
            {
                break;
            }

            afterId = page[^1].ItemId;
        }

        _logger.LogInformation(
            "Included per seat applied to existing subscribers TenantId={TenantId} PlanHash={PlanHash} " +
            "MeterKey={MeterKey} IncludedPerSeat={IncludedPerSeat} Applied={Applied} Skipped={Skipped} " +
            "Failed={Failed} CorrelationId={CorrelationId}",
            PaymentLogValue.Id(plan.TenantId),
            PaymentLogValue.Hash(plan.ItemId),
            PaymentLogValue.Label(meterKey),
            meter.IncludedPerSeat,
            extension.Scheduled,
            extension.Skipped,
            extension.Failed,
            correlationId);

        return extension;
    }

    private async Task<ExistingSubscriberPriceTerms.Outcome> ApplyToAsync(
        SubscriptionDetail subscription,
        string planId,
        string meterKey,
        bool includedPerSeat,
        string? seatItemKey,
        string? actorId,
        string? userId,
        string correlationId,
        CancellationToken cancellationToken)
    {
        // One re-read on a lost race, as the price and credit term pushes do.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var meter = subscription.Plan.PlanId == planId
                ? subscription.Plan.Meters.Find(candidate =>
                    string.Equals(candidate.MeterKey, meterKey, StringComparison.Ordinal))
                : null;

            var markSeats = includedPerSeat &&
                seatItemKey is not null &&
                !subscription.QuantityItems.Exists(item =>
                    item.CountsMembers && string.Equals(item.ItemKey, seatItemKey, StringComparison.Ordinal));

            if (meter is null || (meter.IncludedPerSeat == includedPerSeat && !markSeats))
            {
                return ExistingSubscriberPriceTerms.Outcome.Skipped;
            }

            if (meter.IncludedPerSeat != includedPerSeat)
            {
                await FreezeRunningWindowAsync(subscription, meter, cancellationToken);
            }

            if (await _subscriptions.TrySetMeterIncludedPerSeatAsync(
                    subscription.TenantId,
                    subscription.ItemId,
                    subscription.Version,
                    planId,
                    meterKey,
                    includedPerSeat,
                    markSeats ? seatItemKey : null,
                    cancellationToken))
            {
                await RecordOnTimelineAsync(
                    subscription, meterKey, includedPerSeat, correlationId, actorId, userId, cancellationToken);

                return ExistingSubscriberPriceTerms.Outcome.Scheduled;
            }

            var reread = await _subscriptions.GetByIdAsync(
                subscription.TenantId, subscription.ItemId, cancellationToken);

            if (reread is null)
            {
                return ExistingSubscriberPriceTerms.Outcome.Skipped;
            }

            subscription = reread;
        }

        _logger.LogWarning(
            "Included per seat lost the race for a subscription twice and left it unchanged " +
            "SubscriptionId={SubscriptionId}",
            PaymentLogValue.Id(subscription.ItemId));

        return ExistingSubscriberPriceTerms.Outcome.Failed;
    }

    /// <summary>
    /// Opens the running window at the allowance it has under the terms being replaced, so the
    /// change waits for the next window (decision 5). A window already open is left alone.
    /// </summary>
    private async Task FreezeRunningWindowAsync(
        SubscriptionDetail subscription,
        PlanMeter meter,
        CancellationToken cancellationToken)
    {
        if (!MeterPeriodResolver.TryGetPeriod(subscription, meter, _time.GetUtcNow().UtcDateTime, out var period))
        {
            return;
        }

        var opening = await _allowances.OpeningAllowanceAsync(subscription, meter, period, cancellationToken);

        await _usage.OpenWindowAsync(
            new SubscriptionUsageCounter
            {
                ItemId = SubscriptionUsageCounter.CreateId(subscription.ItemId, meter.MeterKey, period.Key),
                TenantId = subscription.TenantId,
                OrganizationId = subscription.OrganizationId,
                SubscriptionId = subscription.ItemId,
                MeterKey = meter.MeterKey,
                PeriodKey = period.Key,
                LimitSnapshot = opening,
                // Under the terms being replaced: null when the meter was not per seat yet, which is
                // what keeps a later seat increase from raising this window.
                SeatsSnapshot = MeterAllowance.SeatsBehind(subscription, meter),
                PeriodStartUtc = period.StartUtc,
                PeriodEndUtc = period.EndUtc,
                ExpiresAtUtc = meter.ResetPolicy == MeterResetPolicy.Never
                    ? DateTime.MaxValue
                    : period.EndUtc.AddDays(Math.Max(1, _options.CurrentValue.CounterRetentionDays))
            },
            cancellationToken);
    }

    private Task RecordOnTimelineAsync(
        SubscriptionDetail subscription,
        string meterKey,
        bool includedPerSeat,
        string correlationId,
        string? actorId,
        string? userId,
        CancellationToken cancellationToken) =>
        _audit is null
            ? Task.CompletedTask
            : _audit.RecordAsync(
                new SubscriptionAuditEvent
                {
                    TenantId = subscription.TenantId,
                    OrganizationId = subscription.OrganizationId,
                    SubscriptionId = subscription.ItemId,
                    OperationId = correlationId,
                    CorrelationId = correlationId,
                    Operation = "IncludedPerSeatApplied",
                    Stage = "Catalogue",
                    Outcome = "Applied",
                    Source = actorId is null ? "Worker" : "Api",
                    ActorId = actorId,
                    UserId = userId,
                    CurrencyCode = subscription.CurrencyCode,
                    Detail = $"Included per seat for {meterKey}: {(includedPerSeat ? "on" : "off")}, from the next usage window",
                    OccurredAtUtc = _time.GetUtcNow().UtcDateTime
                },
                cancellationToken);
}
