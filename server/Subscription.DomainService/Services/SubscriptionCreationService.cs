using FluentValidation;
using Microsoft.Extensions.Logging;
using Payment.DomainService.Enums;
using Payment.DomainService.Utilities;
using Subscription.DomainService.Entities;
using Subscription.DomainService.Enums;
using Subscription.DomainService.Repositories;
using Subscription.DomainService.Scheduling;
using Subscription.DomainService.Requests;
using Subscription.DomainService.Responses;
using Subscription.DomainService.Utilities;

namespace Subscription.DomainService.Services;

/// <summary>
/// Turns a chosen plan and price into a stored subscription.
/// </summary>
public sealed class SubscriptionCreationService : ISubscriptionCreationService
{
    private const string StripeProvider = PaymentConstants.StripeProvider;

    private readonly ISubscriptionCatalogueRepository _catalogue;
    private readonly ISubscriptionRepository _subscriptions;
    private readonly ISubscriptionDiscountRepository _discounts;
    private readonly IBillingAccountRepository _billingAccounts;
    private readonly IValidator<CreateSubscriptionRequest> _validator;
    private readonly ILogger<SubscriptionCreationService> _logger;
    private readonly ISubscriptionWorkScheduler? _scheduler;
    private readonly TimeProvider _time;

    public SubscriptionCreationService(
        ISubscriptionCatalogueRepository catalogue,
        ISubscriptionRepository subscriptions,
        ISubscriptionDiscountRepository discounts,
        IBillingAccountRepository billingAccounts,
        IValidator<CreateSubscriptionRequest> validator,
        ILogger<SubscriptionCreationService> logger,
        TimeProvider? time = null,
        ISubscriptionWorkScheduler? scheduler = null,
        ISubscriptionBillingProfileGuard? billingProfile = null,
        ICampaignRedemptionRepository? redemptions = null,
        ISubscriptionMerchantProfileService? merchantProfile = null,
        ISubscriptionPaymentProviderReadinessService? readiness = null,
        ISubscriptionTenantRoster? roster = null,
        ITrialUsageRepository? trialUsages = null,
        IMemberDirectory? directory = null)
    {
        _directory = directory;
        _roster = roster;
        _trialUsages = trialUsages;
        _catalogue = catalogue;
        _subscriptions = subscriptions;
        _discounts = discounts;
        _billingAccounts = billingAccounts;
        _validator = validator;
        _logger = logger;
        _scheduler = scheduler;
        _billingProfile = billingProfile;
        _redemptions = redemptions;
        _merchantProfile = merchantProfile;
        _readiness = readiness;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// Optional the way <see cref="_billingProfile"/> is: absent, every subscription this tenant
    /// creates resolves to Stripe -- the same answer a tenant that has never saved a merchant
    /// profile gets from <see cref="ISubscriptionMerchantProfileService.ResolveProviderNameAsync"/>
    /// itself, so a test or host that never wires this dependency sees no behavior change.
    /// </summary>
    private readonly ISubscriptionMerchantProfileService? _merchantProfile;

    /// <summary>
    /// Optional for the same reason <see cref="_merchantProfile"/> is. Absent, the readiness gate
    /// below is simply not enforced -- safe only because it is additive: nothing about routing an
    /// existing subscription depends on it, and every caller that wires <see cref="_merchantProfile"/>
    /// for a real host wires this alongside it.
    /// </summary>
    private readonly ISubscriptionPaymentProviderReadinessService? _readiness;

    /// <summary>
    /// Optional so existing callers compile unchanged. Absent, the tenant is not recorded and the
    /// repair sweep can still find it through the work queue -- but only while it has a row there.
    /// </summary>
    private readonly ISubscriptionTenantRoster? _roster;

    /// <summary>
    /// Optional so existing callers compile unchanged. Absent, the one-trial-per-plan rule is simply
    /// not enforced — every signup gets the plan's trial, which is what every subscription created
    /// before the rule existed got. Every real host wires it.
    /// </summary>
    private readonly ITrialUsageRepository? _trialUsages;

    /// <summary>
    /// Optional so existing callers compile unchanged. Absent, the subscription records no
    /// organization name and its documents print the organization id instead.
    /// </summary>
    /// <remarks>
    /// Asked here because this is the only point the buyer's token is in hand. The documents are
    /// issued later by the worker, which has no caller to ask IAM on behalf of.
    /// </remarks>
    private readonly IMemberDirectory? _directory;

    /// <summary>
    /// Optional the way <see cref="_scheduler"/> and <see cref="_billingProfile"/> are: a great
    /// many existing tests construct this service without one, and a subscription request that
    /// names no campaign discount never touches it. Absent, a campaign discount code is refused
    /// with <c>subscription_discount_reservation_conflict</c> rather than granted without ever
    /// having reserved it — the same fail-closed choice <see cref="_billingProfile"/>'s own doc
    /// comment makes for the opposite direction (absent there means the requirement is simply not
    /// enforced, which is safe only because nothing there can be redeemed twice).
    /// </summary>
    private readonly ICampaignRedemptionRepository? _redemptions;

    /// <summary>
    /// Whether there is anybody to address this organization's invoices to.
    /// </summary>
    /// <remarks>
    /// Optional so existing callers compile unchanged; where it is absent the requirement is simply
    /// not enforced, which is the same outcome as turning it off in configuration.
    /// </remarks>
    private readonly ISubscriptionBillingProfileGuard? _billingProfile;

    public Task<SubscriptionOperationResult<SubscriptionDetail>> CreateAsync(
        CreateSubscriptionRequest request,
        SubscriptionContext context,
        string correlationId,
        CancellationToken cancellationToken,
        bool offline = false) =>
        CreateCoreAsync(request, context, offline, correlationId, cancellationToken);

    /// <param name="offline">
    /// Whether the subscription is billed by invoice outside Utilities; false for every card subscriber.
    /// </param>
    private async Task<SubscriptionOperationResult<SubscriptionDetail>> CreateCoreAsync(
        CreateSubscriptionRequest request,
        SubscriptionContext context,
        bool offline,
        string correlationId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        var invalid = await SubscriptionValidation
            .CheckAsync<CreateSubscriptionRequest, SubscriptionDetail>(
                _validator,
                request,
                "subscription_request_invalid",
                "The subscription request is invalid.",
                correlationId,
                cancellationToken);

        if (invalid is not null)
        {
            return invalid;
        }

        var terms = await ResolveTermsAsync(request, context, correlationId, cancellationToken);

        if (!terms.IsSuccess)
        {
            return terms.ToFailure<SubscriptionDetail>();
        }

        var (plan, price) = terms.Value;

        var profileMissing = await MissingBillingProfileFieldsAsync(
            context,
            plan,
            price,
            preview: false,
            offline: offline,
            cancellationToken);

        if (profileMissing.Count > 0)
        {
            // Refused before anything is charged, which is the only moment refusing is free. Once the
            // money has moved the invoice is owed whatever the profile says, and it will be addressed
            // to an organization id — see the issuer's subscriber snapshot.
            return Failure(
                PaymentFailureKind.Validation,
                "subscription_billing_profile_incomplete",
                "This organization's billing profile is missing details an invoice must carry. " +
                    "Complete it before starting a paid subscription.",
                correlationId,
                new Dictionary<string, string[]>
                {
                    ["BillingProfile"] = [.. profileMissing]
                });
        }

        var built = await BuildSubscriptionAsync(
            request, context, plan, price, preview: false, offline, correlationId, cancellationToken);

        if (!built.Result.IsSuccess)
        {
            return built.Result;
        }

        var subscription = built.Result.Value!;

        // Before the subscription exists, never after: the repair sweep visits only rostered
        // tenants, so a subscription persisted for a tenant this failed to record would be one no
        // sweep ever repairs. Failing here refuses the subscribe while nothing has been written;
        // recording a tenant whose create then fails costs only an extra tenant on the roster.
        if (_roster is not null)
        {
            await _roster.RecordAsync(context.TenantId, cancellationToken);
        }

        if (!await _subscriptions.TryCreateAsync(subscription, cancellationToken))
        {
            // A campaign discount turns this ordinary conflict into a possible crash-window
            // retry: a prior attempt for this organization may already have persisted its own
            // subscription and died before finishing that subscription's own reservation. Rather
            // than reporting a hard conflict on every retry of a genuinely half-finished attempt,
            // recognise it and complete the missing reservation on the subscription that already
            // exists.
            if (subscription.Discount is { Campaign.Kind: not CampaignKind.Standard })
            {
                var recovered = await TryRecoverIncompleteReservationAsync(
                    context, subscription.Discount, correlationId, cancellationToken);
                if (recovered is not null)
                {
                    return recovered;
                }
            }

            return Failure(
                PaymentFailureKind.Conflict,
                "subscription_already_active",
                "This organization already has a live subscription.",
                correlationId);
        }

        // Before the campaign, so a lost race is refused before anything else is claimed. A campaign
        // refused after this leaves the trial claim behind a subscription that never started, which
        // the next signup's TrialAlreadyClaimedAsync gives back.
        if (subscription.Trial is not null &&
            plan.OneTrialPerPlan &&
            _trialUsages is not null &&
            TrialUsage.For(subscription, plan.SubscriberScope, plan.Code, _time.GetUtcNow().UtcDateTime)
                is { } claim &&
            !await _trialUsages.TryReserveAsync(claim, cancellationToken))
        {
            // A second signup for the same trial got here first, between this one's eligibility
            // check and its insert. Asking again quotes the plan without its trial.
            await ExpireUnreservableAsync(subscription, cancellationToken);
            return Failure(
                PaymentFailureKind.Conflict,
                "subscription_trial_already_used",
                "This plan's trial has already been used. Subscribe again to continue without it.",
                correlationId);
        }

        if (subscription.Discount is { Campaign.Kind: not CampaignKind.Standard } campaignDiscount)
        {
            var reserved = await ReserveCampaignAsync(
                context, subscription, campaignDiscount, correlationId, cancellationToken);

            if (!reserved.IsSuccess)
            {
                return reserved;
            }
        }

        _logger.LogInformation(
            "Subscription created TenantId={TenantId} OrganizationHash={OrganizationHash} " +
            "SubscriptionId={SubscriptionId} Plan={Plan} Status={Status} CorrelationId={CorrelationId}",
            PaymentLogValue.Id(context.TenantId),
            PaymentLogValue.Hash(context.OrganizationId),
            PaymentLogValue.Id(subscription.ItemId),
            PaymentLogValue.Label(plan.Code),
            PaymentLogValue.Label(subscription.Status.ToString()),
            correlationId);

        LogDiscountsApplied(subscription, correlationId);

        // A first charge that is never paid has to be noticed by something. Announced here rather
        // than discovered by a roster pass, and best effort inside the scheduler: a subscription
        // that exists must not be reported as failed because its recovery could not be booked.
        if (_scheduler is not null && subscription.Status == SubscriptionStatus.Incomplete)
        {
            await _scheduler.ScheduleActivationRecoveryAsync(subscription, cancellationToken);
        }

        return SubscriptionOperationResult<SubscriptionDetail>.Success(
            subscription,
            correlationId);
    }

    public async Task<SubscriptionOperationResult<SubscriptionPreviewResponse>> PreviewAsync(
        CreateSubscriptionRequest request,
        SubscriptionContext context,
        string correlationId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        var invalid = await SubscriptionValidation
            .CheckAsync<CreateSubscriptionRequest, SubscriptionPreviewResponse>(
                _validator,
                request,
                "subscription_request_invalid",
                "The subscription request is invalid.",
                correlationId,
                cancellationToken);

        if (invalid is not null)
        {
            return invalid;
        }

        var terms = await ResolveTermsAsync(request, context, correlationId, cancellationToken);

        if (!terms.IsSuccess)
        {
            return terms.ToFailure<SubscriptionPreviewResponse>();
        }

        var (plan, price) = terms.Value;

        // Not a failure here, unlike CreateAsync: the price is worth showing even to an
        // organization that still owes its profile, so the missing fields become a blocker
        // alongside the figures rather than the only thing reported.
        var profileMissing = await MissingBillingProfileFieldsAsync(
            context,
            plan,
            price,
            preview: true,
            offline: false,
            cancellationToken);

        var built = await BuildSubscriptionAsync(
            request, context, plan, price, preview: true, offline: false, correlationId, cancellationToken);

        if (!built.Result.IsSuccess)
        {
            return built.Result.ToFailure<SubscriptionPreviewResponse>();
        }

        var subscription = built.Result.Value!;
        var blockers = new List<SubscriptionPreviewBlockerResponse>();

        if (profileMissing.Count > 0)
        {
            blockers.Add(new SubscriptionPreviewBlockerResponse
            {
                Code = "subscription_billing_profile_incomplete",
                Message = "This organization's billing profile is missing details an invoice must " +
                    "carry. Complete it before starting a paid subscription.",
                Fields = new Dictionary<string, string[]>
                {
                    ["BillingProfile"] = [.. profileMissing]
                }
            });
        }

        // The same condition TryCreateAsync's unique index would refuse a real signup for — read
        // rather than attempted, since a preview writes nothing to conflict on. Both reservation
        // statuses matter: an Incomplete checkout left over from an abandoned attempt blocks a new
        // one exactly as a Live subscription does.
        //
        // Only for an organization-wise plan, which is all that index covers. Both reads answer for
        // the organization's own subscription, and a user-wise one is held beside it — several to an
        // organization — so quoting it as blocked refused a signup the create would have accepted.
        if (plan.SubscriberScope != SubscriberScope.User)
        {
            var liveTask = _subscriptions.GetLiveAsync(
                context.TenantId, context.OrganizationId, _time.GetUtcNow().UtcDateTime,
                cancellationToken);
            var incompleteTask = _subscriptions.GetIncompleteAsync(
                context.TenantId, context.OrganizationId, cancellationToken);

            await Task.WhenAll(liveTask, incompleteTask);

            if (liveTask.Result is not null || incompleteTask.Result is not null)
            {
                blockers.Add(new SubscriptionPreviewBlockerResponse
                {
                    Code = "subscription_already_active",
                    Message = "This organization already has a live subscription."
                });
            }
        }

        return SubscriptionOperationResult<SubscriptionPreviewResponse>.Success(
            BuildPreviewResponse(
                subscription,
                built.StubCharge,
                blockers,
                request.TimeZoneId,
                trialAlreadyUsed: TrialDurationNormalizer.HasTrial(plan) && subscription.Trial is null),
            correlationId);
    }

    public async Task<SubscriptionOperationResult<SubscriptionDiscountPreviewResponse>> PreviewDiscountAsync(
        CreateSubscriptionRequest request,
        SubscriptionContext context,
        string correlationId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        var requestedCode = request.DiscountCode?.Trim().ToLowerInvariant();
        var discounted = await PreviewAsync(request, context, correlationId, cancellationToken);

        if (discounted.IsSuccess && !string.IsNullOrWhiteSpace(requestedCode))
        {
            var catalogueDiscount = await _discounts.FindActiveByCodeAsync(
                context.TenantId, context.OrganizationId, requestedCode, cancellationToken);

            if (catalogueDiscount is { Campaign.OneUsePerOrganization: true } &&
                _redemptions is not null &&
                await _redemptions.FindActiveForOrganizationAsync(
                    context.TenantId, context.OrganizationId, catalogueDiscount.ItemId,
                    cancellationToken) is not null)
            {
                return await StandardQuoteAsync(
                    request, context, "AlreadyRedeemed", "subscription_discount_already_redeemed",
                    "This organization has already redeemed this campaign.", correlationId,
                    cancellationToken);
            }

            return SubscriptionOperationResult<SubscriptionDiscountPreviewResponse>.Success(
                new SubscriptionDiscountPreviewResponse
                {
                    Status = "Applied",
                    Quote = discounted.Value!
                },
                correlationId);
        }

        if (discounted.IsSuccess)
        {
            return SubscriptionOperationResult<SubscriptionDiscountPreviewResponse>.Success(
                new SubscriptionDiscountPreviewResponse
                {
                    Status = "NotFound",
                    ReasonCode = "subscription_discount_not_found",
                    Message = "Enter a discount code to preview it.",
                    Quote = discounted.Value!
                },
                correlationId);
        }

        var status = discounted.ErrorCode switch
        {
            "subscription_discount_not_found" => "NotFound",
            "subscription_discount_not_started" => "NotStarted",
            "subscription_discount_expired" => "Expired",
            "subscription_discount_not_applicable" or
            "subscription_discount_currency_mismatch" => "NotApplicable",
            "subscription_discount_already_redeemed" => "AlreadyRedeemed",
            "subscription_discount_reservation_conflict" => "Unavailable",
            _ => null
        };

        if (status is null)
        {
            return discounted.ToFailure<SubscriptionDiscountPreviewResponse>();
        }

        return await StandardQuoteAsync(
            request, context, status, discounted.ErrorCode!, discounted.ErrorMessage,
            correlationId, cancellationToken);
    }

    private async Task<SubscriptionOperationResult<SubscriptionDiscountPreviewResponse>> StandardQuoteAsync(
        CreateSubscriptionRequest request,
        SubscriptionContext context,
        string status,
        string reasonCode,
        string? message,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var withoutCode = new CreateSubscriptionRequest
        {
            PlanCode = request.PlanCode,
            PriceId = request.PriceId,
            Quantities = [.. request.Quantities.Select(item => new SubscriptionQuantityRequest
            {
                ItemKey = item.ItemKey,
                Quantity = item.Quantity
            })],
            TimeZoneId = request.TimeZoneId,
            OrganizationId = request.OrganizationId,
            BillingEmail = request.BillingEmail,
            BillingName = request.BillingName,
            BillingLanguage = request.BillingLanguage
        };

        var standard = await PreviewAsync(
            withoutCode, context, correlationId, cancellationToken);

        return standard.IsSuccess
            ? SubscriptionOperationResult<SubscriptionDiscountPreviewResponse>.Success(
                new SubscriptionDiscountPreviewResponse
                {
                    Status = status,
                    ReasonCode = reasonCode,
                    Message = message,
                    Quote = standard.Value!
                },
                correlationId)
            : standard.ToFailure<SubscriptionDiscountPreviewResponse>();
    }

    private async Task<SubscriptionOperationResult<(Plan Plan, Price Price)>> ResolveTermsAsync(
        CreateSubscriptionRequest request,
        SubscriptionContext context,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var plan = await _catalogue.FindPlanByCodeAsync(
            context.TenantId,
            context.OrganizationId,
            request.PlanCode,
            cancellationToken);

        if (plan is null)
        {
            // Only now that no active plan resolved is the archived catalogue consulted, and only
            // to say why. Resolving both statuses together would let an organization's archived
            // plan shadow the tenant's active one of the same code and refuse a sale that should
            // have gone through — the active fallback above must stay the only thing that decides
            // what is sold.
            var archived = await _catalogue.FindArchivedPlanByCodeAsync(
                context.TenantId,
                context.OrganizationId,
                request.PlanCode,
                cancellationToken);

            return archived is null
                ? SubscriptionOperationResult<(Plan, Price)>.Failure(
                    PaymentFailureKind.NotFound,
                    "subscription_plan_not_found",
                    "The plan does not exist or is not on sale.",
                    correlationId)
                : SubscriptionOperationResult<(Plan, Price)>.Failure(
                    PaymentFailureKind.Conflict,
                    "subscription_plan_archived",
                    "This plan is archived and can no longer be sold or changed.",
                    correlationId);
        }

        var price = await _catalogue.GetPriceAsync(
            context.TenantId,
            request.PriceId,
            cancellationToken);

        if (price is null ||
            !string.Equals(price.PlanId, plan.ItemId, StringComparison.Ordinal) ||
            price.Status != CatalogueStatus.Active)
        {
            return SubscriptionOperationResult<(Plan, Price)>.Failure(
                PaymentFailureKind.NotFound,
                "subscription_price_not_found",
                "The price does not exist for this plan.",
                correlationId);
        }

        return SubscriptionOperationResult<(Plan, Price)>.Success(
            (plan, price),
            correlationId);
    }

    /// <summary>
    /// Everything <see cref="CreateAsync"/> and <see cref="PreviewAsync"/> share: resolving the
    /// discount, building the quantities and schedules, and freezing the opening charge onto an
    /// in-memory subscription. Neither caller may diverge here — a branch in this method is a
    /// chance for the two to price the same request differently.
    /// </summary>
    /// <remarks>
    /// The only place <paramref name="preview"/> changes anything is the billing account: a real
    /// signup gets or creates the durable one, a preview builds an unsaved stand-in whose id is
    /// never read for anything but the field it fills on the built subscription. Everything that
    /// decides the price runs identically either way.
    /// </remarks>
    private async Task<SubscriptionBuildOutcome> BuildSubscriptionAsync(
        CreateSubscriptionRequest request,
        SubscriptionContext context,
        Plan plan,
        Price price,
        bool preview,
        bool offline,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var discount = await ResolveDiscountAsync(request, context, plan, price, correlationId, cancellationToken);
        if (!discount.IsSuccess)
        {
            return new SubscriptionBuildOutcome(discount.ToFailure<SubscriptionDetail>(), null);
        }

        var quantities = SubscriptionQuantityBuilder.Build(request.Quantities, plan, price);

        if (quantities is null)
        {
            return new SubscriptionBuildOutcome(
                Failure(
                    PaymentFailureKind.Validation,
                    "subscription_quantity_invalid",
                    "The quantities do not match the plan's items or fall outside their bounds.",
                    correlationId),
                null);
        }

        var now = _time.GetUtcNow().UtcDateTime;

        if (!BillingLocalTime.TryFindTimeZone(request.TimeZoneId, out var timeZone))
        {
            return new SubscriptionBuildOutcome(
                Failure(
                    PaymentFailureKind.Validation,
                    "subscription_schedule_invalid",
                    "The billing schedule could not be derived from this time zone.",
                    correlationId),
                null);
        }

        // Resolve the trial once for both the frozen subscription terms and the fee schedule.
        // This keeps preview and creation on the exact same boundary. A subscriber who has already
        // had this plan's trial gets none, and from here on is an ordinary paid signup: no trial
        // means the schedule anchors on now and checkout takes the opening charge.
        var trial = await TrialAlreadyClaimedAsync(context, plan, preview, now, cancellationToken)
            ? null
            : BuildTrial(plan, now, timeZone);

        if (trial is not null &&
            SubscriptionQuantityBuilder.ExceedsTrialMaximum(plan.QuantityItems, quantities, held: null))
        {
            return new SubscriptionBuildOutcome(
                Failure(
                    PaymentFailureKind.Validation,
                    "subscription_trial_quantity_exceeded",
                    "The trial does not cover this many units. Choose fewer to start the trial.",
                    correlationId),
                null);
        }

        // A calendar-aligned price anchors on the first of the month rather than on this instant;
        // every later boundary then derives from that anchor exactly as an anniversary one does.
        // The usage schedule is never realigned — metering keeps the plan's own independent
        // cadence, which is the whole reason it is a separate schedule.
        var calendarAligned = CalendarBillingAlignment.IsCalendarAligned(
            price.BillingAlignment,
            price.Interval,
            price.IntervalCount,
            price.CalendarStubBaseUnitAmountMinor);

        // Spec 008. Checked after the trial is resolved, because a buyer who already used the trial
        // gets none and may then prepay.
        var prepaidPeriods = request.PrepaidPeriods ?? 1;

        if (prepaidPeriods > 1 &&
            (trial is not null || prepaidPeriods > (price.MaxPrepaidPeriods ?? 1)))
        {
            return new SubscriptionBuildOutcome(
                Failure(
                    PaymentFailureKind.Validation,
                    "subscription_prepaid_periods_unavailable",
                    trial is not null
                        ? "A signup that starts with a trial cannot pay for several periods upfront."
                        : "This price cannot be paid for that many periods upfront.",
                    correlationId),
                null);
        }

        // A trial defers the first paid period to the day it ends, and for a yearly price that day
        // decides the whole annual cycle: a 25 August signup on a trial running to 20 September
        // starts its year on 1 October, not 1 September. The trial's end is known here, so the
        // schedule is anchored on it rather than corrected later — every boundary derives from the
        // anchor, and one anchored a month early stays a month early forever.
        //
        // Both trial modes, now that neither charges at signup. Anchoring a card-required trial at
        // "now" was right only while it paid for its first period on day one.
        var scheduleAnchorUtc = trial is not null
            ? trial.EndsAtUtc
            : now;

        var feeScheduleBuilt = calendarAligned
            ? CalendarBillingAlignment.TryCreateSchedule(
                price.Interval, scheduleAnchorUtc, request.TimeZoneId, out var feeSchedule)
            : BillingPeriodCalculator.TryCreateSchedule(
                price.Interval,
                price.IntervalCount,
                scheduleAnchorUtc,
                request.TimeZoneId,
                out feeSchedule);

        if (!feeScheduleBuilt ||
            !BillingPeriodCalculator.TryCreateSchedule(
                plan.UsageInterval,
                plan.UsageIntervalCount,
                now,
                request.TimeZoneId,
                out var usageSchedule))
        {
            return new SubscriptionBuildOutcome(
                Failure(
                    PaymentFailureKind.Validation,
                    "subscription_schedule_invalid",
                    "The billing schedule could not be derived from this time zone.",
                    correlationId),
                null);
        }

        // A preview writes nothing: reconciling inserts or updates a durable billing account, which a
        // quote nobody has confirmed must not leave behind. Only the id is read from it below, and
        // it plays no part in the price — an unsaved stand-in serves exactly as well.
        var contact = preview
            ? default
            : await BillingContactAsync(request, context, cancellationToken);

        // The merchant profile's own selection, resolved once here rather than trusted from any
        // caller input -- CreateSubscriptionRequest carries no provider field, deliberately, so a
        // subscriber can never choose which provider their own money moves through. Both branches
        // resolve the same name: a preview's stand-in account only ever fills the field it is read
        // for, never anything that decides the price.
        var providerName = _merchantProfile is not null
            ? await _merchantProfile.ResolveProviderNameAsync(context.TenantId, cancellationToken)
            : StripeProvider;

        // Run for a preview too, not only real creation: the plan asks preview to reflect
        // exactly what Subscribe would do, and a provider that cannot take a charge is not a
        // valid purchase to preview -- reporting it only once the customer presses Subscribe
        // means the preview lied about being purchasable. Preview still writes nothing; this
        // only decides whether to fail, never what to persist.
        SubscriptionPaymentProviderReadinessResult? readinessResult = null;

        // An offline subscription never reaches a provider, so a tenant whose card configuration is
        // broken can still put a contract customer on a plan. Its billing account is pinned to no
        // configuration, which is what keeps any later card path from finding one to charge.
        if (_readiness is not null && !offline)
        {
            readinessResult = await _readiness.CheckAsync(
                context.TenantId, context.OrganizationId, providerName, cancellationToken);

            if (readinessResult.Readiness != SubscriptionPaymentProviderReadiness.Ready)
            {
                return new SubscriptionBuildOutcome(
                    Failure(
                        PaymentFailureKind.Validation,
                        ReadinessErrorCode(readinessResult.Readiness),
                        "This tenant's selected payment provider is not ready to take a charge. " +
                            "An administrator needs to fix its configuration before a new " +
                            "subscription can be created.",
                        correlationId),
                    null);
            }
        }

        // The organization scope readiness actually resolved the configuration from -- not
        // necessarily the subscriber's own; a tenant-wide or console-level configuration
        // resolves under a different organization. Frozen onto the billing account now, before
        // any money moves, so checkout charges through the exact configuration that just passed
        // readiness rather than one resolved independently (and possibly differently) later. See
        // BillingAccount.ProviderOrganizationId.
        //
        // A resolved provider's own OrganizationId is read as-is, null included: null there is
        // the meaningful fact that the configuration is tenant-wide, not an absent value to
        // paper over. Falling back to context.OrganizationId only when readiness found no
        // provider at all (readiness disabled, or _readiness itself not wired up) previously
        // coerced that tenant-wide null into the subscriber's own organization every time,
        // silently discarding the one thing this field exists to record.
        var providerOrganizationId = readinessResult is not null
            ? readinessResult.Provider?.OrganizationId
            : context.OrganizationId;

        // The exact configuration row readiness resolved -- not merely the organization it
        // happens to be scoped to. Checkout compares a payment's actually-resolved provider
        // against this, never against an organization id: a tenant-level configuration (whose own
        // OrganizationId is null) answers for every organization that has none of its own, so an
        // organization-id comparison cannot distinguish "resolved the expected shared
        // configuration" from "resolved nothing at all and fell back to the caller's own scope".
        // See BillingAccount.ProviderId.
        var providerId = readinessResult?.Provider?.ItemId;

        var account = preview
            ? new BillingAccount
            {
                TenantId = context.TenantId,
                OrganizationId = context.OrganizationId,
                ProviderName = providerName,
                ProviderOrganizationId = providerOrganizationId,
                ProviderId = providerId
            }
            : await _billingAccounts.GetOrCreateAndReconcileAsync(
                new BillingAccount
                {
                    TenantId = context.TenantId,
                    OrganizationId = context.OrganizationId,
                    ProviderName = providerName,
                    ProviderOrganizationId = providerOrganizationId,
                    ProviderId = providerId,
                    BillingEmail = contact.Email,
                    BillingName = contact.Name,
                    Language = Trimmed(request.BillingLanguage)
                },
                cancellationToken);

        var subscription = BuildSubscription(
            context,
            plan,
            price,
            quantities,
            account,
            feeSchedule,
            usageSchedule,
            discount.Value,
            trial,
            now,
            correlationId);

        if (offline)
        {
            subscription.CollectionMethod = SubscriptionCollectionMethod.OfflineInvoice;
        }

        if (!preview && _directory is not null)
        {
            // Best-effort: the directory never throws, and a name IAM will not give leaves the
            // documents printing the organization id, which is what they printed before.
            subscription.OrganizationName = await _directory.FindOrganizationNameAsync(
                context.OrganizationId, cancellationToken);

            // A token with no name claim leaves the buyer captured as their bare id, and every
            // document the worker later issues for them prints "Initiated by" that id. Asked here,
            // on the buyer's own sign-in, because the worker has no token to ask with.
            if (subscription.PurchasedBy is { } buyer &&
                (string.IsNullOrWhiteSpace(buyer.Name) ||
                 string.Equals(buyer.Name, buyer.UserId, StringComparison.Ordinal)) &&
                await _directory.FindSelfAsync(cancellationToken) is { } self)
            {
                buyer.Name = self.DisplayName;
                buyer.Email ??= self.Email;
            }
        }

        if (!ApplyPeriods(subscription, now, calendarAligned, prepaidPeriods, out var stubCharge))
        {
            return new SubscriptionBuildOutcome(
                Failure(
                    PaymentFailureKind.Validation,
                    "subscription_schedule_invalid",
                    "The billing periods could not be computed for this schedule.",
                    correlationId),
                null);
        }

        return new SubscriptionBuildOutcome(
            SubscriptionOperationResult<SubscriptionDetail>.Success(subscription, correlationId),
            stubCharge);
    }

    private async Task<SubscriptionOperationResult<DiscountTerms?>> ResolveDiscountAsync(
        CreateSubscriptionRequest request,
        SubscriptionContext context,
        Plan plan,
        Price price,
        string correlationId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.DiscountCode))
            return SubscriptionOperationResult<DiscountTerms?>.Success(null, correlationId);

