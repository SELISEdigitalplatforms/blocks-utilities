using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Payment.DomainService.Entities;
using Payment.DomainService.Services;
using Payment.DomainService.Utilities;
using Subscription.DomainService.Entities;
using Subscription.DomainService.Enums;
using Subscription.DomainService.Outbox;
using Subscription.DomainService.Repositories;
using Subscription.DomainService.Scheduling;
using Subscription.DomainService.Utilities;

namespace Subscription.DomainService.Services;

/// <summary>
/// Charges a subscription's renewal, and drives dunning when it declines.
/// </summary>
/// <remarks>
/// One method handles a normal renewal, a dunning retry, and a trial converting to paid — all
/// three are "charge the stored card for the period that is due," and none needs to know which
/// of the three it is. A trial with no stored card behaves the same as a dunning cycle with no
/// card: there is nothing to retry, so it goes straight to <see cref="SubscriptionStatus.Unpaid"/>.
/// </remarks>
public sealed class SubscriptionRenewalService : ISubscriptionRenewalService
{
    private readonly ISubscriptionRepository _subscriptions;
    private readonly IBillingAccountRepository _billingAccounts;
    private readonly ISubscriptionBillingGateway _gateway;
    private readonly ISubscriptionOutboxEventFactory _events;
    private readonly IEntitlementSnapshotCache _cache;
    private readonly IOptionsMonitor<SubscriptionOptions> _options;
    private readonly ILogger<SubscriptionRenewalService> _logger;
    private readonly TimeProvider _time;
    private readonly ISubscriptionDiscountRepository? _discounts;

    /// <summary>
    /// Where the next renewal is announced, when the queue is in use.
    /// </summary>
    /// <remarks>
    /// Optional, and never load-bearing. A renewal that has already charged and written must not be
    /// reported as failed because a scheduling write did not land — the repair sweep exists for
    /// exactly that, and this is the one ordering that keeps money and bookkeeping from trading
    /// places.
    /// </remarks>
    private readonly ISubscriptionWorkScheduler? _scheduler;
    private readonly ISubscriptionAuditTrail? _audit;

    public SubscriptionRenewalService(
        ISubscriptionRepository subscriptions,
        IBillingAccountRepository billingAccounts,
        ISubscriptionBillingGateway gateway,
        ISubscriptionOutboxEventFactory events,
        IEntitlementSnapshotCache cache,
        IOptionsMonitor<SubscriptionOptions> options,
        ILogger<SubscriptionRenewalService> logger,
        TimeProvider? time = null,
        ISubscriptionAuditTrail? audit = null,
        ISubscriptionWorkScheduler? scheduler = null,
        ISubscriptionFinancialDocumentAnnouncer? documents = null,
        ISubscriptionUsageRepository? usage = null,
        IMeterAllowanceResolver? allowances = null,
        ISubscriptionDiscountRepository? discounts = null,
        ICurrencyMinorUnitResolver? minorUnits = null,
        ISubscriptionUsageInvoiceRepository? usageInvoices = null,
        ISubscriptionChargeLease? chargeLeases = null)
    {
        _usageInvoices = usageInvoices;
        _chargeLeases = chargeLeases;
        _usage = usage;
        _allowances = allowances;
        _scheduler = scheduler;
        _subscriptions = subscriptions;
        _billingAccounts = billingAccounts;
        _gateway = gateway;
        _events = events;
        _cache = cache;
        _options = options;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _audit = audit;
        _documents = documents;
        _discounts = discounts;
        _minorUnits = minorUnits;
    }

    /// <summary>Only a paid settlement that carries overage needs it, to mark and document those invoices.</summary>
    private readonly ISubscriptionUsageInvoiceRepository? _usageInvoices;

    /// <summary>
    /// One charge at a time per subscription (spec 009 Amendment 2). Optional so unit tests that
    /// mock the repository need not stub it; production registers it.
    /// </summary>
    private readonly ISubscriptionChargeLease? _chargeLeases;

    /// <summary>Far above the gateway's request timeout, so a live charge never outlasts its lease.</summary>
    private static readonly TimeSpan ChargeLeaseDuration = TimeSpan.FromMinutes(5);

    /// <summary>Only a late charge failure needs it, to read the failed payment's amount back in minor units.</summary>
    private readonly ICurrencyMinorUnitResolver? _minorUnits;

    /// <summary>Optional for the reason the scheduler beside it is: a renewal must not need one.</summary>
    private readonly ISubscriptionFinancialDocumentAnnouncer? _documents;

    /// <summary>
    /// Reads the outgoing usage window's carried-in allowances when a scheduled plan change moves
    /// the usage schedule at this boundary — the same snapshot a plan change applied immediately
    /// takes, for the same reason: once the new schedule is installed, a carry-forward meter's
    /// allowance for the window just closed can no longer be resolved. Both optional, and a null
    /// pair simply falls back to live resolution at rating time.
    /// </summary>
    private readonly ISubscriptionUsageRepository? _usage;
    private readonly IMeterAllowanceResolver? _allowances;

    /// <inheritdoc />
    public Task<bool> RecoverAsync(SubscriptionDetail subscription, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subscription);

        if (subscription.Status != SubscriptionStatus.Unpaid)
        {
            // Called from exactly one place: a card confirmed against a subscription that is
            // already Unpaid. Anything else reaching here is a caller mistake, and this exists
            // specifically because charging a subscription through the wrong entry point is the
            // one failure mode that costs real money -- so it is refused rather than guessed at.
            _logger.LogWarning(
                "RecoverAsync called for a subscription that is not Unpaid TenantId={TenantId} " +
                "SubscriptionId={SubscriptionId} Status={Status}",
                PaymentLogValue.Id(subscription.TenantId),
                PaymentLogValue.Id(subscription.ItemId),
                PaymentLogValue.Label(subscription.Status.ToString()));

            // Refused, not busy: trying again would be refused the same way.
            return Task.FromResult(true);
        }

