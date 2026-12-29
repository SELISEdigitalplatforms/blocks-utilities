using Payment.DomainService.Services;
using Subscription.DomainService.Entities;
using Subscription.DomainService.Enums;
using Subscription.DomainService.Responses;
using Subscription.DomainService.Utilities;

namespace Subscription.DomainService.Services;

public sealed class SubscriptionResponseMapper : ISubscriptionResponseMapper
{
    private readonly TimeProvider _time;
    private readonly ICurrencyMinorUnitResolver _currency;

    /// <summary>
    /// <paramref name="currency"/> defaults to a resolver that reports every currency
    /// unresolvable, matching how DI actually wires this in production -- the payment module
    /// registers the real one as a singleton, so an explicit default here only ever applies to a
    /// caller (chiefly a test) that has no reason to price a meter's overage in the first place.
    /// </summary>
    public SubscriptionResponseMapper(
        TimeProvider? time = null,
        ICurrencyMinorUnitResolver? currency = null)
    {
        _time = time ?? TimeProvider.System;
        _currency = currency ?? UnresolvedCurrencyMinorUnitResolver.Instance;
    }

    public SubscriptionResponse ToResponse(
        SubscriptionDetail subscription,
        string? checkoutUrl = null,
        PendingCheckoutResponse? pendingCheckout = null,
        bool? hasPaymentMethod = null,
        string? providerName = null)
    {
        ArgumentNullException.ThrowIfNull(subscription);

        var band = QuantityDiscountCalculator.ResolveFrom(
            subscription.Plan,
            subscription.Price,
            subscription.QuantityItems);

        // Priced through the same path the renewal itself uses, so what is shown cannot drift from
        // what is taken -- and at the instant that renewal actually charges, not at the moment
        // this response happened to be built.
        //
        // RecurringAmountMinor answers "what will the next full period cost". Priced as of now, a
        // promotional code that expires between now and then is still shown reducing it, so the
        // subscribe response, the plan-change preview's next-period figure and the Subscribe audit
        // event all quoted a discount the subscriber will never receive -- a CHF 1,000/yr price
        // with a code expiring in two days reported 972.90 against an actual renewal of 1,026.95.
        // The purchase preview's NextRenewal had to learn this same lesson; this is the identical
        // question asked of a live subscription.
        //
        // Still the full, un-prorated period: only the pricing instant moves, so a subscription
        // mid-stub keeps reporting the steady-state figure this field has always meant.
        // Falls back to now only when the subscription carries no boundary to price against at
        // all, which is the shape a record has before a schedule is built rather than a real
        // renewal date: pricing that at default(DateTime) would read as "before every discount
        // started" and quote an undiscounted period at a subscriber holding a live code.
        var recurringAtUtc = subscription.NextFeeBillingAtUtc
            ?? (subscription.CurrentPeriodEndUtc == default
                ? _time.GetUtcNow().UtcDateTime
                : subscription.CurrentPeriodEndUtc);

        var recurring = SubscriptionAmountCalculator.PeriodAmountMinor(
            subscription,
            recurringAtUtc);

        return new SubscriptionResponse
        {
            SubscriptionId = subscription.ItemId,
            PurchasedByUserId = subscription.PurchasedBy?.UserId,
            PurchasedByName = subscription.PurchasedBy?.Name,
            CollectionMethod = subscription.CollectionMethod.ToString(),
            Status = subscription.Status.ToString(),
            PlanCode = subscription.Plan.Code,
            PlanName = subscription.Plan.DisplayName,
            CurrencyCode = subscription.CurrencyCode,
            UnitAmountMinor = subscription.Price.UnitAmountMinor,
            Interval = subscription.Price.Interval.ToString(),
            IntervalCount = subscription.Price.IntervalCount,
            UsageInterval = subscription.Plan.UsageInterval.ToString(),
            UsageIntervalCount = subscription.Plan.UsageIntervalCount,
            DisplayPriceNote = subscription.Price.DisplayPriceNote,
            Quantities = subscription.QuantityItems
                .Select(item => QuantityResponseMapper.Subscription(
                    item,
                    subscription.Plan.QuantityItems))
                .ToList(),
            CurrentPeriodStartUtc = subscription.CurrentPeriodStartUtc,
            CurrentPeriodEndUtc = subscription.CurrentPeriodEndUtc,
            // A prepaid pending year still needs processing at its start boundary, but no money is
            // taken there. Report the next actual payment at the end of the bought year while the
            // repository keeps NextFeeBillingAtUtc for the worker transition.
            NextPaymentAtUtc = subscription.NextFeeBillingAtUtc is not null &&
                SubscriptionPaidPeriod.PrepaidTermEndUtc(subscription) is { } prepaidTermEndUtc
                    ? prepaidTermEndUtc
                    : subscription.PendingAnnualPeriod is { IsPrepaid: true } prepaidAnnual
                        ? prepaidAnnual.EndUtc
                        : subscription.NextFeeBillingAtUtc,
            PrepaidPeriods = Math.Max(1, subscription.PrepaidPeriods),
            PrepaidThroughUtc = subscription.PrepaidPeriods > 1 ? subscription.PrepaidThroughUtc : null,
            TrialEndsAtUtc = subscription.Trial?.EndsAtUtc,
            CancelAtPeriodEnd = subscription.CancelAtPeriodEnd,
            CanceledAtUtc = subscription.CanceledAtUtc,
            Cancellation = subscription.CanceledAtUtc is { } requestedAtUtc
                ? new SubscriptionCancellationResponse
                {
                    State = subscription.Status == SubscriptionStatus.Canceled
                        ? "Effective"
                        : "Scheduled",
                    RequestedAtUtc = requestedAtUtc,
                    EffectiveAtUtc = subscription.Status == SubscriptionStatus.Canceled
                        ? subscription.EndedAtUtc ?? requestedAtUtc
                        : subscription.CurrentPeriodEndUtc,
                    CanCancelImmediately = subscription.CanCancelImmediately
                }
                : null,
            PendingQuantityChange = QuantityResponseMapper.Pending(subscription.PendingQuantityChange),
            PendingPlanChange = subscription.PendingPlanChange is { } pendingPlan
                ? new PendingPlanChangeResponse
                {
                    TargetPlanCode = pendingPlan.Plan.Code,
                    TargetPlanName = pendingPlan.Plan.DisplayName,
                    TargetPriceId = pendingPlan.Price.PriceId,
                    Interval = pendingPlan.Price.Interval.ToString(),
                    IntervalCount = pendingPlan.Price.IntervalCount,
                    Quantities =
                    [
                        // Bounds from the plan coming into force, not the one being left: the
                        // quantities listed here are the ones that plan will hold the subscriber to.
                        .. pendingPlan.QuantityItems.Select(item => QuantityResponseMapper.Subscription(
                            item,
                            pendingPlan.Plan.QuantityItems))
                    ],
                    RequestedAtUtc = pendingPlan.RequestedAtUtc,
                    EffectiveAtUtc = pendingPlan.EffectiveAtUtc
                }
                : null,
            CurrentTier = QuantityResponseMapper.Tier(band.Tier),
            RecurringAmountMinor = recurring.AmountMinor,
            TaxAmountMinor = recurring.TaxAmountMinor,
            NetAmountMinor = recurring.NetAmountMinor,
            TaxRateBasisPoints = subscription.Price.TaxRateBasisPoints,
            TaxMode = SubscriptionTaxPresentation.Describe(subscription.Price),
            AutomaticDiscountBasisPoints =
                SubscriptionDiscountPresentation.RateOf(subscription.Price),
            QuantityDiscountCombination =
                SubscriptionDiscountPresentation.Describe(subscription.Price),
            GrossAmountMinor = recurring.GrossAmountMinor,
            BuiltInDiscountMinor = recurring.BuiltInDiscountMinor,
            PromotionalDiscountMinor = recurring.PromotionalDiscountMinor,
            DiscountedAmountMinor = recurring.GrossAmountMinor
                - recurring.BuiltInDiscountMinor
                - recurring.PromotionalDiscountMinor,
            BillingAlignment = subscription.Price.BillingAlignment.ToString(),
            InitialChargeAmountMinor = subscription.InitialChargeAmountMinor,
            InitialChargeProrated = subscription.InitialChargeProrated,
            ProrationDays = subscription.ProrationDays,
            ProrationTotalDays = subscription.ProrationTotalDays,
            CalendarStubBaseUnitAmountMinor = subscription.Price.CalendarStubBaseUnitAmountMinor,
            PendingAnnualPeriod = subscription.PendingAnnualPeriod is { } pending
                ? new PendingAnnualPeriodResponse
                {
                    StartUtc = pending.StartUtc,
                    EndUtc = pending.EndUtc,
                    AmountMinor = pending.AmountMinor,
                    NetAmountMinor = pending.NetAmountMinor,
                    TaxAmountMinor = pending.TaxAmountMinor,
                    IsPrepaid = pending.IsPrepaid
                }
                : null,
            CheckoutUrl = checkoutUrl,
            PendingCheckout = pendingCheckout,
            HasPaymentMethod = hasPaymentMethod,
            Meters = subscription.Plan.Meters
                .Select(meter => ToMeterTerms(subscription, meter))
                .ToList(),
            Version = subscription.Version,
            ProviderName = providerName
        };
    }