        var discount = await _discounts.FindActiveByCodeAsync(
            context.TenantId,
            context.OrganizationId,
            request.DiscountCode.Trim().ToLowerInvariant(),
            cancellationToken);

        if (discount is null)
            return SubscriptionOperationResult<DiscountTerms?>.Failure(
                PaymentFailureKind.NotFound,
                "subscription_discount_not_found",
                "The discount code does not exist or is retired.",
                correlationId);

        var now = _time.GetUtcNow().UtcDateTime;

        if (discount.Terms.StartsAtUtc is { } startsAt && now < startsAt)
            return SubscriptionOperationResult<DiscountTerms?>.Failure(
                PaymentFailureKind.Validation,
                "subscription_discount_not_started",
                "The discount code has not started yet.",
                correlationId);

        if (discount.Terms.ExpiresAtUtc is { } expiry && expiry <= now)
            return SubscriptionOperationResult<DiscountTerms?>.Failure(
                PaymentFailureKind.Validation,
                "subscription_discount_expired",
                "The discount code has expired.",
                correlationId);

        // The legacy expiry above and this window are deliberately separate checks rather than
        // one merged rule: ExpiresAtUtc governs a discount with no campaign at all, and reading a
        // Standard discount's absent RedeemableFromUtc/UntilUtc as "always redeemable" is exactly
        // right for it. A campaign's own window only exists once Kind is not Standard, so this
        // check has nothing to do for every discount created before campaigns did.
        if (discount.Campaign.Kind != CampaignKind.Standard)
        {
            if (discount.Campaign.RedeemableFromUtc is { } from && now < from)
                return SubscriptionOperationResult<DiscountTerms?>.Failure(
                    PaymentFailureKind.Validation,
                    "subscription_discount_not_started",
                    "This campaign has not started yet.",
                    correlationId);

            if (discount.Campaign.RedeemableUntilUtc is { } until && now >= until)
                return SubscriptionOperationResult<DiscountTerms?>.Failure(
                    PaymentFailureKind.Validation,
                    "subscription_discount_expired",
                    "This campaign has ended.",
                    correlationId);
        }

