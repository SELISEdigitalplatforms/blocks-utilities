using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Payment.DomainService.Entities;
using Payment.DomainService.Enums;
using Payment.DomainService.Services;
using Subscription.DomainService.Entities;
using Subscription.DomainService.Enums;
using Subscription.DomainService.Outbox;
using Subscription.DomainService.Repositories;
using Subscription.DomainService.Scheduling;
using Subscription.DomainService.Services;
using Subscription.DomainService.Utilities;
using XUnitTest.Payment;

namespace XUnitTest.Subscription;

/// <summary>
/// Charging a renewal, and the dunning state machine that follows a decline.
/// </summary>
public sealed class SubscriptionRenewalServiceTests
{
    private const string TenantId = "tenant-1";
    private const string OrganizationId = "org-1";

    private readonly Mock<ISubscriptionRepository> _subscriptions = new();
    private readonly Mock<IBillingAccountRepository> _billingAccounts = new();
    private readonly Mock<ISubscriptionBillingGateway> _gateway = new();
    private readonly Mock<IEntitlementSnapshotCache> _cache = new();
    private readonly ControlledTimeProvider _time =
        new(new DateTimeOffset(2026, 8, 31, 22, 0, 0, TimeSpan.Zero));

    private BillingAccount? _account = new()
    {
        TenantId = TenantId,
        OrganizationId = OrganizationId,
        ProviderName = "STRIPE",
        DefaultPaymentMethodId = "pm-1"
    };

    private SubscriptionTransition? _transition;

