namespace Subscription.DomainService.Enums;

/// <summary>
/// The kinds of subscription background work the scheduler can carry.
/// </summary>
/// <remarks>
/// Numbered explicitly and never renumbered: the value is persisted in the root database, so a
/// reordering would silently reinterpret every queued item as work of another kind.
/// </remarks>
public enum SubscriptionWorkType
{
    /// <summary>Carry confirmed payment outcomes into subscriptions waiting on them.</summary>
    ActivationSettlement = 0,

    /// <summary>Find first charges raised but never recorded, and recover or expire them.</summary>
    ActivationRecovery = 1,

    /// <summary>Resolve settlement reservations whose caller never came back.</summary>
    SettlementReservationRecovery = 2,

    /// <summary>Renewals and dunning retries that are due.</summary>
    Renewal = 3,

    /// <summary>Close usage windows that have ended so they can be rated.</summary>
    UsagePeriodClosure = 4,

    /// <summary>Charge rated usage invoices.</summary>
    UsageInvoiceCharge = 5,

    /// <summary>Publish subscription lifecycle events waiting in the outbox.</summary>
    OutboxPublication = 6,

    /// <summary>
    /// Issue the financial document for a settled charge, refund or trial start.
    /// </summary>
    /// <remarks>
    /// Scheduled after the money and state transitions commit, and separate from them for exactly
    /// that reason: a document that cannot be written must not undo a payment that succeeded. Names
    /// a payment when the producer scheduled it, and nothing when the repair sweep did.
    /// </remarks>
    FinancialDocumentIssue = 7,

    /// <summary>
    /// Render an issued document to PDF, store it, and publish its mail command.
    /// </summary>
    /// <remarks>
    /// Its own kind rather than part of issuing, so a template or storage failure retries the render
    /// without re-entering the code that allocates a document number.
    /// </remarks>
    FinancialDocumentDelivery = 8,

    /// <summary>Turn a scheduled period-end cancellation into an ended subscription once its
    /// current period has actually run out.</summary>
    CancellationEffective = 9,

    /// <summary>
    /// Republish a subscription's current-usage projection from its authoritative counters.
    /// </summary>
    /// <remarks>
    /// Scheduled when a synchronous publish could not be completed after the usage it describes had
    /// already committed, and by the repair sweep for projections nobody announced. Safe to repeat and
    /// safe to run late: it reads the counters and republishes, and the version condition on the
    /// projection means a repair carrying an older figure than a recording that has since landed
    /// changes nothing.
    /// <para>
    /// Bookkeeping, not money. Priority sits below every work type that can charge a customer.
    /// </para>
    /// </remarks>
    UsageProjectionRefresh = 10,

    /// <summary>Finishing or failing credit purchases a crash left at Pending or Charged.</summary>
    CreditPurchaseRecovery = 11,

    /// <summary>Marking credit grants expired or forfeited once they have lapsed.</summary>
    CreditGrantMaintenance = 12,

    /// <summary>Tell billing contacts whose card on file is about to expire.</summary>
    PaymentMethodExpiryNotice = 13,

    /// <summary>
    /// Give every live subscriber on a plan a meter's current overage rates, after an operator
    /// saved them with "apply to existing subscribers".
    /// </summary>
    /// <remarks>
    /// Off the request because it writes once per subscriber, and a plan with thousands would time
    /// the request out part-way. Reads the rates from the catalogue when it runs, so two edits in a
    /// row push the latest, and repeating it is a no-op for anyone already on them.
    /// <c>AggregateId</c> is the plan; the work key ends with the meter key.
    /// </remarks>
    PlanMeterRatesPropagation = 14,

    /// <summary>
    /// Give every live subscriber on a plan a meter's current credit terms, after an operator saved
    /// the plan with "apply credit changes to existing subscribers".
    /// </summary>
    /// <remarks>
    /// The credit counterpart of <see cref="PlanMeterRatesPropagation"/>, with the same key shape and
    /// the same reasons for running off the request. Reads the terms from the catalogue when it runs.
    /// </remarks>
    PlanCreditTermsPropagation = 15,

    /// <summary>
    /// Re-read a charge that was accepted and applied, until its money is captured or it fails.
    /// </summary>
    /// <remarks>
    /// Spec 009. Under manual capture the provider only holds the money when a charge is accepted;
    /// this is how the subscription learns that the hold lapsed, was cancelled, or was declined
    /// late. The work key names the payment and the check number; a pending payment schedules the
    /// next check itself.
    /// </remarks>
    ChargeSettlementWatch = 16,

    /// <summary>
    /// Give every live subscriber on a plan a meter's current "included per seat" setting, after an
    /// operator saved the plan with "apply to existing subscribers" (spec 013). Same key shape as
    /// <see cref="PlanCreditTermsPropagation"/>.
    /// </summary>
    PlanIncludedPerSeatPropagation = 17
}