        // One rule, shared with the plan-change path, so a restriction cannot be enforced at signup
        // and forgotten the first time the subscriber moves.
        if (!SubscriptionDiscountApplicability.Permits(discount, plan.Code, price.ItemId))
            return SubscriptionOperationResult<DiscountTerms?>.Failure(
                PaymentFailureKind.Validation,
                "subscription_discount_not_applicable",
                "The discount does not apply to this plan and price.",
                correlationId);

        if (discount.Terms.Kind == DiscountKind.FixedAmount &&
            !string.Equals(discount.CurrencyCode, price.CurrencyCode, StringComparison.Ordinal))
            return SubscriptionOperationResult<DiscountTerms?>.Failure(
                PaymentFailureKind.Validation,
                "subscription_discount_currency_mismatch",
                "The fixed discount is denominated in another currency.",
                correlationId);

        var terms = discount.Terms;
        return SubscriptionOperationResult<DiscountTerms?>.Success(
            new DiscountTerms
            {
                Code = terms.Code,
                Kind = terms.Kind,
                PercentBasisPoints = terms.PercentBasisPoints,
                AmountMinor = terms.AmountMinor,
                // A free-opening-period campaign is single-period by what it is, not by what the
                // catalogue entry happens to carry: it prices one calendar month and nothing past
                // it. Forced here rather than trusted from the catalogue, so this can never apply
                // to a second renewal even if a future edit to the discount left DurationPeriods
                // unset -- the discount would otherwise take 100% off every month forever, since
                // nothing else in the pricing pipeline knows this campaign is meant to be a single
                // free month.
                //
                // A first-annual-period campaign is single-period for the same reason, on the same
                // cadence an ordinary calendar-aligned yearly promotion already relies on: forcing
                // this to 1 is exactly what an ordinary "10% off, one period" discount does on this
                // price, and the existing stub/PendingAnnualPeriod/renewal accounting already
                // expires it after one year without anything here needing to know that. Safe to
                // force unconditionally because CheckCadence already refused this campaign kind
                // against anything but a calendar-aligned yearly price, where that accounting is
                // proven correct.
                DurationPeriods = discount.Campaign.Kind
                    is CampaignKind.FreeOpeningCalendarPeriod or CampaignKind.FirstAnnualPeriod
                    ? 1
                    : terms.DurationPeriods,
                StartsAtUtc = terms.StartsAtUtc,
                ExpiresAtUtc = terms.ExpiresAtUtc,
                // Copied so the restriction outlives the redemption. A plan change re-asks the same
                // question, and it can only do so against terms that remember the answer.
                ApplicablePlanCodes = [.. discount.ApplicablePlanCodes],
                ApplicablePriceIds = [.. discount.ApplicablePriceIds],
                // The catalogue entry's identity and version, and the campaign rules accepted at
                // this exact instant -- never re-read from the catalogue later. A later edit or
                // archival of discount.ItemId must not reach into this subscription: the redemption
                // ledger keys off DiscountId and CampaignVersion below to make sure it never does.
                DiscountId = discount.ItemId,
                DiscountVersion = discount.Version,
                // When this discount was accepted into this subscription's terms -- signup, for
                // every discount alike. Distinct from CampaignRedemption's own Reserved/Redeemed
                // timestamps below, which track the ledger's authoritative state and can move
                // later than this: a campaign is Reserved now and Redeemed only at activation.
                RedeemedAtUtc = now,
                Campaign = discount.Campaign
            },
            correlationId);
    }

    /// <summary>
    /// Claims a just-persisted subscription's campaign, or undoes the subscription if it cannot.
    /// </summary>
    /// <remarks>
    /// Ordered deliberately after <see cref="ISubscriptionRepository.TryCreateAsync"/> rather than
    /// before it. Reserving first, against an id nothing has verified will ever become a real
    /// subscription, would leave an orphaned reservation blocking every future attempt for this
    /// organization and discount if the process died between the two -- with no persisted
    /// subscription left to trace it back to. Reserving after leaves the opposite, narrower
    /// failure instead: a subscription that exists but holds no reservation, which
    /// <see cref="TryRecoverIncompleteReservationAsync"/> is written to find and finish.
    /// <para>
    /// This subscription cannot be deleted -- nothing in this codebase deletes a subscription
    /// record, by design, the same reason nothing deletes a financial document. A reservation
    /// that is refused is compensated instead by expiring this one immediately, which is what
    /// frees <see cref="SubscriptionIndexDefinitions.SubscriptionReservationIndexName"/>'s
    /// per-organization slot for a genuine next attempt.
    /// </para>
    /// </remarks>
    private async Task<SubscriptionOperationResult<SubscriptionDetail>> ReserveCampaignAsync(
        SubscriptionContext context,
        SubscriptionDetail subscription,
        DiscountTerms discount,
        string correlationId,
        CancellationToken cancellationToken)
    {
        if (_redemptions is null)
        {
            // Fail closed: granting a campaign discount with nothing actually enforcing its
            // one-use rule is worse than refusing it. Every existing caller that does not name a
            // campaign discount never reaches here.
            await ExpireUnreservableAsync(subscription, cancellationToken);
            return Failure(
                PaymentFailureKind.Conflict,
                "subscription_discount_reservation_conflict",
                "This discount could not be reserved.",
                correlationId);
        }

        var outcome = await _redemptions.TryReserveAsync(
            new CampaignRedemption
            {
                TenantId = context.TenantId,
                OrganizationId = context.OrganizationId,
                DiscountId = discount.DiscountId!,
                CampaignVersion = discount.DiscountVersion,
                SubscriptionId = subscription.ItemId,
                OneUsePerOrganization = discount.Campaign.OneUsePerOrganization,
                ReservedAtUtc = _time.GetUtcNow().UtcDateTime
            },
            cancellationToken);

        if (outcome != CampaignReservationOutcome.HeldByAnotherSubscription)
        {
            return SubscriptionOperationResult<SubscriptionDetail>.Success(subscription, correlationId);
        }

        await ExpireUnreservableAsync(subscription, cancellationToken);

        return Failure(
            PaymentFailureKind.Conflict,
            "subscription_discount_already_redeemed",
            "This organization has already redeemed this campaign.",
            correlationId);
    }

    /// <summary>
    /// Recovers from the one crash window <see cref="ReserveCampaignAsync"/>'s ordering leaves
    /// open: a prior attempt for this organization persisted its subscription and then died
    /// before reserving its campaign. The organization-level unique index reports that as an
    /// ordinary <c>subscription_already_active</c> conflict, indistinguishable from a genuine
    /// second signup attempt, unless this looks specifically for the half-finished shape and
    /// finishes it.
    /// </summary>
    /// <remarks>
    /// Deliberately narrow: this only recognises the existing incomplete subscription as the same
    /// logical attempt when it names the very same discount code. A different code is a genuinely
    /// different signup this organization is not permitted to start while the first is still
    /// live, and reporting the ordinary conflict for that case is correct, not a gap.
    /// </remarks>
    private async Task<SubscriptionOperationResult<SubscriptionDetail>?> TryRecoverIncompleteReservationAsync(
        SubscriptionContext context,
        DiscountTerms attemptedDiscount,
        string correlationId,
        CancellationToken cancellationToken)
    {
        if (_redemptions is null)
        {
            return null;
        }

        var existing = await _subscriptions.GetIncompleteAsync(
            context.TenantId, context.OrganizationId, cancellationToken);

        if (existing?.Discount is not { } existingDiscount ||
            !string.Equals(existingDiscount.DiscountId, attemptedDiscount.DiscountId, StringComparison.Ordinal))
        {
            return null;
        }

        var outcome = await _redemptions.TryReserveAsync(
            new CampaignRedemption
            {
                TenantId = context.TenantId,
                OrganizationId = context.OrganizationId,
                DiscountId = existingDiscount.DiscountId!,
                CampaignVersion = existingDiscount.DiscountVersion,
                SubscriptionId = existing.ItemId,
                OneUsePerOrganization = existingDiscount.Campaign.OneUsePerOrganization,
                ReservedAtUtc = _time.GetUtcNow().UtcDateTime
            },
            cancellationToken);

        return outcome == CampaignReservationOutcome.HeldByAnotherSubscription
            ? Failure(
                PaymentFailureKind.Conflict,
                "subscription_discount_already_redeemed",
                "This organization has already redeemed this campaign.",
                correlationId)
            : SubscriptionOperationResult<SubscriptionDetail>.Success(existing, correlationId);
    }

    /// <summary>
    /// Whether this subscriber has already had, or is in the middle of claiming, this plan's trial.
    /// </summary>
    /// <remarks>
    /// A claim still at Claimed is only as good as the signup behind it. One whose signup ended
    /// without ever starting is given back here, lazily, rather than by every path that can end a
    /// signup — a crash on any of those paths would otherwise lock the subscriber out for good.
    /// A preview only reads, as everywhere else in this service.
    /// </remarks>
    private async Task<bool> TrialAlreadyClaimedAsync(
        SubscriptionContext context,
        Plan plan,
        bool preview,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (_trialUsages is null ||
            !plan.OneTrialPerPlan ||
            !TrialDurationNormalizer.HasTrial(plan) ||
            TrialUsage.SubjectOf(context.OrganizationId) is not { } subjectId)
        {
            return false;
        }

        var claim = await _trialUsages.FindActiveAsync(
            context.TenantId, plan.SubscriberScope, subjectId, plan.Code, cancellationToken);

        if (claim is null)
        {
            return false;
        }

        if (claim.State == TrialUsageState.Used)
        {
            return true;
        }

        var holder = await _subscriptions.GetByIdAsync(
            context.TenantId, claim.SubscriptionId, cancellationToken);

        if (ReservationStillHolds(holder))
        {
            return true;
        }

        if (!preview)
        {
            await _trialUsages.ReleaseAsync(context.TenantId, claim.ItemId, now, cancellationToken);
        }

        return false;
    }

    /// <summary>
    /// Whether a trial claim still at Claimed should keep blocking a new signup, judged from the
    /// subscription that made it — null when that subscription cannot be found.
    /// </summary>
    /// <remarks>
    /// Blocks while that signup can still start its trial, and once it has started — even if the
    /// subscription has since ended, since ActivatedAtUtc is never cleared. A signup that ended
    /// without starting, or one that cannot be found, gives the trial back: refusing a trial over a
    /// record nobody can see would lock the subscriber out with no way to recover.
    /// </remarks>
    public static bool ReservationStillHolds(SubscriptionDetail? holder) =>
        holder is not null &&
        (holder.Status == SubscriptionStatus.Incomplete || holder.ActivatedAtUtc is not null);

    private async Task ExpireUnreservableAsync(
        SubscriptionDetail subscription, CancellationToken cancellationToken) =>
        await _subscriptions.TryTransitionAsync(
            subscription.TenantId,
            subscription.ItemId,
            new SubscriptionTransition(SubscriptionStatus.Incomplete, SubscriptionStatus.IncompleteExpired)
            {
                EndedAtUtc = _time.GetUtcNow().UtcDateTime,
                ClearNextFeeBillingAt = true
            },
            cancellationToken);

    /// <summary>
    /// What reduced this subscription's charge, and where each reduction came from.
    /// </summary>
    /// <remarks>
    /// Money that came off has to be explainable months later, by which time the catalogue will have
    /// moved and the price may not even be on sale. Written once at signup, against the snapshot the
    /// subscription actually holds, so the record cannot disagree with what is charged. Nothing
    /// customer-identifying: the plan and the price are hashed exactly as they are everywhere else
    /// in this module, and the numbers are terms rather than personal data.
    /// </remarks>
    private void LogDiscountsApplied(SubscriptionDetail subscription, string correlationId)
    {
        var charge = SubscriptionAmountCalculator.PeriodAmountMinor(
            subscription,
            _time.GetUtcNow().UtcDateTime);

        if (charge.BuiltInDiscountMinor == 0 &&
            charge.PromotionalDiscountMinor == 0 &&
            subscription.Price.AutomaticDiscountBasisPoints is null or 0)
        {
            // Nothing came off, so there is nothing to explain. A line here would be noise on the
            // overwhelming majority of subscriptions.
            return;
        }

        _logger.LogInformation(
            "Subscription discounts applied SubscriptionId={SubscriptionId} "
                + "PriceHash={PriceHash} AutomaticBasisPoints={AutomaticBasisPoints} "
                + "Combination={Combination} PromotionPolicy={PromotionPolicy} "
                + "PromotionCode={PromotionCode} GrossMinor={GrossMinor} "
                + "BuiltInDiscountMinor={BuiltInDiscountMinor} "
                + "PromotionalDiscountMinor={PromotionalDiscountMinor} "
                + "CorrelationId={CorrelationId}",
            PaymentLogValue.Id(subscription.ItemId),
            PaymentLogValue.Hash(subscription.Price.PriceId),
            subscription.Price.AutomaticDiscountBasisPoints ?? 0,
            PaymentLogValue.Label(
                SubscriptionDiscountPresentation.Describe(subscription.Price) ?? "None"),
            PaymentLogValue.Label(
                subscription.Plan.QuantityDiscountCombinationPolicy.ToString()),
            PaymentLogValue.Label(subscription.Discount?.Code ?? "None"),
            charge.GrossAmountMinor,
            charge.BuiltInDiscountMinor,
            charge.PromotionalDiscountMinor,
            correlationId);
    }

    private static SubscriptionDetail BuildSubscription(
        SubscriptionContext context,
        Plan plan,
        Price price,
        List<SubscriptionQuantityItem> quantities,
        BillingAccount account,
        BillingSchedule feeSchedule,
        BillingSchedule usageSchedule,
        DiscountTerms? discount,
        TrialTerms? trial,
        DateTime now,
        string correlationId)
    {
        var subscriptionId = Guid.NewGuid().ToString();

        return new SubscriptionDetail
        {
            ItemId = subscriptionId,
            TenantId = context.TenantId,
            OrganizationId = context.OrganizationId,
            PurchasedBy = SubscriptionDocumentSourceFactory.ActorOf(
                context.UserId, context.UserName, context.UserEmail),
            BillingAccountId = account.ItemId,
            Status = SubscriptionStatus.Incomplete,
            CurrencyCode = price.CurrencyCode,
            Plan = SubscriptionSnapshotBuilder.SnapshotOf(plan),
            Price = SubscriptionSnapshotBuilder.SnapshotOf(price),
            QuantityItems = quantities,
            FeeSchedule = feeSchedule,
            UsageSchedule = usageSchedule,
            Discount = discount,
            Trial = trial,
            OrderId = SubscriptionConstants.OrderIdFor(subscriptionId),
            CorrelationId = correlationId,
            CreatedAtUtc = now,
            LastUpdatedDateUtc = now
        };
    }

    /// <summary>
    /// Resolves this plan's trial, in the subscription's own time zone, into the frozen terms a
    /// later catalogue edit can no longer move.
    /// </summary>
    private static TrialTerms? BuildTrial(Plan plan, DateTime now, TimeZoneInfo timeZone)
    {
        if (!TrialDurationNormalizer.HasTrial(plan))
        {
            return null;
        }

        var count = TrialDurationNormalizer.EffectiveCount(plan);
        var endsAtUtc = TrialDurationResolver.ResolveEndUtc(now, timeZone, plan.TrialDurationKind, count);

        return new TrialTerms
        {
            StartsAtUtc = now,
            EndsAtUtc = endsAtUtc,
            DurationKind = plan.TrialDurationKind,
            DurationCount = count,
            RequiresPaymentMethod = plan.TrialRequiresPaymentMethod,
            Grants = plan.TrialGrants
                .Select(grant => new TrialMeterGrant
                {
                    MeterKey = grant.MeterKey,
                    IncludedQuantity = grant.IncludedQuantity
                })
                .ToList()
        };
    }

    /// <summary>
    /// Freezes the opening period's dates and charge onto the subscription.
    /// </summary>
    /// <remarks>
    /// <paramref name="stubCharge"/> is the exact <see cref="PeriodCharge"/> the opening-period
    /// branch below computed to fill <see cref="SubscriptionDetail.InitialChargeAmountMinor"/> —
    /// null when that branch never ran, which is only the card-free trial. The purchase preview
    /// reads it back out rather than recomputing anything, so its subtotal and tax cannot drift
    /// from the figure this method actually froze.
    /// </remarks>
    private static bool ApplyPeriods(
        SubscriptionDetail subscription,
        DateTime now,
        bool calendarAligned,
        int prepaidPeriods,
        out PeriodCharge? stubCharge)
    {
        stubCharge = null;

        if (!BillingPeriodCalculator.TryGetPeriod(
                subscription.FeeSchedule,
                now,
                out var feePeriod) ||
            !BillingPeriodCalculator.TryGetPeriod(
                subscription.UsageSchedule,
                now,
                out var usagePeriod))
        {
            return false;
        }

        var fraction = default(BillingDayFraction);

        if (calendarAligned)
        {
            if (!CalendarBillingAlignment.TryResolveFirstPeriod(
                    now,
                    subscription.FeeSchedule.TimeZoneId,
                    out var first))
            {
                return false;
            }

            // The stub, not the whole period the schedule derives. A subscriber joining on the
            // 25th is entitled from the 25th and pays from the 25th; the derived period starting
            // on the 1st is time they were not here for.
            //
            // Only when there *is* a stub. A signup on the local first opens a whole period at the
            // price's own cadence — a month for a monthly price, a year for a yearly one — and the
            // derived period already says so. Overriding it here would cut an annual subscription
            // down to its first month.
            if (first.IsProrated)
            {
                feePeriod = feePeriod with
                {
                    StartUtc = first.StartUtc,
                    EndUtc = first.EndUtc
                };
            }

            fraction = BillingDayFraction.Of(first);
        }

        // A calendar-aligned yearly subscription that opens mid-month has bought two things: the
        // stub, and the year that starts on the first. The year is priced and frozen here even
        // though it may not be collected until its boundary — what the subscriber was quoted is
        // what settles, whichever of the two timings the price is on.
        //
        // A trial is the exception, for the same reason its stub is: which month the trial ends in
        // decides both. A signup on 25 August whose trial runs to 20 September owes a 20–30
        // September stub and a year starting 1 October, and a year frozen today would say 1
        // September. It is priced at conversion instead, atomically with the stub it follows.
        //
        // Either trial mode. This excluded only card-free trials while a card-required one paid for
        // its first period on the day it signed up; now that neither pays anything at signup, a
        // year frozen here would be frozen against the wrong month for both.
        var annual = fraction.IsPartial && subscription.Trial is null
            ? BuildPendingAnnualPeriod(subscription, feePeriod.EndUtc, now)
            : null;

        // Spec 008: a prepaid term collects everything at checkout, its first year included,
        // whatever the price says about collecting the year at its boundary.
        if (annual is not null && prepaidPeriods > 1)
        {
            annual.CollectedWithCheckout = true;
        }

        subscription.PendingAnnualPeriod = annual;

        // A card-free trial charges nothing now, and what its first paid period will cost depends
        // on when the trial ends — a date that is not this one. Every initial-charge field is left
        // unset rather than filled in from today, because a stored 26/31 that the eventual charge
        // contradicts is worse than an absent one: it reads as a charge that was made.
        //
        // Everything else freezes here, while the terms are the ones the customer is being quoted.
        // A checkout paid tomorrow, resumed next week, or recovered by a sweep settles these
        // figures and not freshly derived ones — a stub priced by the day would otherwise shrink
        // underneath a customer who left the page open overnight.
        // No trial freezes an opening charge, because no trial has one. This field also carries a
        // second meaning the renewal path depends on: a trial with it still unset is one that has
        // not converted. Freezing a figure here for a card-required trial would both invent a
        // charge nobody takes and permanently hide the conversion from TryResolveTrialConversion.
        if (subscription.Trial is null)
        {
            // Ordinary promotional codes belong to the year, not to the days before it. A
            // FirstAnnualPeriod campaign and a code that replaces the price's own discount are the
            // exceptions (see SubscriptionDiscountPeriodAccounting.StubTakesCode), while accounting
            // below ensures the stub does not consume the annual benefit.
            var charge = SubscriptionAmountCalculator.FirstPeriodCharge(
                subscription,
                fraction,
                now,
                includePromotionalDiscount:
                    annual is null ||
                    SubscriptionDiscountPeriodAccounting.StubTakesCode(subscription.Discount));

            stubCharge = charge;

            subscription.InitialChargeAmountMinor = annual is { CollectedWithCheckout: true }
                ? charge.AmountMinor + annual.AmountMinor
                : charge.AmountMinor;
            subscription.InitialChargeDiscountApplied =
                charge.DiscountApplied ||
                annual is { CollectedWithCheckout: true, DiscountApplied: true };
            subscription.InitialChargeProrated = fraction.IsPartial;
            subscription.ProrationDays = fraction.IsPartial ? fraction.CoveredDays : null;
            subscription.ProrationTotalDays = fraction.IsPartial ? fraction.TotalDays : null;

            // Spec 008: the whole periods the opening charge above does not already cover, added
            // to the same charge. A calendar stub stays in front of them: "5 years" is the days to
            // the first plus five whole years.
            if (prepaidPeriods > 1)
            {
                subscription.PrepaidPeriods = prepaidPeriods;

                var extra = SubscriptionAmountCalculator.PrepaidExtraCharge(
                    subscription,
                    fraction.IsPartial,
                    annual,
                    annual?.DiscountApplied ?? charge.DiscountApplied,
                    now);
                var termEndUtc = annual?.EndUtc ?? feePeriod.EndUtc;

                for (var period = 0; period < extra.Periods; period++)
                {
                    if (!BillingPeriodCalculator.TryGetPeriod(
                            subscription.FeeSchedule, termEndUtc, out var next))
                    {
                        return false;
                    }

                    termEndUtc = next.EndUtc;
                }

                stubCharge = SubscriptionAmountCalculator.Combine(charge, extra.Charge);
                subscription.InitialChargeAmountMinor += extra.Charge.AmountMinor;
                subscription.InitialChargeDiscountApplied |= extra.Charge.DiscountApplied;
                subscription.PrepaidDiscountPeriods = extra.DiscountedPeriods;
                subscription.PrepaidThroughUtc = termEndUtc;
            }
        }

        subscription.CurrentPeriodStartUtc = feePeriod.StartUtc;
        subscription.CurrentPeriodEndUtc = feePeriod.EndUtc;

        // Only a card-free trial defers the first fee to the day it ends, because only that
        // one starts without taking payment — which is now every trial, whether or not it asked
        // for a card. This used to bill a card-required trial at its first period's end instead,
        // because that period had already been paid for at signup and billing again on the trial's
        // last day would have taken the same money twice. Card setup removed the charge, and with
        // it the reason: billing at the period end would now charge a subscriber in the middle of
        // a trial that is supposed to be free — on a calendar-aligned monthly price, the opening
        // stub ends on the 1st, which for a trial running past it is days early.
        //
        // This condition deliberately mirrors the one SubscriptionCheckoutService uses to decide
        // whether to charge at all.
        subscription.NextFeeBillingAtUtc =
            subscription.Trial is { } trial
                ? trial.EndsAtUtc
                : feePeriod.EndUtc;
        subscription.CurrentUsagePeriodStartUtc = usagePeriod.StartUtc;
        subscription.CurrentUsagePeriodEndUtc = usagePeriod.EndUtc;
        subscription.NextUsageBillingAtUtc = usagePeriod.EndUtc;

        return true;
    }

    /// <summary>
    /// The year a mid-month calendar-aligned yearly signup has bought but not yet started.
    /// </summary>
    /// <remarks>
    /// Null for everything else, including a monthly calendar price — whose stub is followed by
    /// another month of the same price, not by a separate term that has to be remembered. Shared
    /// with the renewal service, which builds the same record when a card-free trial converts.
    /// <para>
    /// Priced at the full annual amount with the subscriber's promotional code applied, because the
    /// code applies to the year. Frozen here and never recalculated: the boundary is a month away,
    /// and a charge that re-derived its own amount could take a different sum than the one quoted.
    /// </para>
    /// </remarks>
    internal static PendingAnnualPeriod? BuildPendingAnnualPeriod(
        SubscriptionDetail subscription,
        DateTime annualStartUtc,
        DateTime now)
    {
        if (!CalendarBillingAlignment.IsCalendarAligned(subscription.Price) ||
            !CalendarBillingAlignment.NeedsStubBasePrice(
                subscription.Price.Interval,
                subscription.Price.IntervalCount) ||
            !BillingPeriodCalculator.TryGetPeriod(
                subscription.FeeSchedule,
                annualStartUtc,
                out var annualPeriod))
        {
            return null;
        }

        // The whole year, undiminished by any day fraction — the stub covered the days before it.
        var charge = SubscriptionAmountCalculator.FirstPeriodCharge(subscription, default, now);

        return new PendingAnnualPeriod
        {
            StartUtc = annualPeriod.StartUtc,
            EndUtc = annualPeriod.EndUtc,
            AmountMinor = charge.AmountMinor,
            NetAmountMinor = charge.NetAmountMinor,
            TaxAmountMinor = charge.TaxAmountMinor,
            GrossAmountMinor = charge.GrossAmountMinor,
            BuiltInDiscountMinor = charge.BuiltInDiscountMinor,
            PromotionalDiscountMinor = charge.PromotionalDiscountMinor,
            DiscountApplied = charge.DiscountApplied,
            // What the price says to bill for. Whether the money arrived is a separate question,
            // answered by the activation that records the opening payment — a checkout nobody pays
            // must not leave behind a year that reports itself as settled.
            CollectedWithCheckout = subscription.Price.CalendarAnnualChargeTiming ==
                CalendarAnnualChargeTiming.AtCheckout
        };
    }

    /// <summary>
    /// What a full, un-prorated recurring period costs, once the trial (if any) no longer
    /// applies -- the same figure <see cref="SubscriptionResponseMapper"/> reports as an existing
    /// subscription's own <c>RecurringAmountMinor</c>, so a quote and a live subscription
    /// describe the ordinary recurring price identically.
    /// </summary>
    /// <remarks>
    /// Deliberately never the trial-conversion stub, even for a calendar-aligned trial ending
    /// mid-month: this is the steady-state price the subscription settles into, not the shorter
    /// first charge that gets it there. See <see cref="ResolveNextCharge"/> for that charge, which
    /// can differ from this one in both amount and the period it covers.
    /// <para>
    /// Priced at <paramref name="pricingInstantUtc"/> -- the instant this figure's own
    /// <c>RenewalAtUtc</c> reports -- and against the discount-period count that instant will be
    /// reached with, never as of the moment the preview happened to be built. A figure carrying a
    /// date has to be the figure charged on that date: priced at signup, a promotional code that
    /// expires or runs out of periods before then is still shown reducing it, quoting a total the
    /// subscriber will not be charged. The trial path already had to learn this -- see
    /// <see cref="ResolveNextCharge"/>'s own remarks -- and an ordinary renewal is the same
    /// question asked about a later instant.
    /// </para>
    /// </remarks>
    private static PeriodCharge ResolveFullPeriodRenewal(
        SubscriptionDetail subscription,
        DateTime pricingInstantUtc) =>
        SubscriptionAmountCalculator.PeriodAmountMinor(
            subscription,
            pricingInstantUtc,
            discountPeriodsAppliedOverride: ProjectedDiscountPeriods(subscription));

    /// <summary>
    /// The charge, the period it covers, and -- when a calendar-aligned annual price bundles one
    /// in -- the pending annual period alongside it, that the subscription's actual next real
    /// charge will raise. Distinct from <see cref="ResolveFullPeriodRenewal"/>: a calendar-aligned
    /// trial ending mid-month is charged for the prorated stub it actually buys at conversion, not
    /// the full period that follows it.
    /// </summary>
    /// <remarks>
    /// Outside a trial conversion, a pending annual term remains authoritative: one owed at its
    /// boundary is returned from its frozen figures, while one collected with checkout is skipped
    /// so the response does not invent a second charge when the prepaid year opens.
    /// <para>
    /// A trial changes that. The gap between when this preview is built and when the trial
    /// actually converts can be weeks, and pricing that future charge as if it happened today gets
    /// two different things wrong: a calendar-aligned trial ending mid-month buys a partial stub,
    /// not a full period, and a promotional code evaluated today rather than at the conversion
    /// instant can be granted to a subscriber it will have expired for, or withheld from one who
    /// will have become eligible by then.
    /// </para>
    /// <para>
    /// <see cref="SubscriptionRenewalService.TryResolveTrialConversion"/> is asked to resolve the
    /// exact same conversion the real renewal path resolves, anchored on the trial's own end
    /// rather than today -- the one method both a quote and the charge it previews are priced
    /// through, so the two cannot drift apart the way two independent implementations eventually
    /// would. See <see cref="SubscriptionRenewalService.RenewAsync"/>'s own conversion handling,
    /// which this mirrors rather than duplicates independently.
    /// </para>
    /// </remarks>
    private static NextChargeResolution ResolveNextCharge(SubscriptionDetail subscription)
    {
        if (subscription.Trial is not { EndsAtUtc: var trialEndsAtUtc } ||
            subscription.InitialChargeAmountMinor is not null)
        {
            var pendingAnnual = subscription.PendingAnnualPeriod;

            // The annual term was quoted and frozen with the opening stub. When it is collected
            // at the boundary, that frozen term -- not a fresh calculation -- is the next charge.
            if (pendingAnnual is { CollectedWithCheckout: false })
            {
                return new NextChargeResolution(
                    ChargeOf(pendingAnnual),
                    null,
                    false,
                    pendingAnnual.StartUtc,
                    pendingAnnual.StartUtc,
                    pendingAnnual.EndUtc,
                    false,
                    null,
                    null);
            }

            // A term collected with checkout only opens at its start boundary; no money is due
            // there. The next charge is the following annual renewal, at the bought year's end.
            // Spec 008: a prepaid term is next charged when it ends.
            var chargeAtUtc =
                subscription is { PrepaidPeriods: > 1, PrepaidThroughUtc: { } prepaidThroughUtc }
                    ? prepaidThroughUtc
                    : pendingAnnual is { CollectedWithCheckout: true }
                        ? pendingAnnual.EndUtc
                        : subscription.NextFeeBillingAtUtc ?? subscription.CurrentPeriodEndUtc;

            var ordinaryCharge = SubscriptionAmountCalculator.PeriodAmountMinor(
                subscription,
                chargeAtUtc,
                discountPeriodsAppliedOverride: ProjectedDiscountPeriods(subscription));
            var resolvedOrdinaryPeriod = BillingPeriodCalculator.TryGetPeriod(
                subscription.FeeSchedule, chargeAtUtc, out var ordinaryPeriod);

            return new NextChargeResolution(
                ordinaryCharge,
                null,
                false,
                chargeAtUtc,
                resolvedOrdinaryPeriod ? ordinaryPeriod.StartUtc : chargeAtUtc,
                resolvedOrdinaryPeriod ? ordinaryPeriod.EndUtc : chargeAtUtc,
                false,
                null,
                null);
        }

        var converting = SubscriptionRenewalService.TryResolveTrialConversion(
            subscription, trialEndsAtUtc, out var trialEndUtc, out var stub);

        // Not calendar-aligned: the trial's own end is already a clean boundary with no stub of
        // its own, exactly as an anniversary-billed price's schedule was built to make it.
        var pricingInstantUtc = converting ? trialEndUtc : trialEndsAtUtc;
        var convertingToStub = converting && stub.IsProrated;
        var fraction = convertingToStub ? BillingDayFraction.Of(stub) : default;

        // A calendar-aligned yearly price converting mid-month buys the stub and the year that
        // follows it together, priced at the same conversion instant -- the mirror of what
        // ApplyPeriods already does for a non-trial signup, deferred to conversion because which
        // month a trial ends in is not knowable at signup.
        var convertingAnnual = convertingToStub
            ? BuildPendingAnnualPeriod(subscription, stub.EndUtc, trialEndUtc)
            : null;

        var charge = SubscriptionAmountCalculator.PeriodAmountMinor(
            subscription,
            pricingInstantUtc,
            fraction,
            // A promotional code belongs to the year it was meant for, not the days before it --
            // the same rule, and the same exceptions, the real conversion applies.
            includePromotionalDiscount: convertingAnnual is null ||
                SubscriptionDiscountPeriodAccounting.StubTakesCode(subscription.Discount));

        DateTime periodStartUtc;
        DateTime periodEndUtc;

        if (convertingToStub)
        {
            periodStartUtc = stub.StartUtc;
            periodEndUtc = stub.EndUtc;
        }
        else
        {
            BillingPeriodCalculator.TryGetPeriod(
                subscription.FeeSchedule, pricingInstantUtc, out var wholePeriod);
            periodStartUtc = wholePeriod.StartUtc;
            periodEndUtc = wholePeriod.EndUtc;
        }

        return new NextChargeResolution(
            charge,
            convertingAnnual,
            convertingAnnual is { CollectedWithCheckout: true },
            pricingInstantUtc,
            periodStartUtc,
            periodEndUtc,
            convertingToStub,
            convertingToStub ? stub.CoveredDays : null,
            convertingToStub ? stub.TotalDays : null);
    }

    /// <summary>
    /// The discount-period count a future charge will be reached with.
    /// </summary>
    /// <remarks>
    /// Preview is built before activation records whether the opening payment consumed a limited
    /// promotion. Projects that one transition using the exact rule activation uses, without
    /// mutating the built-but-unsaved subscription. Shared by both forward-looking figures, so a
    /// one-period code cannot expire out of one of them and linger in the other.
    /// </remarks>
    private static int ProjectedDiscountPeriods(SubscriptionDetail subscription) =>
        subscription.DiscountPeriodsApplied +
        (SubscriptionDiscountPeriodAccounting.OpeningDiscountPeriods(subscription) ?? 0);

    private static PeriodCharge ChargeOf(PendingAnnualPeriod annual) => new(
        annual.AmountMinor,
        annual.DiscountApplied,
        TaxAmountMinor: annual.TaxAmountMinor,
        NetAmountMinor: annual.NetAmountMinor,
        GrossAmountMinor: annual.GrossAmountMinor,
        BuiltInDiscountMinor: annual.BuiltInDiscountMinor,
        PromotionalDiscountMinor: annual.PromotionalDiscountMinor);

    /// <summary>What <see cref="ResolveNextCharge"/> resolved.</summary>
    private readonly record struct NextChargeResolution(
        PeriodCharge Charge,
        PendingAnnualPeriod? Annual,
        bool AnnualBundled,
        DateTime ChargeAtUtc,
        DateTime PeriodStartUtc,
        DateTime PeriodEndUtc,
        bool Prorated,
        int? CoveredDays,
        int? TotalDays);

    /// <summary>
    /// Turns a built-but-unsaved subscription into the figures a customer is shown.
    /// </summary>
    /// <remarks>
    /// Every money field here is read from what <see cref="ApplyPeriods"/> already froze onto
    /// <paramref name="subscription"/>, or from <paramref name="stubCharge"/> — the exact
    /// <see cref="PeriodCharge"/> that froze it. Nothing is recomputed, so nothing here can
    /// disagree with what <see cref="CreateAsync"/> would have stored or what
    /// <see cref="SubscriptionAmountCalculator.InitialChargeAmountMinor"/> would then charge.
    /// </remarks>
    private static SubscriptionPreviewResponse BuildPreviewResponse(
        SubscriptionDetail subscription,
        PeriodCharge? stubCharge,
        List<SubscriptionPreviewBlockerResponse> blockers,
        string timeZoneId,
        bool trialAlreadyUsed)
    {
        var annual = subscription.PendingAnnualPeriod;
        var annualBundled = annual is { CollectedWithCheckout: true };

        var subtotalMinor = (stubCharge?.GrossAmountMinor ?? 0)
            + (annualBundled ? annual!.GrossAmountMinor : 0);
        var builtInDiscountMinor = (stubCharge?.BuiltInDiscountMinor ?? 0)
            + (annualBundled ? annual!.BuiltInDiscountMinor : 0);
        var promotionalDiscountMinor = (stubCharge?.PromotionalDiscountMinor ?? 0)
            + (annualBundled ? annual!.PromotionalDiscountMinor : 0);
        var taxMinor = (stubCharge?.TaxAmountMinor ?? 0)
            + (annualBundled ? annual!.TaxAmountMinor : 0);
        var netSubtotalMinor = (stubCharge?.NetAmountMinor ?? 0)
            + (annualBundled ? annual!.NetAmountMinor : 0);

        // The first is still a worker boundary: it opens the annual period after the stub. It is
        // not a renewal when that year is included in the checkout total. Exposing the internal
        // boundary as money due would tell the buyer that the year just paid for is charged again
        // on the day it starts.
        var prepaidThroughUtc = subscription.PrepaidPeriods > 1 ? subscription.PrepaidThroughUtc : null;
        var nextRenewalAtUtc = prepaidThroughUtc ??
            (annualBundled ? annual!.EndUtc : subscription.NextFeeBillingAtUtc);

        // The charge actually due next, which for a trial pending conversion can be a shorter,
        // prorated stub that fullPeriodCharge below deliberately does not describe. Read once and
        // reused for the whole NextCharge breakdown below, so nothing here is priced twice.
        var nextCharge = ResolveNextCharge(subscription);

        var nextChargeSubtotalMinor = nextCharge.Charge.GrossAmountMinor
            + (nextCharge.AnnualBundled ? nextCharge.Annual!.GrossAmountMinor : 0);
        var nextChargeBuiltInDiscountMinor = nextCharge.Charge.BuiltInDiscountMinor
            + (nextCharge.AnnualBundled ? nextCharge.Annual!.BuiltInDiscountMinor : 0);
        var nextChargePromotionalDiscountMinor = nextCharge.Charge.PromotionalDiscountMinor
            + (nextCharge.AnnualBundled ? nextCharge.Annual!.PromotionalDiscountMinor : 0);
        var nextChargeNetSubtotalMinor = nextCharge.Charge.NetAmountMinor
            + (nextCharge.AnnualBundled ? nextCharge.Annual!.NetAmountMinor : 0);
        var nextChargeTaxAmountMinor = nextCharge.Charge.TaxAmountMinor
            + (nextCharge.AnnualBundled ? nextCharge.Annual!.TaxAmountMinor : 0);
        // Spec 012: the renewal rounds the combined amount it charges, so the quote does too.
        var (nextChargeTotalMinor, nextChargeRoundingMinor) = CurrencyRounding.Payable(
            nextCharge.Charge.AmountMinor + (nextCharge.AnnualBundled ? nextCharge.Annual!.AmountMinor : 0),
            subscription.CurrencyCode);

        // The steady-state price's date is distinct from the conversion stub's date. A monthly
        // stub reaches the first full period at its end; an annual term bundled into the conversion
        // has already been paid, so its next full charge is at that year's end.
        var recurringChargeAtUtc = nextCharge.Prorated
            ? nextCharge.AnnualBundled
                ? nextCharge.Annual!.EndUtc
                : nextCharge.PeriodEndUtc
            : nextCharge.ChargeAtUtc;

        // The full, un-prorated recurring period -- NextRenewalAmountMinor's documented meaning
        // since long before this response carried a tax breakdown, preserved exactly: never the
        // trial-conversion stub, whatever the schedule happens to be. Priced at the instant it is
        // reported as due, which is the one thing about it that has changed: the date below and
        // the money above it now describe the same charge.
        var fullPeriodCharge = ResolveFullPeriodRenewal(subscription, recurringChargeAtUtc);

        var (renewalPayable, renewalRounding) =
            CurrencyRounding.Payable(fullPeriodCharge.AmountMinor, subscription.CurrencyCode);

        return new SubscriptionPreviewResponse
        {
            CurrencyCode = subscription.CurrencyCode,
            SubtotalMinor = subtotalMinor,
            DiscountMinor = builtInDiscountMinor + promotionalDiscountMinor,
            BuiltInDiscountMinor = builtInDiscountMinor,
            PromotionalDiscountMinor = promotionalDiscountMinor,
            TaxMinor = taxMinor,
            NetSubtotalMinor = netSubtotalMinor,
            Tax = BuildTaxResponse(subscription.Price, taxMinor),
            // The exact expression SubscriptionCheckoutService charges — see its own call to the
            // same method — so this figure and the one actually taken cannot diverge.
            TotalDueNowMinor = SubscriptionAmountCalculator.InitialChargeAmountMinor(subscription),
            RoundingAdjustmentMinor = CurrencyRounding.AdjustmentBetween(
                SubscriptionAmountCalculator.InitialChargeAmountMinor(subscription),
                netSubtotalMinor + taxMinor,
                subscription.CurrencyCode),
            Prorated = subscription.InitialChargeProrated,
            CoveredDays = subscription.ProrationDays,
            TotalDays = subscription.ProrationTotalDays,
            PeriodStartUtc = subscription.CurrentPeriodStartUtc,
            // The opening period alone — the stub, when there is one. A prepaid term is in Prepaid.
            PeriodEndUtc = subscription.CurrentPeriodEndUtc,
            NextRenewalAtUtc = nextRenewalAtUtc,
            // Spec 012: quoted as the renewal will charge it.
            NextRenewalAmountMinor = renewalPayable,
            NextRenewal = new SubscriptionPreviewRenewalResponse
            {
                SubtotalMinor = fullPeriodCharge.GrossAmountMinor,
                BuiltInDiscountMinor = fullPeriodCharge.BuiltInDiscountMinor,
                PromotionalDiscountMinor = fullPeriodCharge.PromotionalDiscountMinor,
                DiscountMinor = fullPeriodCharge.BuiltInDiscountMinor
                    + fullPeriodCharge.PromotionalDiscountMinor,
                NetSubtotalMinor = fullPeriodCharge.NetAmountMinor,
                Tax = BuildTaxResponse(subscription.Price, fullPeriodCharge.TaxAmountMinor),
                RoundingAdjustmentMinor = renewalRounding,
                TotalMinor = renewalPayable,
                RenewalAtUtc = recurringChargeAtUtc
            },
            NextCharge = new SubscriptionPreviewNextChargeResponse
            {
                ChargeAtUtc = nextCharge.ChargeAtUtc,
                PeriodStartUtc = nextCharge.PeriodStartUtc,
                PeriodEndUtc = nextCharge.PeriodEndUtc,
                Prorated = nextCharge.Prorated,
                CoveredDays = nextCharge.CoveredDays,
                TotalDays = nextCharge.TotalDays,
                SubtotalMinor = nextChargeSubtotalMinor,
                BuiltInDiscountMinor = nextChargeBuiltInDiscountMinor,
                PromotionalDiscountMinor = nextChargePromotionalDiscountMinor,
                DiscountMinor = nextChargeBuiltInDiscountMinor + nextChargePromotionalDiscountMinor,
                NetSubtotalMinor = nextChargeNetSubtotalMinor,
                Tax = BuildTaxResponse(subscription.Price, nextChargeTaxAmountMinor),
                RoundingAdjustmentMinor = nextChargeRoundingMinor,
                TotalMinor = nextChargeTotalMinor
            },
            TrialEndsAtUtc = subscription.Trial?.EndsAtUtc,
            TrialAlreadyUsed = trialAlreadyUsed,
            RequiresCardSetup = SubscriptionAmountCalculator.RequiresCardSetup(subscription),
            PendingAnnualPeriod = annual is null
                ? null
                : new SubscriptionPreviewAnnualPeriodResponse
                {
                    StartUtc = annual.StartUtc,
                    EndUtc = annual.EndUtc,
                    GrossAmountMinor = annual.GrossAmountMinor,
                    AmountMinor = annual.AmountMinor,
                    NetAmountMinor = annual.NetAmountMinor,
                    TaxAmountMinor = annual.TaxAmountMinor,
                    CollectedWithCheckout = annual.CollectedWithCheckout
                },
            Prepaid = prepaidThroughUtc is { } termEndUtc
                ? new SubscriptionPreviewPrepaidResponse
                {
                    Periods = subscription.PrepaidPeriods,
                    // Whole periods begin after a stub, or with the signup itself.
                    StartUtc = subscription.InitialChargeProrated
                        ? subscription.CurrentPeriodEndUtc
                        : subscription.CurrentPeriodStartUtc,
                    EndUtc = termEndUtc,
                    // Gross is untouched by any code, so N whole periods are N times one.
                    GrossAmountMinor = subscription.PrepaidPeriods *
                        SubscriptionAmountCalculator.FirstPeriodCharge(
                            subscription, default, subscription.CreatedAtUtc).GrossAmountMinor
                }
                : null,
            Campaign = BuildCampaignPreview(subscription),
            Blockers = blockers,
            QuotedAtUtc = subscription.CreatedAtUtc,
            QuoteValidUntilUtc = QuoteValidUntilUtc(subscription, timeZoneId)
        };
    }

    /// <summary>
    /// The price's own configured tax, applied to one already-computed amount -- or null when the
    /// price carries no tax at all.
    /// </summary>
    /// <remarks>
    /// Reuses <see cref="SubscriptionTaxPresentation.Describe(PriceSnapshot)"/> rather than
    /// re-deciding "does this price have tax" here: that helper already carries the one edge worth
    /// getting wrong once, not twice -- a price authored before <see cref="TaxMode"/> existed has a
    /// rate and no mode, and is exclusive; an untaxed price reports nothing, so a client is never
    /// tempted to render "excluding CHF 0.00 tax". <paramref name="taxAmountMinor"/> is passed in
    /// rather than recomputed, so this never becomes a second place tax is actually calculated --
    /// it only decides whether to report the figure the caller already has.
    /// </remarks>
    private static SubscriptionPreviewTaxResponse? BuildTaxResponse(
        PriceSnapshot price, long taxAmountMinor)
    {
        var mode = SubscriptionTaxPresentation.Describe(price);

        return mode is null
            ? null
            : new SubscriptionPreviewTaxResponse
            {
                RateBasisPoints = price.TaxRateBasisPoints!.Value,
                Mode = mode,
                AmountMinor = taxAmountMinor
            };
    }

    /// <summary>
    /// The buyer-facing explanation for a campaign discount, or null when there is none to explain
    /// -- no discount at all, or an ordinary Standard one that needs no explaining because it never
    /// stops applying on its own.
    /// </summary>
    /// <remarks>
    /// <see cref="CampaignTerms.EntitlementOverride"/> is only ever honoured by
    /// <see cref="EntitlementService"/> for <see cref="CampaignKind.FreeOpeningCalendarPeriod"/> --
    /// see <c>EntitlementServiceCampaignTests</c>'s
    /// <c>A_first_annual_period_campaign_never_overrides_an_entitlement_either</c>. Surfacing one
    /// here for a <see cref="CampaignKind.FirstAnnualPeriod"/> campaign would describe a cap that
    /// is never actually enforced, so it is read only for the kind that honours it.
    /// </remarks>
    private static SubscriptionPreviewCampaignResponse? BuildCampaignPreview(
        SubscriptionDetail subscription)
    {
        if (subscription.Discount?.Campaign is not { Kind: var kind } campaign ||
            kind == CampaignKind.Standard)
        {
            return null;
        }

        return kind switch
        {
            CampaignKind.FreeOpeningCalendarPeriod => new SubscriptionPreviewCampaignResponse
            {
                Kind = nameof(CampaignKind.FreeOpeningCalendarPeriod),
                Description = "Your first calendar month is free. Standard pricing begins once " +
                    "this opening period ends.",
                // The same clock check EntitlementService and the plan/quantity-change lock read
                // for this campaign kind -- the opening period is over exactly when this passes.
                DiscountEndsAtUtc = subscription.CurrentPeriodEndUtc,
                TemporaryEntitlementKey = campaign.EntitlementOverride?.EntitlementKey,
                TemporaryEntitlementLimit = campaign.EntitlementOverride?.Limit
            },
            CampaignKind.FirstAnnualPeriod => new SubscriptionPreviewCampaignResponse
            {
                Kind = nameof(CampaignKind.FirstAnnualPeriod),
                Description = "This discount applies to your first year only. Standard pricing " +
                    "resumes at your first renewal.",
                // The discounted year's own end where one is still pending (a mid-month signup,
                // priced but not yet open); otherwise the current period already *is* that year,
                // opened on the calendar boundary itself, and CurrentPeriodEndUtc already names it.
                DiscountEndsAtUtc = subscription.PendingAnnualPeriod?.EndUtc
                    ?? subscription.CurrentPeriodEndUtc
            },
            _ => null
        };
    }

    /// <summary>
    /// The earliest instant this quote's proration could no longer hold: the next local midnight
    /// in the request's own time zone, since a day fraction is the only thing here that moves
    /// with the clock. Null when nothing is prorated, because then no boundary changes the
    /// answer — a flat monthly price quoted today prices the same tomorrow.
    /// </summary>
    private static DateTime? QuoteValidUntilUtc(SubscriptionDetail subscription, string timeZoneId)
    {
        if (!subscription.InitialChargeProrated)
        {
            return null;
        }

        // Already validated by CreateSubscriptionRequestValidator before either method runs, so
        // this only fails for a caller that bypassed validation — fail closed with no boundary
        // rather than guess one.
        if (!BillingLocalTime.TryFindTimeZone(timeZoneId, out var timeZone))
        {
            return null;
        }

        var local = BillingLocalTime.ToLocal(subscription.CreatedAtUtc, timeZone);
        var nextLocalMidnight = local.Date.AddDays(1);

        return BillingLocalTime.ToUtc(nextLocalMidnight, timeZone);
    }

    private static string ReadinessErrorCode(SubscriptionPaymentProviderReadiness readiness) =>
        readiness switch
        {
            SubscriptionPaymentProviderReadiness.Unsupported =>
                "subscription_payment_provider_unsupported",
            SubscriptionPaymentProviderReadiness.NotConfigured =>
                "subscription_payment_provider_not_configured",
            SubscriptionPaymentProviderReadiness.Disabled =>
                "subscription_payment_provider_disabled",
            SubscriptionPaymentProviderReadiness.Misconfigured =>
                "subscription_payment_provider_misconfigured",
            _ => "subscription_payment_provider_credentials_unavailable"
        };

    private static SubscriptionOperationResult<SubscriptionDetail> Failure(
        PaymentFailureKind kind,
        string errorCode,
        string errorMessage,
        string correlationId,
        IReadOnlyDictionary<string, string[]>? validationErrors = null) =>
        SubscriptionOperationResult<SubscriptionDetail>.Failure(
            kind,
            errorCode,
            errorMessage,
            correlationId,
            validationErrors);

    /// <summary>
    /// What the organization's billing profile still needs before it can be invoiced.
    /// </summary>
    /// <remarks>
    /// Asked only of a subscription that will move money. A free plan produces no invoice, so
    /// requiring an invoicing identity to start one would be a rule with no document behind it.
    /// <para>
    /// "Will move money" is read from the price rather than from the computed total, and deliberately
    /// errs towards asking: a plan with quantity items counts even before the quantities are known,
    /// because a subscription that starts free on zero seats will be charged the moment one is added,
    /// and asking then means asking in the middle of an upgrade.
    /// </para>
    /// </remarks>
    /// <param name="preview">
    /// True to leave <see cref="ISubscriptionBillingProfileGuard.RememberInitiatorAsync"/> unread.
    /// A preview has not started anything, and recording an initiator for a quote that may never
    /// be confirmed would misname who actually began the subscription.
    /// </param>
    private async Task<IReadOnlyList<string>> MissingBillingProfileFieldsAsync(
        SubscriptionContext context,
        Plan plan,
        Price price,
        bool preview,
        bool offline,
        CancellationToken cancellationToken)
    {
        // An offline subscription is always held to it, free price or not: every document it
        // produces is a record somebody else invoices from, and one addressed to nobody is useless.
        if (_billingProfile is null ||
            (!offline && price.UnitAmountMinor <= 0 && plan.QuantityItems.Count == 0))
        {
            return [];
        }

        var missing = await _billingProfile.MissingFieldsAsync(
            context.TenantId,
            context.OrganizationId,
            cancellationToken);

        // Not for an offline activation: the caller is an operator from the console, and
        // remembering them would put somebody from another organization on the customer's invoices.
        if (missing.Count == 0 && !preview && !offline)
        {
            // Whoever starts a subscription is, by acting, somebody an invoice may have to name.
            await _billingProfile.RememberInitiatorAsync(
                context.TenantId,
                context.OrganizationId,
                context.UserId,
                context.UserName,
                context.UserEmail,
                cancellationToken);
        }

        return missing;
    }

    /// <summary>Who renewal and usage-threshold mail should address.</summary>
    private async Task<BillingContactDefaults> BillingContactAsync(
        CreateSubscriptionRequest request,
        SubscriptionContext context,
        CancellationToken cancellationToken)
    {
        var requestedName = Trimmed(request.BillingName);
        var requestedEmail = Trimmed(request.BillingEmail);

        if (_billingProfile is null || (requestedName is not null && requestedEmail is not null))
        {
            return new BillingContactDefaults(requestedName, requestedEmail);
        }

        var saved = await _billingProfile.ContactDefaultsAsync(
            context.TenantId,
            context.OrganizationId,
            cancellationToken);

        return new BillingContactDefaults(
            requestedName ?? saved.Name,
            requestedEmail ?? saved.Email);
    }

    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>What building an unsaved subscription produced.</summary>
    /// <param name="StubCharge">
    /// The opening period's own charge, as computed inside <see cref="ApplyPeriods"/> — null when
    /// <see cref="Result"/> failed, and also null for a card-free trial, which never prices an
    /// opening period at all.
    /// </param>
    private readonly record struct SubscriptionBuildOutcome(
        SubscriptionOperationResult<SubscriptionDetail> Result,
        PeriodCharge? StubCharge);
}
