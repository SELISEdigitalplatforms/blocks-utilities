using Microsoft.Extensions.Logging;
using Payment.DomainService.Utilities;
using Subscription.DomainService.Entities;
using Subscription.DomainService.Enums;
using Subscription.DomainService.Repositories;
using Subscription.DomainService.Scheduling;
using Subscription.DomainService.Utilities;

namespace Subscription.DomainService.Services;

/// <summary>
/// Raises a running per-seat window when seats are added (spec 013, Amendment 1).
/// </summary>
public interface IPerSeatAllowanceRaiser
{
    /// <summary>
    /// After a seat increase is applied: raises every open per-seat window of the subscription to
    /// the new seats. Never throws; a raise that fails here is caught up by
    /// <see cref="CatchUpAsync"/> the next time the window is used or read.
    /// </summary>
    Task RaiseOpenWindowsAsync(
        SubscriptionDetail subscription,
        IReadOnlyList<SubscriptionQuantityItem> appliedQuantities,
        string correlationId,
        CancellationToken cancellationToken);

    /// <summary>
    /// The same raise for one counter already read, returning it as it now stands. Returns the
    /// counter unchanged when it needs no raise.
    /// </summary>
    Task<SubscriptionUsageCounter> CatchUpAsync(
        SubscriptionDetail subscription,
        PlanMeter meter,
        SubscriptionUsageCounter counter,
        CancellationToken cancellationToken);
}

/// <inheritdoc />
public sealed class PerSeatAllowanceRaiser : IPerSeatAllowanceRaiser
{
    private readonly ISubscriptionUsageRepository _usage;
    private readonly ISubscriptionWorkScheduler? _scheduler;
    private readonly ILogger<PerSeatAllowanceRaiser> _logger;
    private readonly TimeProvider _time;

    public PerSeatAllowanceRaiser(
        ISubscriptionUsageRepository usage,
        ILogger<PerSeatAllowanceRaiser> logger,
        ISubscriptionWorkScheduler? scheduler = null,
        TimeProvider? time = null)
    {
        _usage = usage;
        _logger = logger;
        _scheduler = scheduler;
        _time = time ?? TimeProvider.System;
    }

    public async Task RaiseOpenWindowsAsync(
        SubscriptionDetail subscription,
        IReadOnlyList<SubscriptionQuantityItem> appliedQuantities,
        string correlationId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        ArgumentNullException.ThrowIfNull(appliedQuantities);

        var meters = subscription.Plan.Meters
            .Where(meter => meter.IncludedPerSeat && meter.ResetPolicy != MeterResetPolicy.Never)
            .ToList();

        if (meters.Count == 0)
        {
            return;
        }

        try
        {
            var raised = false;
            var now = _time.GetUtcNow().UtcDateTime;
            // Measured at the quantities just applied, not the ones the caller read before applying.
            var seats = MeterAllowance.SeatsOf(appliedQuantities);

            foreach (var meter in meters)
            {
                if (seats is null ||
                    !MeterPeriodResolver.TryGetPeriod(subscription, meter, now, out var period))
                {
                    continue;
                }

                var counter = await _usage.GetCounterAsync(
                    subscription.TenantId,
                    SubscriptionUsageCounter.CreateId(subscription.ItemId, meter.MeterKey, period.Key, null),
                    cancellationToken).ConfigureAwait(false);

                // No counter: the window has not opened, and opens with the new seats on its own.
                if (counter is not null && await TryRaiseAsync(subscription, meter, counter, seats.Value, cancellationToken).ConfigureAwait(false) is not null)
                {
                    raised = true;
                }
            }

            if (raised && _scheduler is not null)
            {
                await _scheduler.ScheduleUsageProjectionRefreshAsync(
                    subscription.TenantId,
                    subscription.OrganizationId,
                    subscription.ItemId,
                    correlationId,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogError(
                exception,
                "Could not raise per-seat usage windows after a seat increase; the next use or " +
                "entitlement read catches up. TenantId={TenantId} SubscriptionId={SubscriptionId} CorrelationId={CorrelationId}",
                PaymentLogValue.Id(subscription.TenantId),
                PaymentLogValue.Id(subscription.ItemId),
                correlationId);
        }
    }

    public async Task<SubscriptionUsageCounter> CatchUpAsync(
        SubscriptionDetail subscription,
        PlanMeter meter,
        SubscriptionUsageCounter counter,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        ArgumentNullException.ThrowIfNull(meter);
        ArgumentNullException.ThrowIfNull(counter);

        if (!meter.IncludedPerSeat ||
            counter.SeatsSnapshot is null ||
            MeterAllowance.SeatsOf(subscription) is not { } seats)
        {
            return counter;
        }

        // Lost the race to another raise: read what it wrote rather than report the old figure.
        return await TryRaiseAsync(subscription, meter, counter, seats, cancellationToken).ConfigureAwait(false)
            ?? await _usage.GetCounterAsync(subscription.TenantId, counter.ItemId, cancellationToken).ConfigureAwait(false)
            ?? counter;
    }

    /// <summary>The raised counter, or null when there was nothing to raise or the raise lost a race.</summary>
    private async Task<SubscriptionUsageCounter?> TryRaiseAsync(
        SubscriptionDetail subscription,
        PlanMeter meter,
        SubscriptionUsageCounter counter,
        long seats,
        CancellationToken cancellationToken)
    {
        // Only up: a decrease waits for the next window (PendingQuantityChange), and a window
        // frozen without seats (null) was not per seat when it opened and is never raised.
        if (counter.SeatsSnapshot is not { } frozen ||
            seats <= frozen ||
            counter.LimitSnapshot is not { } limit)
        {
            return null;
        }

        var added = meter.IncludedQuantity * (seats - frozen);
        var allowance = limit + added + counter.PurchasedConsumed;

        // Re-armed: alerts the subscriber is now below fire again when crossed (decision 13).
        var cleared = counter.NotifiedThresholds
            .Where(threshold => counter.Balance * 100 < allowance * threshold)
            .ToList();

        return await _usage.TryRaiseSeatsAsync(
            subscription.TenantId,
            counter.ItemId,
            frozen,
            seats,
            added,
            cleared,
            cancellationToken).ConfigureAwait(false);
    }
}
