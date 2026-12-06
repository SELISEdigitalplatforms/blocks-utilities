using MongoDB.Bson.Serialization.Attributes;
using Subscription.DomainService.Enums;

namespace Subscription.DomainService.Entities;

/// <summary>
/// An organization's subscription to a plan. The aggregate everything else hangs off.
/// </summary>
/// <remarks>
/// Named <c>SubscriptionDetail</c> rather than <c>Subscription</c> because a type sharing its
/// name with the root namespace is ambiguous to the compiler — the same reason payments have a
/// <c>PaymentDetail</c> and no <c>Payment</c>.
/// <para>
/// The organization here is the <em>subscriber</em> — the customer who pays — not a merchant.
/// The tenant holds the merchant configuration; its organizations are its customers.
/// </para>
/// </remarks>
[BsonIgnoreExtraElements]
public sealed class SubscriptionDetail
{
    [BsonId]
    public string ItemId { get; set; } = Guid.NewGuid().ToString();

    public string TenantId { get; set; } = string.Empty;

    /// <summary>The subscribing organization. Always present: entitlement without one is meaningless.</summary>
    public string OrganizationId { get; set; } = string.Empty;

    /// <summary>
    /// The person who bought the subscription, as their identity provider named them at signup.
    /// </summary>
    /// <remarks>
    /// Written once at creation and never changed — not by a plan change, not by whoever renews or
    /// cancels later. Null when no person signed up (an API key, or the console acting for an
    /// organization) and on every subscription created before this existed. A user-wise plan's
    /// one-trial rule keys on <see cref="FinancialDocumentPerson.UserId"/> here; see
    /// <see cref="TrialUsage"/>.
    /// </remarks>
    public FinancialDocumentPerson? PurchasedBy { get; set; }

    /// <summary>
    /// The organization's name in IAM, as it was at signup. Null when IAM would not say, and on
    /// subscriptions created before it was recorded.
    /// </summary>
    /// <remarks>
    /// Captured at signup because that is the only time a caller's token is available to ask IAM
    /// with. The documents that print it are issued by the worker, which has none.
    /// </remarks>
    public string? OrganizationName { get; set; }

    public string BillingAccountId { get; set; } = string.Empty;

    public SubscriptionStatus Status { get; set; } =
        SubscriptionStatus.Incomplete;

    /// <summary>
    /// How this subscription's money is collected. Set at creation, never changed.
    /// </summary>
    /// <remarks>
    /// Absent on every subscription written before offline billing existed, which deserializes to
    /// <see cref="SubscriptionCollectionMethod.AutomaticCharge"/> — exactly what they are.
    /// </remarks>
    public SubscriptionCollectionMethod CollectionMethod { get; set; }

    /// <summary>Whether this subscription is billed outside Utilities and must never be charged.</summary>
    [BsonIgnore]
    public bool IsOffline => CollectionMethod == SubscriptionCollectionMethod.OfflineInvoice;

    /// <summary>
    /// Fixed for the life of the subscription. Refunds must return in the currency they
    /// arrived in, and invoice history that spans currencies cannot be totalled.
    /// </summary>
    public string CurrencyCode { get; set; } = string.Empty;

    public PlanSnapshot Plan { get; set; } = new();

    public PriceSnapshot Price { get; set; } = new();

    public List<SubscriptionQuantityItem> QuantityItems { get; set; } = [];

    /// <summary>When the subscription fee falls due.</summary>
    public BillingSchedule FeeSchedule { get; set; } = new();

    /// <summary>
    /// When metered usage is counted and settled. Independent of the fee schedule on purpose:
    /// an annual plan still meters monthly, since waiting a year to bill usage is a year of
    /// unsecured credit.
    /// </summary>
    public BillingSchedule UsageSchedule { get; set; } = new();

    public TrialTerms? Trial { get; set; }

    public DiscountTerms? Discount { get; set; }

    /// <summary>
    /// How many periods <see cref="Discount"/> has already reduced the charge for. Set to 1 at
    /// creation when a discount was applied to the first charge; the renewal service increments
    /// it further whenever it applies the discount again, so <see cref="DiscountTerms.DurationPeriods"/>
    /// can be enforced without re-deriving history from past charges.
    /// </summary>
    public int DiscountPeriodsApplied { get; set; }

    /// <summary>
    /// What the first charge was fixed at when checkout was created, if it was ever calculated.
    /// </summary>
    /// <remarks>
    /// Frozen rather than derived, because the alternative is a price that moves while the
    /// customer is looking at it. A calendar-aligned first period is a fraction of a month, and
    /// recalculating it when a customer returns to a checkout the next morning would quote them
    /// one day less than the page they left open says — the same charge has to survive a delayed
    /// payment, a resumed checkout and a recovery sweep.
    /// <para>
    /// Null on subscriptions created before this existed, and on any path that never priced a
    /// first period. Kept after activation for tracing: "why was this customer charged 32.74"
    /// has no other answer once the period it covered has closed.
    /// </para>
    /// </remarks>
    public long? InitialChargeAmountMinor { get; set; }