        // Everything after this point is the same charge, the same idempotency key derivation, and
        // the same compare-and-set transition an ordinary renewal uses -- reused rather than
        // duplicated so this money follows one set of rules, not two. What makes it safe to reuse
        // for a subscription that lost access is the pair of fixes above it: the period and price
        // are anchored on the trial's own end regardless of how long the subscription sat Unpaid,
        // and a decline here leaves Unpaid alone instead of granting access through PastDue.
        return RenewAsync(subscription, cancellationToken);
    }

    public async Task<bool> RenewAsync(
        SubscriptionDetail subscription,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subscription);

        if (_chargeLeases is null)
        {
            await RenewLeasedAsync(subscription, cancellationToken);

            return true;
        }

        var leaseId = Guid.NewGuid().ToString("N");
        var now = _time.GetUtcNow().UtcDateTime;

        if (!await _chargeLeases.TryAcquireAsync(
                subscription, leaseId, now + ChargeLeaseDuration, now, cancellationToken))
        {
            _logger.LogInformation(
                "Renewal skipped: another run holds the charge lease or changed the subscription " +
                "TenantId={TenantId} SubscriptionId={SubscriptionId}",
                PaymentLogValue.Id(subscription.TenantId),
                PaymentLogValue.Id(subscription.ItemId));

            return false;
        }

        try
        {
            await RenewLeasedAsync(subscription, cancellationToken);
        }
        finally
        {
            // Not the caller's token: a cancelled run must still hand the subscription back.
            await _chargeLeases.ReleaseAsync(
                subscription.TenantId, subscription.ItemId, leaseId, CancellationToken.None);
        }

        return true;
    }

    private async Task RenewLeasedAsync(
        SubscriptionDetail subscription,
        CancellationToken cancellationToken)
    {

        using var logScope = _logger.BeginScope(new Dictionary<string, object?>
        {
            ["TenantId"] = PaymentLogValue.Id(subscription.TenantId),
            ["SubscriptionId"] = PaymentLogValue.Id(subscription.ItemId)
        });

        var now = _time.GetUtcNow().UtcDateTime;
        await AuditAsync(subscription, "Started", "InProgress", null, null, null,
            subscription.DunningAttemptCount + 1, cancellationToken);

        // Spec 009: what is still owed for a change already applied comes first. A decline here
        // is this attempt's outcome; a success clears it and, if the period is not due yet, is
        // the whole of this renewal.
        if (subscription.OutstandingSettlement is not null)
        {
            // A paid retry that lost a race deducted what it paid (#882). This run still holds the
            // charge lease, so it reads the subscription again and carries on: no sweep looks at
            // an Unpaid one, so stopping here would leave a remainder or a due period uncharged.
            for (var round = 1; subscription.OutstandingSettlement is { } outstanding; round++)
            {
                var retry = await RetryOutstandingSettlementAsync(
                    subscription, outstanding, now, cancellationToken);

                if (retry == SettlementRetry.Stopped)
                {
                    return;
                }

                if (retry == SettlementRetry.Deducted)
                {
                    if (round == 3 ||
                        await _subscriptions.GetByIdAsync(
                                subscription.TenantId, subscription.ItemId, cancellationToken)
                            is not { Status: SubscriptionStatus.Active or SubscriptionStatus.PastDue or
                                SubscriptionStatus.Unpaid } fresh)
                    {
                        return;
                    }

                    subscription = fresh;
                }
            }

            if (subscription.CurrentPeriodEndUtc > now)
            {
                return;
            }
        }

        // An invoice-billed subscription skips the gateway. It has no card to look for, and must
        // never be moved to Unpaid for lacking one: the period simply opens, and an Unpaid invoice
        // records what it costs.
        BillingAccount? account = null;

        // Spec 008: a period inside a prepaid term charges nothing, so it needs no card either.
        var insidePrepaidTerm = SubscriptionPaidPeriod.PrepaidTermEndUtc(subscription) is { } termEndUtc &&
            now < termEndUtc;

        if (!subscription.IsOffline && !insidePrepaidTerm)
        {
            // Read here, but a missing card is only judged once the charge is priced below: a
            // period that costs nothing (a free plan) has nothing to put on a card.
            account = await _billingAccounts.GetAsync(
                subscription.TenantId,
                subscription.BillingAccountId,
                cancellationToken);
        }

        // Which instant the period being charged belongs to. Normally now — but a trial converting
        // for the first time is charged for the period its *trial ended* in, however late this
        // runs. Anchoring on the clock instead would skip the days between the trial's end and
        // today, and those are days the subscriber was entitled to and nobody billed.
        var converting = TryResolveTrialConversion(subscription, now, out var trialEndUtc, out var stub);

        // The calendar case above covers a price with a variable-length opening stub. A price
        // billed on its own anniversary has no stub — its first paid period is simply the whole
        // period the schedule's own anchor already sits at, which is the trial's end (the schedule
        // was built that way). That makes "now" a safe stand-in only while this runs promptly, and
        // it does not run promptly for a subscription that sat Unpaid until somebody came back
        // with a card: TryGetPeriod(schedule, now) would then resolve whatever period "now" falls
        // in, silently skipping the one actually owed, and price it at whatever is live today
        // rather than what was quoted when the trial ended.
        var firstConversionUtc = subscription.Trial is { EndsAtUtc: var trialEndsAtUtc } &&
            subscription.InitialChargeAmountMinor is null &&
            trialEndsAtUtc <= now
                ? trialEndsAtUtc
                : (DateTime?)null;

        // Never earlier than the end of the period already paid for. A renewal is owed the period
        // that starts there, and "now" only lands in it when this runs on schedule. Run early --
        // the simulation console's advance-renewal does exactly that -- "now" is still inside the
        // current period, so that period was resolved again, charged in full a second time, and
        // written back as the subscription's period: the period moved backwards and the stub
        // already paid at signup was billed again as a whole month.
        var periodAnchorUtc = converting
            ? trialEndUtc
            : firstConversionUtc ??
              (now < subscription.CurrentPeriodEndUtc ? subscription.CurrentPeriodEndUtc : now);

        // Selected before the period is resolved, because it decides which schedule resolves it.
        // A monthly-to-annual change resolved against the outgoing monthly schedule would charge
        // the annual price and then persist a period ending one month later — leaving the
        // subscription due again next month for a year it has just paid for.
        //
        // Both can never be pending at once — the repository refuses to hold a plan change over a
        // quantity change and vice versa — so there is no question here of which wins.
        var pendingPlan = DuePlanChange(subscription);

        // The rhythm this renewal actually opens a period on: the target's where a change is due
        // at this boundary, the subscription's own otherwise.
        var effectiveFeeSchedule = pendingPlan?.FeeSchedule ?? subscription.FeeSchedule;

        if (!BillingPeriodCalculator.TryGetPeriod(
                effectiveFeeSchedule,
                periodAnchorUtc,
                out var period))
        {
            // A schedule that resolved at creation and stopped resolving is a configuration
            // problem, not a billing outcome — leave the subscription as it is and let the next
            // sweep try again rather than guessing at a period to write.
            _logger.LogError(
                "Subscription renewal could not resolve a billing period; the schedule's time " +
                "zone may no longer be valid");
            await AuditAsync(subscription, "PeriodResolved", "Failed",
                "billing_period_unresolvable", null, null, null, cancellationToken);

            return;
        }

        var attemptNumber = subscription.DunningAttemptCount + 1;
        var orderId = SubscriptionConstants.RenewalOrderIdFor(subscription.ItemId, period.Key);
        var idempotencyKey = SubscriptionConstants.RenewalKeyFor(
            subscription.ItemId,
            period.Key,
            attemptNumber);

        // Taken before the in-memory copy below is repainted with any scheduled change, so the
        // events announcing that change can still say what it changed from.
        var previousPlan = subscription.Plan;
        var previousQuantities = subscription.QuantityItems;

        // A decrease scheduled for the end of the period now closing takes effect from here, so
        // this renewal is the first one priced at the new quantity — and the invoice it produces
        // must say the same. Applied to the in-memory subscription before pricing, and written in
        // the same transition that advances the period.
        var pendingQuantities = DueQuantityChange(subscription);

        if (pendingQuantities is not null)
        {
            subscription.QuantityItems = pendingQuantities;
        }

        // Frozen before the schedule below is swapped, and only when the swap actually re-anchors
        // metering. A carry-forward meter's carried-in allowance for the window now closing cannot
        // be resolved once UsageSchedule names a different rhythm — the same defect an immediate
        // plan change already guards against by snapshotting before it re-anchors.
        var outgoingUsagePeriod = pendingPlan is not null &&
            MovesUsageSchedule(subscription.UsageSchedule, pendingPlan.UsageSchedule)
                ? await SnapshotOutgoingUsagePeriodAsync(subscription, cancellationToken)
                : null;

        if (pendingPlan is not null)
        {
            subscription.Plan = pendingPlan.Plan;
            subscription.Price = pendingPlan.Price;
            subscription.QuantityItems = pendingPlan.QuantityItems;
            subscription.FeeSchedule = pendingPlan.FeeSchedule;
            subscription.UsageSchedule = pendingPlan.UsageSchedule;
        }

        // A discount or tax edit an operator extended to this subscriber, announced for this
        // boundary. Installed before pricing, exactly like the changes above, so the period it was
        // announced for is the first one billed on it. Not when a plan change lands here too: that
        // moves the subscriber onto terms quoted for the price they are moving to, and those win.
        var duePriceTerms = DuePriceTerms(subscription);
        var priceTermsApplied = duePriceTerms is not null &&
            pendingPlan is null &&
            duePriceTerms.PriceId == subscription.Price.PriceId;

        if (priceTermsApplied)
        {
            duePriceTerms!.Terms.ApplyTo(subscription.Price);
        }

        // A card-free trial that ends mid-month buys the rest of that month, not all of it. This
        // is the only renewal that can be charging for a partial period: every later one runs on a
        // boundary, where the period it opens is whole by construction.
        //
        // The period *key* is deliberately left as the calendar month's, which is what the order id
        // and idempotency key above were built from. A late sweep charging August must key on
        // August, so that when it then advances to 1 September the next pass raises a genuinely
        // different charge rather than colliding with this one.
        var fraction = converting ? BillingDayFraction.Of(stub) : default;

        // A trial that ends on the local first has no stub to buy: the period it converts into is a
        // whole one at the price's own cadence, which the schedule already derived. Truncating it
        // to the stub's month would charge a year's money for a month and leave a second year
        // pending behind it.
        var convertingToStub = converting && stub.IsProrated;

        if (convertingToStub)
        {
            period = period with { StartUtc = stub.StartUtc, EndUtc = stub.EndUtc };
        }

        // Priced at the instant the period being charged *began*, not the instant this sweep runs.
        // Whether a promotion is still live depends on the clock, so pricing a conversion from
        // "now" would charge a subscriber who was mid-promotion when their trial ended the
        // undiscounted amount purely because a worker was held up, or because they were Unpaid for
        // a week before adding a card — and would make the same contractual period cost two
        // different figures depending on when this happened to run. Only a first conversion moves
        // it; an ordinary renewal begins at the boundary it is running on.
        var pricingInstantUtc = converting ? trialEndUtc : firstConversionUtc ?? now;

        // The year a calendar-aligned yearly subscription bought at signup, now due to open. Its
        // amount was frozen with the quote and is not re-derived here — the boundary is a month
        // after the checkout that priced it.
        var openingAnnualPeriod = DueAnnualPeriod(subscription, period);

        // A converting trial's year, priced here for the same reason its stub is: which month the
        // trial ended in decides both, and neither was knowable at signup.
        // Only a stub is followed by a year that has to be remembered. A conversion that opened a
        // whole year is already inside it, and holding another would bill the same subscriber for
        // two.
        var convertingAnnual = convertingToStub
            ? SubscriptionCreationService.BuildPendingAnnualPeriod(
                subscription,
                period.EndUtc,
                pricingInstantUtc)
            : null;

        // Picks up a precedence (or other combination-behaviour) edit made to the catalogue entry
        // since this discount was redeemed. DiscountTerms.Campaign is otherwise frozen at
        // redemption forever -- see its own remarks -- which is right for the discount's rate and
        // eligibility, but wrong for "how it meets the price's own discount": an admin who fixes a
        // campaign's precedence after subscribers already hold it expects the next renewal to bill
        // correctly, not to keep stacking under whatever the plan's fallback policy was.
        await ResyncDiscountCampaignAsync(subscription, cancellationToken);

        var charge = openingAnnualPeriod is { } annual
            ? new PeriodCharge(
                // Settled means the money came in with the opening charge, so this boundary moves
                // the subscription into the year and takes nothing. Charging again would bill the
                // same year twice.
                //
                // Read from what the activation recorded, never from the price's configuration: a
                // year that was meant to be collected at checkout but never was is a year still
                // owed, and only the payment can say which it is.
                annual.IsPrepaid ? 0 : annual.AmountMinor,
                // A limited promotion is spent by the charge that reduced money, and a prepaid year
                // reduced it once already — at the checkout or the trial conversion that collected
                // it. Counting it again here, where nothing is taken, would expire a three-month
                // promotion after two bills.
                //
                // A year still owed is the opposite case: this boundary is the charge that spends
                // it, so it is reported as applied exactly once, here.
                DiscountApplied: !annual.IsPrepaid && annual.DiscountApplied,
                NetAmountMinor: annual.NetAmountMinor,
                TaxAmountMinor: annual.TaxAmountMinor,
                GrossAmountMinor: annual.GrossAmountMinor,
                BuiltInDiscountMinor: annual.BuiltInDiscountMinor,
                PromotionalDiscountMinor: annual.PromotionalDiscountMinor)
            : SubscriptionAmountCalculator.PeriodAmountMinor(
                subscription,
                pricingInstantUtc,
                fraction,
                // A promotional code belongs to the year, so a yearly stub is priced without one --
                // unless the code is one of the kinds that reaches back to the stub.
                includePromotionalDiscount: convertingAnnual is null ||
                    SubscriptionDiscountPeriodAccounting.StubTakesCode(subscription.Discount));

        // "Collect the year with the first payment" — and for a card-free trial this conversion is
        // the first payment there has ever been. Taken together with the stub in one charge, and
        // the year is settled from the moment it succeeds.
        if (convertingAnnual is { CollectedWithCheckout: true })
        {
            charge = charge with
            {
                AmountMinor = charge.AmountMinor + convertingAnnual.AmountMinor,
                NetAmountMinor = charge.NetAmountMinor + convertingAnnual.NetAmountMinor,
                TaxAmountMinor = charge.TaxAmountMinor + convertingAnnual.TaxAmountMinor,
                // What the pair is made of, summed with the pair. These three are what the payment
                // records for the invoice to explain itself from, and a gross that covered only the
                // stub beside a net that covered both would state a bill whose own subtotal is
                // smaller than its net of discounts.
                GrossAmountMinor = charge.GrossAmountMinor + convertingAnnual.GrossAmountMinor,
                BuiltInDiscountMinor =
                    charge.BuiltInDiscountMinor + convertingAnnual.BuiltInDiscountMinor,
                PromotionalDiscountMinor =
                    charge.PromotionalDiscountMinor + convertingAnnual.PromotionalDiscountMinor,
                DiscountApplied = charge.DiscountApplied || convertingAnnual.DiscountApplied
            };

            convertingAnnual.IsPrepaid = true;
        }

        // Spec 008: paid for by the opening charge. Nothing is taken, no invoice is owed, and the
        // promotional code is not spent again.
        if (subscription.PrepaidThroughUtc is { } prepaidThroughUtc && period.StartUtc < prepaidThroughUtc)
        {
            charge = new PeriodCharge(0, DiscountApplied: false);
        }

        // Spec 012: a CHF amount to pay lands on 0.50. Net, tax and credit stay exact, so the invoice
        // shows the difference as its own Rounding row.
        charge = charge with
        {
            AmountMinor = CurrencyRounding.Payable(charge.AmountMinor, subscription.CurrencyCode).AmountMinor
        };

        if (openingAnnualPeriod is not null)
        {
            // The period is the one that was quoted, not one derived now. They agree in the
            // ordinary case; using the stored pair means they cannot drift if anything about the
            // schedule is later corrected.
            period = period with
            {
                StartUtc = openingAnnualPeriod.StartUtc,
                EndUtc = openingAnnualPeriod.EndUtc
            };
        }

        if (!subscription.IsOffline && !insidePrepaidTerm && charge.AmountMinor > 0 &&
            string.IsNullOrWhiteSpace(account?.DefaultPaymentMethodId))
        {
            // Retrying without a card to charge is pointless — including a trial that never took
            // one, which reaches this exact path at its end. The plan and quantities go back to
            // the ones held, since a change due at this boundary was not applied and the Unpaid
            // event must not announce it.
            subscription.Plan = previousPlan;
            subscription.QuantityItems = previousQuantities;
            await MoveToUnpaidAsync(subscription, "no_payment_method", cancellationToken);
            await AuditAsync(subscription, "PaymentMethodChecked", "Failed",
                "no_payment_method", null, null, attemptNumber, cancellationToken);

            return;
        }

        // Nothing is collected for an offline subscription, whatever the amount: the gateway is
        // never called, so a card that happens to be on the billing account can never be charged.
        var outcome = subscription.IsOffline || charge.AmountMinor <= 0
            ? SubscriptionOperationResult<string>.Success(string.Empty, subscription.CorrelationId)
            : await _gateway.ChargeAsync(
                new SubscriptionChargeRequest
                {
                    TenantId = subscription.TenantId,
                    // The merchant's scope, not the subscriber's: the tenant configures one
                    // provider and every organization is charged through it. Falls back for
                    // accounts predating the field, which used the subscriber's.
                    OrganizationId =
                        account!.ProviderOrganizationId ?? subscription.OrganizationId,
                    SubscriberOrganizationId = subscription.OrganizationId,
                    ProviderName = account.ProviderName,
                    // Checked non-blank above for every subscription that reaches the gateway; the
                    // conditions around that check hide it from flow analysis.
                    StoredPaymentMethodId = account.DefaultPaymentMethodId!,
                    ProviderCustomerId = account.ProviderCustomerId,
                    AmountMinor = charge.AmountMinor,
                    // The split as it was calculated, so a renewal invoice can show a subtotal and
                    // a tax line that add up to the charge above. Credit is not part of it: it pays
                    // the bill rather than changing what the bill was for, so a credited renewal
                    // sends a net and tax that describe more than AmountMinor — the gateway falls
                    // back to a single line when they disagree.
                    NetAmountMinor = charge.NetAmountMinor,
                    TaxAmountMinor = charge.TaxAmountMinor,
                    TaxRateBasisPoints = subscription.Price.TaxRateBasisPoints,
                    TaxMode = subscription.Price.TaxMode,
                    CreditConsumedMinor = charge.CreditConsumedMinor,
                    // What came off before tax, from the same calculation the amount came from, so
                    // the payment record can explain its own total later.
                    GrossAmountMinor = charge.GrossAmountMinor,
                    BuiltInDiscountMinor = charge.BuiltInDiscountMinor,
                    PromotionalDiscountMinor = charge.PromotionalDiscountMinor,
                    AutomaticDiscountBasisPoints =
                        SubscriptionDiscountPresentation.RateOf(subscription.Price),
                    QuantityDiscountBasisPoints = QuantityDiscountCalculator.ResolveFrom(
                        subscription.Plan,
                        subscription.Price,
                        subscription.QuantityItems).Tier?.DiscountBasisPoints,
                    DiscountCombination =
                        SubscriptionDiscountPresentation.Describe(subscription.Price),
                    CurrencyCode = subscription.CurrencyCode,
                    OrderId = orderId,
                    Description = $"{subscription.Plan.DisplayName} renewal"
                },
                idempotencyKey,
                subscription.CorrelationId,
                cancellationToken);

        // An offline renewal never reached the gateway, so its trail must not read as a charge.
        await AuditAsync(subscription, subscription.IsOffline ? "RecordedOffline" : "ChargeCompleted",
            outcome.IsSuccess ? "Succeeded" : "Failed", outcome.ErrorCode,
            charge.AmountMinor, outcome.Value, attemptNumber, cancellationToken);

        if (outcome.IsSuccess)
        {
            await ApplySuccessAsync(
                subscription,
                period,
                charge,
                // Every conversion records what its first paid charge was, stub or whole year — a
                // card-free trial leaves these unset at signup, so this is the only place they can
                // be filled in. A whole period simply records a fraction that is not partial.
                converting ? fraction : null,
                outcome.Value,
                attemptNumber,
                pendingQuantities,
                openingAnnualPeriod is not null,
                convertingAnnual,
                cancellationToken,
                new AppliedChangeOrigin(previousPlan, previousQuantities),
                pendingPlan,
                outgoingUsagePeriod,
                duePriceTerms,
                priceTermsApplied);

            return;
        }

        _logger.LogWarning(
            "Subscription renewal declined AttemptNumber={AttemptNumber} Reason={Reason}",
            attemptNumber,
            PaymentLogValue.Label(outcome.ErrorCode ?? "unknown"));

        await ApplyFailureAsync(subscription, period.Key, attemptNumber, now, cancellationToken);
    }

    /// <summary>
    /// Refreshes this subscription's held <see cref="CampaignTerms"/> from the catalogue entry it
    /// was redeemed from, in memory, just before this renewal prices it.
    /// </summary>
    /// <remarks>
    /// Best-effort and read-only: a missing repository, a discount that has since been archived, or
    /// a lookup failure all leave the frozen terms exactly as they were, so a resync that cannot
    /// complete degrades to today's behaviour rather than blocking a renewal over it. Nothing here
    /// is persisted back onto the stored subscription -- the next renewal resyncs again the same
    /// way, which costs one extra lookup a period and keeps this from needing its own write path or
    /// migration.
    /// </remarks>
    private async Task ResyncDiscountCampaignAsync(
        SubscriptionDetail subscription,
        CancellationToken cancellationToken)
    {
        if (_discounts is null ||
            subscription.Discount is not { DiscountId: { Length: > 0 } discountId } terms)
        {
            return;
        }

        try
        {
            var current = await _discounts.FindByIdAsync(
                subscription.TenantId, discountId, cancellationToken);

            if (current is not null && current.Status == CatalogueStatus.Active)
            {
                terms.Campaign = current.Campaign;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(
                exception,
                "Could not resync a held discount's campaign terms before renewal; pricing with " +
                "the terms redeemed at signup TenantId={TenantId} SubscriptionId={SubscriptionId}",
                PaymentLogValue.Id(subscription.TenantId),
                PaymentLogValue.Id(subscription.ItemId));
        }
    }

    private Task AuditAsync(
        SubscriptionDetail subscription,
        string stage,
        string outcome,
        string? errorCode,
        long? amountMinor,
        string? paymentDetailId,
        int? attempt,
        CancellationToken cancellationToken) =>
        _audit is null
            ? Task.CompletedTask
            : _audit.RecordAsync(new SubscriptionAuditEvent
            {
                TenantId = subscription.TenantId,
                OrganizationId = subscription.OrganizationId,
                SubscriptionId = subscription.ItemId,
                OperationId = $"renewal:{subscription.ItemId}:{subscription.CurrentPeriodEndUtc:O}",
                CorrelationId = subscription.CorrelationId,
                Operation = "Renewal",
                Stage = stage,
                Outcome = outcome,
                Source = "Worker",
                PaymentDetailId = paymentDetailId,
                AmountMinor = amountMinor,
                CurrencyCode = subscription.CurrencyCode,
                FromStatus = subscription.Status.ToString(),
                ErrorCode = errorCode,
                Attempt = attempt
            }, cancellationToken);

    /// <summary>
    /// The quantities a scheduled decrease puts in force, or null when nothing is due.
    /// </summary>
    /// <remarks>
    /// Due once its effective instant has passed. Read here rather than on a timer because the
    /// renewal is already the thing that runs at a period boundary, and giving a decrease its own
    /// sweep would mean two clocks that could disagree about which period a quantity belonged to.
    /// </remarks>
    private static List<SubscriptionQuantityItem>? DueQuantityChange(SubscriptionDetail subscription) =>
        subscription.PendingQuantityChange is { } pending &&
        pending.EffectiveAtUtc <= subscription.CurrentPeriodEndUtc
            ? pending.RequestedQuantities
            : null;

    /// <summary>
    /// The plan change a schedule puts in force at this boundary, or null when nothing is due.
    /// </summary>
    /// <remarks>
    /// The same "has its instant passed" test <see cref="DueQuantityChange"/> makes, for the same
    /// reason — and it is applied only where that one is: on the success path. A renewal whose
    /// card declines leaves the change pending and the subscriber on the plan they are already
    /// paying for, so dunning retries against the plan that was quoted rather than one nobody has
    /// paid for yet. The first renewal that actually settles is the one that moves them.
    /// </remarks>
    /// <summary>
    /// Whether installing this schedule actually re-anchors metering, rather than replacing it
    /// with an equivalent one.
    /// </summary>
    /// <remarks>
    /// A plan change that keeps the same usage rhythm leaves the open window exactly where it was,
    /// and closing it early would cut a metering period short for no reason — the subscriber's
    /// usage would be rated in two pieces because their <em>fee</em> plan changed.
    /// </remarks>
    private static bool MovesUsageSchedule(BillingSchedule current, BillingSchedule target) =>
        current.Interval != target.Interval ||
        current.IntervalCount != target.IntervalCount ||
        current.AnchorInstantUtc != target.AnchorInstantUtc ||
        !string.Equals(current.TimeZoneId, target.TimeZoneId, StringComparison.Ordinal);

    /// <summary>
    /// The usage window a scheduled plan change is cutting short, queued for rating exactly as an
    /// immediate plan change queues its own.
    /// </summary>
    private async Task<PendingUsagePeriod> SnapshotOutgoingUsagePeriodAsync(
        SubscriptionDetail subscription,
        CancellationToken cancellationToken)
    {
        var periodKey = PeriodKey.Create(
            subscription.UsageSchedule.Interval,
            subscription.CurrentUsagePeriodStartUtc);

        return new PendingUsagePeriod
        {
            PeriodKey = periodKey,
            PeriodStartUtc = subscription.CurrentUsagePeriodStartUtc,
            PeriodEndUtc = subscription.CurrentUsagePeriodEndUtc,
            Plan = subscription.Plan,
            Price = subscription.Price,
            CurrencyCode = subscription.CurrencyCode,
            CorrelationId = subscription.CorrelationId,
            MeterAllowances = await MeterAllowanceSnapshot.CaptureAsync(
                subscription,
                new BillingPeriod(
                    0,
                    subscription.CurrentUsagePeriodStartUtc,
                    subscription.CurrentUsagePeriodEndUtc,
                    periodKey),
                _usage,
                _allowances,
                cancellationToken)
        };
    }

    private static PendingPlanChange? DuePlanChange(SubscriptionDetail subscription) =>
        subscription.PendingPlanChange is { } pending &&
        pending.EffectiveAtUtc <= subscription.CurrentPeriodEndUtc
            ? pending
            : null;

    /// <summary>
    /// The extended discount or tax edit this boundary is the one announced for, or null.
    /// </summary>
    /// <remarks>
    /// The same "has its instant passed" test as the two above, and like them applied only on the
    /// success path: a declined renewal leaves the terms pending, and each dunning retry prices the
    /// period on them again until one settles.
    /// </remarks>
    private static PendingPriceTerms? DuePriceTerms(SubscriptionDetail subscription) =>
        subscription.PendingPriceTerms is { } pending &&
        pending.EffectiveAtUtc <= subscription.CurrentPeriodEndUtc
            ? pending
            : null;

    /// <summary>
    /// Whether this renewal is a calendar-aligned card-free trial converting to paid, and if so
    /// which period it should charge for.
    /// </summary>
    /// <remarks>
    /// Anchored on the trial's own end date and nothing else. A sweep that runs the next morning,
    /// or a fortnight later after an outage, must still charge for the period the subscriber was
    /// entitled to from — pricing from "now" would shorten it by however late the sweep ran, and
    /// once the clock has crossed a month boundary it would skip those days entirely.
    /// <para>
    /// The caller charges that period, advances to its end, and leaves the subscription due again
    /// immediately. A conversion discovered a fortnight late therefore bills the stub it owes and
    /// then the whole months since, one boundary at a time, each under its own period key.
    /// </para>
    /// <para>
    /// Deliberately <em>not</em> keyed on <see cref="SubscriptionStatus.Trialing"/>. The first
    /// attempt at a conversion can decline, which moves the subscription to
    /// <see cref="SubscriptionStatus.PastDue"/> — and a dunning retry that no longer recognised
    /// the conversion would abandon the unpaid stub and bill whatever month the clock had reached
    /// by then. What actually ends a conversion is its first paid period being recorded, so that
    /// is what this asks about.
    /// </para>
    /// <para>
    /// Internal rather than private so <c>SubscriptionCreationService</c>'s purchase preview can
    /// call the exact same resolution to project what a trial's own conversion will actually
    /// charge — passing the trial's own end as <paramref name="nowUtc"/> asks "as of the instant
    /// this trial ends, what would convert." Sharing this one method is what keeps a quote and the
    /// real conversion it previews from ever pricing the same trial two different ways.
    /// </para>
    /// </remarks>
    internal static bool TryResolveTrialConversion(
        SubscriptionDetail subscription,
        DateTime nowUtc,
        out DateTime trialEndUtc,
        out CalendarFirstPeriod stub)
    {
        trialEndUtc = default;
        stub = default;

        if (subscription.InitialChargeAmountMinor is not null ||
            !CalendarBillingAlignment.IsCalendarAligned(subscription.Price) ||
            subscription.Trial is not { EndsAtUtc: var endsAtUtc } ||
            endsAtUtc > nowUtc)
        {
            return false;
        }

        trialEndUtc = endsAtUtc;

        return CalendarBillingAlignment.TryResolveFirstPeriod(
            endsAtUtc,
            subscription.FeeSchedule.TimeZoneId,
            out stub);
    }

    /// <param name="firstPaidFraction">
    /// The day fraction this charge covered, when it was a card-free trial's first paid period and
    /// therefore the moment those tracing fields become knowable. Null on every ordinary renewal,
    /// which must never overwrite what the original checkout froze.
    /// </param>
    /// <param name="openedAnnualPeriod">
    /// Whether this transition is the one moving a calendar-aligned yearly subscription out of its
    /// opening stub and into the year it bought, so the pending record is discarded with it.
    /// </param>
    private async Task ApplySuccessAsync(
        SubscriptionDetail subscription,
        BillingPeriod period,
        PeriodCharge charge,
        BillingDayFraction? firstPaidFraction,
        string? paymentDetailId,
        int attemptNumber,
        List<SubscriptionQuantityItem>? appliedQuantities,
        bool openedAnnualPeriod,
        PendingAnnualPeriod? annualPeriodToHold,
        CancellationToken cancellationToken,
        AppliedChangeOrigin origin,
        PendingPlanChange? appliedPlanChange = null,
        PendingUsagePeriod? outgoingUsagePeriod = null,
        PendingPriceTerms? duePriceTerms = null,
        bool priceTermsApplied = false)
    {
        var offlineInvoice = OfflineRenewalInvoice(subscription, period, charge);

        var applied = await _subscriptions.TryTransitionAsync(
            subscription.TenantId,
            subscription.ItemId,
            new SubscriptionTransition(subscription.Status, SubscriptionStatus.Active)
            {
                ActivatedAtUtc = subscription.ActivatedAtUtc ?? _time.GetUtcNow().UtcDateTime,
                // A quantity increase taken between reading this subscription and writing here
                // would be granted after the period it was prorated against had closed, on top of a
                // period billed at the smaller quantity. Refused rather than reconciled: the next
                // pass renews once the reservation is resolved.
                RequireNoSettlementReservation = true,
                CurrentPeriodStartUtc = period.StartUtc,
                CurrentPeriodEndUtc = period.EndUtc,
                NextFeeBillingAtUtc = period.EndUtc,
                ClearPastDueSinceAt = true,
                DunningAttemptCount = 0,
                // Both in the one transition: applying the quantity and forgetting the schedule
                // must not come apart, or the next renewal applies it again.
                QuantityItems = appliedPlanChange?.QuantityItems ?? appliedQuantities,
                ClearPendingQuantityChange = appliedQuantities is not null,
                // The same discipline for a scheduled plan change, and every part of it in this one
                // write: a renewal that installed the plan without its price would bill the new
                // plan at the old rate, and one that installed both without clearing the schedule
                // would install them again next period.
                Plan = appliedPlanChange?.Plan,
                // Or the same price on the extended terms it was just billed on — installed and
                // forgotten in this one write for the same reason, or the next renewal would apply
                // them again and announce nothing.
                Price = appliedPlanChange?.Price ?? (priceTermsApplied ? subscription.Price : null),
                // Due means spent, applied or not: a subscriber a plan change moved off the price
                // has nothing left for these terms to apply to.
                ClearPendingPriceTerms = duePriceTerms is not null,
                FeeSchedule = appliedPlanChange?.FeeSchedule,
                UsageSchedule = appliedPlanChange?.UsageSchedule,
                ClearPendingPlanChange = appliedPlanChange is not null,
                // Queued in the same write that re-anchors metering, so there is no window in
                // which the schedule has moved and the period it replaced was never captured.
                OutgoingUsagePeriod = outgoingUsagePeriod,
                // Opening the year and forgetting that it was pending must be one write, or the
                // next sweep finds it again and charges for the same year twice.
                ClearPendingAnnualPeriod = openedAnnualPeriod,
                PendingAnnualPeriod = annualPeriodToHold,
                DiscountPeriodsApplied = subscription.DiscountPeriodsApplied +
                    (charge.DiscountApplied ? 1 : 0),
                // Written in the same transition that opens the period they describe, so a trial
                // that converted can always account for what its first paid charge was.
                InitialChargeAmountMinor = firstPaidFraction is null ? null : charge.AmountMinor,
                InitialChargeProrated = firstPaidFraction?.IsPartial,
                InitialChargeDiscountApplied =
                    firstPaidFraction is null ? null : charge.DiscountApplied,
                ProrationDays = firstPaidFraction is { IsPartial: true } paid
                    ? paid.CoveredDays
                    : null,
                ProrationTotalDays = firstPaidFraction is { IsPartial: true } paidTotal
                    ? paidTotal.TotalDays
                    : null,
                CreditBalanceMinor = subscription.CreditBalanceMinor - charge.CreditConsumedMinor,
                LastRenewalPaymentDetailId = string.IsNullOrEmpty(paymentDetailId)
                    ? null
                    : paymentDetailId,
                Event = _events.CreateRenewalOutcome(
                    subscription,
                    SubscriptionConstants.SubscriptionRenewed,
                    period.Key,
                    attemptNumber,
                    subscription.CorrelationId),
                // A scheduled change carried out here is news of its own, not a detail of the
                // renewal: a consumer listening for plan or quantity changes would otherwise never
                // hear of one that waited for the period end. In this same write, so the change and
                // its announcement cannot come apart.
                AdditionalEvents = AppliedChangeEvents(
                    subscription, origin, appliedQuantities, appliedPlanChange),
                // Spec 006: the record of what this offline period would have cost, in the write
                // that opens the period — there is no payment for any sweep to find it from later.
                DocumentSource = offlineInvoice
            },
            cancellationToken);

        if (!applied)
        {
            // Either another worker already settled this renewal — its outcome stands — or a
            // settlement reservation was taken between reading this subscription and writing here.
            // Both are safe to walk away from: the charge is keyed on the period and the attempt
            // number, neither of which this failure moves, so the next pass raises no second charge
            // and finds the one already made.
            _logger.LogInformation(
                "A renewal was charged but not applied and will be retried " +
                "AttemptNumber={AttemptNumber} PeriodKey={PeriodKey} " +
                "ReservationHeld={ReservationHeld}",
                attemptNumber,
                PaymentLogValue.Label(period.Key),
                subscription.SettlementReservation is not null);
            await AuditAsync(subscription, "StateApplied", "Deferred",
                "renewal_state_conflict", null, paymentDetailId, attemptNumber,
                cancellationToken);

            return;
        }

        _cache.Invalidate(subscription.TenantId, subscription.OrganizationId);

        // A converted trial is the one event that must move an already-open window's frozen
        // allowance: MeterAllowance.Base now resolves the plan's quantity instead of the trial's
        // grant. A plan change riding along on the same renewal needs nothing here — it already
        // re-anchored the usage schedule and opened a correct window of its own.
        //
        // Gated on the subscription having a trial at all, not on the transition's own from-status.
        // A card-free trial converts Trialing -> Unpaid, not Trialing -> Active; the renewal that
        // actually moves it to Active runs later, from Unpaid, through this same method — and by
        // then subscription.Status is already Unpaid, not Trialing. The per-meter check inside
        // ResnapshotTrialConversionAsync is what keeps this from re-snapshotting every ordinary
        // renewal: only a window that opened before the trial ended could still be holding its
        // grant.
        if (subscription.Trial is not null && appliedPlanChange is null)
        {
            await ResnapshotTrialConversionAsync(subscription, cancellationToken);
        }

        if (_documents is not null && paymentDetailId is { Length: > 0 } invoiced)
        {
            // After the period is opened and the charge recorded, so the invoice can only describe a
            // renewal that actually happened. A renewal that charged nothing — fully credited, fully
            // discounted — has no payment and therefore nothing to invoice.
            await _documents.AnnounceChargeAsync(
                subscription,
                invoiced,
                SubscriptionChargeKind.Renewal,
                period.Key,
                subscription.CorrelationId,
                cancellationToken);
        }

        if (_documents is not null && offlineInvoice is not null)
        {
            // Only makes the recorded obligation prompt; the repair sweep issues it regardless.
            await _documents.RequestPendingAsync(
                subscription,
                subscription.CorrelationId,
                cancellationToken);
        }

        _logger.LogInformation(
            "Subscription renewed AttemptNumber={AttemptNumber} PeriodKey={PeriodKey}",
            attemptNumber,
            PaymentLogValue.Label(period.Key));

        await ScheduleNextRenewalAsync(subscription, period, cancellationToken);

        if (_scheduler is not null && paymentDetailId is { Length: > 0 })
        {
            await _scheduler.ScheduleChargeSettlementWatchAsync(
                subscription, paymentDetailId, 1, subscription.CorrelationId, cancellationToken);
        }
        await AuditAsync(subscription, "StateApplied", "Succeeded", null, null,
            paymentDetailId, attemptNumber, cancellationToken);
    }

    /// <summary>
    /// The Unpaid invoice an invoice-billed renewal owes, or null when it owes none.
    /// </summary>
    /// <remarks>
    /// Owed exactly when a card renewal would have raised a charge — a positive amount. A period
    /// discounted to nothing, or a year already invoiced with the opening charge, is invoiced by a
    /// card subscription never, and by an offline one the same, so the customer is never handed a
    /// second invoice for money the first one already asked for.
    /// <para>
    /// <paramref name="subscription"/> already carries any plan or quantity change this boundary
    /// applies, so the invoice describes the terms the period was priced on. The period itself is
    /// the one actually opened rather than one re-derived from its key, so a converting trial's
    /// stub is stated as the stub it was.
    /// </para>
    /// </remarks>
    private SubscriptionDocumentSource? OfflineRenewalInvoice(
        SubscriptionDetail subscription,
        BillingPeriod period,
        PeriodCharge charge)
    {
        if (!subscription.IsOffline || charge.AmountMinor <= 0)
        {
            return null;
        }

        var source = SubscriptionDocumentSourceFactory.ForOfflineCharge(
            subscription,
            SubscriptionChargeKind.Renewal,
            period.Key,
            SubscriptionFinancialDocumentIssuer.AmountsOfUncollectedCharge(subscription, charge),
            initiatedBy: null,
            _time.GetUtcNow().UtcDateTime,
            subscription.CorrelationId);

        source.Period = new FinancialDocumentPeriod
        {
            StartUtc = period.StartUtc,
            EndUtc = period.EndUtc,
            TimeZoneId = subscription.FeeSchedule.TimeZoneId,
            PeriodKey = period.Key
        };

        return source;
    }

    /// <summary>The change events a renewal owes for whatever scheduled change it carries out.</summary>
    /// <remarks>
    /// <paramref name="subscription"/> has already been repainted with the change for pricing, so it
    /// carries the new plan the way <c>CreatePlanChanged</c> requires; <paramref name="origin"/> is
    /// what it held before. The pending change itself — still on the copy, since the write that
    /// clears it has not happened — names who asked for it.
    /// </remarks>
    private List<SubscriptionOutboxEvent> AppliedChangeEvents(
        SubscriptionDetail subscription,
        AppliedChangeOrigin origin,
        List<SubscriptionQuantityItem>? appliedQuantities,
        PendingPlanChange? appliedPlanChange)
    {
        var events = new List<SubscriptionOutboxEvent>();

        if (appliedQuantities is not null)
        {
            events.Add(_events.CreateQuantityChanged(
                subscription,
                origin.Quantities,
                appliedQuantities,
                subscription.PendingQuantityChange?.RequestedByName,
                subscription.CorrelationId));
        }

        if (appliedPlanChange is not null)
        {
            events.Add(_events.CreatePlanChanged(
                subscription,
                origin.Plan.Code,
                origin.Plan.DisplayName,
                appliedPlanChange.RequestedByName,
                subscription.CorrelationId));
        }

        return events;
    }

    /// <summary>What a renewal found before applying any scheduled change to its in-memory copy.</summary>
    private readonly record struct AppliedChangeOrigin(
        PlanSnapshot Plan,
        List<SubscriptionQuantityItem> Quantities);

    /// <summary>
    /// Re-freezes each open counter's allowance now that this subscription has converted out of its
    /// trial, and asks the projection to re-read it.
    /// </summary>
    /// <remarks>
    /// Best-effort and logged only, like every other post-transition follow-up here: the counter
    /// lives in a different collection from the subscription, so it cannot join the transition's own
    /// write regardless of how this is called.
    /// <para>
    /// ponytail: a lost write here is not a dead end — every later renewal or recovery while the
    /// window still overlaps the trial calls this again, and the repository's
    /// <c>LimitSnapshot != allowance</c> filter makes an already-correct snapshot a cheap no-op. So
    /// the ceiling is only "stale until the next renewal," never "stale forever." If even that
    /// window is unacceptable, move this onto the outbox instead of calling it inline here.
    /// </para>
    /// </remarks>
    private async Task ResnapshotTrialConversionAsync(
        SubscriptionDetail subscription,
        CancellationToken cancellationToken)
    {
        if (_usage is null || _allowances is null)
        {
            return;
        }

        try
        {
            // The subscription just transitioned in the store — to Active on an ordinary or
            // converting renewal, possibly still Unpaid mid-recovery elsewhere in this method — but
            // this in-memory copy is not guaranteed to reflect that, and the opening-allowance
            // resolution below must see a non-Trialing status or it recomputes the trial's grant
            // instead of the plan's quantity. Restored after, since this same object still names the
            // transition's own "from" status in the log lines below it.
            var previousStatus = subscription.Status;
            subscription.Status = SubscriptionStatus.Active;

            // Whether any counter actually moved, so a subscription whose trial ended long ago does
            // not enqueue a projection refresh on every renewal from here to the end of its life —
            // the per-window check below already skips every meter, so this stays false and nothing
            // downstream is asked to re-read what did not change.
            var resnapshotted = false;

            try
            {
                foreach (var meter in subscription.Plan.Meters)
                {
                    if (!MeterPeriodResolver.TryGetPeriod(
                            subscription, meter, _time.GetUtcNow().UtcDateTime, out var period))
                    {
                        continue;
                    }

                    // Only a window whose snapshot could have been the trial's grant. A window that
                    // opened after the trial ended already froze the plan's own quantity, and
                    // re-freezing it here would move an allowance the customer is already spending
                    // against — the invariant
                    // An_opened_window_is_still_held_to_the_allowance_it_opened_with protects.
                    if (subscription.Trial is not { } trial || period.StartUtc >= trial.EndsAtUtc)
                    {
                        continue;
                    }

                    var counterId = SubscriptionUsageCounter.CreateId(
                        subscription.ItemId, meter.MeterKey, period.Key);

                    var counter = await _usage.GetCounterAsync(
                        subscription.TenantId, counterId, cancellationToken);

                    // No counter means nothing was recorded during the trial; the window will open
                    // at the correct plan allowance on its own and there is nothing to correct.
                    if (counter is null)
                    {
                        continue;
                    }

                    var allowance = await _allowances.OpeningAllowanceAsync(
                        subscription, meter, period, cancellationToken);

                    // A Never meter's one lifetime window never closes, so the guard above — a
                    // window that opened before the trial ended — can never turn false the way a
                    // periodic meter's does once its next window opens after conversion. Checked
                    // here instead: once the counter already reads what a converted subscription's
                    // allowance actually is, every later renewal would otherwise attempt the exact
                    // same write, forever, for as long as the subscription keeps renewing.
                    if (counter.LimitSnapshot == allowance)
                    {
                        continue;
                    }

                    var retainedThresholds = counter.NotifiedThresholds
                        .Where(threshold => counter.Balance * 100 >= allowance * threshold)
                        .ToList();

                    resnapshotted |= await _usage.TryResnapshotAllowanceAsync(
                        subscription.TenantId, counterId, allowance, retainedThresholds,
                        MeterAllowance.SeatsBehind(subscription, meter),
                        cancellationToken);
                }
            }
            finally
            {
                subscription.Status = previousStatus;
            }

            if (resnapshotted && _scheduler is not null)
            {
                await _scheduler.ScheduleUsageProjectionRefreshAsync(
                    subscription.TenantId,
                    subscription.OrganizationId,
                    subscription.ItemId,
                    subscription.CorrelationId,
                    cancellationToken);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogError(
                exception,
                "Could not re-snapshot usage allowances after a trial conversion; the window stays " +
                "at the trial grant until it next rolls over TenantId={TenantId} " +
                "SubscriptionId={SubscriptionId}",
                PaymentLogValue.Id(subscription.TenantId),
                PaymentLogValue.Id(subscription.ItemId));
        }
    }

    /// <summary>
    /// Announces the period that has just become due, so nothing has to go looking for it.
    /// </summary>
    /// <remarks>
    /// Keyed on the new period, which makes it idempotent for free: the sweep scheduling the same
    /// period, or a second worker renewing concurrently, lands on the one occurrence.
    /// <para>
    /// Failures are swallowed deliberately. The money has moved and the renewal is recorded; a
    /// scheduling write that fails costs a later start, not a lost renewal, and the sweep finds it.
    /// Throwing here would turn a bookkeeping problem into a renewal that looks unfinished.
    /// </para>
    /// </remarks>
    private async Task ScheduleNextRenewalAsync(
        SubscriptionDetail subscription,
        BillingPeriod period,
        CancellationToken cancellationToken)
    {
        if (_scheduler is null)
        {
            return;
        }

        try
        {
            await _scheduler.ScheduleAsync(
                SubscriptionWorkType.Renewal,
                subscription.TenantId,
                $"renewal:{period.Key}",
                period.EndUtc,
                subscription.CorrelationId,
                subscription.ItemId,
                subscription.OrganizationId,
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogError(
                exception,
                "A renewal succeeded but its next occurrence could not be scheduled; the repair " +
                "sweep will find it PeriodKey={PeriodKey}",
                PaymentLogValue.Label(period.Key));
        }
    }

    /// <summary>
    /// The pending year this renewal is opening, or null when it is an ordinary renewal.
    /// </summary>
    /// <remarks>
    /// Due once the boundary it was quoted for has arrived. A subscription still inside its stub
    /// has nothing to open — its stub is the period it is being renewed out of, and that renewal
    /// is this one.
    /// </remarks>
    private static PendingAnnualPeriod? DueAnnualPeriod(
        SubscriptionDetail subscription,
        BillingPeriod period) =>
        subscription.PendingAnnualPeriod is { } pending &&
        pending.StartUtc <= period.StartUtc
            ? pending
            : null;

    /// <inheritdoc />
    public async Task RecordLateChargeFailureAsync(
        SubscriptionDetail subscription,
        PaymentDetail payment,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        ArgumentNullException.ThrowIfNull(payment);

        // A lost race means another writer changed the settlement first (#882): read it again and add
        // to what is stored now. Three rounds is far more than two writers on one subscription need.
        for (var round = 1; round <= 3; round++)
        {
            if (round > 1)
            {
                subscription = await _subscriptions.GetByIdAsync(
                    subscription.TenantId, subscription.ItemId, cancellationToken) ?? subscription;
            }

            if (await TryRecordLateChargeFailureAsync(subscription, payment, cancellationToken) != false)
            {
                return;
            }
        }

        _logger.LogError(
            "A late charge failure could not be recorded after repeated write conflicts " +
            "SubscriptionId={SubscriptionId} PaymentId={PaymentId}",
            PaymentLogValue.Id(subscription.ItemId),
            PaymentLogValue.Id(payment.ItemId));
    }

    /// <returns>True when written, false when the write lost a race, null when there was nothing to write.</returns>
    private async Task<bool?> TryRecordLateChargeFailureAsync(
        SubscriptionDetail subscription,
        PaymentDetail payment,
        CancellationToken cancellationToken)
    {
        // Unpaid too: it can still recover, and RecoverAsync collects the settlement first. It stays
        // Unpaid (ApplyFailureAsync's Unpaid branch), so this restores no access.
        if (subscription.Status is not (SubscriptionStatus.Active or SubscriptionStatus.PastDue or
            SubscriptionStatus.Unpaid))
        {
            // Cancelled or never live: nothing to collect against, so only the log says so.
            _logger.LogWarning(
                "A late charge failure was ignored because the subscription is not live " +
                "SubscriptionId={SubscriptionId} Status={Status} PaymentId={PaymentId}",
                PaymentLogValue.Id(subscription.ItemId),
                PaymentLogValue.Label(subscription.Status.ToString()),
                PaymentLogValue.Id(payment.ItemId));

            return null;
        }

        if (subscription.OutstandingSettlement is { } already &&
            string.Equals(already.FailedPaymentDetailId, payment.ItemId, StringComparison.Ordinal))
        {
            return null;
        }

        if (_minorUnits is null ||
            !_minorUnits.TryConvert(payment.PreciseAmount, payment.CurrencyCode, out var amountMinor))
        {
            _logger.LogError(
                "A late charge failure could not be recorded because its amount could not be " +
                "read back SubscriptionId={SubscriptionId} PaymentId={PaymentId} Currency={Currency}",
                PaymentLogValue.Id(subscription.ItemId),
                PaymentLogValue.Id(payment.ItemId),
                PaymentLogValue.Label(payment.CurrencyCode));

            return null;
        }

        var now = _time.GetUtcNow().UtcDateTime;
        var basis = SettlementBasis.Of(subscription.OutstandingSettlement);
        var outstanding = subscription.OutstandingSettlement ?? new OutstandingSettlement
        {
            CurrencyCode = payment.CurrencyCode,
            OrderId = payment.OrderId ?? SubscriptionConstants.OrderIdFor(subscription.ItemId),
            Description = payment.Description,
            TaxRateBasisPoints = payment.SubscriptionTaxRateBasisPoints,
            TaxMode = payment.SubscriptionTaxMode,
            AutomaticDiscountBasisPoints = payment.SubscriptionAutomaticDiscountBasisPoints,
            QuantityDiscountBasisPoints = payment.SubscriptionQuantityDiscountBasisPoints,
            DiscountCombination = payment.SubscriptionDiscountCombination,
            Settlement = payment.SubscriptionSettlement
        };

        // A second failure while one is open adds to it: one amount, one dunning cycle.
        outstanding.AmountMinor += amountMinor;
        outstanding.NetAmountMinor += payment.SubscriptionNetAmountMinor ?? 0;
        outstanding.TaxAmountMinor += payment.SubscriptionTaxAmountMinor ?? 0;
        outstanding.GrossAmountMinor += payment.SubscriptionGrossAmountMinor ?? 0;
        outstanding.BuiltInDiscountMinor += payment.SubscriptionBuiltInDiscountMinor ?? 0;
        outstanding.PromotionalDiscountMinor += payment.SubscriptionPromotionalDiscountMinor ?? 0;
        outstanding.FailedPaymentDetailId = payment.ItemId;
        outstanding.FailedAtUtc = now;

        _logger.LogWarning(
            "An applied subscription charge failed after acceptance and is now outstanding " +
            "SubscriptionId={SubscriptionId} PaymentId={PaymentId} PaymentStatus={PaymentStatus} " +
            "OutstandingMinor={OutstandingMinor}",
            PaymentLogValue.Id(subscription.ItemId),
            PaymentLogValue.Id(payment.ItemId),
            PaymentLogValue.Label(payment.PaymentStatus),
            outstanding.AmountMinor);

        return await ApplyFailureAsync(
            subscription,
            outstanding.SettlementId,
            subscription.DunningAttemptCount + 1,
            now,
            cancellationToken,
            outstanding,
            basis);
    }

    /// <inheritdoc />
    public async Task<UsageChargeFailureOutcome> RecordUsageChargeFailureAsync(
        SubscriptionDetail subscription,
        SubscriptionUsageInvoice invoice,
        bool hasPaymentMethod,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        ArgumentNullException.ThrowIfNull(invoice);

        if (CarriesUsageInvoice(subscription, invoice))
        {
            return UsageChargeFailureOutcome.HandedOver;
        }

        if (subscription.Status == SubscriptionStatus.Trialing)
        {
            // A paid settlement moves the subscription to Active, which would end the trial early, so
            // the invoice waits and is charged again until the trial has converted.
            return UsageChargeFailureOutcome.Retry;
        }

        if (subscription.Status is not (SubscriptionStatus.Active or SubscriptionStatus.PastDue or
            SubscriptionStatus.Unpaid))
        {
            return UsageChargeFailureOutcome.NotCollectable;
        }

        var now = _time.GetUtcNow().UtcDateTime;
        var basis = SettlementBasis.Of(subscription.OutstandingSettlement);
        var outstanding = subscription.OutstandingSettlement ?? new OutstandingSettlement
        {
            CurrencyCode = invoice.CurrencyCode,
            // The overage's own order id, so the retry is the same order at the provider.
            OrderId = SubscriptionConstants.UsageInvoiceOrderIdFor(invoice.SubscriptionId, invoice.PeriodKey),
            Description = "Metered usage overage",
            TaxRateBasisPoints = invoice.TaxRateBasisPoints,
            TaxMode = invoice.TaxMode?.ToString(),
            AutomaticDiscountBasisPoints = invoice.AutomaticDiscountBasisPoints
        };

        // A failure while one is open adds to it: one amount, one dunning cycle.
        outstanding.AmountMinor += invoice.TotalAmountMinor;
        outstanding.NetAmountMinor += invoice.NetAmountMinor;
        outstanding.TaxAmountMinor += invoice.TaxAmountMinor;
        outstanding.GrossAmountMinor += invoice.Lines.Sum(line => line.AmountMinor);
        outstanding.BuiltInDiscountMinor += invoice.DiscountAmountMinor;
        outstanding.UsageInvoiceIds.Add(invoice.ItemId);
        outstanding.FailedAtUtc = now;

        _logger.LogWarning(
            "A usage overage charge failed and is now outstanding on the subscription " +
            "SubscriptionId={SubscriptionId} PeriodKey={PeriodKey} HasPaymentMethod={HasPaymentMethod} " +
            "OutstandingMinor={OutstandingMinor}",
            PaymentLogValue.Id(subscription.ItemId),
            PaymentLogValue.Label(invoice.PeriodKey),
            hasPaymentMethod,
            outstanding.AmountMinor);

        var written = !hasPaymentMethod && subscription.Status != SubscriptionStatus.Unpaid
            // No card: Unpaid straight away, exactly as a renewal with no card.
            ? await MoveToUnpaidAsync(subscription, "no_payment_method", cancellationToken, outstanding, basis)
            : await ApplyFailureAsync(
                subscription,
                outstanding.SettlementId,
                subscription.DunningAttemptCount + 1,
                now,
                cancellationToken,
                outstanding,
                basis);

        // Lost a race on status or on the settlement itself (#882): charge the invoice again later.
        return written ? UsageChargeFailureOutcome.HandedOver : UsageChargeFailureOutcome.Retry;
    }

    private static bool CarriesUsageInvoice(SubscriptionDetail subscription, SubscriptionUsageInvoice invoice) =>
        subscription.OutstandingSettlement?.UsageInvoiceIds.Contains(invoice.ItemId) == true;

    /// <summary>
    /// Marks each usage invoice a paid settlement carried as charged, and records its document from the
    /// invoice's own figures (spec 009 Amendment 1).
    /// </summary>
    /// <remarks>
    /// The document source first, then the invoice, as the offline path does: the source is idempotent
    /// on its key, so a worker that dies between the two leaves only an invoice still marked
    /// outstanding. shortcut: nothing sweeps such an invoice back to charged; the money and the
    /// document are right, only the invoice's state lags. Add a repair pass if it ever shows up.
    /// </remarks>
    private async Task SettleUsageInvoicesAsync(
        SubscriptionDetail subscription,
        IReadOnlyList<string> usageInvoiceIds,
        string paymentDetailId,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (_usageInvoices is null || usageInvoiceIds.Count == 0)
        {
            return;
        }

        foreach (var invoiceId in usageInvoiceIds)
        {
            var invoice = await _usageInvoices.GetByIdAsync(subscription.TenantId, invoiceId, cancellationToken);

            // Pending as well as outstanding: a worker that died mid-handover leaves the invoice
            // pending while the settlement already carries it, and the sweep would charge it again.
            if (invoice is not { State: SubscriptionUsageInvoiceState.Outstanding or SubscriptionUsageInvoiceState.Pending })
            {
                continue;
            }

            await _subscriptions.TryAppendDocumentSourceAsync(
                subscription.TenantId,
                subscription.ItemId,
                SubscriptionDocumentSourceFactory.ForSettledUsage(
                    subscription, invoice, paymentDetailId, now, invoice.CorrelationId),
                cancellationToken);

            await _usageInvoices.TryMarkSettledAsync(
                subscription.TenantId, invoiceId, paymentDetailId, cancellationToken);
        }

        if (_documents is not null)
        {
            await _documents.RequestPendingAsync(subscription, subscription.CorrelationId, cancellationToken);
        }
    }

    private enum SettlementRetry
    {
        /// <summary>Paid and cleared; the in-memory copy matches what was written.</summary>
        Settled,

        /// <summary>Declined, no card, or nothing could be written: this run is over.</summary>
        Stopped,

        /// <summary>Paid, but lost a race and deducted what it paid: read the subscription again.</summary>
        Deducted
    }

    /// <summary>Charges an outstanding settlement again.</summary>
    private async Task<SettlementRetry> RetryOutstandingSettlementAsync(
        SubscriptionDetail subscription,
        OutstandingSettlement outstanding,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var attemptNumber = subscription.DunningAttemptCount + 1;
        var account = await _billingAccounts.GetAsync(
            subscription.TenantId, subscription.BillingAccountId, cancellationToken);

        if (string.IsNullOrWhiteSpace(account?.DefaultPaymentMethodId))
        {
            await MoveToUnpaidAsync(subscription, "no_payment_method", cancellationToken);

            return SettlementRetry.Stopped;
        }

        outstanding.AttemptCount += 1;

        var outcome = await _gateway.ChargeAsync(
            new SubscriptionChargeRequest
            {
                TenantId = subscription.TenantId,
                OrganizationId = account.ProviderOrganizationId ?? subscription.OrganizationId,
                SubscriberOrganizationId = subscription.OrganizationId,
                ProviderName = account.ProviderName,
                StoredPaymentMethodId = account.DefaultPaymentMethodId,
                ProviderCustomerId = account.ProviderCustomerId,
                AmountMinor = outstanding.AmountMinor,
                CurrencyCode = outstanding.CurrencyCode,
                OrderId = outstanding.OrderId,
                Description = outstanding.Description,
                NetAmountMinor = outstanding.NetAmountMinor,
                TaxAmountMinor = outstanding.TaxAmountMinor,
                TaxRateBasisPoints = outstanding.TaxRateBasisPoints,
                TaxMode = Enum.TryParse<TaxMode>(outstanding.TaxMode, out var taxMode) ? taxMode : null,
                GrossAmountMinor = outstanding.GrossAmountMinor,
                BuiltInDiscountMinor = outstanding.BuiltInDiscountMinor,
                PromotionalDiscountMinor = outstanding.PromotionalDiscountMinor,
                AutomaticDiscountBasisPoints = outstanding.AutomaticDiscountBasisPoints,
                QuantityDiscountBasisPoints = outstanding.QuantityDiscountBasisPoints,
                DiscountCombination = outstanding.DiscountCombination,
                Settlement = outstanding.Settlement
            },
            SubscriptionConstants.OutstandingSettlementKeyFor(
                outstanding.SettlementId, outstanding.AttemptCount, outstanding.Revision),
            subscription.CorrelationId,
            cancellationToken);

        await AuditAsync(subscription, "OutstandingSettlementCharged",
            outcome.IsSuccess ? "Succeeded" : "Failed", outcome.ErrorCode,
            outstanding.AmountMinor, outcome.Value, attemptNumber, cancellationToken);

        if (!outcome.IsSuccess)
        {
            // Not written again if it loses the race (#882): the writer that won moved the revision,
            // which is part of the next retry's key, so this unsaved attempt count cannot be reused.
            await ApplyFailureAsync(
                subscription, outstanding.SettlementId, attemptNumber, now, cancellationToken, outstanding,
                SettlementBasis.Of(outstanding));

            return SettlementRetry.Stopped;
        }

        // Spec 009 Amendment 2: with the period also due, the period charge that follows decides the
        // status. Going Active here would let its decline land in PastDue, which grants access, and
        // resetting the count would reuse an earlier declined attempt's renewal key for this period.
        var periodDue = subscription.CurrentPeriodEndUtc <= now;

        var applied = await _subscriptions.TryTransitionAsync(
            subscription.TenantId,
            subscription.ItemId,
            new SubscriptionTransition(
                subscription.Status,
                periodDue ? subscription.Status : SubscriptionStatus.Active)
            {
                ClearOutstandingSettlement = true,
                // Only what was charged may be cleared (#882).
                ExpectedOutstandingSettlementId = outstanding.SettlementId,
                ExpectedOutstandingRevision = outstanding.Revision,
                ClearPastDueSinceAt = !periodDue,
                DunningAttemptCount = periodDue ? null : 0,
                NextFeeBillingAtUtc = periodDue ? null : subscription.CurrentPeriodEndUtc,
                LastRenewalPaymentDetailId = outcome.Value,
                Event = _events.CreateRenewalOutcome(
                    subscription,
                    SubscriptionConstants.SubscriptionChargeSettled,
                    outstanding.SettlementId,
                    attemptNumber,
                    subscription.CorrelationId)
            },
            cancellationToken);

        if (!applied)
        {
            if (outcome.Value is { Length: > 0 } paid &&
                await DeductPaidSettlementAsync(subscription, outstanding, paid, now, cancellationToken))
            {
                await AfterSettlementPaidAsync(subscription, outstanding, paid, now, cancellationToken);

                return SettlementRetry.Deducted;
            }

            return SettlementRetry.Stopped;
        }

        // The in-memory copy must agree with what was just written, because a period that is also
        // due continues straight into the ordinary renewal, which compares against it.
        subscription.OutstandingSettlement = null;

        if (!periodDue)
        {
            subscription.Status = SubscriptionStatus.Active;
            subscription.DunningAttemptCount = 0;
            subscription.PastDueSinceUtc = null;
            subscription.NextFeeBillingAtUtc = subscription.CurrentPeriodEndUtc;
        }

        _cache.Invalidate(subscription.TenantId, subscription.OrganizationId);

        if (outcome.Value is { Length: > 0 } paymentDetailId)
        {
            await AfterSettlementPaidAsync(subscription, outstanding, paymentDetailId, now, cancellationToken);
        }

        return SettlementRetry.Settled;
    }

    private static bool IsEmpty(OutstandingSettlement settlement) =>
        settlement is
        {
            AmountMinor: 0, NetAmountMinor: 0, TaxAmountMinor: 0, GrossAmountMinor: 0,
            BuiltInDiscountMinor: 0, PromotionalDiscountMinor: 0, UsageInvoiceIds.Count: 0
        };

    /// <summary>Whether a stored settlement still holds everything a paid retry charged.</summary>
    private static bool Contains(OutstandingSettlement current, OutstandingSettlement paid) =>
        current.AmountMinor >= paid.AmountMinor &&
        current.NetAmountMinor >= paid.NetAmountMinor &&
        current.TaxAmountMinor >= paid.TaxAmountMinor &&
        current.GrossAmountMinor >= paid.GrossAmountMinor &&
        current.BuiltInDiscountMinor >= paid.BuiltInDiscountMinor &&
        current.PromotionalDiscountMinor >= paid.PromotionalDiscountMinor &&
        paid.UsageInvoiceIds.All(current.UsageInvoiceIds.Contains);

    private async Task AfterSettlementPaidAsync(
        SubscriptionDetail subscription,
        OutstandingSettlement paid,
        string paymentDetailId,
        DateTime now,
        CancellationToken cancellationToken)
    {
        await SettleUsageInvoicesAsync(subscription, paid.UsageInvoiceIds, paymentDetailId, now, cancellationToken);

        if (_scheduler is not null)
        {
            await _scheduler.ScheduleChargeSettlementWatchAsync(
                subscription, paymentDetailId, 1, subscription.CorrelationId, cancellationToken);
        }
    }

    /// <summary>
    /// A retry was paid, but another writer added to the settlement while its charge was in flight, so
    /// clearing it would drop that addition (#882). Subtracts exactly what was charged instead and
    /// leaves the status and dunning count alone, so the caller can read it again and collect only
    /// the addition in the same run.
    /// </summary>
    /// <returns>True when the deduction was written.</returns>
    private async Task<bool> DeductPaidSettlementAsync(
        SubscriptionDetail subscription,
        OutstandingSettlement paid,
        string paymentDetailId,
        DateTime now,
        CancellationToken cancellationToken)
    {
        for (var round = 1; round <= 3; round++)
        {
            var stored = await _subscriptions.GetByIdAsync(
                subscription.TenantId, subscription.ItemId, cancellationToken);

            if (stored?.OutstandingSettlement is not { } current ||
                current.SettlementId != paid.SettlementId ||
                current.Revision == paid.Revision)
            {
                // Not a settlement race: the status moved instead, which the clear already guarded.
                _logger.LogError(
                    "A paid outstanding settlement could not be cleared and was not changed by another " +
                    "writer SubscriptionId={SubscriptionId} PaymentId={PaymentId}",
                    PaymentLogValue.Id(subscription.ItemId),
                    PaymentLogValue.Id(paymentDetailId));

                return false;
            }

            if (!Contains(current, paid))
            {
                // Something already took the paid part out (another retry cleared or deducted it).
                // Subtracting again would go negative or forgive what was added, so a person looks.
                _logger.LogError(
                    "A paid outstanding settlement was not deducted because the stored settlement no " +
                    "longer contains what was paid SubscriptionId={SubscriptionId} PaymentId={PaymentId}",
                    PaymentLogValue.Id(subscription.ItemId),
                    PaymentLogValue.Id(paymentDetailId));

                return false;
            }

            var basis = SettlementBasis.Of(current);
            current.AmountMinor -= paid.AmountMinor;
            current.NetAmountMinor -= paid.NetAmountMinor;
            current.TaxAmountMinor -= paid.TaxAmountMinor;
            current.GrossAmountMinor -= paid.GrossAmountMinor;
            current.BuiltInDiscountMinor -= paid.BuiltInDiscountMinor;
            current.PromotionalDiscountMinor -= paid.PromotionalDiscountMinor;
            current.UsageInvoiceIds.RemoveAll(paid.UsageInvoiceIds.Contains);

            if (IsEmpty(current))
            {
                // Nothing was added, only an attempt count moved (a concurrent declined retry): what
                // was paid is all that was owed. Never from a status a retry could not settle from,
                // so an ended subscription is not brought back to Active.
                if (stored.Status is not (SubscriptionStatus.PastDue or SubscriptionStatus.Unpaid))
                {
                    _logger.LogError(
                        "A paid outstanding settlement was not cleared because the subscription is no " +
                        "longer in dunning SubscriptionId={SubscriptionId} Status={Status} PaymentId={PaymentId}",
                        PaymentLogValue.Id(subscription.ItemId),
                        PaymentLogValue.Label(stored.Status.ToString()),
                        PaymentLogValue.Id(paymentDetailId));

                    return false;
                }

                // Same rule as a clean clear (Amendment 2): a due period decides the status.
                var periodDue = stored.CurrentPeriodEndUtc <= now;
                var cleared = await _subscriptions.TryTransitionAsync(
                    subscription.TenantId,
                    subscription.ItemId,
                    new SubscriptionTransition(
                        stored.Status,
                        periodDue ? stored.Status : SubscriptionStatus.Active)
                    {
                        ClearOutstandingSettlement = true,
                        ExpectedOutstandingSettlementId = basis!.Value.SettlementId,
                        ExpectedOutstandingRevision = basis.Value.Revision,
                        ClearPastDueSinceAt = !periodDue,
                        DunningAttemptCount = periodDue ? null : 0,
                        NextFeeBillingAtUtc = periodDue ? null : stored.CurrentPeriodEndUtc,
                        LastRenewalPaymentDetailId = paymentDetailId,
                        Event = _events.CreateRenewalOutcome(
                            stored,
                            SubscriptionConstants.SubscriptionChargeSettled,
                            paid.SettlementId,
                            stored.DunningAttemptCount,
                            stored.CorrelationId)
                    },
                    cancellationToken);

                if (cleared)
                {
                    _cache.Invalidate(subscription.TenantId, subscription.OrganizationId);

                    return true;
                }

                continue;
            }

            var deducted = await _subscriptions.TryTransitionAsync(
                subscription.TenantId,
                subscription.ItemId,
                Guard(
                    new SubscriptionTransition(stored.Status, stored.Status)
                    {
                        OutstandingSettlement = current,
                        LastRenewalPaymentDetailId = paymentDetailId
                    },
                    basis),
                cancellationToken);

            if (deducted)
            {
                _logger.LogWarning(
                    "A paid outstanding settlement was deducted rather than cleared because it grew while " +
                    "the charge was in flight SubscriptionId={SubscriptionId} PaymentId={PaymentId} " +
                    "RemainingMinor={RemainingMinor}",
                    PaymentLogValue.Id(subscription.ItemId),
                    PaymentLogValue.Id(paymentDetailId),
                    current.AmountMinor);

                return true;
            }
        }

        _logger.LogError(
            "A paid outstanding settlement could not be deducted after repeated write conflicts " +
            "SubscriptionId={SubscriptionId} PaymentId={PaymentId}",
            PaymentLogValue.Id(subscription.ItemId),
            PaymentLogValue.Id(paymentDetailId));

        return false;
    }

    /// <returns>Whether the outcome was written; false when a compare-and-set lost a race.</returns>
    /// <param name="basis">
    /// The settlement as it was read before <paramref name="outstanding"/> was built from it, or null
    /// when there was none. The write only applies while it is still stored that way (#882).
    /// </param>
    private async Task<bool> ApplyFailureAsync(
        SubscriptionDetail subscription,
        string periodKey,
        int attemptNumber,
        DateTime now,
        CancellationToken cancellationToken,
        OutstandingSettlement? outstanding = null,
        SettlementBasis? basis = null)
    {
        var maxAttempts = Math.Max(1, _options.CurrentValue.DunningMaxAttempts);

        if (subscription.Status == SubscriptionStatus.Unpaid)
        {
            // Stays Unpaid rather than advancing to PastDue, which is a live status —
            // TryGetLiveAsync and the entitlement it feeds both grant access to it, so moving an
            // Unpaid subscription there on a decline would restore paid access to somebody who
            // just failed to pay for it.
            //
            // The attempt count still advances, in an Unpaid-to-Unpaid write of its own. The next
            // charge's idempotency key is derived from it, and leaving it still would give a
            // second attempt — from a genuinely different card the subscriber added after this one
            // was declined — the identical key the first attempt used, so the gateway would replay
            // the stale decline instead of trying the new card at all.
            var applied = await ApplyTransitionAsync(
                subscription,
                SubscriptionStatus.Unpaid,
                SubscriptionStatus.Unpaid,
                periodKey,
                attemptNumber,
                new SubscriptionTransition(SubscriptionStatus.Unpaid, SubscriptionStatus.Unpaid)
                {
                    DunningAttemptCount = attemptNumber,
                    OutstandingSettlement = outstanding,
                    Event = _events.CreateRenewalOutcome(
                        subscription,
                        SubscriptionConstants.SubscriptionRenewalFailed,
                        periodKey,
                        attemptNumber,
                        subscription.CorrelationId)
                },
                cancellationToken,
                basis);

            await AuditAsync(subscription, "StateApplied", "Failed", "recovery_charge_declined",
                null, null, attemptNumber, cancellationToken);

            return applied;
        }

        if (subscription.Status != SubscriptionStatus.PastDue)
        {
            var applied = await ApplyTransitionAsync(
                subscription,
                subscription.Status,
                SubscriptionStatus.PastDue,
                periodKey,
                attemptNumber,
                new SubscriptionTransition(subscription.Status, SubscriptionStatus.PastDue)
                {
                    PastDueSinceUtc = now,
                    DunningAttemptCount = attemptNumber,
                    OutstandingSettlement = outstanding,
                    NextFeeBillingAtUtc = NextDunningAttemptAt(now),
                    Event = _events.CreateRenewalOutcome(
                        subscription,
                        SubscriptionConstants.SubscriptionPastDue,
                        periodKey,
                        attemptNumber,
                        subscription.CorrelationId)
                },
                cancellationToken,
                basis);

            return applied;
        }

        if (attemptNumber < maxAttempts)
        {
            var applied = await ApplyTransitionAsync(
                subscription,
                SubscriptionStatus.PastDue,
                SubscriptionStatus.PastDue,
                periodKey,
                attemptNumber,
                new SubscriptionTransition(SubscriptionStatus.PastDue, SubscriptionStatus.PastDue)
                {
                    DunningAttemptCount = attemptNumber,
                    OutstandingSettlement = outstanding,
                    NextFeeBillingAtUtc = NextDunningAttemptAt(now),
                    Event = _events.CreateRenewalOutcome(
                        subscription,
                        SubscriptionConstants.SubscriptionRenewalFailed,
                        periodKey,
                        attemptNumber,
                        subscription.CorrelationId)
                },
                cancellationToken,
                basis);

            return applied;
        }

        return await MoveToUnpaidAsync(subscription, "dunning_exhausted", cancellationToken, outstanding, basis);
    }

    /// <param name="outstanding">
    /// Written with the move when given, so an amount that has not been stored yet (a failure that
    /// goes straight to Unpaid) survives into the Unpaid recovery.
    /// </param>
    /// <param name="basis">See <see cref="ApplyFailureAsync"/>.</param>
    private async Task<bool> MoveToUnpaidAsync(
        SubscriptionDetail subscription,
        string reason,
        CancellationToken cancellationToken,
        OutstandingSettlement? outstanding = null,
        SettlementBasis? basis = null)
    {
        if (subscription.Status == SubscriptionStatus.Unpaid)
        {
            return false;
        }

        var applied = await _subscriptions.TryTransitionAsync(
            subscription.TenantId,
            subscription.ItemId,
            Guard(new SubscriptionTransition(subscription.Status, SubscriptionStatus.Unpaid)
            {
                ClearPastDueSinceAt = true,
                ClearNextFeeBillingAt = true,
                DunningAttemptCount = 0,
                OutstandingSettlement = outstanding,
                Event = _events.Create(
                    subscription,
                    SubscriptionConstants.SubscriptionUnpaid,
                    subscription.CorrelationId)
            }, basis),
            cancellationToken);

        if (!applied)
        {
            return false;
        }

        _cache.Invalidate(subscription.TenantId, subscription.OrganizationId);

        _logger.LogInformation(
            "Subscription moved to unpaid Reason={Reason}",
            PaymentLogValue.Label(reason));

        return true;
    }

    private async Task<bool> ApplyTransitionAsync(
        SubscriptionDetail subscription,
        SubscriptionStatus expected,
        SubscriptionStatus target,
        string periodKey,
        int attemptNumber,
        SubscriptionTransition transition,
        CancellationToken cancellationToken,
        SettlementBasis? basis = null)
    {
        var applied = await _subscriptions.TryTransitionAsync(
            subscription.TenantId,
            subscription.ItemId,
            Guard(transition, basis),
            cancellationToken);

        if (!applied)
        {
            return false;
        }

        _cache.Invalidate(subscription.TenantId, subscription.OrganizationId);

        _logger.LogInformation(
            "Subscription renewal outcome recorded FromStatus={FromStatus} ToStatus={ToStatus} " +
            "AttemptNumber={AttemptNumber} PeriodKey={PeriodKey}",
            PaymentLogValue.Label(expected.ToString()),
            PaymentLogValue.Label(target.ToString()),
            attemptNumber,
            PaymentLogValue.Label(periodKey));

        return true;
    }

    /// <summary>The stored settlement a write read before changing it (#882).</summary>
    private readonly record struct SettlementBasis(string SettlementId, int Revision)
    {
        public static SettlementBasis? Of(OutstandingSettlement? settlement) =>
            settlement is null ? null : new SettlementBasis(settlement.SettlementId, settlement.Revision);
    }

    /// <summary>
    /// Makes a transition that writes a settlement conditional on the settlement it was built from,
    /// and moves the revision on (#882). A transition that writes none is returned unchanged.
    /// </summary>
    /// <remarks>
    /// A null <paramref name="basis"/> means none was stored, so the write requires that still to be
    /// true: a caller that forgets to say what it read is refused rather than allowed to overwrite.
    /// </remarks>
    private static SubscriptionTransition Guard(SubscriptionTransition transition, SettlementBasis? basis)
    {
        if (transition.OutstandingSettlement is not { } outstanding)
        {
            return transition;
        }

        outstanding.Revision = (basis?.Revision ?? 0) + 1;

        return basis is { } read
            ? transition with
            {
                ExpectedOutstandingSettlementId = read.SettlementId,
                ExpectedOutstandingRevision = read.Revision
            }
            : transition with { RequireNoOutstandingSettlement = true };
    }

    private DateTime NextDunningAttemptAt(DateTime now) =>
        now.AddHours(Math.Max(1, _options.CurrentValue.DunningRetryIntervalHours));
}
