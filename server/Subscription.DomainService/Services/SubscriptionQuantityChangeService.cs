using System.Globalization;
using FluentValidation;
using Microsoft.Extensions.Logging;
using Payment.DomainService.Entities;
using Payment.DomainService.Enums;
using Payment.DomainService.Utilities;
using Subscription.DomainService.Entities;
using Subscription.DomainService.Enums;
using Subscription.DomainService.Outbox;
using Subscription.DomainService.Repositories;
using Subscription.DomainService.Scheduling;
using Subscription.DomainService.Requests;
using Subscription.DomainService.Responses;
using Subscription.DomainService.Utilities;

namespace Subscription.DomainService.Services;

/// <summary>
/// Changes how many units a live subscription has bought, without changing what it is on.
/// </summary>
/// <remarks>
/// The two directions are not symmetrical, because the money is not.
/// <list type="bullet">
/// <item>An <b>increase</b> hands over the units immediately, so it is charged immediately — the
/// prorated difference for what remains of the paid period, taken before the quantity moves. A
/// declined card leaves the subscription exactly as it was.</item>
/// <item>A <b>decrease</b> is not refunded, so it cannot take effect on request: the units are
/// paid for until the period ends and the subscriber keeps them. It is held as a pending change
/// and applied by the renewal.</item>
/// </list>
/// <para>
/// A trial is the exception to both: it paid for nothing, so an increase within its ceiling and
/// any decrease apply at once and move no money. The conversion bills whatever is held by then.
/// </para>
/// <para>
/// Both directions price through <see cref="QuantityDiscountCalculator"/>, so crossing a volume
/// band is an ordinary consequence of the quantity moving rather than a separate operation.
/// </para>
/// </remarks>
public sealed class SubscriptionQuantityChangeService : ISubscriptionQuantityChangeService
{
    private static readonly SubscriptionStatus[] EligibleStatuses =
    [
        SubscriptionStatus.Trialing,
        SubscriptionStatus.Active
    ];

    /// <summary>
    /// Failures that state plainly that no money moved, and so may give the reservation back.
    /// </summary>
    /// <remarks>
    /// Everything absent from this list — a timeout, an unreachable provider, an unexpected
    /// exception — is an <em>unanswered</em> charge, not a declined one. The provider may have
    /// collected and lost the reply. Releasing on those would let the next attempt open a fresh
    /// reservation, raise a second charge under a new key, and take the money twice.
    /// </remarks>
    private static readonly PaymentFailureKind[] SettledFailureKinds =
    [
        PaymentFailureKind.ProviderRejected,
        PaymentFailureKind.Validation,
        PaymentFailureKind.NotFound,
        PaymentFailureKind.Conflict,
        PaymentFailureKind.RateLimited
    ];

    private readonly ISubscriptionContextResolver _contextResolver;
    private readonly ISubscriptionRepository _subscriptions;
    private readonly ISubscriptionAssignmentRepository? _assignments;
    private readonly IBillingAccountRepository _billingAccounts;
    private readonly ISubscriptionBillingGateway _gateway;
    private readonly ISubscriptionOutboxEventFactory _events;
    private readonly IEntitlementSnapshotCache _cache;
    private readonly IValidator<ChangeQuantityRequest> _validator;
    private readonly ISubscriptionWorkScheduler? _scheduler;
    private readonly ILogger<SubscriptionQuantityChangeService> _logger;
    private readonly TimeProvider _time;