    private MeterTermsResponse ToMeterTerms(SubscriptionDetail subscription, PlanMeter meter) => new()
    {
        MeterKey = meter.MeterKey,
        DisplayName = meter.DisplayName,
        UnitLabel = meter.UnitLabel,
        QuantityScale = meter.QuantityScale,
        IncludedQuantity = meter.IncludedQuantity,
        TrialIncludedQuantity = subscription.Status == SubscriptionStatus.Trialing
            ? subscription.Trial?.Grants.Find(grant =>
                string.Equals(grant.MeterKey, meter.MeterKey, StringComparison.Ordinal))?.IncludedQuantity
            : null,
        ResetPolicy = meter.ResetPolicy.ToString(),
        CarryForwardCap = meter.CarryForwardCap,
        OverageAllowed = meter.OverageAllowed,
        Unlimited = meter.Unlimited,
        IncludedPerSeat = meter.IncludedPerSeat,
        IncludedTotal = meter.IncludedPerSeat && MeterAllowance.SeatsOf(subscription) is { } seats
            ? meter.IncludedQuantity * seats
            : null,
        OveragePricing = meter.OverageAllowed
            ? ResolveOveragePricing(meter, subscription.CurrencyCode)
            : null,
        CreditPurchase = ResolveCreditPurchase(meter, subscription.CurrencyCode)
    };

