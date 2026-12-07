using Payment.DomainService.Entities;
using Subscription.DomainService.Entities;
using Subscription.DomainService.Enums;
using Subscription.DomainService.Utilities;

namespace Subscription.DomainService.Services;

/// <summary>
/// Freezes what a financial event was about, at the moment it happened.
/// </summary>
/// <remarks>
/// Pure and static, because it runs inside money paths that cannot afford a dependency or a
/// round trip, and because what it produces has to be reproducible from its inputs alone: the same
/// transition composed twice must yield the same source key, or the append that is supposed to be
/// idempotent stops being.
/// <para>
/// The counterpart of the issuer. This says what the money was for; the issuer says what the money
/// was. Splitting them that way is what lets the document be written long after the event without
/// describing it in terms of a plan the subscriber has since moved off.
/// </para>
/// </remarks>
public static class SubscriptionDocumentSourceFactory
{
    /// <summary>
    /// The obligation a settled charge leaves behind.
    /// </summary>
    /// <remarks>
    /// Records no amounts. What was taken is on the payment, which is the only version of the figures
    /// the bank agrees with; a second copy here would be free to disagree with it.
    /// </remarks>
    public static SubscriptionDocumentSource ForCharge(
        SubscriptionDetail subscription,
        string paymentDetailId,
        SubscriptionChargeKind chargeKind,
        string? periodKey,
        FinancialDocumentPerson? initiatedBy,
        DateTime occurredAtUtc,
        string correlationId)
    {
        ArgumentNullException.ThrowIfNull(subscription);

        var charge = new SubscriptionChargeReference(
            subscription.ItemId,
            chargeKind,
            periodKey);

        return new SubscriptionDocumentSource
        {
            SourceKey = FinancialDocumentSourceKey.ForPayment(paymentDetailId),
            PaymentDetailId = paymentDetailId,
            DocumentType = FinancialDocumentType.Invoice,
            ChargeKind = chargeKind,
            PeriodKey = periodKey,
            CurrencyCode = subscription.CurrencyCode,
            Subject = SubjectOf(subscription),
            QuantityItems = Frozen(subscription.QuantityItems),
            // Resolved here, against the schedule in force now. A renewal's period cannot be worked
            // out later: a plan change rebuilds the fee schedule, and the same period key against the
            // new one names different dates.
            Period = PeriodFor(subscription, charge),
            InitiatedBy = initiatedBy,
            OccurredAtUtc = occurredAtUtc,
            CorrelationId = correlationId
        };
    }

    /// <summary>
    /// The obligation an opening period that activated with nothing due leaves behind: a document
    /// stating what it was worth, even though nothing was collected.
    /// </summary>
    /// <remarks>
    /// Unlike <see cref="ForCharge"/>, this freezes <see cref="SubscriptionDocumentSource.Amounts"/>.
    /// There is no payment behind this event to read them from later — the card-setup record it
    /// keys off carries no money at all — so the figures have to be pinned down here or nowhere, the
    /// same reason a banked-credit source freezes them.
    /// </remarks>
    /// <param name="paymentMethodSetupPaymentId">
    /// The card-setup payment's id, used only to key the obligation for idempotency. It carries no
    /// money and is never read back as the document's payment.
    /// </param>
    /// <param name="amounts">
    /// The breakdown to freeze, from <c>SubscriptionFinancialDocumentIssuer.RecomposeInitialCharge</c>
    /// — computed here, at activation, because there is no later moment a payment would let it be
    /// recomputed at.
    /// </param>
    public static SubscriptionDocumentSource ForOpeningDiscount(
        SubscriptionDetail subscription,
        string paymentMethodSetupPaymentId,
        FinancialDocumentAmounts amounts,
        FinancialDocumentPerson? initiatedBy,
        DateTime occurredAtUtc,
        string correlationId)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        ArgumentNullException.ThrowIfNull(amounts);

        var charge = new SubscriptionChargeReference(
            subscription.ItemId,
            SubscriptionChargeKind.Initial,
            null);

