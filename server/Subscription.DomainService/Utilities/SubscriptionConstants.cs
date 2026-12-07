using System.Security.Cryptography;
using System.Text;

using Subscription.DomainService.Enums;

namespace Subscription.DomainService.Utilities;

public static class SubscriptionConstants
{
    /// <summary>Upper bound on periods paid upfront in one checkout (spec 008): ten years monthly.</summary>
    public const int MaxPrepaidPeriods = 120;

    /// <summary>
    /// Where subscription domain events are published. The worker consumes usage-threshold
    /// events from this topic and forwards a mail command to the platform mail module.
    /// </summary>
    public const string LifecycleTopic =
        "blocks_subscription_lifecycle_topic";

    public const string UsageThresholdEmailQueue =
        "blocks_subscription_usage_threshold_email_listener";
    public const string MailQueue = "blocks_email_listener";
    public const string UsageThresholdMailPurpose =
        "subscription_usage_threshold";

    /// <summary>
    /// One purpose per kind of document, so a tenant can word an invoice, a trial confirmation and a
    /// credit note differently - they are three different pieces of news.
    /// </summary>
    public const string InvoiceMailPurpose = "subscription_invoice";
    public const string TrialInvoiceMailPurpose = "subscription_trial_invoice";
    public const string CreditNoteMailPurpose = "subscription_credit_note";
    public const string DefaultMailLanguage = "en-US";

    /// <summary>
    /// One purpose per change the billing contact is told about, for the same reason the documents
    /// have one each: a tenant words "you now have ten seats" and "your subscription has ended"
    /// differently, and the mail module picks the template by purpose alone.
    /// </summary>
    public const string QuantityChangedMailPurpose = "subscription_quantity_changed";
    public const string PlanChangedMailPurpose = "subscription_plan_changed";
    public const string CancellationRequestedMailPurpose = "subscription_cancellation_requested";
    public const string CanceledMailPurpose = "subscription_canceled";

    /// <summary>
    /// Sent when an operator extends a discount or tax edit to a subscriber already on the price, so
    /// they hear of the new terms before the renewal that bills them.
    /// </summary>
    public const string PriceTermsChangedMailPurpose = "subscription_price_terms_changed";

    /// <summary>
    /// Sent when an operator extends a meter's new overage rates to a subscriber already on the
    /// plan. The change is already in effect when this is sent.
    /// </summary>
    public const string OverageRatesChangedMailPurpose = "subscription_overage_rates_changed";

    /// <summary>
    /// Sent when an operator extends a meter's new credit terms to a subscriber already on the plan.
    /// The change is already in effect when this is sent.
    /// </summary>
    public const string CreditTermsChangedMailPurpose = "subscription_credit_terms_changed";
    public const string CancellationWithdrawnMailPurpose = "subscription_cancellation_withdrawn";

    /// <summary>
    /// Sent to the billing contact when the card renewals charge is about to expire, so it can be
    /// replaced through payment-method setup before a renewal fails for want of it.
    /// </summary>
    public const string PaymentMethodExpiringMailPurpose = "subscription_payment_method_expiring";

    /// <summary>Sent to the person given or losing a seat, rather than to the billing contact.</summary>
    public const string MemberAssignedMailPurpose = "subscription_member_assigned";
    public const string MemberRemovedMailPurpose = "subscription_member_removed";

    /// <summary>
    /// Sent to the billing contact when an organization's standalone credit purchase is paid for
    /// (spec 005), on top of the invoice mail the document path sends.
    /// </summary>
    public const string OrganizationCreditsPurchasedMailPurpose = "organization_credits_purchased";

    public const string SubscriptionCreated = "SubscriptionCreated";
    public const string SubscriptionTrialStarted =
        "SubscriptionTrialStarted";
    public const string SubscriptionActivated =
        "SubscriptionActivated";
    public const string SubscriptionActivationFailed =
        "SubscriptionActivationFailed";
    public const string SubscriptionCancellationRequested =
        "SubscriptionCancellationRequested";
    public const string SubscriptionCancellationWithdrawn =
        "SubscriptionCancellationWithdrawn";
    public const string SubscriptionCanceled = "SubscriptionCanceled";
    public const string UsageThresholdReached = "UsageThresholdReached";
    public const string SubscriptionRenewed = "SubscriptionRenewed";
    public const string SubscriptionRenewalFailed = "SubscriptionRenewalFailed";
    public const string SubscriptionPastDue = "SubscriptionPastDue";
    public const string SubscriptionUnpaid = "SubscriptionUnpaid";

    /// <summary>An outstanding settlement (spec 009) was collected by a dunning retry.</summary>
    public const string SubscriptionChargeSettled = "SubscriptionChargeSettled";
    public const string SubscriptionPlanChanged = "SubscriptionPlanChanged";

