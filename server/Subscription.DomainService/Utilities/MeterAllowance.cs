using Subscription.DomainService.Entities;
using Subscription.DomainService.Enums;

namespace Subscription.DomainService.Utilities;

/// <summary>
/// How much of a meter a subscription may use in one window.
/// </summary>
/// <remarks>
/// Pure and static, like the amount and proration calculators, so every rule below can be
/// asserted without a database. Reading the previous window's counter is the caller's job; this
/// only decides what to do with what comes back.
/// </remarks>
public static class MeterAllowance
{
    /// <summary>
    /// The plan's own allowance, before anything is carried into it.
    /// </summary>
    /// <remarks>
    /// A trial's grant replaces the plan's allowance rather than adding to it. Where each unit
    /// costs the seller money, a trial that hands out the full monthly quota is an open invitation
    /// to sign up, consume and leave.
    /// </remarks>
    public static decimal Base(SubscriptionDetail subscription, PlanMeter meter)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        ArgumentNullException.ThrowIfNull(meter);

        return TrialGrantOf(subscription, meter)?.IncludedQuantity ?? PlanQuantity(subscription, meter);
    }

    /// <summary>
    /// The seats a meter's allowance is multiplied by, or null when it is not: the meter is not
    /// per seat, a trial grant replaces the plan's amount, or the plan has no single seat item.
    /// </summary>
    /// <remarks>
    /// Frozen onto a window's counter as <see cref="SubscriptionUsageCounter.SeatsSnapshot"/>. A
    /// null there is what keeps a seat increase from raising a window that was not per seat when
    /// it opened (spec 013, Amendment 1). A trial grant stays fixed whatever the seats (decision 4).
    /// </remarks>
    public static long? SeatsBehind(SubscriptionDetail subscription, PlanMeter meter)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        ArgumentNullException.ThrowIfNull(meter);

        return meter.IncludedPerSeat && TrialGrantOf(subscription, meter) is null
            ? SeatsOf(subscription)
            : null;
    }

    /// <summary>
    /// The quantity of the one item marked as counting seats, or null when the plan has none or
    /// several. No unmarked fallback, unlike the seat assignment code: decision 15 of spec 013.
    /// </summary>
    public static long? SeatsOf(SubscriptionDetail subscription)
    {
        ArgumentNullException.ThrowIfNull(subscription);

        return SeatsOf(subscription.QuantityItems);
    }

    /// <inheritdoc cref="SeatsOf(SubscriptionDetail)"/>
    public static long? SeatsOf(IReadOnlyList<SubscriptionQuantityItem> quantities)
    {
        ArgumentNullException.ThrowIfNull(quantities);

        var marked = quantities.Where(item => item.CountsMembers).ToList();

        return marked.Count == 1 ? marked[0].Quantity : null;
    }

    /// <summary>
    /// The seats a window's allowance stands on: the counter's frozen seats once it is open, else
    /// the seats it would open with. Null when the window is not per seat.
    /// </summary>
    public static long? WindowSeats(
        SubscriptionDetail subscription,
        PlanMeter meter,
        SubscriptionUsageCounter? counter) =>
        counter is null ? SeatsBehind(subscription, meter) : counter.SeatsSnapshot;

    /// <summary>
    /// "6 per seat × 2 seats" behind an allowance of 12, for display (spec 013 AC-13); nulls when
    /// the allowance is not exactly that, such as a window carrying units forward or drawing
    /// credits, which then shows its total alone.
    /// </summary>
    public static (decimal? PerSeat, long? Seats) Breakdown(PlanMeter meter, long? seats, decimal allowance)
    {
        ArgumentNullException.ThrowIfNull(meter);

        return meter.IncludedPerSeat && seats is { } count && meter.IncludedQuantity * count == allowance
            ? (meter.IncludedQuantity, count)
            : (null, null);
    }

    /// <summary>The plan's own amount for one window: per seat times the seats, or as authored.</summary>
    private static decimal PlanQuantity(SubscriptionDetail subscription, PlanMeter meter) =>
        meter.IncludedPerSeat && SeatsOf(subscription) is { } seats
            ? meter.IncludedQuantity * seats
            : meter.IncludedQuantity;

    private static TrialMeterGrant? TrialGrantOf(SubscriptionDetail subscription, PlanMeter meter) =>
        subscription.Status == SubscriptionStatus.Trialing && subscription.Trial is { } trial
            ? trial.Grants.Find(candidate =>
                string.Equals(candidate.MeterKey, meter.MeterKey, StringComparison.Ordinal))
            : null;

    /// <summary>
    /// What the window before this one leaves behind for it.
    /// </summary>
    /// <param name="previousCounter">
    /// The previous window's counter, or null when that window recorded no usage at all.
    /// </param>
    /// <remarks>
    /// Four things carry nothing, each for its own reason:
    /// <list type="bullet">
    /// <item>a meter that does not carry forward, and a subscription inside its trial — the grant
    /// is meant to be the whole trial allowance, not a float to bank;</item>
    /// <item>a window that started before the current usage schedule was anchored. That covers the
    /// first window of a subscription, whose predecessor precedes the subscription, and every
    /// window that preceded a plan change, since a change re-anchors the schedule at the change
    /// instant. Carrying across a change would let repeated changes bank allowance;</item>
    /// <item>a window that overlapped the trial, so nothing rolls out of a trial either;</item>
    /// <item>a window that went into overage, which carries zero rather than a negative — the
    /// overage was already invoiced, and letting it reduce the next allowance charges twice.</item>
    /// </list>
    /// <para>
    /// A window with no counter is a window in which nothing was recorded, so its whole allowance
    /// went unused and its whole allowance carries. Measured from the plan rather than from what
    /// that window itself opened with, which is not knowable without a document: an idle window
    /// that had itself carried something in passes on the plan's quantity, not more.
    /// </para>
    /// </remarks>
    public static decimal CarriedIn(
        SubscriptionDetail subscription,
        PlanMeter meter,
        BillingPeriod previousPeriod,
        SubscriptionUsageCounter? previousCounter)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        ArgumentNullException.ThrowIfNull(meter);

        if (meter.ResetPolicy != MeterResetPolicy.CarryForward ||
            subscription.Status == SubscriptionStatus.Trialing ||
            previousPeriod.StartUtc < subscription.UsageSchedule.AnchorInstantUtc)
        {
            return 0;
        }

        if (subscription.Trial is { } trial &&
            previousPeriod.StartUtc < trial.EndsAtUtc)
        {
            return 0;
        }

        var planQuantity = PlanQuantity(subscription, meter);

        var unused = previousCounter is null
            ? planQuantity
            : (previousCounter.LimitSnapshot ?? planQuantity) - previousCounter.Balance;

        if (unused <= 0)
        {
            return 0;
        }

        // Spec 013: the cap grows with the seats, like the allowance it bounds (decision 3).
        var seats = meter.IncludedPerSeat ? SeatsOf(subscription) ?? 1 : 1;

        return meter.CarryForwardCap is { } cap
            ? Math.Min(unused, Math.Max(0, cap * seats))
            : unused;
    }

    /// <summary>
    /// The allowance a window is actually measured against.
    /// </summary>
    /// <remarks>
    /// The counter's snapshot wins whenever there is one. It is frozen by the insert that opens
    /// the window, so every later call in that window is held to the same number even if the plan
    /// is edited underneath it or the previous window's counter is repaired. The computed value is
    /// only the answer for a window that has not opened yet.
    /// <para>
    /// Credits drawn in the window are added on top. Every caller that measures overage subtracts
    /// this figure from the balance, so this is the one place that keeps a balance paid for with
    /// credits from being billed again as overage at period close.
    /// </para>
    /// </remarks>
    public static decimal Effective(SubscriptionUsageCounter? counter, decimal computed) =>
        counter?.LimitSnapshot is { } frozen
            ? frozen + counter.PurchasedConsumed
            : computed;
}