    /// <summary>
    /// What one bought credit costs this subscriber, or null when this meter's credits are not for
    /// sale in their currency.
    /// </summary>
    /// <remarks>
    /// Read from the subscription's own snapshot, which is what a purchase is quoted from. A
    /// purchase is only ever charged in the subscription's currency, so a price in any other
    /// currency is not an offer this subscriber can take up and is not shown.
    /// </remarks>
    private CreditPurchaseTermsResponse? ResolveCreditPurchase(PlanMeter meter, string currencyCode)
    {
        if (meter.TopUp is not { Enabled: true } topUp ||
            topUp.PriceIn(currencyCode) is not { } price ||
            !MinorUnitMajorAmountFormatter.TryFormat(
                _currency, price.UnitAmountMinor, currencyCode, out var amount))
        {
            return null;
        }

        return new CreditPurchaseTermsResponse
        {
            CurrencyCode = currencyCode,
            UnitAmountMinor = price.UnitAmountMinor,
            UnitAmount = amount,
            MinQuantity = topUp.MinQuantity,
            MaxQuantity = topUp.MaxQuantity,
            ExpiryPolicy = topUp.ExpiryPolicy.ToString(),
            ExpiresAfter = topUp.ExpiresAfter is { } lifetime
                ? new CreditExpiryDurationResponse
                {
                    Count = lifetime.Count,
                    Unit = lifetime.Unit.ToString()
                }
                : null,
            TaxRateBasisPoints = topUp.TaxRateBasisPoints,
            TaxMode = topUp.TaxMode?.ToString()
        };
    }

    private OveragePricingResponse? ResolveOveragePricing(PlanMeter meter, string currencyCode)
    {
        var table = meter.RateTables.Find(candidate =>
            string.Equals(candidate.CurrencyCode, currencyCode, StringComparison.OrdinalIgnoreCase));

        // Overage allowed with no rate table for this subscription's currency, and overage
        // allowed with a rate table this subscription's currency does not match, both read the
        // same way to a client: allowed, but nothing here prices it.
        if (table is null)
        {
            return null;
        }

        var tiers = new List<OverageTierResponse>(table.Tiers.Count);

        foreach (var tier in table.Tiers)
        {
            if (!MinorUnitMajorAmountFormatter.TryFormat(
                _currency, tier.UnitAmountMinor, currencyCode, out var amount))
            {
                // A rate table naming a currency the payment module can no longer resolve is a
                // configuration gap, not something to fabricate a conversion for. Report the
                // whole tier list unavailable rather than a partially-priced one -- a client
                // cannot use "the first two tiers converted, the third did not" for anything.
                return null;
            }

            tiers.Add(new OverageTierResponse
            {
                UpToQuantity = tier.UpToQuantity,
                UnitAmount = amount
            });
        }

        return new OveragePricingResponse
        {
            CurrencyCode = currencyCode,
            Tiers = tiers
        };
    }

    /// <summary>
    /// Resolves nothing, honestly, so a mapper built without a real currency resolver never
    /// fabricates a conversion -- it simply reports every meter's overage as unpriced, which is
    /// the correct answer for a caller that never wired one in.
    /// </summary>
    private sealed class UnresolvedCurrencyMinorUnitResolver : ICurrencyMinorUnitResolver
    {
        public static readonly UnresolvedCurrencyMinorUnitResolver Instance = new();

        public bool TryConvert(decimal amount, string currencyCode, out long minorUnits)
        {
            minorUnits = 0;
            return false;
        }

        public bool TryConvertBack(long minorUnits, string currencyCode, out decimal amount)
        {
            amount = 0;
            return false;
        }
    }
}