    public const string SubscriptionQuantityChanged = "SubscriptionQuantityChanged";

    /// <summary>
    /// An operator extended a discount or tax edit to this subscriber, effective at a later renewal.
    /// </summary>
    public const string SubscriptionPriceTermsChangeScheduled = "SubscriptionPriceTermsChangeScheduled";

    /// <summary>
    /// An operator extended a meter's new overage rates to this subscriber, effective immediately.
    /// </summary>
    public const string SubscriptionOverageRatesChanged = "SubscriptionOverageRatesChanged";

    /// <summary>
    /// An operator extended a meter's new credit terms to this subscriber, effective immediately.
    /// </summary>
    public const string SubscriptionCreditTermsChanged = "SubscriptionCreditTermsChanged";

    /// <summary>A person was given, or lost, a seat on a user-wise subscription.</summary>
    public const string SubscriptionMemberAssigned = "SubscriptionMemberAssigned";
    public const string SubscriptionMemberReleased = "SubscriptionMemberReleased";
    public const string UsageRated = "UsageRated";
    public const string UsageRatingFailed = "UsageRatingFailed";

    /// <summary>
    /// The lifecycle events that become a notification email, and the purpose each is sent under.
    /// </summary>
    /// <remarks>
    /// Also the set whose outbox payload is cleared once published: these payloads carry who made
    /// the change and the reason they gave, and the outbox entry outlives the mail by years because
    /// its deduplication key must.
    /// </remarks>
    public static readonly IReadOnlyDictionary<string, string> NotificationMailPurposes =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [SubscriptionQuantityChanged] = QuantityChangedMailPurpose,
            [SubscriptionPlanChanged] = PlanChangedMailPurpose,
            [SubscriptionPriceTermsChangeScheduled] = PriceTermsChangedMailPurpose,
            [SubscriptionOverageRatesChanged] = OverageRatesChangedMailPurpose,
            [SubscriptionCreditTermsChanged] = CreditTermsChangedMailPurpose,
            [SubscriptionCancellationRequested] = CancellationRequestedMailPurpose,
            [SubscriptionCanceled] = CanceledMailPurpose,
            [SubscriptionCancellationWithdrawn] = CancellationWithdrawnMailPurpose,
            [SubscriptionMemberAssigned] = MemberAssignedMailPurpose,
            [SubscriptionMemberReleased] = MemberRemovedMailPurpose,
            [OrganizationCreditsPurchased] = OrganizationCreditsPurchasedMailPurpose
        };

    /// <summary>
    /// Prefix for the order id a subscription's charges carry. Derived from the subscription id
    /// rather than stored separately, so a payment can be found again after a crash between
    /// starting the charge and recording the link to it.
    /// </summary>
    public const string OrderIdPrefix = "sub:";

    public static string OrderIdFor(string subscriptionId) =>
        $"{OrderIdPrefix}{subscriptionId}";

    /// <summary>
    /// The idempotency key a subscription's first charge is raised under.
    /// </summary>
    /// <remarks>
    /// Derived rather than random, and derived in one place so the checkout that writes it and
    /// the recovery sweep that looks it up cannot disagree. It is what lets a charge be found
    /// again after a crash between raising it and recording the link to it.
    /// </remarks>
    public static string InitialChargeKeyFor(string subscriptionId) =>
        DeterministicKey($"sub-init:{subscriptionId}");

    /// <summary>
    /// A renewal's order id, scoped to the period it charges rather than to the subscription.
    /// </summary>
    /// <remarks>
    /// The payment module allows only one recurring payment per order id, ever — so an order id
    /// shared across every renewal would reject the second one outright. Scoping it to the
    /// period keeps it stable across retries within that period (which is what lets a crash
    /// between raising the charge and recording it be recovered by idempotency key) while
    /// guaranteeing the next period's renewal never collides with an id already used.
    /// </remarks>
    public static string RenewalOrderIdFor(string subscriptionId, string periodKey) =>
        $"{OrderIdPrefix}{subscriptionId}:{periodKey}";

    /// <summary>
    /// The idempotency key one renewal or dunning attempt is raised under.
    /// </summary>
    /// <remarks>
    /// Includes the attempt number because, unlike the initial charge, a dunning retry is a
    /// genuinely new charge attempt, not a replay of the last one — each must be free to
    /// succeed or fail independently of the attempt before it.
    /// </remarks>
    public static string RenewalKeyFor(string subscriptionId, string periodKey, int attempt) =>
        DeterministicKey($"sub-renew:{subscriptionId}:{periodKey}:{attempt}");

    /// <summary>
    /// The idempotency key one card-collection attempt is raised under.
    /// </summary>
    /// <remarks>
    /// Carries the attempt number for the same reason a dunning retry does: a hosted session that
    /// expired cannot be reopened, so a second attempt has to be a new session, and the provider
    /// would replay the first one under the first key. The same holds for a session that
    /// completed: the payment module keeps the consumed record under its key, so replacing a
    /// stored card needs the next attempt too. Derived rather than random so a crash between
    /// opening the session and recording the link to it can still find it.
    /// </remarks>
    public static string PaymentMethodSetupKeyFor(string subscriptionId, int attempt) =>
        DeterministicKey($"sub-setup:{subscriptionId}:{attempt}");

    public static string PlanChangeKeyFor(string subscriptionId, int version) =>
        DeterministicKey($"sub-planchange:{subscriptionId}:{version}");

    /// <summary>
    /// The order a settlement is charged under, named for what it settles and scoped by the
    /// reservation it settles.
    /// </summary>
    /// <remarks>
    /// Scoped by the reservation rather than the version. A settlement writes its reservation before
    /// it spends anything, so that id is available and is the one identifier a concurrent change
    /// cannot move — which is exactly what a retry needs to find the charge it already raised instead
    /// of taking the money a second time.
    /// <para>
    /// The kind is in the id because invoice history reads it back: both kinds shared the
    /// <c>quantity:</c> form, so a plan-change invoice classified itself as a renewal, and the
    /// suffix it could not parse became the period key. The id is a label and a classifier, never the
    /// dedupe: that is <see cref="SettlementChargeKeyFor"/>, which is deliberately left alone here so
    /// a reservation taken before this change and replayed after it still finds its own attempt
    /// rather than raising a second.
    /// </para>
    /// <para>
    /// The segments are short because the whole id has to fit the payment module's 80-character
    /// order-id limit, and a subscription id and a reservation id already spend 68 of it. Spelling
    /// this "planchange" put it at 84 — which is how the existing "quantity" spelling turned out to
    /// have been two characters over the limit all along, untested.
    /// </para>
    /// <para>
    /// Rows charged before the kinds were told apart carry the old <c>quantity</c> spelling whichever
    /// kind they were, so a historical plan-change invoice reads as a quantity change. Better than
    /// reading as a renewal, and not worth rewriting settled financial records to improve. Both old
    /// spellings are still read — see <see cref="LegacyPlanChangeSegment"/> — and neither is written.
    /// </para>
    /// </remarks>
    public static string SettlementOrderIdFor(
        string subscriptionId,
        SettlementReservationKind kind,
        string reservationId) =>
        $"{OrderIdPrefix}{subscriptionId}:{SettlementSegmentFor(kind)}:{reservationId}";

    /// <summary>
    /// The segment naming a settlement's kind, shared by the writer and the reader so they cannot
    /// disagree about the spelling.
    /// </summary>
    public static string SettlementSegmentFor(SettlementReservationKind kind) =>
        kind switch
        {
            SettlementReservationKind.PlanChange => PlanChangeSegment,
            _ => QuantitySegment
        };

    public const string PlanChangeSegment = "pc";

    public const string QuantitySegment = "qty";

    public const string UsageSegment = "usage";

    /// <summary>Marks a credit purchase's order id. Short for the same reason the others are.</summary>
    public const string CreditPurchaseSegment = "cr";

    /// <summary>
    /// A credit purchase's order id: <c>sub:{subscriptionId}:cr:{token}</c>.
    /// </summary>
    /// <remarks>
    /// Scoped by a token of its own rather than by the purchase record's id, which carries the
    /// caller's idempotency key and would push the whole past the payment module's 80-character
    /// limit. A 32-character token leaves it at 76. Stable across retries because the token is
    /// stored on the purchase record before the first charge attempt.
    /// </remarks>
    public static string CreditPurchaseOrderIdFor(string subscriptionId, string token) =>
        $"{OrderIdPrefix}{subscriptionId}:{CreditPurchaseSegment}:{token}";

    /// <summary>
    /// The order id of a standalone credit purchase (spec 005). Its own prefix, so
    /// <see cref="SubscriptionOrderId.Parse"/> reads it as no subscription charge at all and the
    /// settled-charge sweep never goes looking for a subscription that does not exist. The token
    /// sits last, where <c>GrantIdFor</c> reads it from either form.
    /// </summary>
    public const string OrganizationCreditOrderIdPrefix = "orgcredit:";

    /// <remarks>
    /// No organization id: the payment module caps an order id at 80 characters, and a GUID
    /// organization id pushed this form to 82. The purchase record carries the organization.
    /// </remarks>
    public static string OrganizationCreditPurchaseOrderIdFor(string token) =>
        $"{OrganizationCreditOrderIdPrefix}{CreditPurchaseSegment}:{token}";

    /// <summary>The idempotency key a credit purchase is charged under. One per purchase record.</summary>
    public static string CreditPurchaseChargeKeyFor(string purchaseId) =>
        DeterministicKey($"sub-credit:{purchaseId}");

    public const string SubscriptionCreditsPurchased = "SubscriptionCreditsPurchased";
    public const string SubscriptionCreditsGranted = "SubscriptionCreditsGranted";
    public const string SubscriptionCreditsMoved = "SubscriptionCreditsMoved";
    public const string SubscriptionCreditsExhausted = "SubscriptionCreditsExhausted";

    /// <summary>Standalone credits an organization holds outside any subscription (spec 005).</summary>
    public const string OrganizationCreditsPurchased = "OrganizationCreditsPurchased";
    public const string OrganizationCreditsGranted = "OrganizationCreditsGranted";
    public const string OrganizationCreditsExhausted = "OrganizationCreditsExhausted";

    /// <summary>
    /// Spellings written before the settlement kinds were distinguished and before the ids were
    /// shortened to fit the order-id limit. Read forever, written never: the rows carrying them are
    /// settled payments, and a financial record does not get rewritten to tidy up a string.
    /// </summary>
    public const string LegacyPlanChangeSegment = "planchange";

    /// <summary>
    /// The one both kinds shared. A row carrying it may be either, and is reported as a quantity
    /// change because that is what the great majority of them are.
    /// </summary>
    public const string LegacySettlementSegment = "quantity";

    public static string SettlementChargeKeyFor(string subscriptionId, string claimId) =>
        DeterministicKey($"sub-quantity:{subscriptionId}:{claimId}");

    /// <summary>
    /// The key a payment recorded from an already-settled invoice is written under.
    /// </summary>
    /// <remarks>
    /// Distinct from the key the charge attempt itself reserved, so the bookkeeping record can
    /// never collide with it. Stated here rather than built at each end: a sweep looking for a
    /// charge that a crash left unaccounted for has to look under the same name the gateway wrote,
    /// and two spellings of that name is how a paid-for increase gets released as unpaid.
    /// </remarks>
    public static string RecordedSettlementKeyFor(string chargeIdempotencyKey) =>
        $"{chargeIdempotencyKey}:settled";

    /// <summary>
    /// A usage invoice's order id, scoped to the period it charges and stable across every
    /// retry — unlike the idempotency key below, this must never change: a fresh order id per
    /// attempt would let the payment module's "one recurring payment per order id" rule be
    /// satisfied by a second, duplicate charge for the same period.
    /// </summary>
    public static string UsageInvoiceOrderIdFor(string subscriptionId, string periodKey) =>
        $"{OrderIdPrefix}{subscriptionId}:{UsageSegment}:{periodKey}";

    /// <summary>
    /// The idempotency key one overage-charge attempt is raised under. Carries the attempt
    /// number for the same reason a renewal's dunning retry does — a retried charge must be
    /// free to succeed where the last one declined, not replay its cached failure.
    /// </summary>
    /// <summary>The idempotency key one retry of an outstanding settlement (spec 009) is raised under.</summary>
    /// <remarks>
    /// Carries the revision (#882): an amount added while a declined retry was in flight leaves that
    /// retry's attempt count unsaved, and the changed amount must still never reuse its key. Revision 0
    /// keeps the original shape, so settlements stored before revisions existed keep their keys.
    /// </remarks>
    public static string OutstandingSettlementKeyFor(string settlementId, int attempt, int revision = 0) =>
        DeterministicKey(revision == 0
            ? $"sub-outstanding:{settlementId}:{attempt}"
            : $"sub-outstanding:{settlementId}:r{revision}:{attempt}");

    public static string UsageInvoiceKeyFor(string subscriptionId, string periodKey, int attempt) =>
        DeterministicKey($"sub-usage:{subscriptionId}:{periodKey}:{attempt}");

    /// <summary>
    /// A stable UUID for a logical idempotency key.
    /// </summary>
    /// <remarks>
    /// Two requirements meet here and only this satisfies both. The payment module refuses any
    /// idempotency key that does not parse as a UUID, and every charge this module raises has to
    /// be re-derivable from stored state — a random key would be lost with the process that
    /// raised it, taking with it the only way the recovery sweep can tell a charge that already
    /// happened from one that never did.
    /// <para>
    /// Hashing gives both: the same inputs produce the same UUID on every machine and every
    /// restart. The readable name survives as the hash input rather than in the key itself, so
    /// an initial charge and a renewal for one subscription can never collapse onto the same
    /// key. Half of a SHA-256 is far more than enough to keep them apart.
    /// </para>
    /// </remarks>
    private static string DeterministicKey(string logicalName) =>
        new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(logicalName)).AsSpan(0, 16))
            .ToString();
}