    /// <summary>Whether that first charge covered part of a month rather than all of one.</summary>
    public bool InitialChargeProrated { get; set; }

    /// <summary>
    /// Whether a promotional discount actually reduced that frozen first charge.
    /// </summary>
    /// <remarks>
    /// Frozen with the amount, and for the same reason. Whether a discount applies depends on the
    /// clock — a limited promotion expires — so asking the question again at activation can give a
    /// different answer than the charge already taken. A first charge that was discounted and then
    /// activated after the promotion lapsed would otherwise consume no period, and the subscriber
    /// would get one more discounted renewal than they were sold.
    /// </remarks>
    public bool InitialChargeDiscountApplied { get; set; }

    /// <summary>
    /// How many periods the opening charge paid for (spec 008). 0 on older records, same as 1.
    /// </summary>
    public int PrepaidPeriods { get; set; }

    /// <summary>
    /// The end of the last period the opening charge paid for, when it paid for more than one.
    /// </summary>
    /// <remarks>
    /// Renewals opening a period that starts before this charge nothing, and every change that
    /// waits for "the end of what was paid" waits for this — see
    /// <see cref="Utilities.SubscriptionPaidPeriod"/>. Only meaningful once the subscription has
    /// activated: an unpaid checkout never renews.
    /// </remarks>
    public DateTime? PrepaidThroughUtc { get; set; }

    /// <summary>
    /// How many of the prepaid periods the promotional code reduced. Recorded as
    /// <see cref="DiscountPeriodsApplied"/> on activation.
    /// </summary>
    public int PrepaidDiscountPeriods { get; set; }

    /// <summary>Calendar dates the first period covered — the 7 of "7/31". Null when not prorated.</summary>
    public int? ProrationDays { get; set; }

    /// <summary>Dates in the month it was a fraction of — the 31 of "7/31". Null when not prorated.</summary>
    public int? ProrationTotalDays { get; set; }

    /// <summary>
    /// Banked value from a downgrade's unused time, in this subscription's own currency.
    /// Consumed automatically by future renewals before anything is charged — never paid out.
    /// </summary>
    public long CreditBalanceMinor { get; set; }

    /// <summary>
    /// Derived from the subscription id and stored, so a charge can be found again after a
    /// crash between raising it and recording the link to it.
    /// </summary>
    public string OrderId { get; set; } = string.Empty;

    public string? InitialPaymentDetailId { get; set; }

    /// <summary>
    /// How many card-collection sessions this subscription has opened, when it activates on a
    /// stored card rather than a charge.
    /// </summary>
    /// <remarks>
    /// Part of the idempotency key each attempt is raised under, which is what makes a second
    /// attempt a genuinely new session rather than a replay of the expired one. Zero for the
    /// first attempt; advances after an expired, abandoned or completed setup, so a subscription
    /// that paid its way in leaves zero the first time it replaces its card.
    /// </remarks>
    public int PaymentMethodSetupAttempt { get; set; }

    /// <summary>The most recent renewal's payment, for support traceability.</summary>
    public string? LastRenewalPaymentDetailId { get; set; }

    /// <summary>When the current dunning cycle started. Null outside <see cref="SubscriptionStatus.PastDue"/>.</summary>
    public DateTime? PastDueSinceUtc { get; set; }

    /// <summary>Renewal attempts made in the current dunning cycle. Resets to 0 on every successful charge.</summary>
    public int DunningAttemptCount { get; set; }

    public DateTime CurrentPeriodStartUtc { get; set; }

    public DateTime CurrentPeriodEndUtc { get; set; }

    public DateTime? NextFeeBillingAtUtc { get; set; }

    public DateTime CurrentUsagePeriodStartUtc { get; set; }

    public DateTime CurrentUsagePeriodEndUtc { get; set; }

    public DateTime? NextUsageBillingAtUtc { get; set; }

    /// <summary>
    /// Usage windows atomically detached by plan changes and still awaiting rating under their
    /// original plan terms. This prevents both lost overage and a free allowance reset.
    /// </summary>
    public List<PendingUsagePeriod> PendingUsagePeriods { get; set; } = [];

    /// <summary>
    /// The year a calendar-aligned yearly subscription has bought but not yet started, if it is
    /// still inside its opening stub.
    /// </summary>
    /// <remarks>
    /// Present only between a mid-month signup and the first of the following month. While it is
    /// here the subscription is mid-transaction in a way plan and quantity changes cannot safely
    /// reason about — a year is already priced and possibly already paid for — so both are refused
    /// until the boundary settles it.
    /// </remarks>
    public PendingAnnualPeriod? PendingAnnualPeriod { get; set; }