        return new SubscriptionDocumentSource
        {
            SourceKey = FinancialDocumentSourceKey.ForPayment(paymentMethodSetupPaymentId),
            DocumentType = FinancialDocumentType.Invoice,
            ChargeKind = SubscriptionChargeKind.Initial,
            CurrencyCode = subscription.CurrencyCode,
            Subject = SubjectOf(subscription),
            QuantityItems = Frozen(subscription.QuantityItems),
            Period = PeriodFor(subscription, charge),
            Amounts = amounts,
            InitiatedBy = initiatedBy,
            OccurredAtUtc = occurredAtUtc,
            CorrelationId = correlationId
        };
    }

    /// <summary>
    /// The obligation a charge leaves behind on an offline subscription, which records what was
    /// owed instead of collecting it.
    /// </summary>
    /// <remarks>
    /// Freezes <see cref="SubscriptionDocumentSource.Amounts"/> for the reason
    /// <see cref="ForOpeningDiscount"/> does: no payment will ever exist to read them from.
    /// </remarks>
    /// <param name="periodKey">The renewal's period key; null for the opening charge.</param>
    public static SubscriptionDocumentSource ForOfflineCharge(
        SubscriptionDetail subscription,
        SubscriptionChargeKind chargeKind,
        string? periodKey,
        FinancialDocumentAmounts amounts,
        FinancialDocumentPerson? initiatedBy,
        DateTime occurredAtUtc,
        string correlationId)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        ArgumentNullException.ThrowIfNull(amounts);

        var charge = new SubscriptionChargeReference(subscription.ItemId, chargeKind, periodKey);

        return new SubscriptionDocumentSource
        {
            SourceKey = FinancialDocumentSourceKey.ForOfflineCharge(
                subscription.ItemId, chargeKind, periodKey),
            DocumentType = FinancialDocumentType.Invoice,
            ChargeKind = chargeKind,
            PeriodKey = periodKey,
            CurrencyCode = subscription.CurrencyCode,
            Subject = SubjectOf(subscription),
            QuantityItems = Frozen(subscription.QuantityItems),
            Period = PeriodFor(subscription, charge),
            Amounts = amounts,
            InitiatedBy = initiatedBy,
            OccurredAtUtc = occurredAtUtc,
            CorrelationId = correlationId
        };
    }

    /// <summary>
    /// A usage overage paid through an outstanding settlement (spec 009 Amendment 1): the overage's own
    /// figures, frozen from its usage invoice, issued as paid by the settlement's payment.
    /// </summary>
    /// <remarks>
    /// Frozen rather than read off the payment, because that payment can also cover other overages or
    /// a failed plan or seat charge, which already have their own invoices.
    /// </remarks>
    public static SubscriptionDocumentSource ForSettledUsage(
        SubscriptionDetail subscription,
        SubscriptionUsageInvoice invoice,
        string paymentDetailId,
        DateTime occurredAtUtc,
        string correlationId)
    {
        ArgumentNullException.ThrowIfNull(invoice);

        var source = ForOfflineCharge(
            subscription,
            SubscriptionChargeKind.Usage,
            invoice.PeriodKey,
            AmountsOf(invoice),
            initiatedBy: null,
            occurredAtUtc,
            correlationId);

        source.SourceKey = FinancialDocumentSourceKey.ForSettledUsage(subscription.ItemId, invoice.PeriodKey);
        source.SettledByPaymentDetailId = paymentDetailId;

        return source;
    }

    /// <summary>The figures a usage invoice was rated at, which are what a card would have been charged.</summary>
    public static FinancialDocumentAmounts AmountsOf(SubscriptionUsageInvoice invoice)
    {
        ArgumentNullException.ThrowIfNull(invoice);

        return new FinancialDocumentAmounts
        {
            GrossSubtotalMinor = invoice.Lines.Sum(line => line.AmountMinor),
            AutomaticDiscountMinor = invoice.DiscountAmountMinor,
            NetSubtotalMinor = invoice.NetAmountMinor,
            TaxRateBasisPoints = invoice.TaxRateBasisPoints,
            TaxMode = invoice.TaxMode?.ToString(),
            TaxAmountMinor = invoice.TaxAmountMinor,
            RoundingAdjustmentMinor = CurrencyRounding.AdjustmentBetween(
                invoice.TotalAmountMinor,
                invoice.NetAmountMinor + invoice.TaxAmountMinor,
                invoice.CurrencyCode),
            TotalMinor = invoice.TotalAmountMinor,
            AutomaticDiscountBasisPoints = invoice.AutomaticDiscountBasisPoints
        };
    }

    /// <summary>The obligation a trial start leaves behind: a document stating terms, not a charge.</summary>
    public static SubscriptionDocumentSource? ForTrial(
        SubscriptionDetail subscription,
        FinancialDocumentPerson? initiatedBy,
        string correlationId)
    {
        ArgumentNullException.ThrowIfNull(subscription);

        if (subscription.Trial is not { } trial)
        {
            return null;
        }

        return new SubscriptionDocumentSource
        {
            SourceKey = FinancialDocumentSourceKey.ForTrial(subscription.ItemId, trial.StartsAtUtc),
            DocumentType = FinancialDocumentType.TrialInvoice,
            ChargeKind = SubscriptionChargeKind.Initial,
            CurrencyCode = subscription.CurrencyCode,
            Subject = SubjectOf(subscription),
            QuantityItems = Frozen(subscription.QuantityItems),
            Period = new FinancialDocumentPeriod
            {
                StartUtc = trial.StartsAtUtc,
                EndUtc = trial.EndsAtUtc,
                TimeZoneId = subscription.FeeSchedule.TimeZoneId
            },
            Trial = new FinancialDocumentTrial
            {
                StartsAtUtc = trial.StartsAtUtc,
                EndsAtUtc = trial.EndsAtUtc,
                RequiresPaymentMethod = trial.RequiresPaymentMethod,
                FirstBillingAtUtc = subscription.NextFeeBillingAtUtc
            },
            InitiatedBy = initiatedBy,
            OccurredAtUtc = trial.StartsAtUtc,
            CorrelationId = correlationId
        };
    }

    /// <summary>
    /// Who acted, from a user id alone.
    /// </summary>
    /// <remarks>
    /// The name is left for the issuer to resolve from the billing contact recorded against that user,
    /// because a worker settling a change hours later has no session to read a name from. Null for no
    /// user, which is what makes the document say the system acted rather than naming whoever last
    /// touched the subscription.
    /// </remarks>
    public static FinancialDocumentPerson? ActorOf(string? userId) =>
        userId is { Length: > 0 } present
            ? new FinancialDocumentPerson { UserId = present }
            : null;

    /// <summary>Who acted, with the name and address their identity provider gave at the time.</summary>
    public static FinancialDocumentPerson? ActorOf(string? userId, string? name, string? email) =>
        userId is { Length: > 0 } || name is { Length: > 0 }
            ? new FinancialDocumentPerson
            {
                UserId = userId,
                Name = name is { Length: > 0 } ? name : email is { Length: > 0 } ? email : userId ?? string.Empty,
                Email = email
            }
            : null;

    /// <summary>
    /// Copies the units, item by item.
    /// </summary>
    /// <remarks>
    /// A copy of the list is not a copy of the units. The items are reference types, so a snapshot
    /// holding the same instances would follow the subscription: a seat count changed later in the
    /// same request would silently rewrite what the obligation says was charged for, which is the one
    /// thing it exists to pin down.
    /// </remarks>
    private static List<SubscriptionQuantityItem> Frozen(
        IEnumerable<SubscriptionQuantityItem> items) =>
    [
        .. items.Select(item => new SubscriptionQuantityItem
        {
            ItemKey = item.ItemKey,
            UnitLabel = item.UnitLabel,
            Quantity = item.Quantity,
            UnitAmountMinor = item.UnitAmountMinor
        })
    ];

    public static FinancialDocumentSubject SubjectOf(SubscriptionDetail subscription)
    {
        ArgumentNullException.ThrowIfNull(subscription);

        return new FinancialDocumentSubject
        {
            PlanCode = subscription.Plan.Code,
            PlanName = subscription.Plan.DisplayName,
            PriceId = subscription.Price.PriceId,
            Interval = subscription.Price.Interval,
            IntervalCount = subscription.Price.IntervalCount,
            UnitAmountMinor = subscription.Price.UnitAmountMinor
        };
    }

    /// <summary>
    /// The service period a charge covered, from the period key where there is one.
    /// </summary>
    /// <remarks>
    /// The key rather than the subscription's current period, because the two disagree whenever the
    /// document is issued after the subscription has moved on — normally a matter of seconds, but a
    /// renewal that catches up several periods after an outage settles them one after another and
    /// each has to say which one it covered.
    /// <para>
    /// The subscription's own snapshotted fee schedule turns that start into a start and an end, so
    /// the boundaries are the ones the subscriber was actually billed on rather than a month added to
    /// a date.
    /// </para>
    /// </remarks>
    public static FinancialDocumentPeriod PeriodFor(
        SubscriptionDetail subscription,
        SubscriptionChargeReference charge)
    {
        ArgumentNullException.ThrowIfNull(subscription);

        var timeZoneId = subscription.FeeSchedule.TimeZoneId;

        if (charge.Kind == SubscriptionChargeKind.Usage)
        {
            // The usage window, which is a different cadence from the fee period on purpose: an
            // annual plan still meters monthly.
            if (PeriodKey.TryDecodeStart(charge.PeriodKey, out var usageStart) &&
                BillingPeriodCalculator.TryGetPeriod(
                    subscription.UsageSchedule,
                    usageStart,
                    out var usagePeriod))
            {
                return new FinancialDocumentPeriod
                {
                    StartUtc = usagePeriod.StartUtc,
                    EndUtc = usagePeriod.EndUtc,
                    TimeZoneId = timeZoneId,
                    PeriodKey = charge.PeriodKey ?? string.Empty
                };
            }

            return new FinancialDocumentPeriod
            {
                StartUtc = subscription.CurrentUsagePeriodStartUtc,
                EndUtc = subscription.CurrentUsagePeriodEndUtc,
                TimeZoneId = timeZoneId,
                PeriodKey = charge.PeriodKey ?? string.Empty
            };
        }

        if (charge.Kind == SubscriptionChargeKind.Renewal &&
            PeriodKey.TryDecodeStart(charge.PeriodKey, out var start) &&
            BillingPeriodCalculator.TryGetPeriod(subscription.FeeSchedule, start, out var period))
        {
            return new FinancialDocumentPeriod
            {
                StartUtc = period.StartUtc,
                EndUtc = period.EndUtc,
                TimeZoneId = timeZoneId,
                PeriodKey = period.Key
            };
        }

        // The initial charge and both settlements: the period the subscription is in, which for the
        // initial charge is exactly the one it paid for and for a settlement is the one the change
        // was prorated against.
        return new FinancialDocumentPeriod
        {
            StartUtc = subscription.CurrentPeriodStartUtc,
            // Spec 008: an opening charge for several periods covered the whole prepaid term.
            EndUtc = charge.Kind == SubscriptionChargeKind.Initial &&
                subscription is { PrepaidPeriods: > 1, PrepaidThroughUtc: { } prepaidThroughUtc }
                    ? prepaidThroughUtc
                    : subscription.CurrentPeriodEndUtc,
            TimeZoneId = timeZoneId,
            PeriodKey = charge.PeriodKey ?? string.Empty,
            IsProrated = charge.Kind == SubscriptionChargeKind.Initial &&
                subscription.InitialChargeProrated,
            ProratedDays = charge.Kind == SubscriptionChargeKind.Initial
                ? subscription.ProrationDays
                : null,
            ProratedTotalDays = charge.Kind == SubscriptionChargeKind.Initial
                ? subscription.ProrationTotalDays
                : null
        };
    }
}