    public SubscriptionRenewalServiceTests()
    {
        _billingAccounts
            .Setup(repository => repository.GetAsync(
                TenantId, "acct-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _account);

        _subscriptions
            .Setup(repository => repository.TryTransitionAsync(
                TenantId,
                "sub-1",
                It.IsAny<SubscriptionTransition>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, string, SubscriptionTransition, CancellationToken>(
                (_, _, transition, _) => _transition = transition)
            .ReturnsAsync(true);

        _gateway
            .Setup(gateway => gateway.ChargeAsync(
                It.IsAny<SubscriptionChargeRequest>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .Callback<SubscriptionChargeRequest, string, string, CancellationToken>(
                (request, _, _, _) => _charge = request)
            .ReturnsAsync(SubscriptionOperationResult<string>.Success("pay-1", "corr-1"));
    }

    private SubscriptionChargeRequest? _charge;

    [Fact]
    public async Task A_successful_renewal_advances_the_period_and_clears_dunning()
    {
        var subscription = NewSubscription(SubscriptionStatus.Active);
        subscription.DunningAttemptCount = 2;
        subscription.PastDueSinceUtc = _time.GetUtcNow().UtcDateTime.AddDays(-3);

        await Service().RenewAsync(subscription, CancellationToken.None);

        _transition!.NewStatus.Should().Be(SubscriptionStatus.Active);
        _transition.DunningAttemptCount.Should().Be(0);
        _transition.ClearPastDueSinceAt.Should().BeTrue();
        _transition.LastRenewalPaymentDetailId.Should().Be("pay-1");
        _transition.Event!.EventType.Should().Be(SubscriptionConstants.SubscriptionRenewed);
    }

    [Fact]
    public async Task A_successful_renewal_drops_the_cached_entitlement()
    {
        await Service().RenewAsync(NewSubscription(SubscriptionStatus.Active), CancellationToken.None);

        _cache.Verify(cache => cache.Invalidate(TenantId, OrganizationId), Times.Once);
    }

    [Fact]
    public async Task A_successful_renewal_writes_the_credit_balance_decremented_by_what_it_consumed()
    {
        var subscription = NewSubscription(SubscriptionStatus.Active);
        subscription.CreditBalanceMinor = 3_000;

        await Service().RenewAsync(subscription, CancellationToken.None);

        // The period costs 8,900; the full 3,000 credit is consumed and the transition banks
        // what remains — nothing, in this case, since the credit is smaller than the charge.
        _transition!.CreditBalanceMinor.Should().Be(0);
    }

    [Fact]
    public async Task A_first_decline_moves_active_to_past_due()
    {
        Decline();

        var subscription = NewSubscription(SubscriptionStatus.Active);

        await Service().RenewAsync(subscription, CancellationToken.None);

        _transition!.ExpectedStatus.Should().Be(SubscriptionStatus.Active);
        _transition.NewStatus.Should().Be(SubscriptionStatus.PastDue);
        _transition.DunningAttemptCount.Should().Be(1);
        _transition.PastDueSinceUtc.Should().NotBeNull();
        _transition.Event!.EventType.Should().Be(SubscriptionConstants.SubscriptionPastDue);
    }

    [Fact]
    public async Task A_retry_short_of_the_ceiling_stays_past_due()
    {
        Decline();

        var subscription = NewSubscription(SubscriptionStatus.PastDue);
        subscription.DunningAttemptCount = 1;

        await Service().RenewAsync(subscription, CancellationToken.None);

        _transition!.NewStatus.Should().Be(SubscriptionStatus.PastDue);
        _transition.DunningAttemptCount.Should().Be(2);
        _transition.Event!.EventType.Should().Be(SubscriptionConstants.SubscriptionRenewalFailed);
    }

    [Fact]
    public async Task A_decline_at_the_attempt_ceiling_moves_to_unpaid()
    {
        Decline();

        var subscription = NewSubscription(SubscriptionStatus.PastDue);
        subscription.DunningAttemptCount = 3;

        await Service().RenewAsync(subscription, CancellationToken.None);

        _transition!.NewStatus.Should().Be(SubscriptionStatus.Unpaid);
        _transition.ClearPastDueSinceAt.Should().BeTrue();
        _transition.ClearNextFeeBillingAt.Should().BeTrue();
        _transition.Event!.EventType.Should().Be(SubscriptionConstants.SubscriptionUnpaid);
    }

    [Fact]
    public async Task No_stored_payment_method_skips_straight_to_unpaid_with_no_attempts()
    {
        _account = new BillingAccount
        {
            TenantId = TenantId,
            OrganizationId = OrganizationId,
            ProviderName = "STRIPE",
            DefaultPaymentMethodId = null
        };

        var subscription = NewSubscription(SubscriptionStatus.Active);

        await Service().RenewAsync(subscription, CancellationToken.None);

        _transition!.NewStatus.Should().Be(SubscriptionStatus.Unpaid);
        _gateway.Verify(
            gateway => gateway.ChargeAsync(
                It.IsAny<SubscriptionChargeRequest>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()),
            Times.Never,
            "retrying without a card to charge is pointless");
    }

    [Fact]
    public async Task A_free_plan_with_no_stored_payment_method_renews_without_a_card()
    {
        _account = new BillingAccount
        {
            TenantId = TenantId,
            OrganizationId = OrganizationId,
            ProviderName = "STRIPE",
            DefaultPaymentMethodId = null
        };

        var subscription = NewSubscription(SubscriptionStatus.Active);
        subscription.Price.UnitAmountMinor = 0;

        await Service().RenewAsync(subscription, CancellationToken.None);

        _transition!.NewStatus.Should().Be(SubscriptionStatus.Active);
        _gateway.Verify(
            gateway => gateway.ChargeAsync(
                It.IsAny<SubscriptionChargeRequest>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()),
            Times.Never,
            "a period that costs nothing has nothing to charge");
    }

    [Fact]
    public async Task Credit_covering_the_whole_period_renews_without_a_card()
    {
        _account = new BillingAccount
        {
            TenantId = TenantId,
            OrganizationId = OrganizationId,
            ProviderName = "STRIPE",
            DefaultPaymentMethodId = null
        };

        var subscription = NewSubscription(SubscriptionStatus.Active);
        subscription.CreditBalanceMinor = 10_000;

        await Service().RenewAsync(subscription, CancellationToken.None);

        // The period costs 8,900, all of it paid from credit, so nothing is left for a card.
        _transition!.NewStatus.Should().Be(SubscriptionStatus.Active);
        _transition.CreditBalanceMinor.Should().Be(1_100);
        _gateway.Verify(
            gateway => gateway.ChargeAsync(
                It.IsAny<SubscriptionChargeRequest>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task A_prepaid_year_opens_without_a_card()
    {
        _account = new BillingAccount
        {
            TenantId = TenantId,
            OrganizationId = OrganizationId,
            ProviderName = "STRIPE",
            DefaultPaymentMethodId = null
        };

        var now = _time.GetUtcNow().UtcDateTime;
        var subscription = NewSubscription(SubscriptionStatus.Active);
        subscription.PendingAnnualPeriod = new PendingAnnualPeriod
        {
            StartUtc = now.AddMonths(-1),
            EndUtc = now.AddYears(1),
            AmountMinor = 89_000,
            CollectedWithCheckout = true,
            IsPrepaid = true
        };

        await Service().RenewAsync(subscription, CancellationToken.None);

        // The year was paid at checkout, so opening it takes nothing and needs no card.
        _transition!.NewStatus.Should().Be(SubscriptionStatus.Active);
        _gateway.Verify(
            gateway => gateway.ChargeAsync(
                It.IsAny<SubscriptionChargeRequest>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task A_free_plan_moving_to_a_paid_plan_with_no_card_goes_unpaid_on_the_plan_it_held()
    {
        _account = new BillingAccount
        {
            TenantId = TenantId,
            OrganizationId = OrganizationId,
            ProviderName = "STRIPE",
            DefaultPaymentMethodId = null
        };

        var subscription = NewSubscription(SubscriptionStatus.Active);
        subscription.Price.UnitAmountMinor = 0;
        subscription.CurrentPeriodEndUtc = _time.GetUtcNow().UtcDateTime;
        subscription.PendingPlanChange = ScheduledChange(subscription.CurrentPeriodEndUtc);

        await Service().RenewAsync(subscription, CancellationToken.None);

        _transition!.NewStatus.Should().Be(SubscriptionStatus.Unpaid);
        _transition.Plan.Should().BeNull("the change it could not pay for is not installed");
        subscription.Plan.Code.Should().Be("professional");
    }

    [Fact]
    public async Task A_trial_with_a_card_converts_to_active_on_success()
    {
        var subscription = NewSubscription(SubscriptionStatus.Trialing);

        await Service().RenewAsync(subscription, CancellationToken.None);

        _transition!.ExpectedStatus.Should().Be(SubscriptionStatus.Trialing);
        _transition.NewStatus.Should().Be(SubscriptionStatus.Active);
    }

    [Fact]
    public async Task A_trial_with_no_card_converts_straight_to_unpaid()
    {
        _account = new BillingAccount
        {
            TenantId = TenantId,
            OrganizationId = OrganizationId,
            ProviderName = "STRIPE",
            DefaultPaymentMethodId = null
        };

        var subscription = NewSubscription(SubscriptionStatus.Trialing);

        await Service().RenewAsync(subscription, CancellationToken.None);

        _transition!.NewStatus.Should().Be(SubscriptionStatus.Unpaid);
    }

    [Fact]
    public async Task Already_unpaid_is_left_alone()
    {
        _account = new BillingAccount
        {
            TenantId = TenantId,
            OrganizationId = OrganizationId,
            ProviderName = "STRIPE",
            DefaultPaymentMethodId = null
        };

        var subscription = NewSubscription(SubscriptionStatus.Unpaid);

        await Service().RenewAsync(subscription, CancellationToken.None);

        _subscriptions.Verify(
            repository => repository.TryTransitionAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<SubscriptionTransition>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task A_successful_renewal_refuses_to_land_on_an_unresolved_quantity_reservation()
    {
        // The in-memory check in the sweep covers the ordinary case. This closes the gap between
        // reading the subscription and writing the transition, where a request arriving in between
        // can take a reservation the renewal has already priced without.
        var subscription = NewSubscription(SubscriptionStatus.Active);

        await Service().RenewAsync(subscription, CancellationToken.None);

        _subscriptions.Verify(
            repository => repository.TryTransitionAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.Is<SubscriptionTransition>(transition =>
                    transition.NewStatus == SubscriptionStatus.Active &&
                    transition.RequireNoSettlementReservation),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task A_fully_discounted_period_renews_without_charging_anything()
    {
        var subscription = NewSubscription(SubscriptionStatus.Active);
        subscription.Discount = new DiscountTerms
        {
            Kind = DiscountKind.FixedAmount,
            AmountMinor = 100_000
        };

        await Service().RenewAsync(subscription, CancellationToken.None);

        _gateway.Verify(
            gateway => gateway.ChargeAsync(
                It.IsAny<SubscriptionChargeRequest>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
        _transition!.NewStatus.Should().Be(SubscriptionStatus.Active);
    }

    private void Decline() =>
        _gateway
            .Setup(gateway => gateway.ChargeAsync(
                It.IsAny<SubscriptionChargeRequest>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(SubscriptionOperationResult<string>.Failure(
                PaymentFailureKind.ProviderRejected,
                "card_declined",
                "The card was declined.",
                "corr-1"));

    private readonly Mock<ISubscriptionUsageRepository> _usage = new();

    private SubscriptionRenewalService Service(
        ISubscriptionWorkScheduler? scheduler = null,
        bool withUsage = false,
        ISubscriptionDiscountRepository? discounts = null,
        ICurrencyMinorUnitResolver? minorUnits = null,
        ISubscriptionUsageInvoiceRepository? usageInvoices = null,
        ISubscriptionFinancialDocumentAnnouncer? documents = null,
        ISubscriptionChargeLease? chargeLeases = null) => new(
        _subscriptions.Object,
        _billingAccounts.Object,
        _gateway.Object,
        new SubscriptionOutboxEventFactory(),
        _cache.Object,
        new OptionsStub(),
        NullLogger<SubscriptionRenewalService>.Instance,
        _time,
        audit: null,
        scheduler: scheduler,
        documents: documents,
        usage: withUsage ? _usage.Object : null,
        allowances: withUsage ? new MeterAllowanceResolver(_usage.Object) : null,
        discounts: discounts,
        minorUnits: minorUnits,
        usageInvoices: usageInvoices,
        chargeLeases: chargeLeases);

    // ---- Re-snapshotting a converted trial's allowance ----------------------------------------

    private static SubscriptionDetail NewTrialingSubscription(
        DateTime trialEndsAtUtc,
        SubscriptionStatus status = SubscriptionStatus.Trialing)
    {
        var subscription = NewSubscription(status);
        subscription.Trial = new TrialTerms
        {
            EndsAtUtc = trialEndsAtUtc,
            RequiresPaymentMethod = true,
            Grants = [new TrialMeterGrant { MeterKey = "token", IncludedQuantity = 250 }]
        };
        subscription.InitialChargeAmountMinor = null;
        subscription.Plan.Meters =
        [
            new PlanMeter
            {
                MeterKey = "token",
                UnitLabel = "token",
                IncludedQuantity = 1550.55m,
                OverageAllowed = true,
                ResetPolicy = MeterResetPolicy.Periodic
            }
        ];
        subscription.UsageSchedule = new BillingSchedule
        {
            Interval = BillingInterval.Month,
            IntervalCount = 1,
            AnchorInstantUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            TimeZoneId = "UTC",
            AnchorDayOfMonth = 1
        };

        return subscription;
    }

    /// <summary>The 876a7ef4 shape: a converted trial's counter must move off the trial's grant.</summary>
    [Fact]
    public async Task A_trial_conversion_resnapshots_the_counter_from_the_grant_to_the_plans_quantity()
    {
        // Strictly inside the current window (Aug 1 - Sep 1), not on its boundary: the window's
        // snapshot could only have been the trial's grant if the trial was still open when the
        // window opened, and a trial ending exactly at the window's own start already resolves the
        // plan's quantity on its own.
        var subscription = NewTrialingSubscription(new DateTime(2026, 8, 15, 0, 0, 0, DateTimeKind.Utc));
        var scheduler = new Mock<ISubscriptionWorkScheduler>();

        // Keyed off whichever id the service actually composes rather than a period key spelled out
        // here: PeriodKey.Create's exact shape is BillingPeriodCalculator's concern, not this test's.
        _usage
            .Setup(repository => repository.GetCounterAsync(
                TenantId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string counterId, CancellationToken _) => new SubscriptionUsageCounter
            {
                ItemId = counterId,
                TenantId = TenantId,
                OrganizationId = OrganizationId,
                SubscriptionId = "sub-1",
                MeterKey = "token",
                Balance = 1100.75m,
                LimitSnapshot = 250,
                NotifiedThresholds = [50, 75, 90],
                PeriodStartUtc = new DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc),
                PeriodEndUtc = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc)
            });

        decimal? resnappedAllowance = null;
        IReadOnlyList<int>? retainedThresholds = null;

        _usage
            .Setup(repository => repository.TryResnapshotAllowanceAsync(
                TenantId, It.IsAny<string>(), It.IsAny<decimal>(), It.IsAny<IReadOnlyList<int>>(),
                It.IsAny<long?>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string _, decimal allowance, IReadOnlyList<int> thresholds,
                long? _, CancellationToken _) =>
            {
                resnappedAllowance = allowance;
                retainedThresholds = thresholds;
            })
            .ReturnsAsync(true);

        await Service(scheduler.Object, withUsage: true).RenewAsync(subscription, CancellationToken.None);

        resnappedAllowance.Should().Be(1550.55m, "the plan's own quantity, not the trial's grant");
        // 1100.75 clears 50% of 1550.55 but neither 75% nor 90%, so only 50 is still crossed.
        retainedThresholds.Should().Equal(50);
        scheduler.Verify(
            work => work.ScheduleUsageProjectionRefreshAsync(
                TenantId, OrganizationId, "sub-1", It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    /// <summary>
    /// The matching negative for the test above: a subscription whose trial window has long since
    /// rolled must not enqueue a projection refresh on every renewal for the rest of its life. The
    /// per-window check already reaches no repository call at all here, so nothing is left for the
    /// scheduler to be told about.
    /// </summary>
    [Fact]
    public async Task A_renewal_of_a_subscription_whose_trial_window_has_rolled_schedules_no_refresh()
    {
        var subscription = NewTrialingSubscription(
            new DateTime(2026, 1, 15, 0, 0, 0, DateTimeKind.Utc), SubscriptionStatus.Active);
        var scheduler = new Mock<ISubscriptionWorkScheduler>();

        await Service(scheduler.Object, withUsage: true).RenewAsync(subscription, CancellationToken.None);

        _usage.Verify(
            repository => repository.TryResnapshotAllowanceAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<decimal>(),
                It.IsAny<IReadOnlyList<int>>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()),
            Times.Never);
        scheduler.Verify(
            work => work.ScheduleUsageProjectionRefreshAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private static SubscriptionDetail NewTrialingSubscriptionWithLifetimeMeter(
        DateTime trialEndsAtUtc)
    {
        var subscription = NewTrialingSubscription(trialEndsAtUtc);
        // A Never meter's one lifetime window starts at signup, not at any billing anchor — set
        // explicitly rather than left at NewSubscription's real-clock default, since that default
        // being after trialEndsAtUtc would make the window look like it opened after the trial had
        // already ended.
        subscription.CreatedAtUtc = new DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc);
        subscription.Plan.Meters =
        [
            new PlanMeter
            {
                MeterKey = "token",
                UnitLabel = "token",
                IncludedQuantity = 450,
                OverageAllowed = false,
                ResetPolicy = MeterResetPolicy.Never
            }
        ];

        return subscription;
    }

    /// <summary>
    /// The same widening as the periodic case above, but on a meter with no period to roll into —
    /// <see cref="MeterPeriodResolver"/> gives a <c>Never</c> meter one fixed lifetime window, so
    /// the per-window guard this method leans on for every other reset policy can never turn false
    /// on its own for this one. This is the case that guard cannot self-limit for, which is exactly
    /// why the counter's own snapshot is checked before writing.
    /// </summary>
    [Fact]
    public async Task A_trial_conversion_resnapshots_a_lifetime_meters_counter_too()
    {
        var subscription = NewTrialingSubscriptionWithLifetimeMeter(
            new DateTime(2026, 8, 15, 0, 0, 0, DateTimeKind.Utc));

        _usage
            .Setup(repository => repository.GetCounterAsync(
                TenantId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string counterId, CancellationToken _) => new SubscriptionUsageCounter
            {
                ItemId = counterId,
                TenantId = TenantId,
                OrganizationId = OrganizationId,
                SubscriptionId = "sub-1",
                MeterKey = "token",
                Balance = 40,
                LimitSnapshot = 250,
                PeriodStartUtc = subscription.CreatedAtUtc,
                PeriodEndUtc = DateTime.MaxValue
            });

        decimal? resnappedAllowance = null;
        _usage
            .Setup(repository => repository.TryResnapshotAllowanceAsync(
                TenantId, It.IsAny<string>(), It.IsAny<decimal>(), It.IsAny<IReadOnlyList<int>>(),
                It.IsAny<long?>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string _, decimal allowance, IReadOnlyList<int> _, long? _, CancellationToken _) =>
                resnappedAllowance = allowance)
            .ReturnsAsync(true);

        await Service(withUsage: true).RenewAsync(subscription, CancellationToken.None);

        resnappedAllowance.Should().Be(450, "the plan's own lifetime quantity, not the trial's grant");
    }

    /// <summary>
    /// The corner case a lifetime meter's fixed window creates: without the counter-equality check
    /// this method now has, every renewal for the rest of this subscription's life would attempt the
    /// exact same write the test above already proved happens once — because a <c>Never</c> meter's
    /// window never rolls past the trial's end the way a periodic meter's does. Proves the guard by
    /// giving the counter the widened allowance already and asserting nothing is written a second time.
    /// </summary>
    [Fact]
    public async Task A_later_renewal_does_not_rewiden_a_lifetime_meter_already_at_the_plans_quantity()
    {
        var subscription = NewTrialingSubscriptionWithLifetimeMeter(
            new DateTime(2026, 8, 15, 0, 0, 0, DateTimeKind.Utc));

        _usage
            .Setup(repository => repository.GetCounterAsync(
                TenantId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string counterId, CancellationToken _) => new SubscriptionUsageCounter
            {
                ItemId = counterId,
                TenantId = TenantId,
                OrganizationId = OrganizationId,
                SubscriptionId = "sub-1",
                MeterKey = "token",
                Balance = 40,
                // Already the plan's own quantity — as if a previous renewal had already widened
                // it, which is exactly the state a second and every later renewal finds it in.
                LimitSnapshot = 450,
                PeriodStartUtc = subscription.CreatedAtUtc,
                PeriodEndUtc = DateTime.MaxValue
            });

        await Service(withUsage: true).RenewAsync(subscription, CancellationToken.None);

        _usage.Verify(
            repository => repository.TryResnapshotAllowanceAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<decimal>(),
                It.IsAny<IReadOnlyList<int>>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// A plan change riding on the same renewal already re-anchors the usage schedule and opens a
    /// correct window of its own; re-snapshotting on top of that would be resolving an allowance for
    /// a window the renewal is about to replace anyway.
    /// </summary>
    [Fact]
    public async Task A_trial_conversion_with_a_plan_change_riding_along_does_not_resnapshot()
    {
        var subscription = NewTrialingSubscription(new DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc));
        subscription.CurrentPeriodEndUtc = subscription.Trial!.EndsAtUtc;
        subscription.PendingPlanChange = ScheduledChange(subscription.Trial.EndsAtUtc);

        await Service(withUsage: true).RenewAsync(subscription, CancellationToken.None);

        _usage.Verify(
            repository => repository.TryResnapshotAllowanceAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<decimal>(),
                It.IsAny<IReadOnlyList<int>>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// A card-free trial converts Trialing -&gt; Unpaid, not Trialing -&gt; Active — the renewal that
    /// actually reaches Active runs later, from Unpaid, once a card is added. Gating the re-snapshot
    /// on the transition's own from-status would miss this route entirely and leave the window
    /// capped at the trial's grant forever, the exact overcharge this fix exists to close, reached by
    /// a different door.
    /// </summary>
    [Fact]
    public async Task A_recovery_from_unpaid_after_a_lapsed_trial_resnapshots_the_counter()
    {
        // Strictly inside the current window, not on its boundary — see the comment on the
        // conversion test above for why the boundary itself is not this case.
        var trialEndsAtUtc = new DateTime(2026, 8, 15, 0, 0, 0, DateTimeKind.Utc);
        var subscription = NewTrialingSubscription(trialEndsAtUtc, SubscriptionStatus.Unpaid);

        _usage
            .Setup(repository => repository.GetCounterAsync(
                TenantId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string counterId, CancellationToken _) => new SubscriptionUsageCounter
            {
                ItemId = counterId,
                TenantId = TenantId,
                OrganizationId = OrganizationId,
                SubscriptionId = "sub-1",
                MeterKey = "token",
                Balance = 1100.75m,
                LimitSnapshot = 250,
                PeriodStartUtc = new DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc),
                PeriodEndUtc = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc)
            });

        decimal? resnappedAllowance = null;
        _usage
            .Setup(repository => repository.TryResnapshotAllowanceAsync(
                TenantId, It.IsAny<string>(), It.IsAny<decimal>(), It.IsAny<IReadOnlyList<int>>(),
                It.IsAny<long?>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string _, decimal allowance, IReadOnlyList<int> _, long? _, CancellationToken _) =>
                resnappedAllowance = allowance)
            .ReturnsAsync(true);

        await Service(withUsage: true).RecoverAsync(subscription, CancellationToken.None);

        resnappedAllowance.Should().Be(1550.55m, "the plan's own quantity, not the trial's grant");
    }

    /// <summary>
    /// A dunning retry with no trial in its history must never call the resolver down this path —
    /// <c>subscription.Trial is not null</c> is the whole gate now that the from-status check is
    /// gone, so this is what proves it actually gates rather than passing by accident.
    /// </summary>
    [Fact]
    public async Task A_dunning_recovery_on_a_non_trial_subscription_does_not_resnapshot()
    {
        var subscription = NewSubscription(SubscriptionStatus.PastDue);
        subscription.DunningAttemptCount = 1;
        subscription.PastDueSinceUtc = _time.GetUtcNow().UtcDateTime.AddDays(-3);

        await Service(withUsage: true).RenewAsync(subscription, CancellationToken.None);

        _usage.Verify(
            repository => repository.TryResnapshotAllowanceAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<decimal>(),
                It.IsAny<IReadOnlyList<int>>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _usage.Verify(
            repository => repository.GetCounterAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// A decrease is not refunded, so it waits for the period it was scheduled against to close.
    /// The renewal that closes it is the first one priced at the smaller quantity.
    /// </summary>
    [Fact]
    public async Task A_renewal_applies_a_decrease_scheduled_for_the_period_it_is_closing()
    {
        var subscription = WithScheduledDecrease();

        await Service().RenewAsync(subscription, CancellationToken.None);

        _transition!.QuantityItems!.Single().Quantity.Should().Be(4);
        _transition.ClearPendingQuantityChange.Should().BeTrue(
            "applying the quantity and forgetting the schedule must be one write, or the next " +
            "renewal applies it again");
    }

    [Fact]
    public async Task A_renewal_charges_the_smaller_quantity_and_its_band()
    {
        var subscription = WithScheduledDecrease();

        await Service().RenewAsync(subscription, CancellationToken.None);

        // 4 users at CHF 145 falls back to the 0% band: CHF 580.00, not the 5 x 95% it was on.
        _charge!.AmountMinor.Should().Be(58_000);
    }

    [Fact]
    public async Task A_decrease_scheduled_beyond_this_period_is_left_alone()
    {
        var subscription = WithScheduledDecrease();
        subscription.PendingQuantityChange!.EffectiveAtUtc =
            subscription.CurrentPeriodEndUtc.AddMonths(1);

        await Service().RenewAsync(subscription, CancellationToken.None);

        _transition!.QuantityItems.Should().BeNull();
        _transition.ClearPendingQuantityChange.Should().BeFalse();
    }

    /// <summary>
    /// A decrease carried out by the renewal is announced in the renewal's own write.
    /// </summary>
    /// <remarks>
    /// Guards against the billing contact never hearing that their seats went down: the renewal
    /// used to emit only <c>SubscriptionRenewed</c>, so the quantity-changed email for a scheduled
    /// decrease could never be sent.
    /// </remarks>
    [Fact]
    public async Task A_renewal_carrying_out_a_scheduled_decrease_announces_it_from_the_old_quantity()
    {
        var subscription = WithScheduledDecrease();
        subscription.PendingQuantityChange!.RequestedByName = "Grace Hopper";

        await Service().RenewAsync(subscription, CancellationToken.None);

        var changed = _transition!.AdditionalEvents.Should().ContainSingle(
            "the decrease is news of its own, written with the renewal that applies it").Subject;
        changed.EventType.Should().Be(SubscriptionConstants.SubscriptionQuantityChanged);

        var payload = Payload(changed);
        payload.QuantityChanges.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new LifecycleQuantityChange
            {
                ItemKey = "user", UnitLabel = "user", PreviousQuantity = 5, Quantity = 4
            },
            "the renewal repaints its copy before pricing, and the email must still say what the " +
            "seats went down from");
        payload.ActorName.Should().Be("Grace Hopper",
            "the worker has no caller, so the email names whoever scheduled the decrease");
    }

    [Fact]
    public async Task An_ordinary_renewal_announces_nothing_but_the_renewal()
    {
        await Service().RenewAsync(NewSubscription(SubscriptionStatus.Active), CancellationToken.None);

        _transition!.AdditionalEvents.Should().BeEmpty(
            "a renewal that changes nothing must not tell the billing contact that something changed");
    }

    private static SubscriptionLifecycleEvent Payload(SubscriptionOutboxEvent outboxEvent) =>
        System.Text.Json.JsonSerializer.Deserialize<SubscriptionLifecycleEvent>(
            outboxEvent.Payload,
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    /// <summary>Five users on a 5% band, with a decrease to four waiting for the period to end.</summary>
    private static SubscriptionDetail WithScheduledDecrease()
    {
        var subscription = NewSubscription(SubscriptionStatus.Active);

        subscription.CurrentPeriodEndUtc = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);
        subscription.Price = new PriceSnapshot
        {
            CurrencyCode = "EUR",
            UnitAmountMinor = 14_500,
            QuantityItemKey = "user"
        };
        subscription.Plan = new PlanSnapshot
        {
            Code = "team",
            DisplayName = "Team",
            QuantityItems =
            [
                new PlanQuantityItem
                {
                    ItemKey = "user",
                    UnitLabel = "user",
                    MinQuantity = 1,
                    QuantityDiscountTiers =
                    [
                        new QuantityDiscountTier { MinimumQuantity = 1, MaximumQuantity = 4, DiscountBasisPoints = 0 },
                        new QuantityDiscountTier { MinimumQuantity = 5, MaximumQuantity = 9, DiscountBasisPoints = 500 }
                    ]
                }
            ]
        };
        subscription.QuantityItems =
        [
            new SubscriptionQuantityItem
            {
                ItemKey = "user", UnitLabel = "user", Quantity = 5, UnitAmountMinor = 14_500
            }
        ];
        subscription.PendingQuantityChange = new PendingQuantityChange
        {
            RequestedQuantities =
            [
                new SubscriptionQuantityItem
                {
                    ItemKey = "user", UnitLabel = "user", Quantity = 4, UnitAmountMinor = 14_500
                }
            ],
            EffectiveAtUtc = subscription.CurrentPeriodEndUtc,
            ExpectedVersion = 7
        };

        return subscription;
    }

    [Fact]
    public async Task A_successful_renewal_announces_the_period_that_has_just_become_due()
    {
        // The point of producing where the state changes: nothing has to go looking for this
        // subscription's next renewal, and the key is the period, so the sweep scheduling the same
        // one lands on the same occurrence.
        var scheduler = new Mock<ISubscriptionWorkScheduler>();
        var subscription = NewSubscription(SubscriptionStatus.Active);

        await Service(scheduler.Object).RenewAsync(subscription, CancellationToken.None);

        scheduler.Verify(
            candidate => candidate.ScheduleAsync(
                SubscriptionWorkType.Renewal,
                TenantId,
                It.Is<string>(key => key.StartsWith("renewal:", StringComparison.Ordinal)),
                It.IsAny<DateTime>(),
                It.IsAny<string>(),
                "sub-1",
                OrganizationId,
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task A_renewal_that_cannot_announce_its_next_period_is_still_a_renewal()
    {
        // The money moved and the renewal is recorded. Reporting failure because a scheduling write
        // in another database did not land would turn a bookkeeping problem into a renewal that
        // looks unfinished — and the repair sweep exists precisely to find this.
        var scheduler = new Mock<ISubscriptionWorkScheduler>();
        scheduler
            .Setup(candidate => candidate.ScheduleAsync(
                It.IsAny<SubscriptionWorkType>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("root database unreachable"));

        var subscription = NewSubscription(SubscriptionStatus.Active);

        var act = async () =>
            await Service(scheduler.Object).RenewAsync(subscription, CancellationToken.None);

        await act.Should().NotThrowAsync();

        _subscriptions.Verify(
            repository => repository.TryTransitionAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.Is<SubscriptionTransition>(transition =>
                    transition.NewStatus == SubscriptionStatus.Active),
                It.IsAny<CancellationToken>()),
            Times.Once,
            "the renewal itself still landed");
    }

    [Fact]
    public async Task A_declined_renewal_announces_nothing()
    {
        // Dunning owns the retry cadence, and it is already scheduled by the failure path. A new
        // occurrence here would be a second opinion about when to try again.
        _gateway
            .Setup(gateway => gateway.ChargeAsync(
                It.IsAny<SubscriptionChargeRequest>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(SubscriptionOperationResult<string>.Failure(
                PaymentFailureKind.ProviderRejected, "card_declined", "Declined.", "corr-1"));

        var scheduler = new Mock<ISubscriptionWorkScheduler>();

        await Service(scheduler.Object).RenewAsync(
            NewSubscription(SubscriptionStatus.Active), CancellationToken.None);

        scheduler.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_renewal_charge_carries_the_whole_discount_breakdown()
    {
        // Recorded so an invoice can explain itself later. One combined "something came off" cannot
        // be turned back into which of the three reductions produced it, and that is the question
        // somebody reading a months-old invoice actually has.
        SubscriptionChargeRequest? charged = null;
        _gateway
            .Setup(gateway => gateway.ChargeAsync(
                It.IsAny<SubscriptionChargeRequest>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .Callback((SubscriptionChargeRequest request, string _, string __, CancellationToken ___) =>
                charged = request)
            .ReturnsAsync(SubscriptionOperationResult<string>.Success("pay-1", "corr-1"));

        var subscription = NewSubscription(SubscriptionStatus.Active);
        subscription.Price.UnitAmountMinor = 100_000;
        subscription.Price.AutomaticDiscountBasisPoints = 800;
        subscription.Price.QuantityDiscountCombination = AutomaticDiscountCombination.Additive;
        subscription.Discount = new DiscountTerms
        {
            Code = "extra10",
            Kind = DiscountKind.Percent,
            PercentBasisPoints = 1_000
        };
        subscription.Plan.QuantityDiscountCombinationPolicy =
            QuantityDiscountCombinationPolicy.Stack;

        await Service().RenewAsync(subscription, CancellationToken.None);

        charged.Should().NotBeNull();
        charged!.GrossAmountMinor.Should().Be(100_000);
        charged.BuiltInDiscountMinor.Should().Be(8_000);
        charged.PromotionalDiscountMinor.Should().Be(9_200, "10% of what the 8% left");
        charged.AutomaticDiscountBasisPoints.Should().Be(800);
        charged.DiscountCombination.Should().Be("Additive");
        charged.AmountMinor.Should().Be(82_800);
    }

    /// <summary>
    /// The bug this guards against: an admin fixes a discount's precedence to "replace the price's
    /// own discount" after subscribers already redeemed it. Without a resync, the frozen terms held
    /// on the subscription keep whatever precedence was in force at signup, and the plan's Stack
    /// policy keeps applying both reductions renewal after renewal -- exactly the customer-visible
    /// overcharge the report described.
    /// </summary>
    [Fact]
    public async Task A_renewal_resyncs_a_held_discounts_campaign_precedence_from_the_catalogue()
    {
        SubscriptionChargeRequest? charged = null;
        _gateway
            .Setup(gateway => gateway.ChargeAsync(
                It.IsAny<SubscriptionChargeRequest>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .Callback((SubscriptionChargeRequest request, string _, string __, CancellationToken ___) =>
                charged = request)
            .ReturnsAsync(SubscriptionOperationResult<string>.Success("pay-1", "corr-1"));

        var subscription = NewSubscription(SubscriptionStatus.Active);
        subscription.Price.UnitAmountMinor = 100_000;
        subscription.Price.AutomaticDiscountBasisPoints = 800;
        subscription.Plan.QuantityDiscountCombinationPolicy =
            QuantityDiscountCombinationPolicy.Stack;
        subscription.Discount = new DiscountTerms
        {
            Code = "extra10",
            Kind = DiscountKind.Percent,
            PercentBasisPoints = 1_000,
            DiscountId = "discount-1",
            // Redeemed before the catalogue entry ever named a precedence -- today's
            // stacking-under-the-plan's-policy behaviour, frozen at signup.
            Campaign = new CampaignTerms()
        };

        var discounts = new Mock<ISubscriptionDiscountRepository>();
        discounts
            .Setup(repository => repository.FindByIdAsync(
                TenantId, "discount-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Discount
            {
                ItemId = "discount-1",
                TenantId = TenantId,
                Status = CatalogueStatus.Active,
                Campaign = new CampaignTerms
                {
                    Precedence = CampaignPrecedence.ReplaceBuiltIn,
                    PrecedenceConfigured = true
                }
            });

        await Service(discounts: discounts.Object).RenewAsync(subscription, CancellationToken.None);

        charged.Should().NotBeNull();
        charged!.BuiltInDiscountMinor.Should().Be(0, "the resynced precedence replaces it rather than stacking");
        charged.PromotionalDiscountMinor.Should().Be(10_000, "10% of the raw gross, not what the 8% left");
        charged.AmountMinor.Should().Be(90_000);
    }

    [Fact]
    public async Task An_undiscounted_renewal_still_states_its_gross()
    {
        // Gross is what tells a reader "nothing came off" apart from "this predates the breakdown".
        SubscriptionChargeRequest? charged = null;
        _gateway
            .Setup(gateway => gateway.ChargeAsync(
                It.IsAny<SubscriptionChargeRequest>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .Callback((SubscriptionChargeRequest request, string _, string __, CancellationToken ___) =>
                charged = request)
            .ReturnsAsync(SubscriptionOperationResult<string>.Success("pay-1", "corr-1"));

        await Service().RenewAsync(NewSubscription(SubscriptionStatus.Active), CancellationToken.None);

        charged!.GrossAmountMinor.Should().Be(8_900);
        charged.BuiltInDiscountMinor.Should().Be(0);
        charged.PromotionalDiscountMinor.Should().Be(0);
        charged.AutomaticDiscountBasisPoints.Should().BeNull();
        charged.DiscountCombination.Should().BeNull();
    }

    // ---- Recovering an Unpaid trial once a card is finally supplied --------------------------
    //
    // RecoverAsync exists for exactly one moment: a card confirmed against a subscription that
    // already lost access for want of one. What is pinned below is what makes reusing RenewAsync
    // safe for that moment rather than dangerous -- the anchor a late recovery prices against, and
    // what a declined recovery attempt must not do.

    private static SubscriptionDetail NewUnconvertedTrial(DateTime trialEndsAtUtc) => new()
    {
        ItemId = "sub-1",
        TenantId = TenantId,
        OrganizationId = OrganizationId,
        BillingAccountId = "acct-1",
        Status = SubscriptionStatus.Unpaid,
        CurrencyCode = "EUR",
        Plan = new PlanSnapshot { Code = "professional", DisplayName = "Professional" },
        Price = new PriceSnapshot { CurrencyCode = "EUR", UnitAmountMinor = 8_900 },
        // Anniversary billing, not calendar-aligned -- the case that has no stub of its own and
        // therefore no help from TryResolveTrialConversion's calendar-only branch. #353 anchors the
        // schedule at the trial's own end, which is what a correct recovery has to reproduce even
        // when it runs long after that instant.
        FeeSchedule = new BillingSchedule
        {
            Interval = BillingInterval.Month,
            IntervalCount = 1,
            AnchorInstantUtc = trialEndsAtUtc,
            TimeZoneId = "UTC",
            AnchorDayOfMonth = trialEndsAtUtc.Day
        },
        Trial = new TrialTerms { EndsAtUtc = trialEndsAtUtc, RequiresPaymentMethod = false },
        InitialChargeAmountMinor = null
    };

    [Fact]
    public async Task Recovering_a_trial_that_lapsed_weeks_ago_still_charges_the_period_it_owes()
    {
        // The trial ended 1 January; the card arrives 20 February, seven weeks later. A recovery
        // anchored on "now" would resolve whatever period February falls in and skip the one
        // actually owed -- this is the trap #353 caught for the prompt case and this closes for the
        // late one.
        var trialEndsAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        _time.Advance(new DateTimeOffset(2026, 2, 20, 9, 0, 0, TimeSpan.Zero) - _time.GetUtcNow());
        var subscription = NewUnconvertedTrial(trialEndsAtUtc);

        await Service().RecoverAsync(subscription, CancellationToken.None);

        _transition!.CurrentPeriodStartUtc.Should().Be(trialEndsAtUtc,
            "the period owed is the one right after the trial, not whichever one 20 February falls in");
        _transition.CurrentPeriodEndUtc.Should().Be(new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc));
        _charge!.AmountMinor.Should().Be(8_900, "a whole period at the quoted price, not a stub");
    }

    [Fact]
    public async Task A_successful_recovery_moves_straight_to_active()
    {
        var subscription = NewUnconvertedTrial(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        await Service().RecoverAsync(subscription, CancellationToken.None);

        _transition!.ExpectedStatus.Should().Be(SubscriptionStatus.Unpaid);
        _transition.NewStatus.Should().Be(SubscriptionStatus.Active);
    }

    [Fact]
    public async Task A_declined_recovery_stays_unpaid_rather_than_reaching_pastdue()
    {
        // The trap: PastDue is a live status. ApplyFailureAsync's ordinary branch would have moved
        // any non-PastDue subscription there on a decline, which for Unpaid means granting paid
        // access to somebody whose card was just refused.
        Decline();
        var subscription = NewUnconvertedTrial(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        await Service().RecoverAsync(subscription, CancellationToken.None);

        _transition!.ExpectedStatus.Should().Be(SubscriptionStatus.Unpaid);
        _transition.NewStatus.Should().Be(SubscriptionStatus.Unpaid);
        _transition.NewStatus.Should().NotBe(SubscriptionStatus.PastDue);
    }

    [Fact]
    public async Task A_second_recovery_after_a_decline_is_not_replayed_as_the_first_ones_result()
    {
        // The attempt count is what the charge's idempotency key is derived from. Left unmoved by a
        // declined recovery, a second attempt -- from a genuinely different card the subscriber
        // supplied afterward -- would derive the identical key the first attempt used, and the
        // gateway would hand back the stale decline instead of trying the new card at all.
        Decline();
        var subscription = NewUnconvertedTrial(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        await Service().RecoverAsync(subscription, CancellationToken.None);

        _transition!.DunningAttemptCount.Should().Be(
            1, "so the next attempt's idempotency key is not the one this decline already used");
    }

    [Fact]
    public async Task RecoverAsync_refuses_a_subscription_that_is_not_unpaid()
    {
        // Called from exactly one place. Anything reaching this method for a live subscription is
        // a caller mistake, and charging it through the wrong entry point is the failure mode this
        // guard exists to rule out entirely rather than trust every future caller to avoid.
        var subscription = NewSubscription(SubscriptionStatus.Active);

        await Service().RecoverAsync(subscription, CancellationToken.None);

        _gateway.Verify(
            gateway => gateway.ChargeAsync(
                It.IsAny<SubscriptionChargeRequest>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
        _subscriptions.Verify(
            repository => repository.TryTransitionAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<SubscriptionTransition>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// A renewal run before the paid period ends charges the next period, never the current one
    /// again.
    /// </summary>
    /// <remarks>
    /// Seen on dev through the console's advance-renewal: signed up on the 21st and charged a
    /// prorated stub to the 1st, then renewed early. "Now" still sat inside that period, so the
    /// whole month was resolved, charged in full, and written back -- the period moved backwards
    /// and days already paid for were billed a second time.
    /// </remarks>
    [Fact]
    public async Task A_renewal_run_before_the_period_ends_charges_the_next_period_not_the_current_one()
    {
        var subscription = NewSubscription(SubscriptionStatus.Active);
        subscription.CurrentPeriodStartUtc = new DateTime(2026, 8, 21, 13, 34, 0, DateTimeKind.Utc);
        subscription.CurrentPeriodEndUtc = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);

        await Service().RenewAsync(subscription, CancellationToken.None);

        _transition!.CurrentPeriodStartUtc.Should().Be(new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc));
        _transition.CurrentPeriodEndUtc.Should().Be(new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc));
        _transition.NextFeeBillingAtUtc.Should().Be(new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc));
    }

    private static SubscriptionDetail NewSubscription(SubscriptionStatus status) => new()
    {
        ItemId = "sub-1",
        TenantId = TenantId,
        OrganizationId = OrganizationId,
        BillingAccountId = "acct-1",
        Status = status,
        CurrencyCode = "EUR",
        Plan = new PlanSnapshot { Code = "professional", DisplayName = "Professional" },
        Price = new PriceSnapshot { CurrencyCode = "EUR", UnitAmountMinor = 8_900 },
        FeeSchedule = new BillingSchedule
        {
            Interval = BillingInterval.Month,
            IntervalCount = 1,
            AnchorInstantUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            TimeZoneId = "UTC",
            AnchorDayOfMonth = 1
        }
    };

    // ---- Applying a plan change scheduled for this boundary ----------------------------------

    /// <summary>
    /// The boundary a scheduled plan change was booked for installs it, in the one write that
    /// advances the period.
    /// </summary>
    /// <remarks>
    /// All of it together, deliberately: a renewal that installed the plan without its price would
    /// bill the new plan at the old rate, and one that installed both without clearing the schedule
    /// would install them again next period.
    /// </remarks>
    [Fact]
    public async Task A_due_plan_change_is_installed_by_the_renewal_that_opens_its_period()
    {
        var subscription = NewSubscription(SubscriptionStatus.Active);
        subscription.CurrentPeriodEndUtc = _time.GetUtcNow().UtcDateTime;
        subscription.PendingPlanChange = ScheduledChange(subscription.CurrentPeriodEndUtc);

        await Service().RenewAsync(subscription, CancellationToken.None);

        _transition!.Plan!.Code.Should().Be("premium");
        _transition.Price!.UnitAmountMinor.Should().Be(19_900);
        _transition.ClearPendingPlanChange.Should().BeTrue();
        _transition.FeeSchedule.Should().NotBeNull();
        _transition.UsageSchedule.Should().NotBeNull();
    }

    /// <summary>
    /// A plan change installed by the renewal is announced in the renewal's own write, from the plan
    /// being left to the plan arrived at.
    /// </summary>
    [Fact]
    public async Task A_renewal_installing_a_scheduled_plan_change_announces_it_from_the_old_plan()
    {
        var subscription = NewSubscription(SubscriptionStatus.Active);
        subscription.CurrentPeriodEndUtc = _time.GetUtcNow().UtcDateTime;
        subscription.PendingPlanChange = ScheduledChange(subscription.CurrentPeriodEndUtc);
        subscription.PendingPlanChange.RequestedByName = "Grace Hopper";

        await Service().RenewAsync(subscription, CancellationToken.None);

        var changed = _transition!.AdditionalEvents.Should().ContainSingle().Subject;
        changed.EventType.Should().Be(SubscriptionConstants.SubscriptionPlanChanged);

        var payload = Payload(changed);
        payload.PlanCode.Should().Be("premium");
        payload.PlanName.Should().Be("Premium");
        payload.PreviousPlanCode.Should().Be("professional",
            "the renewal repaints its copy with the new plan before pricing, and an email reading " +
            "'moved from Premium to Premium' tells the customer nothing");
        payload.PreviousPlanName.Should().Be("Professional");
        payload.ActorName.Should().Be("Grace Hopper");
    }

    /// <summary>
    /// A monthly-to-annual change opens an annual period, not another monthly one.
    /// </summary>
    /// <remarks>
    /// The period has to be resolved from the schedule being moved <em>onto</em>. Resolved from
    /// the outgoing monthly schedule it would charge the annual price and then persist a period
    /// ending one month later, leaving the subscription due again next month for a year it had
    /// just paid for — money taken twice for the same weeks.
    /// </remarks>
    [Fact]
    public async Task A_monthly_to_annual_change_opens_an_annual_period_not_another_month()
    {
        var subscription = NewSubscription(SubscriptionStatus.Active);
        subscription.CurrentPeriodEndUtc = _time.GetUtcNow().UtcDateTime;

        var change = ScheduledChange(subscription.CurrentPeriodEndUtc);
        change.FeeSchedule = new BillingSchedule
        {
            Interval = BillingInterval.Year,
            IntervalCount = 1,
            AnchorInstantUtc = subscription.CurrentPeriodEndUtc,
            TimeZoneId = "UTC",
            AnchorDayOfMonth = 1
        };
        subscription.PendingPlanChange = change;

        await Service().RenewAsync(subscription, CancellationToken.None);

        var opened = _transition!.CurrentPeriodEndUtc!.Value - _transition.CurrentPeriodStartUtc!.Value;
        opened.Should().BeCloseTo(TimeSpan.FromDays(365), TimeSpan.FromDays(1));
        _transition.NextFeeBillingAtUtc.Should().Be(_transition.CurrentPeriodEndUtc);
    }

    /// <summary>
    /// The renewal charges the plan being moved onto, not the one being left.
    /// </summary>
    [Fact]
    public async Task A_due_plan_change_is_charged_at_the_target_price()
    {
        var subscription = NewSubscription(SubscriptionStatus.Active);
        subscription.CurrentPeriodEndUtc = _time.GetUtcNow().UtcDateTime;
        subscription.PendingPlanChange = ScheduledChange(subscription.CurrentPeriodEndUtc);

        await Service().RenewAsync(subscription, CancellationToken.None);

        _charge!.AmountMinor.Should().Be(19_900);
    }

    /// <summary>
    /// A change booked for a later boundary is left alone by the renewals before it.
    /// </summary>
    [Fact]
    public async Task A_plan_change_booked_for_a_later_boundary_is_not_installed_yet()
    {
        var subscription = NewSubscription(SubscriptionStatus.Active);
        subscription.CurrentPeriodEndUtc = _time.GetUtcNow().UtcDateTime;
        subscription.PendingPlanChange = ScheduledChange(
            subscription.CurrentPeriodEndUtc.AddYears(1));

        await Service().RenewAsync(subscription, CancellationToken.None);

        _transition!.Plan.Should().BeNull();
        _transition.ClearPendingPlanChange.Should().BeFalse();
    }

    /// <summary>
    /// A declined renewal leaves the change pending and the subscriber on the plan they are paying
    /// for.
    /// </summary>
    /// <remarks>
    /// The same discipline a scheduled quantity change already follows: it is applied on the
    /// success path only. Installing the plan here would leave dunning retrying against a price
    /// nobody has paid for, and would hand over a plan the failed charge did not buy.
    /// </remarks>
    [Fact]
    public async Task A_declined_renewal_leaves_a_due_plan_change_pending()
    {
        var subscription = NewSubscription(SubscriptionStatus.Active);
        subscription.CurrentPeriodEndUtc = _time.GetUtcNow().UtcDateTime;
        subscription.PendingPlanChange = ScheduledChange(subscription.CurrentPeriodEndUtc);

        _gateway
            .Setup(gateway => gateway.ChargeAsync(
                It.IsAny<SubscriptionChargeRequest>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SubscriptionOperationResult<string>.Failure(
                PaymentFailureKind.ProviderRejected, "card_declined", "declined", "corr-1"));

        await Service().RenewAsync(subscription, CancellationToken.None);

        _transition!.NewStatus.Should().Be(SubscriptionStatus.PastDue);
        _transition.Plan.Should().BeNull();
        _transition.ClearPendingPlanChange.Should().BeFalse();
    }

    /// <summary>
    /// A change that keeps the same metering rhythm does not cut the open usage window short.
    /// </summary>
    [Fact]
    public async Task A_due_plan_change_on_the_same_usage_rhythm_leaves_the_usage_window_alone()
    {
        var subscription = NewSubscription(SubscriptionStatus.Active);
        subscription.CurrentPeriodEndUtc = _time.GetUtcNow().UtcDateTime;

        var change = ScheduledChange(subscription.CurrentPeriodEndUtc);
        // The rhythm the subscriber already meters on, unchanged by the move.
        subscription.UsageSchedule = change.UsageSchedule;
        subscription.PendingPlanChange = change;

        await Service().RenewAsync(subscription, CancellationToken.None);

        _transition!.OutgoingUsagePeriod.Should().BeNull();
    }

    /// <summary>
    /// A change that re-anchors metering freezes the window it is closing, in the same write.
    /// </summary>
    /// <remarks>
    /// Guards the same defect an immediate plan change guards: once <c>UsageSchedule</c> names a
    /// different rhythm, a carry-forward meter's carried-in allowance for the window just closed
    /// can no longer be resolved at all.
    /// </remarks>
    [Fact]
    public async Task A_due_plan_change_that_re_anchors_metering_freezes_the_window_it_closes()
    {
        var subscription = NewSubscription(SubscriptionStatus.Active);
        subscription.CurrentPeriodEndUtc = _time.GetUtcNow().UtcDateTime;
        subscription.UsageSchedule = new BillingSchedule
        {
            Interval = BillingInterval.Month,
            IntervalCount = 1,
            AnchorInstantUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            TimeZoneId = "UTC",
            AnchorDayOfMonth = 1
        };
        subscription.CurrentUsagePeriodStartUtc = new DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc);
        subscription.CurrentUsagePeriodEndUtc = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);

        var change = ScheduledChange(subscription.CurrentPeriodEndUtc);
        change.UsageSchedule = new BillingSchedule
        {
            Interval = BillingInterval.Year,
            IntervalCount = 1,
            AnchorInstantUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            TimeZoneId = "UTC",
            AnchorDayOfMonth = 1
        };
        subscription.PendingPlanChange = change;

        await Service().RenewAsync(subscription, CancellationToken.None);

        _transition!.OutgoingUsagePeriod.Should().NotBeNull();
        _transition.OutgoingUsagePeriod!.PeriodStartUtc.Should().Be(
            new DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc));
    }

    private static PendingPlanChange ScheduledChange(DateTime effectiveAtUtc) => new()
    {
        Plan = new PlanSnapshot { Code = "premium", DisplayName = "Premium" },
        Price = new PriceSnapshot { CurrencyCode = "EUR", UnitAmountMinor = 19_900 },
        QuantityItems = [],
        FeeSchedule = new BillingSchedule
        {
            Interval = BillingInterval.Month,
            IntervalCount = 1,
            AnchorInstantUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            TimeZoneId = "UTC",
            AnchorDayOfMonth = 1
        },
        UsageSchedule = new BillingSchedule
        {
            Interval = BillingInterval.Month,
            IntervalCount = 1,
            AnchorInstantUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            TimeZoneId = "UTC",
            AnchorDayOfMonth = 1
        },
        EffectiveAtUtc = effectiveAtUtc
    };

    // ---- Applying a discount or tax edit extended to existing subscribers ----------------------

    [Fact]
    public async Task An_extended_discount_bills_the_renewal_it_was_announced_for()
    {
        var subscription = OnPriceWithExtendedDiscount(
            effectiveAtUtc: new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc));

        await Service().RenewAsync(subscription, CancellationToken.None);

        _charge!.AutomaticDiscountBasisPoints.Should().Be(1500,
            "the subscriber was told this renewal is the first on 15% off, and the bill must say so");
        _charge.AmountMinor.Should().Be(7_565, "15% off 8,900 is 7,565");
        _transition!.Price!.AutomaticDiscountBasisPoints.Should().Be(1500,
            "every later renewal continues on the terms this one installed");
        _transition.ClearPendingPriceTerms.Should().BeTrue(
            "terms left pending after being installed would be applied and announced again");
    }

    [Fact]
    public async Task An_extended_discount_waits_for_the_renewal_it_was_announced_for()
    {
        var subscription = OnPriceWithExtendedDiscount(
            effectiveAtUtc: new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc));

        await Service().RenewAsync(subscription, CancellationToken.None);

        _charge!.AutomaticDiscountBasisPoints.Should().Be(800,
            "the subscriber was promised the old terms until October, so September is billed on them");
        _transition!.Price.Should().BeNull();
        _transition.ClearPendingPriceTerms.Should().BeFalse(
            "the change is still owed to the October renewal");
    }

    [Fact]
    public async Task An_extended_discount_for_a_price_the_subscriber_has_left_is_dropped()
    {
        var subscription = OnPriceWithExtendedDiscount(
            effectiveAtUtc: new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc));
        subscription.PendingPriceTerms!.PriceId = "price-they-left";

        await Service().RenewAsync(subscription, CancellationToken.None);

        _charge!.AutomaticDiscountBasisPoints.Should().Be(800,
            "a subscriber who moved price was quoted that price's terms, not the one they left");
        _transition!.ClearPendingPriceTerms.Should().BeTrue(
            "there is nothing left for those terms to apply to");
    }

    /// <summary>8% off today, with 15% extended to them for <paramref name="effectiveAtUtc"/>.</summary>
    private static SubscriptionDetail OnPriceWithExtendedDiscount(DateTime effectiveAtUtc)
    {
        var subscription = NewSubscription(SubscriptionStatus.Active);

        subscription.CurrentPeriodEndUtc = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);
        subscription.Price.PriceId = "price-1";
        subscription.Price.AutomaticDiscountBasisPoints = 800;
        subscription.PendingPriceTerms = new PendingPriceTerms
        {
            PriceId = "price-1",
            Terms = new PriceTerms { AutomaticDiscountBasisPoints = 1500 },
            EffectiveAtUtc = effectiveAtUtc
        };

        return subscription;
    }

    // ---- Spec 009: charges that fail after they were applied ---------------------------------

    private static PaymentDetail FailedPayment() => new()
    {
        ItemId = "pay-9",
        TenantId = TenantId,
        PaymentStatus = PaymentStatuses.Expired,
        PreciseAmount = 89m,
        CurrencyCode = "EUR",
        OrderId = "order-9",
        SubscriptionNetAmountMinor = 8_200,
        SubscriptionTaxAmountMinor = 700
    };

    private static OutstandingSettlement Outstanding(long amountMinor = 8_900) => new()
    {
        SettlementId = "settle-1",
        AmountMinor = amountMinor,
        CurrencyCode = "EUR",
        OrderId = "order-9",
        FailedPaymentDetailId = "pay-9"
    };

    private Mock<ICurrencyMinorUnitResolver> MinorUnits()
    {
        var minorUnits = new Mock<ICurrencyMinorUnitResolver>();
        long converted = 8_900;
        minorUnits.Setup(resolver => resolver.TryConvert(89m, "EUR", out converted)).Returns(true);

        return minorUnits;
    }

    [Fact]
    public async Task A_late_charge_failure_keeps_the_change_and_puts_the_amount_into_dunning()
    {
        var subscription = NewSubscription(SubscriptionStatus.Active);

        await Service(minorUnits: MinorUnits().Object)
            .RecordLateChargeFailureAsync(subscription, FailedPayment(), CancellationToken.None);

        _transition!.NewStatus.Should().Be(SubscriptionStatus.PastDue);
        _transition.DunningAttemptCount.Should().Be(1);
        _transition.OutstandingSettlement!.AmountMinor.Should().Be(8_900);
        _transition.OutstandingSettlement.NetAmountMinor.Should().Be(8_200);
        _transition.OutstandingSettlement.FailedPaymentDetailId.Should().Be("pay-9");
        _transition.Event!.EventType.Should().Be(SubscriptionConstants.SubscriptionPastDue);
        _gateway.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_second_late_failure_adds_to_the_open_settlement()
    {
        var subscription = NewSubscription(SubscriptionStatus.PastDue);
        subscription.DunningAttemptCount = 1;
        subscription.OutstandingSettlement = Outstanding(5_000);
        subscription.OutstandingSettlement.FailedPaymentDetailId = "pay-8";

        await Service(minorUnits: MinorUnits().Object)
            .RecordLateChargeFailureAsync(subscription, FailedPayment(), CancellationToken.None);

        _transition!.OutstandingSettlement!.SettlementId.Should().Be("settle-1");
        _transition.OutstandingSettlement.AmountMinor.Should().Be(13_900);
        _transition.DunningAttemptCount.Should().Be(2);
    }

    /// <summary>
    /// A hold can expire after dunning ran out. The amount waits in the settlement so recovery
    /// collects it, and the subscription stays Unpaid so no access comes back.
    /// </summary>
    [Fact]
    public async Task A_late_failure_on_an_unpaid_subscription_is_kept_for_recovery()
    {
        var subscription = NewSubscription(SubscriptionStatus.Unpaid);
        subscription.DunningAttemptCount = 4;
        subscription.OutstandingSettlement = Outstanding(5_000);
        subscription.OutstandingSettlement.FailedPaymentDetailId = "pay-8";

        await Service(minorUnits: MinorUnits().Object)
            .RecordLateChargeFailureAsync(subscription, FailedPayment(), CancellationToken.None);

        _transition!.ExpectedStatus.Should().Be(SubscriptionStatus.Unpaid);
        _transition.NewStatus.Should().Be(SubscriptionStatus.Unpaid);
        _transition.OutstandingSettlement!.SettlementId.Should().Be("settle-1");
        _transition.OutstandingSettlement.AmountMinor.Should().Be(13_900);
        _transition.OutstandingSettlement.FailedPaymentDetailId.Should().Be("pay-9");
        _gateway.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_late_failure_on_an_unpaid_subscription_opens_a_settlement_when_none_is_open()
    {
        var subscription = NewSubscription(SubscriptionStatus.Unpaid);

        await Service(minorUnits: MinorUnits().Object)
            .RecordLateChargeFailureAsync(subscription, FailedPayment(), CancellationToken.None);

        _transition!.NewStatus.Should().Be(SubscriptionStatus.Unpaid);
        _transition.RequireNoOutstandingSettlement.Should().BeTrue();
        _transition.OutstandingSettlement!.AmountMinor.Should().Be(8_900);
    }

    [Theory]
    [InlineData(SubscriptionStatus.Canceled)]
    [InlineData(SubscriptionStatus.Trialing)]
    public async Task A_late_failure_is_not_recorded_when_there_is_nothing_to_collect_against(
        SubscriptionStatus status)
    {
        await Service(minorUnits: MinorUnits().Object)
            .RecordLateChargeFailureAsync(NewSubscription(status), FailedPayment(), CancellationToken.None);

        _transition.Should().BeNull();
    }

    [Fact]
    public async Task A_dunning_retry_charges_what_is_outstanding_instead_of_the_period()
    {
        var subscription = NewSubscription(SubscriptionStatus.PastDue);
        subscription.DunningAttemptCount = 1;
        subscription.OutstandingSettlement = Outstanding();
        subscription.CurrentPeriodEndUtc = _time.GetUtcNow().UtcDateTime.AddDays(10);
        var scheduler = new Mock<ISubscriptionWorkScheduler>();

        await Service(scheduler.Object).RenewAsync(subscription, CancellationToken.None);

        _charge!.AmountMinor.Should().Be(8_900);
        _charge.OrderId.Should().Be("order-9");
        _gateway.Verify(gateway => gateway.ChargeAsync(
            It.IsAny<SubscriptionChargeRequest>(),
            SubscriptionConstants.OutstandingSettlementKeyFor("settle-1", 1),
            It.IsAny<string>(),
            It.IsAny<CancellationToken>()), Times.Once);
        _transition!.NewStatus.Should().Be(SubscriptionStatus.Active);
        _transition.ClearOutstandingSettlement.Should().BeTrue();
        _transition.DunningAttemptCount.Should().Be(0);
        _transition.NextFeeBillingAtUtc.Should().Be(subscription.CurrentPeriodEndUtc);
        _transition.Event!.EventType.Should().Be(SubscriptionConstants.SubscriptionChargeSettled);
        scheduler.Verify(s => s.ScheduleChargeSettlementWatchAsync(
            subscription, "pay-1", 1, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_declined_outstanding_retry_is_one_more_dunning_attempt()
    {
        Decline();
        var subscription = NewSubscription(SubscriptionStatus.PastDue);
        subscription.DunningAttemptCount = 1;
        subscription.OutstandingSettlement = Outstanding();
        subscription.CurrentPeriodEndUtc = _time.GetUtcNow().UtcDateTime.AddDays(10);

        await Service().RenewAsync(subscription, CancellationToken.None);

        _transition!.NewStatus.Should().Be(SubscriptionStatus.PastDue);
        _transition.DunningAttemptCount.Should().Be(2);
        _transition.OutstandingSettlement!.AttemptCount.Should().Be(1);
        _transition.Event!.EventType.Should().Be(SubscriptionConstants.SubscriptionRenewalFailed);
    }

    [Fact]
    public async Task The_last_declined_outstanding_retry_moves_to_unpaid_and_keeps_what_is_owed()
    {
        Decline();
        var subscription = NewSubscription(SubscriptionStatus.PastDue);
        subscription.DunningAttemptCount = new SubscriptionOptions().DunningMaxAttempts - 1;
        subscription.OutstandingSettlement = Outstanding();
        subscription.CurrentPeriodEndUtc = _time.GetUtcNow().UtcDateTime.AddDays(10);

        await Service().RenewAsync(subscription, CancellationToken.None);

        _transition!.NewStatus.Should().Be(SubscriptionStatus.Unpaid);
        _transition.ClearOutstandingSettlement.Should().BeFalse();
        // Rewritten rather than left alone, so the advanced attempt count survives into recovery.
        _transition.OutstandingSettlement!.SettlementId
            .Should().Be(subscription.OutstandingSettlement!.SettlementId);
    }

    [Fact]
    public async Task A_settled_outstanding_amount_lets_a_due_renewal_go_ahead()
    {
        var subscription = NewSubscription(SubscriptionStatus.PastDue);
        subscription.DunningAttemptCount = 1;
        subscription.OutstandingSettlement = Outstanding();
        subscription.CurrentPeriodEndUtc = _time.GetUtcNow().UtcDateTime;

        await Service().RenewAsync(subscription, CancellationToken.None);

        _gateway.Verify(gateway => gateway.ChargeAsync(
            It.IsAny<SubscriptionChargeRequest>(),
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<CancellationToken>()), Times.Exactly(2));
        // Amendment 2: the paid settlement left it PastDue; the renewal is what makes it Active.
        _transition!.ExpectedStatus.Should().Be(SubscriptionStatus.PastDue);
        _transition.NewStatus.Should().Be(SubscriptionStatus.Active);
        _transition.Event!.EventType.Should().Be(SubscriptionConstants.SubscriptionRenewed);
    }

    // ---- Spec 009 Amendment 2: one charge at a time ---------------------------------------------

    private static Mock<ISubscriptionChargeLease> Lease(bool granted)
    {
        var lease = new Mock<ISubscriptionChargeLease>();
        lease
            .Setup(leases => leases.TryAcquireAsync(
                It.IsAny<SubscriptionDetail>(), It.IsAny<string>(), It.IsAny<DateTime>(),
                It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(granted);

        return lease;
    }

    [Fact]
    public async Task A_held_charge_lease_charges_nothing_and_says_so()
    {
        var lease = Lease(granted: false);
        var subscription = NewSubscription(SubscriptionStatus.PastDue);
        subscription.OutstandingSettlement = Outstanding();

        var ran = await Service(chargeLeases: lease.Object).RenewAsync(subscription, CancellationToken.None);

        ran.Should().BeFalse();
        _gateway.VerifyNoOtherCalls();
        _transition.Should().BeNull();
        lease.Verify(leases => leases.ReleaseAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never, "a lease it never took is not its to release");
    }

    [Fact]
    public async Task A_granted_charge_lease_is_taken_for_a_while_and_released_after_the_charge()
    {
        var lease = Lease(granted: true);
        var subscription = NewSubscription(SubscriptionStatus.PastDue);
        subscription.OutstandingSettlement = Outstanding();
        var now = _time.GetUtcNow().UtcDateTime;

        var ran = await Service(chargeLeases: lease.Object).RenewAsync(subscription, CancellationToken.None);

        ran.Should().BeTrue();
        _charge.Should().NotBeNull();
        lease.Verify(leases => leases.TryAcquireAsync(
            subscription, It.IsAny<string>(), now.AddMinutes(5), now, It.IsAny<CancellationToken>()));
        lease.Verify(leases => leases.ReleaseAsync(
            TenantId, "sub-1", It.IsAny<string>(), CancellationToken.None), Times.Once);
    }

    [Fact]
    public async Task The_charge_lease_is_released_even_when_the_run_throws()
    {
        var lease = Lease(granted: true);
        string? taken = null;
        lease
            .Setup(leases => leases.TryAcquireAsync(
                It.IsAny<SubscriptionDetail>(), It.IsAny<string>(), It.IsAny<DateTime>(),
                It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Callback<SubscriptionDetail, string, DateTime, DateTime, CancellationToken>(
                (_, leaseId, _, _, _) => taken = leaseId)
            .ReturnsAsync(true);
        _billingAccounts
            .Setup(repository => repository.GetAsync(TenantId, "acct-1", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("database"));
        var subscription = NewSubscription(SubscriptionStatus.PastDue);
        subscription.OutstandingSettlement = Outstanding();

        var act = () => Service(chargeLeases: lease.Object).RenewAsync(subscription, CancellationToken.None);

        await act.Should().ThrowAsync<TimeoutException>();
        lease.Verify(leases => leases.ReleaseAsync(TenantId, "sub-1", taken!, CancellationToken.None), Times.Once);
    }

    // ---- Spec 009 Amendment 2: a paid settlement does not decide a due period ------------------

    private void SettlementPaysThenPeriod(bool periodPaid) =>
        _gateway
            .SetupSequence(gateway => gateway.ChargeAsync(
                It.IsAny<SubscriptionChargeRequest>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(SubscriptionOperationResult<string>.Success("pay-settle", "corr-1"))
            .ReturnsAsync(periodPaid
                ? SubscriptionOperationResult<string>.Success("pay-period", "corr-1")
                : SubscriptionOperationResult<string>.Failure(
                    PaymentFailureKind.ProviderRejected, "card_declined", "Declined.", "corr-1"));

    [Fact]
    public async Task Recovery_that_pays_the_settlement_but_not_the_period_stays_unpaid()
    {
        var subscription = NewSubscription(SubscriptionStatus.Unpaid);
        subscription.DunningAttemptCount = 4;
        subscription.OutstandingSettlement = Outstanding();
        subscription.CurrentPeriodEndUtc = _time.GetUtcNow().UtcDateTime;
        SettlementPaysThenPeriod(periodPaid: false);
        var written = TransitionsAnswering();

        await Service().RecoverAsync(subscription, CancellationToken.None);

        written[0].ClearOutstandingSettlement.Should().BeTrue();
        written[0].NewStatus.Should().Be(SubscriptionStatus.Unpaid);
        written[0].DunningAttemptCount.Should().BeNull(
            "the period's renewal key is built from the count, and a reset would replay an old decline");
        written.Should().NotContain(transition => transition.NewStatus == SubscriptionStatus.Active ||
            transition.NewStatus == SubscriptionStatus.PastDue);
        written[^1].NewStatus.Should().Be(SubscriptionStatus.Unpaid);
        written[^1].DunningAttemptCount.Should().Be(5);
    }

    [Fact]
    public async Task Recovery_that_pays_the_settlement_and_the_period_becomes_active()
    {
        var subscription = NewSubscription(SubscriptionStatus.Unpaid);
        subscription.DunningAttemptCount = 4;
        subscription.OutstandingSettlement = Outstanding();
        subscription.CurrentPeriodEndUtc = _time.GetUtcNow().UtcDateTime;
        SettlementPaysThenPeriod(periodPaid: true);
        var written = TransitionsAnswering();

        await Service().RecoverAsync(subscription, CancellationToken.None);

        written[0].NewStatus.Should().Be(SubscriptionStatus.Unpaid);
        written[^1].ExpectedStatus.Should().Be(SubscriptionStatus.Unpaid);
        written[^1].NewStatus.Should().Be(SubscriptionStatus.Active);
    }

    [Fact]
    public async Task A_pastdue_retry_that_pays_the_settlement_but_not_the_period_takes_the_next_attempt()
    {
        var subscription = NewSubscription(SubscriptionStatus.PastDue);
        subscription.DunningAttemptCount = 1;
        subscription.OutstandingSettlement = Outstanding();
        subscription.CurrentPeriodEndUtc = _time.GetUtcNow().UtcDateTime;
        SettlementPaysThenPeriod(periodPaid: false);
        var written = TransitionsAnswering();

        await Service().RenewAsync(subscription, CancellationToken.None);

        written[0].NewStatus.Should().Be(SubscriptionStatus.PastDue);
        written[^1].ExpectedStatus.Should().Be(SubscriptionStatus.PastDue);
        written[^1].NewStatus.Should().Be(SubscriptionStatus.PastDue);
        written[^1].DunningAttemptCount.Should().Be(2);
    }

    // ---- Spec 009 Amendment 1: a failed overage charge goes to dunning --------------------------

    /// <summary>Reads the subscription back as the last transition left it, as the database would.</summary>
    private void ReadsBackLastTransition(SubscriptionDetail subscription) =>
        _subscriptions
            .Setup(repository => repository.GetByIdAsync(TenantId, "sub-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                subscription.OutstandingSettlement =
                    _transition?.OutstandingSettlement ?? subscription.OutstandingSettlement;

                return subscription;
            });

    private static SubscriptionUsageInvoice OverageInvoice(string id = "inv-1", string periodKey = "M20260801T000000Z") => new()
    {
        ItemId = id,
        TenantId = TenantId,
        SubscriptionId = "sub-1",
        PeriodKey = periodKey,
        CurrencyCode = "EUR",
        TotalAmountMinor = 2_160,
        NetAmountMinor = 2_000,
        TaxAmountMinor = 160,
        DiscountAmountMinor = 0,
        Lines = [new UsageInvoiceLine { AmountMinor = 2_000 }],
        State = SubscriptionUsageInvoiceState.Pending,
        CorrelationId = "corr-usage"
    };

    [Fact]
    public async Task A_declined_overage_opens_a_settlement_and_moves_active_to_past_due()
    {
        var subscription = NewSubscription(SubscriptionStatus.Active);
        ReadsBackLastTransition(new SubscriptionDetail { ItemId = "sub-1", TenantId = TenantId });

        var outcome = await Service().RecordUsageChargeFailureAsync(
            subscription, OverageInvoice(), hasPaymentMethod: true, CancellationToken.None);

        outcome.Should().Be(UsageChargeFailureOutcome.HandedOver);
        _transition!.NewStatus.Should().Be(SubscriptionStatus.PastDue);
        _transition.DunningAttemptCount.Should().Be(1);
        var settlement = _transition.OutstandingSettlement!;
        settlement.AmountMinor.Should().Be(2_160);
        settlement.NetAmountMinor.Should().Be(2_000);
        settlement.TaxAmountMinor.Should().Be(160);
        settlement.GrossAmountMinor.Should().Be(2_000);
        settlement.UsageInvoiceIds.Should().Equal("inv-1");
        settlement.OrderId.Should().Be(
            SubscriptionConstants.UsageInvoiceOrderIdFor("sub-1", "M20260801T000000Z"));
    }

    [Fact]
    public async Task An_overage_with_no_card_moves_straight_to_unpaid_and_keeps_the_amount()
    {
        var subscription = NewSubscription(SubscriptionStatus.Active);
        ReadsBackLastTransition(new SubscriptionDetail { ItemId = "sub-1", TenantId = TenantId });

        var outcome = await Service().RecordUsageChargeFailureAsync(
            subscription, OverageInvoice(), hasPaymentMethod: false, CancellationToken.None);

        outcome.Should().Be(UsageChargeFailureOutcome.HandedOver);
        _transition!.NewStatus.Should().Be(SubscriptionStatus.Unpaid);
        _transition.OutstandingSettlement!.AmountMinor.Should().Be(2_160);
        _transition.Event!.EventType.Should().Be(SubscriptionConstants.SubscriptionUnpaid);
    }

    [Fact]
    public async Task An_overage_adds_to_a_settlement_already_open()
    {
        var subscription = NewSubscription(SubscriptionStatus.PastDue);
        subscription.DunningAttemptCount = 1;
        subscription.OutstandingSettlement = Outstanding();
        ReadsBackLastTransition(new SubscriptionDetail { ItemId = "sub-1", TenantId = TenantId });

        await Service().RecordUsageChargeFailureAsync(
            subscription, OverageInvoice(), hasPaymentMethod: true, CancellationToken.None);

        var settlement = _transition!.OutstandingSettlement!;
        settlement.SettlementId.Should().Be("settle-1");
        settlement.AmountMinor.Should().Be(8_900 + 2_160);
        settlement.OrderId.Should().Be("order-9", "the settlement keeps the order it was opened with");
        settlement.UsageInvoiceIds.Should().Equal("inv-1");
        _transition.DunningAttemptCount.Should().Be(2);
    }

    [Fact]
    public async Task The_same_overage_is_never_added_twice()
    {
        var subscription = NewSubscription(SubscriptionStatus.PastDue);
        subscription.OutstandingSettlement = Outstanding();
        subscription.OutstandingSettlement.UsageInvoiceIds.Add("inv-1");

        var outcome = await Service().RecordUsageChargeFailureAsync(
            subscription, OverageInvoice(), hasPaymentMethod: true, CancellationToken.None);

        outcome.Should().Be(UsageChargeFailureOutcome.HandedOver);
        _transition.Should().BeNull();
        subscription.OutstandingSettlement.AmountMinor.Should().Be(8_900);
    }

    [Fact]
    public async Task An_overage_during_a_trial_is_charged_again_later_rather_than_settled()
    {
        var outcome = await Service().RecordUsageChargeFailureAsync(
            NewSubscription(SubscriptionStatus.Trialing), OverageInvoice(), hasPaymentMethod: true,
            CancellationToken.None);

        outcome.Should().Be(UsageChargeFailureOutcome.Retry);
        _transition.Should().BeNull();
    }

    [Theory]
    [InlineData(SubscriptionStatus.Canceled)]
    [InlineData(SubscriptionStatus.Incomplete)]
    public async Task An_overage_on_a_subscription_that_is_not_live_is_not_collectable(SubscriptionStatus status)
    {
        var outcome = await Service().RecordUsageChargeFailureAsync(
            NewSubscription(status), OverageInvoice(), hasPaymentMethod: true, CancellationToken.None);

        outcome.Should().Be(UsageChargeFailureOutcome.NotCollectable);
        _transition.Should().BeNull();
    }

    [Fact]
    public async Task A_handover_whose_write_lost_a_race_asks_to_be_charged_again()
    {
        _subscriptions
            .Setup(repository => repository.TryTransitionAsync(
                TenantId, "sub-1", It.IsAny<SubscriptionTransition>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        _subscriptions
            .Setup(repository => repository.GetByIdAsync(TenantId, "sub-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(NewSubscription(SubscriptionStatus.PastDue));

        var outcome = await Service().RecordUsageChargeFailureAsync(
            NewSubscription(SubscriptionStatus.Active), OverageInvoice(), hasPaymentMethod: true,
            CancellationToken.None);

        outcome.Should().Be(UsageChargeFailureOutcome.Retry);
    }

    [Fact]
    public async Task A_paid_settlement_marks_its_overage_charged_and_documents_it_from_the_invoice()
    {
        var usageInvoices = new Mock<ISubscriptionUsageInvoiceRepository>();
        var documents = new Mock<ISubscriptionFinancialDocumentAnnouncer>();
        var order = new List<string>();
        var outstandingInvoice = OverageInvoice();
        outstandingInvoice.State = SubscriptionUsageInvoiceState.Outstanding;
        usageInvoices
            .Setup(repository => repository.GetByIdAsync(TenantId, "inv-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(outstandingInvoice);
        usageInvoices
            .Setup(repository => repository.TryMarkSettledAsync(TenantId, "inv-1", "pay-1", It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("settle"))
            .ReturnsAsync(true);
        SubscriptionDocumentSource? recorded = null;
        _subscriptions
            .Setup(repository => repository.TryAppendDocumentSourceAsync(
                TenantId, "sub-1", It.IsAny<SubscriptionDocumentSource>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, SubscriptionDocumentSource, CancellationToken>((_, _, source, _) =>
            {
                recorded = source;
                order.Add("record");
            })
            .ReturnsAsync(true);

        var subscription = NewSubscription(SubscriptionStatus.PastDue);
        subscription.DunningAttemptCount = 1;
        subscription.OutstandingSettlement = Outstanding(amountMinor: 8_900 + 2_160);
        subscription.OutstandingSettlement.UsageInvoiceIds.Add("inv-1");
        subscription.CurrentPeriodEndUtc = _time.GetUtcNow().UtcDateTime.AddDays(10);

        await Service(usageInvoices: usageInvoices.Object, documents: documents.Object)
            .RenewAsync(subscription, CancellationToken.None);

        _charge!.AmountMinor.Should().Be(8_900 + 2_160);
        _transition!.NewStatus.Should().Be(SubscriptionStatus.Active);
        order.Should().Equal(["record", "settle"]);
        recorded!.ChargeKind.Should().Be(SubscriptionChargeKind.Usage);
        recorded.SettledByPaymentDetailId.Should().Be("pay-1");
        recorded.PaymentDetailId.Should().BeNull("the payment also covers a plan-change amount");
        recorded.Amounts!.TotalMinor.Should().Be(2_160, "only the overage's own figures are documented");
        recorded.SourceKey.Should().Be(
            FinancialDocumentSourceKey.ForSettledUsage("sub-1", "M20260801T000000Z"));
        documents.Verify(announcer => announcer.RequestPendingAsync(
            subscription, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_paid_settlement_also_closes_an_invoice_a_dead_worker_left_pending()
    {
        var usageInvoices = new Mock<ISubscriptionUsageInvoiceRepository>();
        usageInvoices
            .Setup(repository => repository.GetByIdAsync(TenantId, "inv-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(OverageInvoice());
        var subscription = NewSubscription(SubscriptionStatus.PastDue);
        subscription.DunningAttemptCount = 1;
        subscription.OutstandingSettlement = Outstanding(amountMinor: 2_160);
        subscription.OutstandingSettlement.UsageInvoiceIds.Add("inv-1");
        subscription.CurrentPeriodEndUtc = _time.GetUtcNow().UtcDateTime.AddDays(10);

        await Service(usageInvoices: usageInvoices.Object).RenewAsync(subscription, CancellationToken.None);

        usageInvoices.Verify(repository => repository.TryMarkSettledAsync(
            TenantId, "inv-1", "pay-1", It.IsAny<CancellationToken>()), Times.Once);
    }

    // ---- #882: concurrent writes to the settlement ---------------------------------------------

    /// <summary>Each transition in order, answering with the next result (true once they run out).</summary>
    private List<SubscriptionTransition> TransitionsAnswering(params bool[] results)
    {
        var written = new List<SubscriptionTransition>();
        var queue = new Queue<bool>(results);
        _subscriptions
            .Setup(repository => repository.TryTransitionAsync(
                TenantId, "sub-1", It.IsAny<SubscriptionTransition>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, SubscriptionTransition, CancellationToken>((_, _, transition, _) =>
            {
                written.Add(transition);
                _transition = transition;
            })
            .ReturnsAsync(() => queue.Count == 0 || queue.Dequeue());

        return written;
    }

    [Fact]
    public async Task Opening_a_settlement_requires_that_none_is_stored()
    {
        await Service().RecordUsageChargeFailureAsync(
            NewSubscription(SubscriptionStatus.Active), OverageInvoice(), hasPaymentMethod: true,
            CancellationToken.None);

        _transition!.RequireNoOutstandingSettlement.Should().BeTrue();
        _transition.ExpectedOutstandingSettlementId.Should().BeNull();
        _transition.OutstandingSettlement!.Revision.Should().Be(1);
    }

    [Fact]
    public async Task Adding_to_a_settlement_requires_the_revision_it_read()
    {
        var subscription = NewSubscription(SubscriptionStatus.PastDue);
        subscription.OutstandingSettlement = Outstanding();
        subscription.OutstandingSettlement.Revision = 4;

        await Service().RecordUsageChargeFailureAsync(
            subscription, OverageInvoice(), hasPaymentMethod: true, CancellationToken.None);

        _transition!.ExpectedOutstandingSettlementId.Should().Be("settle-1");
        _transition.ExpectedOutstandingRevision.Should().Be(4);
        _transition.RequireNoOutstandingSettlement.Should().BeFalse();
        _transition.OutstandingSettlement!.Revision.Should().Be(5);
    }

    [Fact]
    public async Task A_paid_retry_only_clears_the_settlement_it_charged()
    {
        var subscription = NewSubscription(SubscriptionStatus.PastDue);
        subscription.DunningAttemptCount = 1;
        subscription.OutstandingSettlement = Outstanding();
        subscription.OutstandingSettlement.Revision = 2;
        subscription.CurrentPeriodEndUtc = _time.GetUtcNow().UtcDateTime.AddDays(10);

        await Service().RenewAsync(subscription, CancellationToken.None);

        _transition!.ClearOutstandingSettlement.Should().BeTrue();
        _transition.ExpectedOutstandingSettlementId.Should().Be("settle-1");
        _transition.ExpectedOutstandingRevision.Should().Be(2);
        _gateway.Verify(gateway => gateway.ChargeAsync(
            It.IsAny<SubscriptionChargeRequest>(),
            SubscriptionConstants.OutstandingSettlementKeyFor("settle-1", 1, 2),
            It.IsAny<string>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_paid_retry_that_lost_the_race_deducts_what_it_charged_instead_of_clearing()
    {
        var usageInvoices = new Mock<ISubscriptionUsageInvoiceRepository>();
        var paidInvoice = OverageInvoice("inv-1");
        paidInvoice.State = SubscriptionUsageInvoiceState.Outstanding;
        usageInvoices
            .Setup(repository => repository.GetByIdAsync(TenantId, "inv-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(paidInvoice);

        var subscription = NewSubscription(SubscriptionStatus.PastDue);
        subscription.DunningAttemptCount = 1;
        subscription.OutstandingSettlement = Outstanding(amountMinor: 2_160);
        subscription.OutstandingSettlement.Revision = 1;
        subscription.OutstandingSettlement.UsageInvoiceIds.Add("inv-1");
        subscription.CurrentPeriodEndUtc = _time.GetUtcNow().UtcDateTime;

        // While the charge was in flight, a second overage of 3_000 was added.
        var stored = NewSubscription(SubscriptionStatus.PastDue);
        stored.DunningAttemptCount = 2;
        stored.OutstandingSettlement = Outstanding(amountMinor: 2_160 + 3_000);
        stored.OutstandingSettlement.Revision = 2;
        stored.OutstandingSettlement.UsageInvoiceIds.AddRange(["inv-1", "inv-2"]);
        var remainder = NewSubscription(SubscriptionStatus.PastDue);
        remainder.DunningAttemptCount = 2;
        remainder.CurrentPeriodEndUtc = subscription.CurrentPeriodEndUtc;
        remainder.OutstandingSettlement = Outstanding(amountMinor: 3_000);
        remainder.OutstandingSettlement.UsageInvoiceIds.Add("inv-2");
        remainder.OutstandingSettlement.Revision = 3;
        ReadsThenAfterWrite(stored, remainder);
        var written = TransitionsAnswering(false, true);

        await Service(usageInvoices: usageInvoices.Object).RenewAsync(subscription, CancellationToken.None);

        written.Should().HaveCount(4);
        var deduction = written[1];
        deduction.ExpectedStatus.Should().Be(SubscriptionStatus.PastDue);
        deduction.NewStatus.Should().Be(SubscriptionStatus.PastDue, "the added overage is still owed");
        deduction.ClearOutstandingSettlement.Should().BeFalse();
        deduction.ExpectedOutstandingRevision.Should().Be(2);
        deduction.OutstandingSettlement!.AmountMinor.Should().Be(3_000);
        deduction.OutstandingSettlement.UsageInvoiceIds.Should().Equal("inv-2");
        deduction.OutstandingSettlement.Revision.Should().Be(3);
        usageInvoices.Verify(repository => repository.TryMarkSettledAsync(
            TenantId, "inv-1", "pay-1", It.IsAny<CancellationToken>()), Times.Once);

        // Amendment 2: the same run reads it again, charges the rest on the new revision's key,
        // keeps PastDue while the period is due, then charges the period.
        _gateway.Verify(gateway => gateway.ChargeAsync(
            It.Is<SubscriptionChargeRequest>(request => request.AmountMinor == 3_000),
            SubscriptionConstants.OutstandingSettlementKeyFor("settle-1", 1, 3),
            It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        written[2].ClearOutstandingSettlement.Should().BeTrue();
        written[2].NewStatus.Should().Be(SubscriptionStatus.PastDue, "the period is due and decides");
        written[3].ExpectedStatus.Should().Be(SubscriptionStatus.PastDue);
        written[3].NewStatus.Should().Be(SubscriptionStatus.Active);
    }

    [Fact]
    public async Task A_paid_retry_never_deducts_from_a_settlement_that_no_longer_holds_what_it_paid()
    {
        var subscription = NewSubscription(SubscriptionStatus.PastDue);
        subscription.DunningAttemptCount = 1;
        subscription.OutstandingSettlement = Outstanding(amountMinor: 8_900);
        subscription.OutstandingSettlement.Revision = 1;
        subscription.CurrentPeriodEndUtc = _time.GetUtcNow().UtcDateTime.AddDays(10);
        var stored = NewSubscription(SubscriptionStatus.PastDue);
        stored.OutstandingSettlement = Outstanding(amountMinor: 3_000);
        stored.OutstandingSettlement.Revision = 3;
        _subscriptions
            .Setup(repository => repository.GetByIdAsync(TenantId, "sub-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored);
        var written = TransitionsAnswering(false);

        await Service().RenewAsync(subscription, CancellationToken.None);

        written.Should().ContainSingle("only the refused clear; nothing may push the amount below zero");
    }

    /// <summary>The deduction's read sees <paramref name="stored"/>; the re-read after it sees what it wrote.</summary>
    private void ReadsThenAfterWrite(SubscriptionDetail stored, SubscriptionDetail afterWrite) =>
        _subscriptions
            .SetupSequence(repository => repository.GetByIdAsync(TenantId, "sub-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored)
            .ReturnsAsync(afterWrite);

    [Fact]
    public async Task A_lost_race_with_nothing_left_and_the_period_due_keeps_unpaid_until_the_period_pays()
    {
        var subscription = NewSubscription(SubscriptionStatus.Unpaid);
        subscription.DunningAttemptCount = 4;
        subscription.OutstandingSettlement = Outstanding(amountMinor: 8_900);
        subscription.OutstandingSettlement.Revision = 1;
        subscription.CurrentPeriodEndUtc = _time.GetUtcNow().UtcDateTime;
        var stored = NewSubscription(SubscriptionStatus.Unpaid);
        stored.DunningAttemptCount = 5;
        stored.CurrentPeriodEndUtc = subscription.CurrentPeriodEndUtc;
        stored.OutstandingSettlement = Outstanding(amountMinor: 8_900);
        stored.OutstandingSettlement.Revision = 2;
        var cleared = NewSubscription(SubscriptionStatus.Unpaid);
        cleared.DunningAttemptCount = 5;
        cleared.CurrentPeriodEndUtc = subscription.CurrentPeriodEndUtc;
        ReadsThenAfterWrite(stored, cleared);
        SettlementPaysThenPeriod(periodPaid: false);
        var written = TransitionsAnswering(false, true);

        await Service().RecoverAsync(subscription, CancellationToken.None);

        written[1].ClearOutstandingSettlement.Should().BeTrue();
        written[1].NewStatus.Should().Be(SubscriptionStatus.Unpaid);
        written[1].DunningAttemptCount.Should().BeNull();
        written.Should().NotContain(transition => transition.NewStatus == SubscriptionStatus.Active ||
            transition.NewStatus == SubscriptionStatus.PastDue);
        _gateway.Verify(gateway => gateway.ChargeAsync(
            It.IsAny<SubscriptionChargeRequest>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<CancellationToken>()), Times.Exactly(2), "the period is charged in the same run");
        written[^1].NewStatus.Should().Be(SubscriptionStatus.Unpaid);
        written[^1].DunningAttemptCount.Should().Be(6);
    }

    [Fact]
    public async Task A_lost_race_stops_when_the_subscription_was_cancelled_meanwhile()
    {
        var subscription = NewSubscription(SubscriptionStatus.PastDue);
        subscription.DunningAttemptCount = 1;
        subscription.OutstandingSettlement = Outstanding(amountMinor: 2_160);
        subscription.OutstandingSettlement.Revision = 1;
        subscription.CurrentPeriodEndUtc = _time.GetUtcNow().UtcDateTime;
        var stored = NewSubscription(SubscriptionStatus.PastDue);
        stored.OutstandingSettlement = Outstanding(amountMinor: 5_160);
        stored.OutstandingSettlement.Revision = 2;
        var cancelled = NewSubscription(SubscriptionStatus.Canceled);
        cancelled.OutstandingSettlement = Outstanding(amountMinor: 3_000);
        cancelled.OutstandingSettlement.Revision = 3;
        ReadsThenAfterWrite(stored, cancelled);
        var written = TransitionsAnswering(false, true);

        await Service().RenewAsync(subscription, CancellationToken.None);

        written.Should().HaveCount(2, "a failed clear and the deduction, nothing after");
        _gateway.Verify(gateway => gateway.ChargeAsync(
            It.IsAny<SubscriptionChargeRequest>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_paid_retry_clears_when_only_the_attempt_count_moved_meanwhile()
    {
        var subscription = NewSubscription(SubscriptionStatus.PastDue);
        subscription.DunningAttemptCount = 1;
        subscription.OutstandingSettlement = Outstanding(amountMinor: 8_900);
        subscription.OutstandingSettlement.Revision = 1;
        subscription.CurrentPeriodEndUtc = _time.GetUtcNow().UtcDateTime.AddDays(10);
        var stored = NewSubscription(SubscriptionStatus.PastDue);
        stored.CurrentPeriodEndUtc = subscription.CurrentPeriodEndUtc;
        stored.OutstandingSettlement = Outstanding(amountMinor: 8_900);
        stored.OutstandingSettlement.Revision = 2;
        var cleared = NewSubscription(SubscriptionStatus.Active);
        cleared.CurrentPeriodEndUtc = subscription.CurrentPeriodEndUtc;
        ReadsThenAfterWrite(stored, cleared);
        var written = TransitionsAnswering(false, true);

        await Service().RenewAsync(subscription, CancellationToken.None);

        written.Should().HaveCount(2);
        written[1].NewStatus.Should().Be(SubscriptionStatus.Active);
        written[1].ClearOutstandingSettlement.Should().BeTrue();
        written[1].ExpectedOutstandingRevision.Should().Be(2);
    }

    [Fact]
    public async Task A_paid_retry_never_brings_an_ended_subscription_back_to_active()
    {
        var subscription = NewSubscription(SubscriptionStatus.PastDue);
        subscription.DunningAttemptCount = 1;
        subscription.OutstandingSettlement = Outstanding(amountMinor: 8_900);
        subscription.OutstandingSettlement.Revision = 1;
        subscription.CurrentPeriodEndUtc = _time.GetUtcNow().UtcDateTime.AddDays(10);
        var stored = NewSubscription(SubscriptionStatus.Canceled);
        stored.OutstandingSettlement = Outstanding(amountMinor: 8_900);
        stored.OutstandingSettlement.Revision = 2;
        _subscriptions
            .Setup(repository => repository.GetByIdAsync(TenantId, "sub-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored);
        var written = TransitionsAnswering(false);

        await Service().RenewAsync(subscription, CancellationToken.None);

        written.Should().ContainSingle("only the refused clear; a cancelled subscription stays cancelled");
    }

    [Fact]
    public async Task A_paid_retry_deducts_rather_than_clears_when_the_same_total_hides_another_overage()
    {
        var subscription = NewSubscription(SubscriptionStatus.PastDue);
        subscription.DunningAttemptCount = 1;
        subscription.OutstandingSettlement = Outstanding(amountMinor: 8_900);
        subscription.OutstandingSettlement.Revision = 1;
        subscription.CurrentPeriodEndUtc = _time.GetUtcNow().UtcDateTime.AddDays(10);
        var stored = NewSubscription(SubscriptionStatus.PastDue);
        stored.OutstandingSettlement = Outstanding(amountMinor: 8_900);
        stored.OutstandingSettlement.Revision = 2;
        stored.OutstandingSettlement.NetAmountMinor = 500;
        stored.OutstandingSettlement.UsageInvoiceIds.Add("inv-2");
        var remainder = NewSubscription(SubscriptionStatus.PastDue);
        remainder.DunningAttemptCount = 1;
        remainder.CurrentPeriodEndUtc = subscription.CurrentPeriodEndUtc;
        remainder.OutstandingSettlement = Outstanding(amountMinor: 0);
        remainder.OutstandingSettlement.NetAmountMinor = 500;
        remainder.OutstandingSettlement.UsageInvoiceIds.Add("inv-2");
        remainder.OutstandingSettlement.Revision = 3;
        ReadsThenAfterWrite(stored, remainder);
        var written = TransitionsAnswering(false, true);

        await Service().RenewAsync(subscription, CancellationToken.None);

        written.Should().HaveCount(3);
        written[1].ClearOutstandingSettlement.Should().BeFalse();
        written[1].NewStatus.Should().Be(SubscriptionStatus.PastDue);
        written[1].OutstandingSettlement!.UsageInvoiceIds.Should().Equal("inv-2");
        // The same run reads it again and collects the rest (Amendment 2).
        written[2].ClearOutstandingSettlement.Should().BeTrue();
        written[2].ExpectedOutstandingRevision.Should().Be(3);
    }

    [Fact]
    public async Task A_late_failure_that_lost_the_race_adds_to_the_settlement_as_now_stored()
    {
        var subscription = NewSubscription(SubscriptionStatus.Active);
        var stored = NewSubscription(SubscriptionStatus.PastDue);
        stored.DunningAttemptCount = 1;
        stored.OutstandingSettlement = Outstanding(amountMinor: 2_160);
        stored.OutstandingSettlement.Revision = 1;
        _subscriptions
            .Setup(repository => repository.GetByIdAsync(TenantId, "sub-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored);
        var written = TransitionsAnswering(false, true);
        var payment = new PaymentDetail
        {
            ItemId = "pay-late",
            PreciseAmount = 89m,
            CurrencyCode = "EUR",
            PaymentStatus = PaymentStatuses.Expired
        };

        await Service(minorUnits: MinorUnits().Object)
            .RecordLateChargeFailureAsync(subscription, payment, CancellationToken.None);

        written.Should().HaveCount(2);
        written[0].RequireNoOutstandingSettlement.Should().BeTrue();
        written[1].ExpectedOutstandingRevision.Should().Be(1);
        written[1].OutstandingSettlement!.AmountMinor.Should().Be(2_160 + 8_900);
    }

    [Fact]
    public async Task A_paid_settlement_with_no_overage_documents_nothing_new()
    {
        var usageInvoices = new Mock<ISubscriptionUsageInvoiceRepository>();
        var documents = new Mock<ISubscriptionFinancialDocumentAnnouncer>();
        var subscription = NewSubscription(SubscriptionStatus.PastDue);
        subscription.DunningAttemptCount = 1;
        subscription.OutstandingSettlement = Outstanding();
        subscription.CurrentPeriodEndUtc = _time.GetUtcNow().UtcDateTime.AddDays(10);

        await Service(usageInvoices: usageInvoices.Object, documents: documents.Object)
            .RenewAsync(subscription, CancellationToken.None);

        usageInvoices.VerifyNoOtherCalls();
        documents.VerifyNoOtherCalls();
    }

    private sealed class OptionsStub : IOptionsMonitor<SubscriptionOptions>
    {
        public SubscriptionOptions CurrentValue { get; } = new() { DunningMaxAttempts = 4 };

        public SubscriptionOptions Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<SubscriptionOptions, string?> listener) => null;
    }
}