    /// <summary>
    /// A reduction in purchased quantity waiting for the paid period to end, if one is scheduled.
    /// </summary>
    /// <remarks>
    /// Singular, and replaced rather than queued: two decreases in one period is a customer
    /// changing their mind, not two instructions to carry out.
    /// </remarks>
    public PendingQuantityChange? PendingQuantityChange { get; set; }

    /// <summary>
    /// A move onto another plan or price waiting for the paid period to end, if one is scheduled.
    /// </summary>
    /// <remarks>
    /// Singular and replaced rather than queued, exactly like
    /// <see cref="PendingQuantityChange"/> — and mutually exclusive with it, since both reprice
    /// the period the next renewal charges for.
    /// <para>
    /// Absent on every subscription written before scheduled plan changes existed, which is the
    /// same thing as having none.
    /// </para>
    /// </remarks>
    public PendingPlanChange? PendingPlanChange { get; set; }

    /// <summary>
    /// A discount or tax edit extended to this subscriber, waiting for the renewal it was announced
    /// for, if an operator chose to extend one.
    /// </summary>
    /// <remarks>
    /// Independent of the two pending changes above: it blocks neither, and is dropped rather than
    /// applied when a plan change moves the subscriber off the price first. Absent on every
    /// subscription written before it existed, which is the same thing as having none.
    /// </remarks>
    public PendingPriceTerms? PendingPriceTerms { get; set; }

    /// <summary>
    /// An increase reserved but not yet settled, if one is in flight.
    /// </summary>
    /// <remarks>
    /// Present only between the reservation and its charge settling — normally for the length of
    /// one card authorization. A claim still here minutes later is a caller that died mid-flight,
    /// which the reconciliation sweep resolves by asking the payment module what became of the
    /// charge.
    /// </remarks>
    public SettlementReservation? SettlementReservation { get; set; }

    /// <summary>
    /// Money still owed for a change already applied, whose charge failed after acceptance. Charged
    /// again by the dunning cycle in place of the period fee. See spec 009.
    /// </summary>
    public OutstandingSettlement? OutstandingSettlement { get; set; }

    /// <summary>
    /// The run currently allowed to charge this subscription, so two runs never charge it at once.
    /// See spec 009 Amendment 2 and <see cref="Repositories.ISubscriptionChargeLease"/>.
    /// </summary>
    public string? ChargeLeaseId { get; set; }

    /// <summary>When <see cref="ChargeLeaseId"/> lapses if its run never released it.</summary>
    public DateTime? ChargeLeaseUntilUtc { get; set; }

    public DateTime? ActivatedAtUtc { get; set; }

    /// <summary>Whether cancellation has been requested but not yet taken effect.</summary>
    public bool CancelAtPeriodEnd { get; set; }

    /// <summary>
    /// Whether a scheduled cancellation may still be escalated to take effect immediately.
    /// </summary>
    /// <remarks>
    /// True for an ordinary period-end cancellation; false when it is locked to an already-paid
    /// annual term, which access must run through rather than forfeit. Meaningless while
    /// <see cref="CancelAtPeriodEnd"/> is false. A record scheduled before this field existed
    /// deserializes it as false — the conservative reading, since escalating one without knowing
    /// whether it was annual-locked risks forfeiting access the subscriber already paid for.
    /// </remarks>
    public bool CanCancelImmediately { get; set; }

    /// <summary>When cancellation was asked for — separate from when it takes effect.</summary>
    public DateTime? CanceledAtUtc { get; set; }

    /// <summary>When entitlement actually stopped.</summary>
    public DateTime? EndedAtUtc { get; set; }

    public string? CancellationReason { get; set; }

    /// <summary>
    /// Who asked for the cancellation, by name, so the email sent when it takes effect at the
    /// period end — written by the worker, which has no caller — can still say who it was.
    /// Cleared with the reason when a cancellation is withdrawn.
    /// </summary>
    public string? CancellationRequestedByName { get; set; }

    public List<SubscriptionOutboxEvent> OutboxEvents { get; set; } = [];

    /// <summary>
    /// Financial events that still owe a document, appended with the transition that caused them.
    /// </summary>
    /// <remarks>
    /// Beside <see cref="OutboxEvents"/> and for the same reason: Mongo and the work queue share no
    /// transaction, so an obligation recorded anywhere else can be lost in the gap. Each entry is
    /// pulled off once its document exists, so a healthy subscription carries none — and any that
    /// remain are exactly what the recovery sweep is looking for, with no time window to fall outside
    /// of. See <see cref="SubscriptionDocumentSource"/>.
    /// </remarks>
    public List<SubscriptionDocumentSource> PendingDocumentSources { get; set; } = [];

    /// <summary>Starts at 1: a zero version cannot be told apart from an absent field.</summary>
    public int Version { get; set; } = 1;

    public string CorrelationId { get; set; } = string.Empty;

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public DateTime LastUpdatedDateUtc { get; set; } = DateTime.UtcNow;
}