    public SubscriptionQuantityChangeService(
        ISubscriptionContextResolver contextResolver,
        ISubscriptionRepository subscriptions,
        ISubscriptionAssignmentRepository? assignments,
        IBillingAccountRepository billingAccounts,
        ISubscriptionBillingGateway gateway,
        ISubscriptionOutboxEventFactory events,
        IEntitlementSnapshotCache cache,
        IValidator<ChangeQuantityRequest> validator,
        ILogger<SubscriptionQuantityChangeService> logger,
        TimeProvider? time = null,
        ISubscriptionWorkScheduler? scheduler = null,
        ISubscriptionFinancialDocumentAnnouncer? announcer = null,
        ISubscriptionFinancialDocumentIssuer? documents = null,
        ISubscriptionBillingProfileGuard? billingProfile = null,
        // Optional like the others above; without it no per-seat window is raised (spec 013).
        IPerSeatAllowanceRaiser? seatRaiser = null)
    {
        _scheduler = scheduler;
        _announcer = announcer;
        _documents = documents;
        _billingProfile = billingProfile;
        _seatRaiser = seatRaiser;
        _contextResolver = contextResolver;
        _subscriptions = subscriptions;
        _assignments = assignments;
        _billingAccounts = billingAccounts;
        _gateway = gateway;
        _events = events;
        _cache = cache;
        _validator = validator;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Announces the settlement invoice. Optional, like the scheduler beside it.</summary>
    private readonly ISubscriptionFinancialDocumentAnnouncer? _announcer;

    /// <summary>
    /// Issues the credit note for an increase that banked value instead of costing anything — a
    /// volume band reached by adding units can leave the period cheaper than it was.
    /// </summary>
    private readonly ISubscriptionFinancialDocumentIssuer? _documents;

    /// <summary>
    /// Whether there is anybody to address the increase's invoice to. Optional, like the scheduler.
    /// </summary>
    private readonly ISubscriptionBillingProfileGuard? _billingProfile;
    private readonly IPerSeatAllowanceRaiser? _seatRaiser;

    public Task<SubscriptionOperationResult<QuantityChangeResponse>> PreviewAsync(
        string subscriptionId,
        ChangeQuantityRequest request,
        string correlationId,
        CancellationToken cancellationToken) =>
        RunAsync(subscriptionId, request, preview: true, correlationId, cancellationToken);

    public Task<SubscriptionOperationResult<QuantityChangeResponse>> ChangeAsync(
        string subscriptionId,
        ChangeQuantityRequest request,
        string correlationId,
        CancellationToken cancellationToken) =>
        RunAsync(subscriptionId, request, preview: false, correlationId, cancellationToken);

    public async Task<SubscriptionOperationResult<QuantityChangeResponse>> CancelPendingAsync(
        string subscriptionId,
        string? organizationId,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var loaded = await LoadAsync(subscriptionId, organizationId, correlationId, cancellationToken);

        if (!loaded.IsSuccess)
        {
            return loaded.ToFailure<QuantityChangeResponse>();
        }

        var subscription = loaded.Value!.Subscription;

        if (subscription.PendingQuantityChange is null)
        {
            return Failure(
                PaymentFailureKind.NotFound,
                "subscription_pending_quantity_change_not_found",
                "There is no scheduled quantity change to cancel.",
                correlationId);
        }

        if (!await _subscriptions.TryClearPendingQuantityChangeAsync(
                subscription.TenantId,
                subscription.ItemId,
                subscription.Version,
                cancellationToken))
        {
            return VersionConflict(correlationId);
        }

        _cache.Invalidate(subscription.TenantId, subscription.OrganizationId);

        return SubscriptionOperationResult<QuantityChangeResponse>.Success(
            await DescribeAsync(
                subscription,
                subscription.QuantityItems,
                subscription.Version + 1,
                preview: false,
                immediate: true,
                effectiveAtUtc: _time.GetUtcNow().UtcDateTime,
                proratedChargeMinor: 0,
                paymentDetailId: null,
                pending: null,
                cancellationToken),
            correlationId);
    }

    private async Task<SubscriptionOperationResult<QuantityChangeResponse>> RunAsync(
        string subscriptionId,
        ChangeQuantityRequest request,
        bool preview,
        string correlationId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var invalid = await SubscriptionValidation
            .CheckAsync<ChangeQuantityRequest, QuantityChangeResponse>(
                _validator,
                request,
                "subscription_quantity_invalid",
                "The quantity change request is invalid.",
                correlationId,
                cancellationToken);

        if (invalid is not null)
        {
            return invalid;
        }

        var loaded = await LoadAsync(
            subscriptionId,
            request.OrganizationId,
            correlationId,
            cancellationToken);

        if (!loaded.IsSuccess)
        {
            return loaded.ToFailure<QuantityChangeResponse>();
        }

        var subscription = loaded.Value!.Subscription;
        var requestedByUserId = loaded.Value!.UserId;
        var requestedByName = SubscriptionContext.ActorNameOf(
            loaded.Value!.UserName, loaded.Value!.UserEmail);

        if (!EligibleStatuses.Contains(subscription.Status))
        {
            return Failure(
                PaymentFailureKind.Conflict,
                "subscription_quantity_change_not_allowed",
                "This subscription cannot change quantity in its current state.",
                correlationId);
        }

        // The plan-change service's identical guard applies here too: a cancellation already
        // schedules nothing to happen at the next renewal, and pricing a quantity change against
        // that boundary would either charge an increase today and push the cancellation date out,
        // or schedule a decrease for a renewal that will never come.
        if (!preview && subscription.CancelAtPeriodEnd)
        {
            return Failure(
                PaymentFailureKind.Conflict,
                "subscription_cancellation_scheduled",
                "This subscription is scheduled to cancel. Undo the cancellation before changing "
                    + "quantity.",
                correlationId);
        }

        // Checked before anything is calculated, so a stale caller is told to re-read rather than
        // shown a quote derived from a quantity that has already moved.
        if (subscription.Version != request.Version)
        {
            return VersionConflict(correlationId);
        }

        // A free-opening-period campaign is a fixed offer at a fixed quantity -- the temporary
        // entitlement it granted was sized for the plan and quantity the subscriber was on when it
        // was accepted. The lock lifts by itself the instant CurrentPeriodEndUtc passes, the same
        // clock check the entitlement override reads elsewhere; nothing has to run at that moment
        // to lift it. Preview is not locked.
        var promotionChangeLocked =
            FreeOpeningPeriod.IsInForce(subscription, _time.GetUtcNow().UtcDateTime);

        if (!preview && promotionChangeLocked)
        {
            return Failure(
                PaymentFailureKind.Conflict,
                "subscription_promotion_change_locked",
                "This subscription is on a free opening period and cannot change quantity until it ends.",
                correlationId);
        }

        // One pending commercial change at a time — the mirror of the check the plan-change
        // service makes against a scheduled quantity change. Both reprice the period the next
        // renewal charges for, and a quantity scheduled against the plan being left would be
        // applied to whichever plan the boundary actually installs.
        if (!preview && subscription.PendingPlanChange is not null)
        {
            return Failure(
                PaymentFailureKind.Conflict,
                "subscription_pending_plan_change_exists",
                "A plan change is already scheduled for the end of this period. Cancel it before "
                    + "changing quantity.",
                correlationId);
        }

        // An increase already holds units and may yet be paid for. A second change quoted against
        // them would be quoting against a quantity that is halfway to being someone else's.
        if (!preview && subscription.SettlementReservation is not null)
        {
            return Failure(
                PaymentFailureKind.Conflict,
                "subscription_quantity_change_in_flight",
                "A quantity change is already being settled on this subscription.",
                correlationId);
        }


        var target = BuildTargetQuantities(subscription, request, out var unknownItemKey);

        if (unknownItemKey is not null)
        {
            return Failure(
                PaymentFailureKind.Validation,
                "subscription_quantity_item_unknown",
                "The plan does not define this quantity item.",
                correlationId);
        }

        if (OutOfBounds(subscription, target, out var offendingKey))
        {
            _logger.LogInformation(
                "Subscription quantity change refused as out of bounds " +
                "SubscriptionId={SubscriptionId} Item={Item}",
                PaymentLogValue.Id(subscription.ItemId),
                PaymentLogValue.Label(offendingKey));

            return Failure(
                PaymentFailureKind.Validation,
                "subscription_quantity_invalid",
                "The requested quantity is outside what this plan permits.",
                correlationId);
        }

        var effective = EffectiveQuantities(subscription);

        if (SameQuantities(effective, target))
        {
            return Failure(
                PaymentFailureKind.Validation,
                "subscription_quantity_unchanged",
                "The requested quantity is already the effective quantity.",
                correlationId);
        }

        var now = _time.GetUtcNow().UtcDateTime;

        // Direction is decided by the item the price is written against, never by the sum of every
        // item. Only one item carries money — GrossAmountMinor and QuantityDiscountCalculator both
        // filter to Price.QuantityItemKey — so summing lets a free item outvote a priced one and
        // send a genuine reduction down the immediate path, taking away seats the subscriber has
        // already paid for. A change that moves only free items reaches IncreaseAsync, prices at
        // zero and applies at once, which is what an increase costing nothing should do.
        var direction =
            QuantityDiscountCalculator.PricedUnits(subscription.Price, target)
                .CompareTo(QuantityDiscountCalculator.PricedUnits(subscription.Price, effective));

        // Before the trial branch, because a decrease during a trial takes the seats away now and
        // the people on them need taking off first just the same.
        if (direction < 0 &&
            await OccupiedBeyondAsync(subscription, target, cancellationToken) is { } stranded)
        {
            return SubscriptionOperationResult<QuantityChangeResponse>.Failure(
                PaymentFailureKind.Conflict,
                "subscription_member_seats_occupied",
                stranded == 1
                    ? "1 person has to come off before this change can take a seat away. Take them off first."
                    : $"{stranded} people have to come off before this change can take their seats away. Take them off first.",
                correlationId);
        }

        // A trial has paid for nothing, so there is no paid remainder to prorate against. Priced
        // through the calculator, the trial window was treated as a paid period and a subscriber
        // was charged for trial days, then charged again for the full period on conversion. Units
        // added inside the trial's ceiling are free now and billed from conversion, which prices
        // whatever the subscription holds by then.
        //
        // A decrease applies now for the same reason. It waits for the period end only because
        // what was paid for is kept until then; a trial paid for nothing, so there is nothing to
        // keep, and waiting would only bill the conversion for units the subscriber gave up.
        if (subscription.Status == SubscriptionStatus.Trialing)
        {
            return await TrialChangeAsync(
                subscription, target, requestedByName, preview, now, correlationId,
                cancellationToken);
        }

        // Only an increase is refused inside an opening stub, and only for a real change.
        //
        // This guard used to fire before the direction was known, which refused decreases too — and
        // a decrease in an opening stub is the case that most needs to work: it takes nothing away
        // now, schedules for the end of what was actually paid for, and moves no money at all. The
        // two halves also fail for different reasons, so they no longer share one message.
        //
        // A prepaid stub no longer refuses the increase outright: IncreaseAsync settles the stub
        // and the paid year together at the new quantity — see
        // SubscriptionProrationCalculator.CalculateOpeningStubUpgrade. Only the unpaid case is
        // still refused here, since there is nothing paid yet to settle a quantity increase
        // against.
        if (!preview && direction >= 0 && subscription.PendingAnnualPeriod is { IsPrepaid: false })
        {
            return Failure(
                PaymentFailureKind.Conflict,
                "subscription_initial_annual_period_unpaid",
                "This subscription's first year has not been charged yet, so units cannot be " +
                "added until it is. Reducing units can be scheduled now.",
                correlationId);
        }

        // Asked of a real increase only. A preview moves no money, and a decrease is scheduled for
        // the period end and never charges — refusing either over an incomplete profile would block
        // an operation that produces no document.
        if (!preview && direction >= 0 && _billingProfile is not null)
        {
            var missing = await _billingProfile.MissingFieldsAsync(
                subscription.TenantId,
                subscription.OrganizationId,
                cancellationToken);

            if (missing.Count > 0)
            {
                return SubscriptionOperationResult<QuantityChangeResponse>.Failure(
                    PaymentFailureKind.Validation,
                    "subscription_billing_profile_incomplete",
                    "This organization's billing profile is missing details an invoice must "
                        + "carry. Complete it before adding units.",
                    correlationId,
                    new Dictionary<string, string[]> { ["BillingProfile"] = [.. missing] });
            }

            await _billingProfile.RememberInitiatorAsync(
                subscription.TenantId,
                subscription.OrganizationId,
                requestedByUserId,
                loaded.Value!.UserName,
                loaded.Value!.UserEmail,
                cancellationToken);
        }

        return direction < 0
            ? await DecreaseAsync(
                subscription, target, requestedByUserId, requestedByName, preview, now, correlationId,
                cancellationToken)
            : await IncreaseAsync(
                subscription, target, requestedByUserId, requestedByName, preview, now, correlationId,
                cancellationToken);
    }

    /// <summary>
    /// An increase: priced for the remainder of the paid period, reserved, then charged.
    /// </summary>
    /// <remarks>
    /// The units are reserved before the card is charged and granted only once it settles, so
    /// there is no window in which money has moved and nothing records why. A declined card
    /// releases the reservation and the subscription stands exactly as it did.
    /// <para>
    /// The charge still comes before the units are usable. Granting them and then billing would
    /// leave a declined card holding seats it never paid for, and taking those back afterwards is
    /// a worse experience than never having been given them.
    /// </para>
    /// </remarks>
    private async Task<SubscriptionOperationResult<QuantityChangeResponse>> IncreaseAsync(
        SubscriptionDetail subscription,
        List<SubscriptionQuantityItem> target,
        string? requestedByUserId,
        string? requestedByName,
        bool preview,
        DateTime now,
        string correlationId,
        CancellationToken cancellationToken)
    {
        long chargeMinor;
        long newCreditBalanceMinor;
        SubscriptionSettlementBreakdown? settlementBreakdown;
        PendingAnnualPeriod? replacementAnnual = null;

        // An increase taken during a prepaid opening stub settles the stub and the paid year
        // together, at the new quantity — see
        // SubscriptionProrationCalculator.CalculateOpeningStubUpgrade. Unlike a plan change, a
        // quantity increase never changes cadence or alignment (the price itself is unchanged), so
        // every prepaid stub qualifies; the only question left is whether the combined delta is
        // owed or not, exactly as an ordinary increase already asks of a single period.
        if (subscription.PendingAnnualPeriod is { IsPrepaid: true } prepaidAnnual)
        {
            var stubFraction = CalendarBillingAlignment.TryResolveFirstPeriod(
                now, subscription.FeeSchedule.TimeZoneId, out var first)
                ? BillingDayFraction.Of(first)
                : default;

            var stubUpgrade = SubscriptionProrationCalculator.CalculateOpeningStubUpgrade(
                subscription,
                // The same plan and price: a quantity change moves the quantity, never either of
                // those.
                subscription.Plan,
                subscription.Price,
                target,
                prepaidAnnual,
                now,
                stubFraction);

            chargeMinor = stubUpgrade.ChargeMinor;
            newCreditBalanceMinor = stubUpgrade.NewCreditBalanceMinor;
            settlementBreakdown = SettlementCharge.BreakdownOf(stubUpgrade);
            replacementAnnual = new PendingAnnualPeriod
            {
                StartUtc = prepaidAnnual.StartUtc,
                EndUtc = prepaidAnnual.EndUtc,
                AmountMinor = stubUpgrade.Annual.Target.ProratedValueMinor,
                NetAmountMinor = stubUpgrade.Annual.Target.ProratedValueMinor
                    - stubUpgrade.Annual.Target.TaxAmountMinor,
                TaxAmountMinor = stubUpgrade.Annual.Target.TaxAmountMinor,
                GrossAmountMinor = stubUpgrade.Annual.Target.GrossAmountMinor,
                BuiltInDiscountMinor = stubUpgrade.Annual.Target.BuiltInDiscountMinor,
                PromotionalDiscountMinor = stubUpgrade.Annual.Target.PromotionalDiscountMinor,
                DiscountApplied = stubUpgrade.TargetAnnualDiscountApplied,
                CollectedWithCheckout = prepaidAnnual.CollectedWithCheckout,
                IsPrepaid = true,
                PaymentDetailId = prepaidAnnual.PaymentDetailId
            };
        }
        else
        {
            var outcome = SubscriptionProrationCalculator.Calculate(
                subscription,
                // The same plan: a quantity change moves the quantity, never the plan. The bands
                // and the combination policy on both sides are the ones the subscriber already
                // holds.
                subscription.Plan,
                subscription.Price,
                target,
                now,
                subscription.CurrentPeriodStartUtc,
                subscription.CurrentPeriodEndUtc,
                // The target is this same current period at a new quantity, not a calendar period
                // bought today — see Calculate's own remarks on targetIsCurrentPeriod.
                targetIsCurrentPeriod: true);

            chargeMinor = outcome.ChargeMinor;
            newCreditBalanceMinor = outcome.NewCreditBalanceMinor;
            settlementBreakdown = SettlementCharge.BreakdownOf(outcome);
        }

        if (preview)
        {
            return SubscriptionOperationResult<QuantityChangeResponse>.Success(
                await DescribeAsync(
                    subscription, target, subscription.Version, preview: true, immediate: true,
                    effectiveAtUtc: now, proratedChargeMinor: chargeMinor,
                    paymentDetailId: null, pending: null, cancellationToken),
                correlationId);
        }

        // Nothing to reserve against: an increase that costs nothing cannot be half-paid, so it
        // takes the ordinary compare-and-set. A band that makes more units cheaper lands here too,
        // and so does a stub-and-annual combination that comes to zero or less.
        //
        // So does every increase on an invoice-billed subscription, which skips the gateway: what it
        // costs is recorded as an Unpaid invoice in the same write instead.
        if (chargeMinor <= 0 || subscription.IsOffline)
        {
            return await ApplyFreeIncreaseAsync(
                subscription,
                target,
                // Clamped so the balance can only fall. Credit spent bringing this change down to
                // nothing is real and must persist, but an increase that reaches a cheaper band
                // must not hand back the difference as new credit: a change that costs nothing
                // costs nothing, and banking value for it is a refund with another name.
                Math.Min(subscription.CreditBalanceMinor, newCreditBalanceMinor),
                now,
                requestedByName,
                settlementBreakdown,
                correlationId,
                cancellationToken,
                replacementAnnual,
                offlineChargeMinor: subscription.IsOffline ? chargeMinor : 0,
                requestedByUserId: requestedByUserId);
        }

        var account = await _billingAccounts.GetAsync(
            subscription.TenantId,
            subscription.BillingAccountId,
            cancellationToken);

        if (string.IsNullOrWhiteSpace(account?.DefaultPaymentMethodId))
        {
            return Failure(
                PaymentFailureKind.Conflict,
                "subscription_payment_method_missing",
                "This increase cannot be charged without a saved payment method.",
                correlationId);
        }

        var reservation = new SettlementReservation
        {
            ReservationId = Guid.NewGuid().ToString("N"),
            Kind = SettlementReservationKind.QuantityIncrease,
            QuantityChange = new ReservedQuantityChange
            {
                RequestedQuantities = target,
                NewCreditBalanceMinor = newCreditBalanceMinor,
                ReplacementPendingAnnualPeriod = replacementAnnual
            },
            ChargeAmountMinor = chargeMinor,
            Settlement = settlementBreakdown,
            BillingAccountId = subscription.BillingAccountId,
            ProviderName = account.ProviderName,
            ProviderOrganizationId = account.ProviderOrganizationId,
            ProviderCustomerId = account.ProviderCustomerId,
            StoredPaymentMethodId = account.DefaultPaymentMethodId,
            ReservedAtUtc = now,
            RequestedByUserId = requestedByUserId,
            RequestedByName = requestedByName,
            CorrelationId = correlationId,
            ReservedAtVersion = subscription.Version
        };

        // The one versioned write, taken while nothing has been spent. Losing it costs the caller
        // a re-read and nothing else.
        if (!await _subscriptions.TryReserveSettlementAsync(
                subscription.TenantId,
                subscription.ItemId,
                subscription.Version,
                reservation,
                cancellationToken))
        {
            return VersionConflict(correlationId);
        }

        // Announced before the charge, so a reservation that is written and then stranded by a
        // dying process is already known about. Best effort inside the scheduler: this must not be
        // able to fail the change it is announcing.
        if (_scheduler is not null)
        {
            await _scheduler.ScheduleReservationRecoveryAsync(
                subscription, reservation, correlationId, cancellationToken);
        }

        var charge = await _gateway.ChargeAsync(
            SettlementCharge.RequestFor(subscription, reservation),
            SettlementCharge.KeyFor(subscription, reservation),
            correlationId,
            cancellationToken);

        if (!charge.IsSuccess)
        {
            _logger.LogWarning(
                "Subscription quantity increase was not charged TenantId={TenantId} " +
                "SubscriptionId={SubscriptionId} Kind={Kind} Reason={Reason}",
                PaymentLogValue.Id(subscription.TenantId),
                PaymentLogValue.Id(subscription.ItemId),
                charge.FailureKind,
                PaymentLogValue.Label(charge.ErrorCode ?? "unknown"));

            if (!SettledFailureKinds.Contains(charge.FailureKind))
            {
                // Nobody knows whether the money moved. The reservation stays, so the next
                // attempt is refused as in flight rather than charging again, and the sweep
                // resolves it by asking the payment module what the provider actually did.
                _logger.LogError(
                    "A subscription quantity increase left its charge unanswered and is held for " +
                    "reconciliation SubscriptionId={SubscriptionId} Kind={Kind}",
                    PaymentLogValue.Id(subscription.ItemId),
                    charge.FailureKind);

                return Failure(
                    // The provider's own kind, so the caller sees 502, 503 or 504 rather than a
                    // decline it can retry straight into a second charge.
                    charge.FailureKind,
                    "subscription_quantity_charge_unresolved",
                    "The charge for the additional units could not be confirmed. " +
                    "Re-read the subscription before trying again.",
                    correlationId);
            }

            await ReleaseAsync(subscription, reservation, cancellationToken);

            // The merchant's provider account refused it, not the card. Telling the payer their
            // card declined sends them to try another one, which fails the same way; this needs
            // the merchant to fix their provider setup.
            if (string.Equals(
                    charge.ErrorCode,
                    PaymentConstants.RecurringPaymentMerchantConfigurationErrorCode,
                    StringComparison.Ordinal))
            {
                return Failure(
                    PaymentFailureKind.ProviderRejected,
                    "subscription_quantity_charge_provider_misconfigured",
                    "The payment provider is not set up to take this charge. The card was not " +
                    "declined, and another card will not help.",
                    correlationId);
            }

            // A stable code rather than the provider's own. A client renders one message for a
            // declined increase; whichever acquirer word came back belongs in the log, above.
            return Failure(
                PaymentFailureKind.ProviderRejected,
                "subscription_quantity_charge_failed",
                "The payment method declined the charge for the additional units.",
                correlationId);
        }

        if (!await PromoteAsync(
                subscription, reservation, charge.Value, correlationId, cancellationToken))
        {
            // The claim is gone, so something else already settled it - the recovery sweep, or a
            // retry of this same request. Either way the units are granted exactly once and the
            // caller is told to re-read rather than shown a version it cannot trust.
            return VersionConflict(correlationId);
        }

        if (_scheduler is not null && charge.Value is { Length: > 0 } charged)
        {
            await _scheduler.ScheduleChargeSettlementWatchAsync(
                subscription, charged, 1, correlationId, cancellationToken);
        }

        _cache.Invalidate(subscription.TenantId, subscription.OrganizationId);

        await AnnounceAsync(
            subscription, charge.Value, requestedByUserId, correlationId, cancellationToken);

        return SubscriptionOperationResult<QuantityChangeResponse>.Success(
            await DescribeAsync(
                subscription,
                target,
                // Two writes: the reservation, then its promotion.
                subscription.Version + 2,
                preview: false,
                immediate: true,
                effectiveAtUtc: now,
                proratedChargeMinor: chargeMinor,
                paymentDetailId: charge.Value,
                pending: null,
                cancellationToken),
            correlationId);
    }

    /// <summary>
    /// A change during a trial, applied now and free: an increase up to the trial's ceiling, or a
    /// decrease.
    /// </summary>
    /// <remarks>
    /// Refused in preview too, like a quantity outside the plan's bounds: there is no price to
    /// quote for units the trial will not hand over. Only growth is judged against the ceiling, so
    /// a decrease always passes it.
    /// </remarks>
    private async Task<SubscriptionOperationResult<QuantityChangeResponse>> TrialChangeAsync(
        SubscriptionDetail subscription,
        List<SubscriptionQuantityItem> target,
        string? requestedByName,
        bool preview,
        DateTime now,
        string correlationId,
        CancellationToken cancellationToken)
    {
        if (SubscriptionQuantityBuilder.ExceedsTrialMaximum(
                subscription.Plan.QuantityItems, target, subscription.QuantityItems))
        {
            return Failure(
                PaymentFailureKind.Validation,
                "subscription_trial_quantity_exceeded",
                "The trial does not cover this many units. Add them once the trial has ended.",
                correlationId);
        }

        if (preview)
        {
            return SubscriptionOperationResult<QuantityChangeResponse>.Success(
                await DescribeAsync(
                    subscription, target, subscription.Version, preview: true, immediate: true,
                    effectiveAtUtc: now, proratedChargeMinor: 0,
                    paymentDetailId: null, pending: null, cancellationToken),
                correlationId);
        }

        return await ApplyFreeIncreaseAsync(
            subscription,
            target,
            // Untouched: nothing was charged, so no credit was spent bringing it down.
            subscription.CreditBalanceMinor,
            now,
            requestedByName,
            settlement: null,
            correlationId,
            cancellationToken);
    }

    /// <summary>An increase with no money attached, applied as an ordinary compare-and-set.</summary>
    private async Task<SubscriptionOperationResult<QuantityChangeResponse>> ApplyFreeIncreaseAsync(
        SubscriptionDetail subscription,
        List<SubscriptionQuantityItem> target,
        long newCreditBalanceMinor,
        DateTime now,
        string? requestedByName,
        SubscriptionSettlementBreakdown? settlement,
        string correlationId,
        CancellationToken cancellationToken,
        PendingAnnualPeriod? replacementPendingAnnualPeriod = null,
        long offlineChargeMinor = 0,
        string? requestedByUserId = null)
    {
        var outboxEvent = _events.CreateQuantityChanged(
            subscription, subscription.QuantityItems, target, requestedByName, correlationId);

        // What an offline increase would have charged, recorded in the applying write. Described at
        // the new quantities, and keyed on the version the versioned write lets succeed exactly once.
        SubscriptionDocumentSource? offlineInvoice = null;

        if (subscription.IsOffline && offlineChargeMinor > 0 && settlement is not null)
        {
            var previousQuantities = subscription.QuantityItems;
            subscription.QuantityItems = target;

            offlineInvoice = SubscriptionDocumentSourceFactory.ForOfflineCharge(
                subscription,
                SubscriptionChargeKind.QuantityChange,
                $"v{subscription.Version}",
                SubscriptionFinancialDocumentIssuer.AmountsOfUncollectedSettlement(
                    subscription, settlement, offlineChargeMinor),
                SubscriptionDocumentSourceFactory.ActorOf(requestedByUserId, requestedByName, null),
                now,
                correlationId);
            offlineInvoice.Settlement = settlement;

            subscription.QuantityItems = previousQuantities;
        }

        // No credit note, because no credit is banked. An increase reaching a cheaper volume band
        // used to hand the difference back as credit; it now applies at zero and leaves the balance
        // where it was. The caller asked for more units, not for money back, and a decrease is
        // never refunded either — paying nothing extra for a better rate is the whole benefit.
        //
        // The balance can still fall here: credit spent bringing the charge down to nothing arrives
        // already deducted in newCreditBalanceMinor, which the caller clamps so it can only
        // decrease. That consumption is recorded by the settlement on the charge itself.

        if (!await _subscriptions.TryApplyQuantityChangeAsync(
                subscription.TenantId,
                subscription.ItemId,
                subscription.Version,
                target,
                newCreditBalanceMinor,
                null,
                outboxEvent,
                cancellationToken,
                documentSource: offlineInvoice,
                replacementPendingAnnualPeriod: replacementPendingAnnualPeriod))
        {
            return VersionConflict(correlationId);
        }

        if (_seatRaiser is not null)
        {
            await _seatRaiser.RaiseOpenWindowsAsync(subscription, target, correlationId, cancellationToken);
        }

        if (offlineInvoice is not null && _announcer is not null)
        {
            // Only makes the recorded obligation prompt; the repair sweep issues it regardless.
            await _announcer.RequestPendingAsync(subscription, correlationId, cancellationToken);
        }

        if (replacementPendingAnnualPeriod is not null)
        {
            subscription.PendingAnnualPeriod = replacementPendingAnnualPeriod;
        }


        if (_scheduler is not null)
        {
            await _scheduler.ScheduleOutboxPublicationAsync(
                subscription,
                outboxEvent,
                cancellationToken);

            // The projection describes this subscription's allowance and terms, and both just
            // changed. Announced rather than published inline: the counter version has not moved, so
            // nothing about usage is stale — only the metadata is, and a queue item repairs that
            // without adding a write to a path that has just moved money.
            //
            // The version sweep cannot find this on its own. It compares counter versions, and a
            // change that alters the allowance without recording usage leaves the counter version
            // exactly where it was, so an announcement here is the only thing that makes the new
            // terms visible before the next backfill cycle.
            await _scheduler.ScheduleUsageProjectionRefreshAsync(
                subscription.TenantId,
                subscription.OrganizationId,
                subscription.ItemId,
                correlationId,
                cancellationToken);
        }

        _cache.Invalidate(subscription.TenantId, subscription.OrganizationId);

        // Nothing to announce: this path issues no credit note any more, so there is no pending
        // document for the announcer to hurry along.

        return SubscriptionOperationResult<QuantityChangeResponse>.Success(
            await DescribeAsync(
                subscription, target, subscription.Version + 1, preview: false, immediate: true,
                effectiveAtUtc: now, proratedChargeMinor: 0,
                paymentDetailId: null, pending: null, cancellationToken),
            correlationId);
    }

    /// <summary>
    /// Announces the settlement's invoice, without letting that failure reach the caller.
    /// </summary>
    /// <remarks>
    /// The units are granted and the card is charged by the time this runs. A queue write that fails
    /// costs a later invoice, which the repair sweep finds; failing the request would cost the
    /// subscriber a change they have paid for.
    /// </remarks>
    private async Task AnnounceAsync(
        SubscriptionDetail subscription,
        string? paymentDetailId,
        string? requestedByUserId,
        string correlationId,
        CancellationToken cancellationToken)
    {
        if (_announcer is null || paymentDetailId is not { Length: > 0 } invoiced)
        {
            return;
        }

        try
        {
            await _announcer.AnnounceChargeAsync(
                subscription,
                invoiced,
                SubscriptionChargeKind.QuantityChange,
                null,
                correlationId,
                cancellationToken,
                SubscriptionDocumentSourceFactory.ActorOf(requestedByUserId));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogError(
                exception,
                "A quantity change settled but its invoice could not be announced " +
                "SubscriptionId={SubscriptionId} CorrelationId={CorrelationId}",
                PaymentLogValue.Id(subscription.ItemId),
                correlationId);
        }
    }

    private async Task<bool> PromoteAsync(
        SubscriptionDetail subscription,
        SettlementReservation reservation,
        string? paymentDetailId,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var outboxEvent = _events.CreateQuantityChanged(
            subscription,
            subscription.QuantityItems,
            reservation.QuantityChange!.RequestedQuantities,
            reservation.RequestedByName,
            correlationId);

        // Stamped with the payment that settled it, exactly as the recovery sweep stamps it — see
        // PendingAnnualPeriod.SettledBy.
        var replacementAnnual =
            reservation.QuantityChange!.ReplacementPendingAnnualPeriod?.SettledBy(paymentDetailId);

        var promoted = await _subscriptions.TryPromoteQuantityReservationAsync(
            subscription.TenantId,
            subscription.ItemId,
            reservation.ReservationId,
            reservation.QuantityChange!.RequestedQuantities,
            reservation.QuantityChange!.NewCreditBalanceMinor,
            paymentDetailId,
            outboxEvent,
            cancellationToken,
            replacementAnnual);

        if (promoted && replacementAnnual is not null)
        {
            subscription.PendingAnnualPeriod = replacementAnnual;
        }

        if (promoted && _seatRaiser is not null)
        {
            await _seatRaiser.RaiseOpenWindowsAsync(
                subscription, reservation.QuantityChange!.RequestedQuantities, correlationId, cancellationToken);
        }

        if (promoted && _scheduler is not null)
        {
            await _scheduler.ScheduleOutboxPublicationAsync(
                subscription,
                outboxEvent,
                cancellationToken);
        }

        return promoted;
    }


    private async Task ReleaseAsync(
        SubscriptionDetail subscription,
        SettlementReservation reservation,
        CancellationToken cancellationToken)
    {
        if (await _subscriptions.TryReleaseSettlementAsync(
                subscription.TenantId,
                subscription.ItemId,
                reservation.ReservationId,
                cancellationToken))
        {
            return;
        }

        // Left for the sweep rather than retried here: it asks the payment module what became of
        // the charge, which is the only thing that can tell a lost release from a settled reservation.
        _logger.LogError(
            "A declined subscription quantity increase could not release its reservation " +
            "SubscriptionId={SubscriptionId}",
            PaymentLogValue.Id(subscription.ItemId));
    }

    /// <summary>
    /// The instant the subscriber stops having paid for what they hold.
    /// </summary>
    /// <remarks>
    /// Normally the current period's end. Not so inside a calendar-aligned opening stub with a
    /// prepaid year: <see cref="SubscriptionDetail.CurrentPeriodEndUtc"/> is then the upcoming 1st,
    /// which is the end of the <em>stub</em> and not of the year that has already been paid for.
    /// Scheduling a decrease there would have taken seats away about a month after signup, in the
    /// middle of an annual commitment the subscriber had settled in full — a refund by another
    /// name, and the one thing a decrease must never be.
    /// <para>
    /// An unpaid <c>AtBoundary</c> year is deliberately not treated this way. Nothing has been paid
    /// beyond the stub yet, so the stub's end really is the end of what was bought.
    /// </para>
    /// </remarks>
    /// <remarks>
    /// Shared with the plan-change service, which schedules against the identical instant: both
    /// are asking the same question — when does the time the subscriber already paid for run out —
    /// and two copies of that answer would eventually disagree.
    /// </remarks>
    private static DateTime PaidThrough(SubscriptionDetail subscription) =>
        SubscriptionPaidPeriod.PaidThroughUtc(subscription);

    /// <summary>
    /// A decrease: scheduled for the end of the paid period, never refunded.
    /// </summary>
    /// <summary>
    /// How many people sit on seats a decrease would remove, or null when none do.
    /// </summary>
    /// <remarks>
    /// Refused rather than resolved for them. A decrease takes effect at the period end and is not
    /// refunded, so quietly releasing whoever sits on the highest seats would take access away from
    /// somebody the administrator never named — and they are the only one who knows which of them
    /// should lose it.
    /// <para>
    /// Checked when the decrease is asked for, which is when it can still be acted on. Assignment
    /// separately refuses to fill seats a scheduled decrease will remove, so the two cannot drift
    /// apart between the request and the period turning over.
    /// </para>
    /// <para>
    /// Answers null for anything that is not a user-wise subscription, which is every subscription
    /// in production today: they have no seats, so a decrease has nobody to displace.
    /// </para>
    /// </remarks>
    private async Task<long?> OccupiedBeyondAsync(
        SubscriptionDetail subscription,
        IReadOnlyList<SubscriptionQuantityItem> target,
        CancellationToken cancellationToken)
    {
        if (_assignments is null ||
            subscription.Plan.SubscriberScope != SubscriberScope.User)
        {
            return null;
        }

        var counting = target.Count == 1
            ? target[0]
            : target.SingleOrDefault(item => item.CountsMembers);

        if (counting is null)
        {
            return null;
        }

        var held = await _assignments.CountActiveAsync(
            subscription.TenantId, subscription.ItemId, cancellationToken);

        // How many have to come off, not how many are on: going from five seats to three with
        // five people seated strands two of them, and "5 people" sent the administrator to empty
        // the whole subscription.
        return held > counting.Quantity ? held - counting.Quantity : null;
    }

    private async Task<SubscriptionOperationResult<QuantityChangeResponse>> DecreaseAsync(
        SubscriptionDetail subscription,
        List<SubscriptionQuantityItem> target,
        string? requestedByUserId,
        string? requestedByName,
        bool preview,
        DateTime now,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var pending = new PendingQuantityChange
        {
            RequestedQuantities = target,
            RequestedAtUtc = now,
            EffectiveAtUtc = PaidThrough(subscription),
            RequestedByUserId = requestedByUserId,
            RequestedByName = requestedByName,
            ExpectedVersion = subscription.Version
        };

        if (preview)
        {
            return SubscriptionOperationResult<QuantityChangeResponse>.Success(
                await DescribeAsync(
                    subscription, target, subscription.Version, preview: true, immediate: false,
                    effectiveAtUtc: pending.EffectiveAtUtc, proratedChargeMinor: 0,
                    paymentDetailId: null, pending: pending, cancellationToken),
                correlationId);
        }

        if (!await _subscriptions.TrySetPendingQuantityChangeAsync(
                subscription.TenantId,
                subscription.ItemId,
                subscription.Version,
                pending,
                cancellationToken))
        {
            return VersionConflict(correlationId);
        }

        return SubscriptionOperationResult<QuantityChangeResponse>.Success(
            await DescribeAsync(
                subscription, target, subscription.Version + 1, preview: false, immediate: false,
                effectiveAtUtc: pending.EffectiveAtUtc, proratedChargeMinor: 0,
                paymentDetailId: null, pending: pending, cancellationToken),
            correlationId);
    }

    /// <summary>A subscription and the caller who asked for it, which the audit trail needs.</summary>
    private sealed record Loaded(
        SubscriptionDetail Subscription,
        string? UserId,
        string? UserName,
        string? UserEmail);

    private async Task<SubscriptionOperationResult<Loaded>> LoadAsync(
        string subscriptionId,
        string? organizationId,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var resolution = await _contextResolver.ResolveAsync(
            correlationId,
            organizationId,
            cancellationToken);

        if (!resolution.IsSuccess)
        {
            return resolution.ToFailure<Loaded>(correlationId);
        }

        var context = resolution.Context!;

        var subscription = await _subscriptions.GetAsync(
            context.TenantId,
            context.OrganizationId,
            subscriptionId,
            cancellationToken);

        return subscription is null
            ? SubscriptionOperationResult<Loaded>.Failure(
                PaymentFailureKind.NotFound,
                "subscription_not_found",
                "The subscription does not exist.",
                correlationId)
            : SubscriptionOperationResult<Loaded>.Success(
                new Loaded(
                    subscription,
                    context.UserId,
                    context.UserName,
                    context.UserEmail),
                correlationId);
    }

    /// <summary>
    /// The requested quantities merged over what the subscription holds, so a request naming one
    /// item leaves the rest alone.
    /// </summary>
    private static List<SubscriptionQuantityItem> BuildTargetQuantities(
        SubscriptionDetail subscription,
        ChangeQuantityRequest request,
        out string? unknownItemKey)
    {
        unknownItemKey = null;

        var target = subscription.QuantityItems
            .Select(item => new SubscriptionQuantityItem
            {
                ItemKey = item.ItemKey,
                UnitLabel = item.UnitLabel,
                Quantity = item.Quantity,
                UnitAmountMinor = item.UnitAmountMinor,
                CountsMembers = item.CountsMembers,
                MaxQuantity = item.MaxQuantity
            })
            .ToList();

        foreach (var requested in request.Quantities)
        {
            var held = target.Find(item =>
                string.Equals(item.ItemKey, requested.ItemKey, StringComparison.Ordinal));

            if (held is null)
            {
                unknownItemKey = requested.ItemKey;
                return target;
            }

            held.Quantity = requested.Quantity;
        }

        return target;
    }

    /// <summary>
    /// The quantities in force for pricing purposes — a pending decrease has not happened yet, so
    /// what is on the subscription is still what the subscriber holds.
    /// </summary>
    private static List<SubscriptionQuantityItem> EffectiveQuantities(
        SubscriptionDetail subscription) => subscription.QuantityItems;

    /// <summary>Bounds come from the snapshot, not the catalogue, like every other plan term.</summary>
    private static bool OutOfBounds(
        SubscriptionDetail subscription,
        List<SubscriptionQuantityItem> target,
        out string offendingKey)
    {
        foreach (var item in target)
        {
            var defined = subscription.Plan.QuantityItems.Find(candidate =>
                string.Equals(candidate.ItemKey, item.ItemKey, StringComparison.Ordinal));

            if (defined is null ||
                item.Quantity < defined.MinQuantity ||
                (defined.MaxQuantity is { } maximum && item.Quantity > maximum))
            {
                offendingKey = item.ItemKey;
                return true;
            }
        }

        offendingKey = string.Empty;
        return false;
    }

    /// <summary>
    /// The preview-only obstacles worth quoting a price alongside rather than refusing outright —
    /// mirrors the same two checks <see cref="RunAsync"/> makes as outright failures on the real
    /// change.
    /// </summary>
    private static List<SubscriptionPreviewBlockerResponse> BuildBlockers(
        SubscriptionDetail subscription, bool preview, DateTime now)
    {
        if (!preview)
        {
            return [];
        }

        var blockers = new List<SubscriptionPreviewBlockerResponse>();

        if (subscription.CancelAtPeriodEnd)
        {
            blockers.Add(new SubscriptionPreviewBlockerResponse
            {
                Code = "subscription_cancellation_scheduled",
                Message = "This subscription is scheduled to cancel. Undo the cancellation before "
                    + "changing quantity."
            });
        }

        if (FreeOpeningPeriod.IsInForce(subscription, now))
        {
            blockers.Add(new SubscriptionPreviewBlockerResponse
            {
                Code = "subscription_promotion_change_locked",
                Message = "This subscription is on a free opening period and cannot change " +
                    "quantity until it ends."
            });
        }

        return blockers;
    }

    private static bool SameQuantities(
        IReadOnlyList<SubscriptionQuantityItem> left,
        IReadOnlyList<SubscriptionQuantityItem> right) =>
        left.Count == right.Count &&
        left.All(item => right.Any(other =>
            string.Equals(other.ItemKey, item.ItemKey, StringComparison.Ordinal) &&
            other.Quantity == item.Quantity));

    /// <summary>
    /// The units the recurring amount is actually calculated from — those matching the price's
    /// quantity item. Zero for a flat-fee price, where no quantity moves any money at all.
    /// </summary>
    private async Task<QuantityChangeResponse> DescribeAsync(
        SubscriptionDetail subscription,
        List<SubscriptionQuantityItem> target,
        int version,
        bool preview,
        bool immediate,
        DateTime effectiveAtUtc,
        long proratedChargeMinor,
        string? paymentDetailId,
        PendingQuantityChange? pending,
        CancellationToken cancellationToken)
    {
        // Same fact the checkout and cancellation responses carry -- the provider this
        // subscription was actually pinned to at creation, read once here so it cannot be left
        // off the way an optional mapper parameter let it be on other response paths (see
        // SubscriptionResponseMapperExtensions).
        var account = await _billingAccounts.GetAsync(
            subscription.TenantId, subscription.BillingAccountId, cancellationToken);

        var current = QuantityDiscountCalculator.ResolveFrom(
            subscription.Plan,
            subscription.Price,
            subscription.QuantityItems);

        var next = QuantityDiscountCalculator.ResolveFrom(
            subscription.Plan,
            subscription.Price,
            target);

        // What the next renewal charges, priced through the same path the renewal itself uses so
        // the figure shown cannot drift from the figure taken.
        var now = _time.GetUtcNow().UtcDateTime;
        var atTarget = CloneAtQuantities(subscription, target);
        var renewal = SubscriptionAmountCalculator.PeriodAmountMinor(atTarget, now);

        return new QuantityChangeResponse
        {
            SubscriptionId = subscription.ItemId,
            Version = version,
            Preview = preview,
            Timing = immediate ? "Immediate" : "NextPeriod",
            EffectiveAtUtc = effectiveAtUtc,
            CurrencyCode = subscription.CurrencyCode,
            Quantities = target.Select(QuantityResponseMapper.Item).ToList(),
            CurrentTier = QuantityResponseMapper.Tier(current.Tier),
            TargetTier = QuantityResponseMapper.Tier(next.Tier),
            ProratedChargeMinor = proratedChargeMinor,
            // Spec 012: quoted as the renewal will charge it.
            NextRenewalAmountMinor = CurrencyRounding.Payable(renewal.AmountMinor, subscription.CurrencyCode).AmountMinor,
            EffectiveUnitAmountMinor = EffectiveUnitAmount(atTarget, now),
            TaxAmountMinor = renewal.TaxAmountMinor,
            NetAmountMinor = renewal.NetAmountMinor,
            CreditConsumedMinor = renewal.CreditConsumedMinor,
            TaxRateBasisPoints = subscription.Price.TaxRateBasisPoints,
            TaxMode = SubscriptionTaxPresentation.Describe(subscription.Price),
            AutomaticDiscountBasisPoints =
                SubscriptionDiscountPresentation.RateOf(subscription.Price),
            QuantityDiscountCombination =
                SubscriptionDiscountPresentation.Describe(subscription.Price),
            GrossAmountMinor = renewal.GrossAmountMinor,
            BuiltInDiscountMinor = renewal.BuiltInDiscountMinor,
            PromotionalDiscountMinor = renewal.PromotionalDiscountMinor,
            DiscountedAmountMinor = renewal.GrossAmountMinor
                - renewal.BuiltInDiscountMinor
                - renewal.PromotionalDiscountMinor,
            PromotionApplied = renewal.DiscountApplied,
            Blockers = BuildBlockers(subscription, preview, now),
            ChargePaymentDetailId = paymentDetailId,
            PendingQuantityChange = QuantityResponseMapper.Pending(pending),
            ProviderName = account?.ProviderName
        };
    }

    /// <summary>
    /// What one unit costs at the target quantity, before tax, or nothing where units do not price
    /// the subscription at all.
    /// </summary>
    /// <remarks>
    /// Taken from the same calculation the charge comes from, one step earlier: after the band, the
    /// promotion and the combination policy, but before tax is added to the whole. Divided out of
    /// the tax-inclusive total instead, a 5% band on a taxed price reported a unit costing
    /// <em>more</em> than the undiscounted list price.
    /// <para>
    /// Null for a flat fee, so a caller cannot print the plan's whole price as the cost of each of
    /// something it tracks for free.
    /// </para>
    /// </remarks>
    private static long? EffectiveUnitAmount(SubscriptionDetail atTarget, DateTime nowUtc)
    {
        var units = QuantityDiscountCalculator.PricedUnits(atTarget.Price, atTarget.QuantityItems);

        if (units <= 0)
        {
            return null;
        }

        // The pre-tax figure behind the same renewal amount, so the two agree to the currency's
        // last unit once tax is added back.
        var beforeTax = SubscriptionAmountCalculator.DiscountedAmountMinor(
            atTarget.Plan,
            atTarget.Discount,
            atTarget.Price,
            atTarget.QuantityItems,
            atTarget.DiscountPeriodsApplied,
            nowUtc);

        return (long)Math.Round((decimal)beforeTax.AmountMinor / units, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// The subscription as it would stand at the target quantities, for pricing only. Never
    /// persisted — a shallow copy is enough because only the quantities differ.
    /// </summary>
    private static SubscriptionDetail CloneAtQuantities(
        SubscriptionDetail subscription,
        List<SubscriptionQuantityItem> target) => new()
    {
        ItemId = subscription.ItemId,
        TenantId = subscription.TenantId,
        OrganizationId = subscription.OrganizationId,
        Status = subscription.Status,
        Plan = subscription.Plan,
        Price = subscription.Price,
        QuantityItems = target,
        CurrencyCode = subscription.CurrencyCode,
        Discount = subscription.Discount,
        DiscountPeriodsApplied = subscription.DiscountPeriodsApplied,
        // Deliberately not the credit balance: a renewal quote is what the period costs, and
        // banked credit is settled against it separately.
        CreditBalanceMinor = 0
    };



    private static SubscriptionOperationResult<QuantityChangeResponse> VersionConflict(
        string correlationId) =>
        Failure(
            PaymentFailureKind.Conflict,
            "subscription_version_conflict",
            "The subscription changed while this request was in flight. Re-read and try again.",
            correlationId);

    private static SubscriptionOperationResult<QuantityChangeResponse> Failure(
        PaymentFailureKind kind,
        string code,
        string message,
        string correlationId) =>
        SubscriptionOperationResult<QuantityChangeResponse>.Failure(kind, code, message, correlationId);
}
