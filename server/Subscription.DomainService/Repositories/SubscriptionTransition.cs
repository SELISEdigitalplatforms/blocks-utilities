using Subscription.DomainService.Entities;
using Subscription.DomainService.Enums;

namespace Subscription.DomainService.Repositories;

/// <summary>
/// One status change and everything that must be written atomically with it.
/// </summary>
/// <remarks>
/// Grouped into a single value rather than passed as a long parameter list, so a caller cannot
/// set a status without saying what it expected the previous one to be. The event travels here
/// too because appending it in the same update is what makes publication survive a crash: Mongo
/// and the bus share no transaction, so a separate write would lose events precisely when
/// something went wrong.
/// </remarks>
public sealed record SubscriptionTransition(
    SubscriptionStatus ExpectedStatus,
    SubscriptionStatus NewStatus)
{
    public DateTime? ActivatedAtUtc { get; init; }

    public DateTime? CanceledAtUtc { get; init; }

    public DateTime? EndedAtUtc { get; init; }

    public bool? CancelAtPeriodEnd { get; init; }

    /// <summary>
    /// Whether the cancellation this transition schedules may later be escalated immediately.
    /// Written alongside <see cref="CancelAtPeriodEnd"/> so the two can never disagree about
    /// which cancellation they describe.
    /// </summary>
    public bool? CanCancelImmediately { get; init; }

    public string? CancellationReason { get; init; }

    /// <summary>Written only when set, like <see cref="CancellationReason"/>.</summary>
    public string? CancellationRequestedByName { get; init; }

    public string? InitialPaymentDetailId { get; init; }

    public string? LastRenewalPaymentDetailId { get; init; }

    public DateTime? CurrentPeriodStartUtc { get; init; }

    public DateTime? CurrentPeriodEndUtc { get; init; }

    public DateTime? NextFeeBillingAtUtc { get; init; }

    /// <summary>Explicitly clears the next billing instant, which a null value cannot express.</summary>
    public bool ClearNextFeeBillingAt { get; init; }

    public DateTime? PastDueSinceUtc { get; init; }

    /// <summary>Explicitly clears the dunning start, which a null value cannot express.</summary>
    public bool ClearPastDueSinceAt { get; init; }

    public int? DunningAttemptCount { get; init; }

    public int? DiscountPeriodsApplied { get; init; }

    /// <summary>
    /// What the first paid period cost, written when that period is actually created.
    /// </summary>
    /// <remarks>
    /// Set by a card-free trial converting to paid, which is the one path where the opening charge
    /// is not known at signup: what it costs depends on when the trial ends. Every other path
    /// freezes these at checkout creation and never writes them again.
    /// </remarks>
    public long? InitialChargeAmountMinor { get; init; }

    public bool? InitialChargeProrated { get; init; }

    public bool? InitialChargeDiscountApplied { get; init; }

    public int? ProrationDays { get; init; }

    public int? ProrationTotalDays { get; init; }

    /// <summary>
    /// Whether to discard the pending annual period, because this transition is the one opening it.
    /// </summary>
    /// <remarks>
    /// Written with the period it opens, so moving into the year and forgetting that it was pending
    /// cannot come apart. A boundary that opened the year and then failed to clear this would find
    /// it again on the next sweep and charge for it twice.
    /// </remarks>
    public bool ClearPendingAnnualPeriod { get; init; }

    /// <summary>
    /// The year to start holding, when this transition is the one that priced it.
    /// </summary>
    /// <remarks>
    /// Written by a card-free trial converting to paid, which is the only path where the year is
    /// not knowable at signup — what it covers depends on when the trial ends.
    /// </remarks>
    public PendingAnnualPeriod? PendingAnnualPeriod { get; init; }

    /// <summary>
    /// Marks the pending year as paid, because this transition recorded the payment that covered
    /// it. Set by activation on a price that collects the year at checkout.
    /// </summary>
    public bool MarkPendingAnnualPeriodPrepaid { get; init; }

    public long? CreditBalanceMinor { get; init; }

    public DateTime? CurrentUsagePeriodStartUtc { get; init; }

    public DateTime? CurrentUsagePeriodEndUtc { get; init; }

    public DateTime? NextUsageBillingAtUtc { get; init; }

    /// <summary>Explicitly clears the next usage-rating instant, which a null value cannot express.</summary>
    public bool ClearNextUsageBillingAt { get; init; }

    /// <summary>
    /// The purchased quantities as of this transition, when a renewal is carrying out a decrease
    /// that was scheduled for the end of the period now closing.
    /// </summary>
    public List<SubscriptionQuantityItem>? QuantityItems { get; init; }

    /// <summary>
    /// A usage window this transition is cutting short, queued for rating exactly as a plan
    /// change detaches its own outgoing window.
    /// </summary>
    /// <remarks>
    /// Written by a cancellation that stops entitlement now — an immediate request, or an
    /// escalated schedule — so the final period's overage is not silently forgone. Queuing it
    /// in the same compare-and-set that moves status to <see cref="SubscriptionStatus.Canceled"/>
    /// means there is no window in which the write can succeed without the window also being
    /// captured: the rating sweep prices it afterward, safely, from the frozen snapshot.
    /// </remarks>
    public PendingUsagePeriod? OutgoingUsagePeriod { get; init; }

    /// <summary>
    /// Whether to discard the scheduled quantity change. Set with
    /// <see cref="QuantityItems"/> so applying a decrease and forgetting it are one write: a
    /// renewal that applied the quantity and then failed to clear the schedule would apply it
    /// again next period.
    /// </summary>
    public bool ClearPendingQuantityChange { get; init; }

    /// <summary>
    /// The plan this transition installs, when a renewal is carrying out a plan change that was
    /// scheduled for the end of the period now closing.
    /// </summary>
    /// <remarks>
    /// Set together with <see cref="Price"/>, <see cref="FeeSchedule"/>,
    /// <see cref="UsageSchedule"/> and <see cref="ClearPendingPlanChange"/>. All of it in one
    /// compare-and-set, for the same reason a scheduled quantity change is: a renewal that
    /// installed the plan and then failed to clear the schedule would install it again next
    /// period, and one that moved the plan without its price would bill the new plan at the old
    /// rate.
    /// <para>
    /// Read from what the change froze, never re-resolved here. The catalogue may have moved in
    /// the month between the change being agreed and this boundary arriving, and a renewal that
    /// looked the plan up again could move a subscriber onto terms nobody quoted them.
    /// </para>
    /// </remarks>
    public PlanSnapshot? Plan { get; init; }

    public PriceSnapshot? Price { get; init; }

    public BillingSchedule? FeeSchedule { get; init; }

    public BillingSchedule? UsageSchedule { get; init; }

    /// <summary>
    /// Whether to discard the scheduled plan change, for the same reason
    /// <see cref="ClearPendingQuantityChange"/> exists.
    /// </summary>
    public bool ClearPendingPlanChange { get; init; }

    /// <summary>
    /// Whether to discard the extended discount or tax edit, because this renewal installed it in
    /// <see cref="Price"/> or found the subscriber had already moved off its price.
    /// </summary>
    public bool ClearPendingPriceTerms { get; init; }

    /// <summary>
    /// Whether this transition must not happen while a quantity increase is mid-settlement.
    /// </summary>
    /// <remarks>
    /// Set by renewals and cancellation. The in-memory check in the renewal sweep closes the
    /// ordinary case; this closes the gap between reading the subscription and writing the
    /// transition, where a reservation can be taken by a request arriving in between. Cancellation
    /// needs the same guard for a different reason: a plan or quantity change mid-settlement
    /// commits through the reservation it holds rather than the version once money has moved (see
    /// <see cref="ISubscriptionRepository.TryChangePlanAsync"/>'s own remarks), so a cancel that
    /// only bumped the version would not stop it from landing afterward — leaving
    /// <c>CancelAtPeriodEnd</c> set on a subscription that just moved plan and renewal date.
    /// <para>
    /// Deliberately opt-in rather than the default for every transition. Activation and usage
    /// rating share this write, and a reservation whose charge the provider never answers for can
    /// only be cleared by a person — a blanket lock would let one stall a subscription's whole
    /// lifecycle rather than one period of its billing.
    /// </para>
    /// </remarks>
    public bool RequireNoSettlementReservation { get; init; }

    /// <summary>
    /// Whether this transition must not happen if a cancellation is already scheduled.
    /// </summary>
    /// <remarks>
    /// Status alone cannot arbitrate two concurrent first-time cancellation requests: scheduling
    /// one leaves status exactly where it found it, so both would otherwise match the same
    /// <see cref="ExpectedStatus"/> filter and both would write — two events, two version bumps,
    /// and whichever request's reason or timestamp happened to land last. Set only by the write
    /// that schedules a cancellation for the first time; the request that finds one already
    /// scheduled takes the read-only idempotent path instead and never reaches this transition.
    /// </remarks>
    public bool RequireCancellationNotAlreadyScheduled { get; init; }

    /// <summary>Record (or replace) what the subscription still owes. See <see cref="Entities.OutstandingSettlement"/>.</summary>
    public OutstandingSettlement? OutstandingSettlement { get; init; }

    public bool ClearOutstandingSettlement { get; init; }

    /// <summary>
    /// Only apply while the stored settlement is still this one at <see cref="ExpectedOutstandingRevision"/>
    /// (#882). Set together; a revision of 0 also matches a settlement stored before revisions existed.
    /// </summary>
    public string? ExpectedOutstandingSettlementId { get; init; }

    public int? ExpectedOutstandingRevision { get; init; }

    /// <summary>Only apply while the subscription owes nothing — the write opens a new settlement.</summary>
    public bool RequireNoOutstandingSettlement { get; init; }

    public SubscriptionOutboxEvent? Event { get; init; }

    /// <summary>
    /// Further events the same write announces, appended with <see cref="Event"/> in one update.
    /// </summary>
    /// <remarks>
    /// For the one transition that is more than one thing happening: a renewal that also carries
    /// out a scheduled decrease or plan change. Appended afterwards instead, a crash between the
    /// two writes would leave the change applied and never announced — the gap the outbox exists
    /// to close.
    /// </remarks>
    public IReadOnlyList<SubscriptionOutboxEvent> AdditionalEvents { get; init; } = [];

    /// <summary>
    /// A document this transition owes, recorded in the same write.
    /// </summary>
    /// <remarks>
    /// For an invoice-billed subscription, whose renewal collects nothing through the gateway: there is no payment
    /// left behind for the settled-payment sweep to rediscover the invoice from, so the obligation
    /// is as atomic as the period it describes or it can be lost — the reason a banked downgrade
    /// credit records its own inside its compare-and-set.
    /// </remarks>
    public SubscriptionDocumentSource? DocumentSource { get; init; }
}
