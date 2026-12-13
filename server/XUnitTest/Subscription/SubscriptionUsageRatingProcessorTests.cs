using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Payment.DomainService.Enums;
using Subscription.DomainService.Entities;
using Subscription.DomainService.Enums;
using Subscription.DomainService.Outbox;
using Subscription.DomainService.Repositories;
using Subscription.DomainService.Services;
using Subscription.DomainService.Utilities;
using XUnitTest.Payment;

namespace XUnitTest.Subscription;

/// <summary>Closing a usage period, pricing its overage, and charging the resulting invoice.</summary>
public sealed class SubscriptionUsageRatingProcessorTests
{
    private const string TenantId = "tenant-1";
    private const string OrganizationId = "org-1";

    private readonly Mock<ISubscriptionRepository> _subscriptions = new();
    private readonly Mock<ISubscriptionUsageRepository> _usage = new();
    private readonly Mock<ISubscriptionUsageInvoiceRepository> _usageInvoices = new();
    private readonly Mock<IBillingAccountRepository> _billingAccounts = new();
    private readonly Mock<ISubscriptionBillingGateway> _gateway = new();
    private readonly Mock<IUsagePeriodClosureRepository> _closures = new();
    private readonly Mock<ISubscriptionRenewalService> _renewals = new();
    private readonly ControlledTimeProvider _time =
        new(new DateTimeOffset(2026, 9, 1, 0, 30, 0, TimeSpan.Zero));

    private IReadOnlyList<SubscriptionDetail> _due = [];
    private IReadOnlyList<SubscriptionUsageInvoice> _dueInvoices = [];
    private SubscriptionUsageInvoice? _createdInvoice;

    public SubscriptionUsageRatingProcessorTests()
    {
        _subscriptions
            .Setup(repository => repository.ListDueForUsageRatingAsync(
                TenantId, It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _due);

        _subscriptions
            .Setup(repository => repository.TryTransitionAsync(
                TenantId,
                It.IsAny<string>(),
                It.IsAny<SubscriptionTransition>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        _subscriptions
            .Setup(repository => repository.TryRemovePendingUsagePeriodAsync(
                TenantId, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        _subscriptions
            .Setup(repository => repository.GetByIdAsync(
                TenantId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string tenantId, string subscriptionId, CancellationToken _) =>
                NewSubscription(subscriptionId));

        _usageInvoices
            .Setup(repository => repository.GetAsync(
                TenantId, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SubscriptionUsageInvoice?)null);

        _usageInvoices
            .Setup(repository => repository.TryCreateAsync(
                It.IsAny<SubscriptionUsageInvoice>(), It.IsAny<CancellationToken>()))
            .Callback<SubscriptionUsageInvoice, CancellationToken>((invoice, _) => _createdInvoice = invoice)
            .ReturnsAsync(true);

        _usageInvoices
            .Setup(repository => repository.ListDueAsync(
                TenantId, It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _dueInvoices);

        _usageInvoices
            .Setup(repository => repository.TryMarkChargedAsync(
                TenantId, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        _usageInvoices
            .Setup(repository => repository.TryMarkAbandonedAsync(
                TenantId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        _usage
            .Setup(repository => repository.ListCountersAsync(
                TenantId, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        _usage
            .Setup(repository => repository.SummariseLedgerBySeatAsync(
                TenantId, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        _billingAccounts
            .Setup(repository => repository.GetAsync(
                TenantId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BillingAccount
            {
                ProviderName = "STRIPE",
                DefaultPaymentMethodId = "pm-1",
                ProviderCustomerId = "cus_123"
            });

        _gateway
            .Setup(gateway => gateway.ChargeAsync(
                It.IsAny<SubscriptionChargeRequest>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SubscriptionOperationResult<string>.Success("in_1", "corr-1"));
    }

    [Fact]
    public async Task A_period_with_no_overage_creates_a_no_charge_invoice()
    {
        _due = [NewSubscription("sub-1")];
        _usage
            .Setup(repository => repository.ListCountersAsync(
                TenantId, "sub-1", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([NewCounter("screening", 100)]);

        await Processor().CloseDuePeriodsAsync(TenantId, CancellationToken.None);

        _createdInvoice!.State.Should().Be(SubscriptionUsageInvoiceState.NoCharge);
        _createdInvoice.TotalAmountMinor.Should().Be(0);
        _createdInvoice.NextAttemptAtUtc.Should().BeNull();
    }

    [Fact]
    public async Task A_period_with_overage_creates_a_pending_invoice_priced_across_meters()
    {
        _due = [NewSubscription("sub-1")];
        _usage
            .Setup(repository => repository.ListCountersAsync(
                TenantId, "sub-1", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([NewCounter("screening", 700), NewCounter("envelope", 50)]);

        await Processor().CloseDuePeriodsAsync(TenantId, CancellationToken.None);

        // screening: 200 overage * 10 = 2,000. envelope has no counter overage (under included).
        _createdInvoice!.State.Should().Be(SubscriptionUsageInvoiceState.Pending);
        _createdInvoice.TotalAmountMinor.Should().Be(2_000);
        _createdInvoice.Lines.Should().ContainSingle(line => line.MeterKey == "screening");
        _createdInvoice.NextAttemptAtUtc.Should().NotBeNull();

        // What the invoice document states the overage against: the window's allowance and
        // everything used in it, as rated -- not recomputed from the plan at issue time.
        var screening = _createdInvoice.Lines.Single();
        screening.IncludedQuantity.Should().Be(500);
        screening.UsedQuantity.Should().Be(700);
        screening.OverageQuantity.Should().Be(200);
        screening.PlaceCount.Should().BeNull("the organization's own allowance is one pool");
    }

    [Fact]
    public async Task A_per_seat_overage_line_records_the_seats_behind_its_allowance()
    {
        // Spec 013: 500 per seat on 2 seats is 1,000; 1,200 used.
        var subscription = NewSubscription("sub-1");
        subscription.QuantityItems =
        [
            new SubscriptionQuantityItem { ItemKey = "seat", UnitLabel = "seat", Quantity = 2, CountsMembers = true }
        ];
        subscription.Plan.Meters[0].IncludedPerSeat = true;
        _due = [subscription];
        var counter = NewCounter("screening", 1_200);
        counter.LimitSnapshot = 1_000;
        counter.SeatsSnapshot = 2;
        _usage
            .Setup(repository => repository.ListCountersAsync(
                TenantId, "sub-1", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([counter]);

        await Processor().CloseDuePeriodsAsync(TenantId, CancellationToken.None);

        var line = _createdInvoice!.Lines.Single(candidate => candidate.MeterKey == "screening");
        line.IncludedQuantity.Should().Be(1_000);
        line.OverageQuantity.Should().Be(200);
        line.IncludedPerSeat.Should().Be(500);
        line.Seats.Should().Be(2);
    }

    /// <summary>Spec 010: counted, never priced; the ordinary meter beside it is rated as before.</summary>
    [Fact]
    public async Task An_unlimited_meter_produces_no_line_however_much_was_used()
    {
        var subscription = NewSubscription("sub-1");
        subscription.Plan.Meters.Add(new PlanMeter
        {
            MeterKey = "signature",
            Unlimited = true,
            IncludedQuantity = 0,
            OverageAllowed = false
        });
        _due = [subscription];
        _usage
            .Setup(repository => repository.ListCountersAsync(
                TenantId, "sub-1", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([NewCounter("screening", 700), NewCounter("signature", 250_000)]);

        await Processor().CloseDuePeriodsAsync(TenantId, CancellationToken.None);

        _createdInvoice!.State.Should().Be(SubscriptionUsageInvoiceState.Pending);
        _createdInvoice.TotalAmountMinor.Should().Be(2_000, "only screening's 200 overage at 10 is priced");
        _createdInvoice.Lines.Should().ContainSingle(line => line.MeterKey == "screening");
    }

    [Fact]
    public async Task A_period_whose_only_usage_is_unlimited_closes_as_no_charge()
    {
        var subscription = NewSubscription("sub-1");
        subscription.Plan.Meters.Add(new PlanMeter
        {
            MeterKey = "signature",
            Unlimited = true,
            IncludedQuantity = 0,
            OverageAllowed = false
        });
        _due = [subscription];
        _usage
            .Setup(repository => repository.ListCountersAsync(
                TenantId, "sub-1", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([NewCounter("signature", 250_000)]);

        await Processor().CloseDuePeriodsAsync(TenantId, CancellationToken.None);

        _createdInvoice!.State.Should().Be(SubscriptionUsageInvoiceState.NoCharge);
        _createdInvoice.Lines.Should().BeEmpty();
        _createdInvoice.NextAttemptAtUtc.Should().BeNull();
    }

    [Fact]
    public async Task Final_rating_uses_the_ledger_when_a_crash_left_the_counter_behind()
    {
        _due = [NewSubscription("sub-1")];
        _usage.Setup(repository => repository.ListCountersAsync(
                TenantId, "sub-1", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _usage.Setup(repository => repository.SummariseLedgerAsync(
                TenantId, "sub-1", "screening", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((700, 1));

        await Processor().CloseDuePeriodsAsync(TenantId, CancellationToken.None);

        _createdInvoice!.TotalAmountMinor.Should().Be(2_000,
            "the append-only record survives a crash before the counter projection is updated");
    }

    [Fact]
    public async Task A_monthly_closeout_never_rates_a_lifetime_capacity_meter()
    {
        var subscription = NewSubscription("sub-1");
        subscription.Plan.Meters[0].ResetPolicy = MeterResetPolicy.Never;
        _due = [subscription];
        _usage
            .Setup(repository => repository.ListCountersAsync(
                TenantId, "sub-1", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([NewCounter("screening", 700)]);

        await Processor().CloseDuePeriodsAsync(TenantId, CancellationToken.None);

        _createdInvoice!.State.Should().Be(SubscriptionUsageInvoiceState.NoCharge);
        _createdInvoice.Lines.Should().BeEmpty(
            "a lifetime capacity is enforced continuously, not sold again as monthly overage");
    }

    [Fact]
    public async Task A_plan_change_rates_the_detached_window_under_its_original_allowance()
    {
        var subscription = NewSubscription("sub-1");
        var oldPlan = subscription.Plan;
        subscription.Plan = new PlanSnapshot { Meters = [] };
        subscription.CurrentUsagePeriodEndUtc = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
        subscription.PendingUsagePeriods =
        [
            new PendingUsagePeriod
            {
                PeriodKey = "M20260801T000000Z",
                Plan = oldPlan,
                Price = subscription.Price,
                CurrencyCode = "CHF",
                CorrelationId = "change-1"
            }
        ];
        _due = [subscription];
        _usage
            .Setup(repository => repository.ListCountersAsync(
                TenantId, "sub-1", "M20260801T000000Z", It.IsAny<CancellationToken>()))
            .ReturnsAsync([NewCounter("screening", 700)]);

        var closed = await Processor().CloseDuePeriodsAsync(TenantId, CancellationToken.None);

        closed.PeriodsClosed.Should().Be(1);
        _createdInvoice!.TotalAmountMinor.Should().Be(2_000);
        _subscriptions.Verify(repository => repository.TryRemovePendingUsagePeriodAsync(
            TenantId, "sub-1", "M20260801T000000Z", It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// Every usage write lazily creates its period's closure record as Open, and a plan change
    /// never closes it — so the detached window always has an Open record, which rating used to
    /// skip forever and never invoice.
    /// </summary>
    [Fact]
    public async Task A_plan_change_window_whose_usage_left_an_open_closure_is_closed_and_rated()
    {
        var subscription = NewSubscription("sub-1");
        var oldPlan = subscription.Plan;
        subscription.Plan = new PlanSnapshot { Meters = [] };
        subscription.CurrentUsagePeriodEndUtc = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
        subscription.PendingUsagePeriods =
        [
            new PendingUsagePeriod
            {
                PeriodKey = "M20260801T000000Z",
                PeriodEndUtc = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc),
                Plan = oldPlan,
                Price = subscription.Price,
                CurrencyCode = "CHF",
                CorrelationId = "change-1"
            }
        ];
        _due = [subscription];
        _usage
            .Setup(repository => repository.ListCountersAsync(
                TenantId, "sub-1", "M20260801T000000Z", It.IsAny<CancellationToken>()))
            .ReturnsAsync([NewCounter("screening", 700)]);

        var closure = new UsagePeriodClosure
        {
            ItemId = "sub-1:M20260801T000000Z",
            TenantId = TenantId,
            SubscriptionId = "sub-1",
            PeriodKey = "M20260801T000000Z",
            State = UsagePeriodClosureState.Open,
            ActiveWriterCount = 0
        };
        _closures
            .Setup(repository => repository.GetAsync(
                TenantId, "sub-1", "M20260801T000000Z", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => closure);
        _closures
            .Setup(repository => repository.TryReserveClosingAsync(
                TenantId, "sub-1", "M20260801T000000Z", It.IsAny<DateTime>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(ClosureReservationOutcome.Reserved);
        _closures
            .Setup(repository => repository.TryCommitClosingAsync(
                TenantId, "sub-1", "M20260801T000000Z", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => closure.State = UsagePeriodClosureState.Closing)
            .ReturnsAsync(ClosureCommitOutcome.Committed);

        var closed = await Processor().CloseDuePeriodsAsync(TenantId, CancellationToken.None);

        closed.PeriodsClosed.Should().Be(1);
        _createdInvoice!.TotalAmountMinor.Should().Be(2_000);
        _subscriptions.Verify(repository => repository.TryRemovePendingUsagePeriodAsync(
            TenantId, "sub-1", "M20260801T000000Z", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_canceled_subscriptions_final_window_is_rated_from_its_own_snapshot()
    {
        var subscription = NewSubscription("sub-1");
        subscription.Status = SubscriptionStatus.Canceled;
        var planAtCancellation = subscription.Plan;
        subscription.PendingUsagePeriods =
        [
            new PendingUsagePeriod
            {
                PeriodKey = "M20260801T000000Z",
                PeriodStartUtc = subscription.CurrentUsagePeriodStartUtc,
                PeriodEndUtc = subscription.CurrentUsagePeriodEndUtc,
                Plan = planAtCancellation,
                Price = subscription.Price,
                CurrencyCode = "CHF",
                CorrelationId = "cancel-1"
            }
        ];
        _due = [subscription];
        _usage
            .Setup(repository => repository.ListCountersAsync(
                TenantId, "sub-1", "M20260801T000000Z", It.IsAny<CancellationToken>()))
            .ReturnsAsync([NewCounter("screening", 700)]);

        var closed = await Processor().CloseDuePeriodsAsync(TenantId, CancellationToken.None);

        closed.PeriodsClosed.Should().Be(1, "a canceled subscription's final overage must still be rated");
        _createdInvoice!.TotalAmountMinor.Should().Be(2_000);
        _subscriptions.Verify(repository => repository.TryRemovePendingUsagePeriodAsync(
            TenantId, "sub-1", "M20260801T000000Z", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_canceled_subscriptions_final_window_within_the_allowance_charges_nothing()
    {
        var subscription = NewSubscription("sub-1");
        subscription.Status = SubscriptionStatus.Canceled;
        subscription.PendingUsagePeriods =
        [
            new PendingUsagePeriod
            {
                PeriodKey = "M20260801T000000Z",
                PeriodStartUtc = subscription.CurrentUsagePeriodStartUtc,
                PeriodEndUtc = subscription.CurrentUsagePeriodEndUtc,
                Plan = subscription.Plan,
                Price = subscription.Price,
                CurrencyCode = "CHF",
                CorrelationId = "cancel-1"
            }
        ];
        _due = [subscription];
        _usage
            .Setup(repository => repository.ListCountersAsync(
                TenantId, "sub-1", "M20260801T000000Z", It.IsAny<CancellationToken>()))
            .ReturnsAsync([NewCounter("screening", 100)]);

        await Processor().CloseDuePeriodsAsync(TenantId, CancellationToken.None);

        _createdInvoice!.State.Should().Be(SubscriptionUsageInvoiceState.NoCharge);
        _createdInvoice.TotalAmountMinor.Should().Be(0);
    }

    /// <summary>
    /// A Canceled subscription can only appear here because it still holds a queued snapshot —
    /// the live-status filter excludes it otherwise. Its own current-window fields must not be
    /// touched a second time: the snapshot already captured that window, and advancing it again
    /// would rate the same usage under two different rows.
    /// </summary>
    [Fact]
    public async Task A_canceled_subscriptions_own_window_is_not_also_advanced_by_the_live_clock()
    {
        var subscription = NewSubscription("sub-1");
        subscription.Status = SubscriptionStatus.Canceled;
        subscription.PendingUsagePeriods =
        [
            new PendingUsagePeriod
            {
                PeriodKey = "M20260801T000000Z",
                PeriodStartUtc = subscription.CurrentUsagePeriodStartUtc,
                PeriodEndUtc = subscription.CurrentUsagePeriodEndUtc,
                Plan = subscription.Plan,
                Price = subscription.Price,
                CurrencyCode = "CHF",
                CorrelationId = "cancel-1"
            }
        ];
        _due = [subscription];
        _usage
            .Setup(repository => repository.ListCountersAsync(
                TenantId, "sub-1", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        await Processor().CloseDuePeriodsAsync(TenantId, CancellationToken.None);

        _subscriptions.Verify(
            repository => repository.TryTransitionAsync(
                TenantId,
                "sub-1",
                It.Is<SubscriptionTransition>(t =>
                    t.CurrentUsagePeriodStartUtc != null || t.CurrentUsagePeriodEndUtc != null),
                It.IsAny<CancellationToken>()),
            Times.Never,
            "advancing a canceled subscription's own usage clock would open a period nothing " +
            "will ever close");
    }

    /// <summary>
    /// Simulates a crash between the invoice being written and the pending period being cleared —
    /// the retry this sweep pass represents must finish the cleanup without billing twice.
    /// </summary>
    [Fact]
    public async Task A_retry_after_a_crash_does_not_duplicate_the_charge_but_still_clears_the_pending_period()
    {
        var subscription = NewSubscription("sub-1");
        subscription.Status = SubscriptionStatus.Canceled;
        subscription.PendingUsagePeriods =
        [
            new PendingUsagePeriod
            {
                PeriodKey = "M20260801T000000Z",
                PeriodStartUtc = subscription.CurrentUsagePeriodStartUtc,
                PeriodEndUtc = subscription.CurrentUsagePeriodEndUtc,
                Plan = subscription.Plan,
                Price = subscription.Price,
                CurrencyCode = "CHF",
                CorrelationId = "cancel-1"
            }
        ];
        _due = [subscription];
        _usageInvoices
            .Setup(repository => repository.GetAsync(
                TenantId, "sub-1", "M20260801T000000Z", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SubscriptionUsageInvoice
            {
                TenantId = TenantId,
                SubscriptionId = "sub-1",
                PeriodKey = "M20260801T000000Z",
                CurrencyCode = "CHF",
                State = SubscriptionUsageInvoiceState.Pending,
                TotalAmountMinor = 2_000
            });

        var closed = await Processor().CloseDuePeriodsAsync(TenantId, CancellationToken.None);

        closed.PeriodsClosed.Should().Be(1, "the sweep still finishes clearing the pointer left behind");
        _usageInvoices.Verify(
            repository => repository.TryCreateAsync(
                It.IsAny<SubscriptionUsageInvoice>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "the invoice this periodKey owns already exists — a second one would double-charge");
        _subscriptions.Verify(repository => repository.TryRemovePendingUsagePeriodAsync(
            TenantId, "sub-1", "M20260801T000000Z", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_pending_period_with_an_active_writer_is_left_for_the_next_pass()
    {
        var subscription = NewSubscription("sub-1");
        subscription.Status = SubscriptionStatus.Canceled;
        subscription.PendingUsagePeriods =
        [
            new PendingUsagePeriod
            {
                PeriodKey = "M20260801T000000Z",
                Plan = subscription.Plan,
                Price = subscription.Price,
                CurrencyCode = "CHF",
                CorrelationId = "cancel-1"
            }
        ];
        _due = [subscription];
        _closures
            .Setup(repository => repository.GetAsync(
                TenantId, "sub-1", "M20260801T000000Z", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UsagePeriodClosure
            {
                ItemId = "sub-1:M20260801T000000Z",
                TenantId = TenantId,
                SubscriptionId = "sub-1",
                PeriodKey = "M20260801T000000Z",
                State = UsagePeriodClosureState.Closing,
                ActiveWriterCount = 1
            });

        var closed = await Processor().CloseDuePeriodsAsync(TenantId, CancellationToken.None);

        closed.PeriodsClosed.Should().Be(0,
            "an in-flight usage write could still change the balance this would invoice");
        _createdInvoice.Should().BeNull();
        _subscriptions.Verify(
            repository => repository.TryRemovePendingUsagePeriodAsync(
                TenantId, "sub-1", "M20260801T000000Z", It.IsAny<CancellationToken>()),
            Times.Never,
            "left in place so the next sweep pass finds it again");
    }

    [Fact]
    public async Task A_pending_period_with_no_active_writers_is_rated_and_marked_closed()
    {
        var subscription = NewSubscription("sub-1");
        subscription.Status = SubscriptionStatus.Canceled;
        subscription.PendingUsagePeriods =
        [
            new PendingUsagePeriod
            {
                PeriodKey = "M20260801T000000Z",
                Plan = subscription.Plan,
                Price = subscription.Price,
                CurrencyCode = "CHF",
                CorrelationId = "cancel-1"
            }
        ];
        _due = [subscription];
        _closures
            .Setup(repository => repository.GetAsync(
                TenantId, "sub-1", "M20260801T000000Z", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UsagePeriodClosure
            {
                ItemId = "sub-1:M20260801T000000Z",
                TenantId = TenantId,
                SubscriptionId = "sub-1",
                PeriodKey = "M20260801T000000Z",
                State = UsagePeriodClosureState.Closing,
                ActiveWriterCount = 0
            });

        var closed = await Processor().CloseDuePeriodsAsync(TenantId, CancellationToken.None);

        closed.PeriodsClosed.Should().Be(1);
        _createdInvoice.Should().NotBeNull();
        _closures.Verify(
            repository => repository.TryMarkClosedAsync(
                TenantId, "sub-1", "M20260801T000000Z", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task A_pending_period_with_a_claim_still_releasing_is_left_for_the_next_pass()
    {
        var subscription = NewSubscription("sub-1");
        subscription.Status = SubscriptionStatus.Canceled;
        subscription.PendingUsagePeriods =
        [
            new PendingUsagePeriod
            {
                PeriodKey = "M20260801T000000Z",
                Plan = subscription.Plan,
                Price = subscription.Price,
                CurrencyCode = "CHF",
                CorrelationId = "cancel-1"
            }
        ];
        _due = [subscription];
        // The counter already reached zero, but a claim is still mid-release (ReleasePending) —
        // the decrement landed, or is about to, and its own state has not yet caught up. Rating
        // must still wait: HasOutstandingClaimsAsync is the second signal that catches this.
        _closures
            .Setup(repository => repository.GetAsync(
                TenantId, "sub-1", "M20260801T000000Z", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UsagePeriodClosure
            {
                ItemId = "sub-1:M20260801T000000Z",
                TenantId = TenantId,
                SubscriptionId = "sub-1",
                PeriodKey = "M20260801T000000Z",
                State = UsagePeriodClosureState.Closing,
                ActiveWriterCount = 0
            });
        _closures
            .Setup(repository => repository.HasOutstandingClaimsAsync(
                TenantId, "sub-1", "M20260801T000000Z", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var closed = await Processor().CloseDuePeriodsAsync(TenantId, CancellationToken.None);

        closed.PeriodsClosed.Should().Be(0,
            "a claim still mid-release could still be about to change the balance this would " +
            "invoice, even though the counter already reads zero");
        _createdInvoice.Should().BeNull();
    }

    /// <summary>
    /// The actual crash scenario the allowance-snapshot finding is about: the ledger append landed
    /// but the counter (and its LimitSnapshot) never did, for a window a cancellation or plan
    /// change has already cut short and queued as a PendingUsagePeriod. With no counter to freeze
    /// an allowance for on its own, final rating must trust the snapshot captured on the pending
    /// period itself rather than resolve live against a synthetic subscription's current
    /// (post-transition) status/trial/schedule.
    /// </summary>
    [Fact]
    public async Task A_pending_periods_frozen_allowance_snapshot_is_used_even_when_the_counter_never_existed()
    {
        var subscription = NewSubscription("sub-1");
        subscription.Status = SubscriptionStatus.Canceled; // post-cancellation: no trial anymore.
        subscription.PendingUsagePeriods =
        [
            new PendingUsagePeriod
            {
                PeriodKey = "M20260801T000000Z",
                PeriodStartUtc = subscription.CurrentUsagePeriodStartUtc,
                PeriodEndUtc = subscription.CurrentUsagePeriodEndUtc,
                Plan = subscription.Plan,
                Price = subscription.Price,
                CurrencyCode = "CHF",
                CorrelationId = "cancel-1",
                // The frozen trial-grant-like allowance captured before cancellation — deliberately
                // different from the plan's plain 500, which is what a live resolve against this
                // now-Canceled, no-trial subscription would fall back to.
                MeterAllowances = new Dictionary<string, decimal>(StringComparer.Ordinal)
                {
                    ["screening"] = 300
                }
            }
        ];
        _due = [subscription];
        // No counter at all: the ledger append landed, the counter projection never did.
        _usage
            .Setup(repository => repository.ListCountersAsync(
                TenantId, "sub-1", "M20260801T000000Z", It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _usage
            .Setup(repository => repository.SummariseLedgerAsync(
                TenantId, "sub-1", "screening", "M20260801T000000Z", It.IsAny<CancellationToken>()))
            .ReturnsAsync((700, 1));

        await Processor().CloseDuePeriodsAsync(TenantId, CancellationToken.None);

        // 700 - 300 (frozen) = 400 overage, at 10/unit = 4,000. Using the live plan allowance of
        // 500 instead would have priced only 200 units (2,000) — silently under-billing the
        // customer for usage their trial grant never actually covered.
        _createdInvoice!.TotalAmountMinor.Should().Be(4_000,
            "the frozen trial-grant snapshot, not the plan's plain allowance a live resolve " +
            "against the post-cancellation subscription would find");
    }

    /// <summary>
    /// A PendingUsagePeriod queued before the allowance snapshot existed carries no
    /// <see cref="PendingUsagePeriod.MeterAllowances"/> at all — production documents already in
    /// flight when this shipped. Final rating must still price them, falling back to the live
    /// resolver exactly as it did before the snapshot existed.
    /// </summary>
    [Fact]
    public async Task A_legacy_pending_period_with_no_allowance_snapshot_falls_back_to_the_live_resolver()
    {
        var subscription = NewSubscription("sub-1");
        subscription.Status = SubscriptionStatus.Canceled;
        subscription.PendingUsagePeriods =
        [
            new PendingUsagePeriod
            {
                PeriodKey = "M20260801T000000Z",
                PeriodStartUtc = subscription.CurrentUsagePeriodStartUtc,
                PeriodEndUtc = subscription.CurrentUsagePeriodEndUtc,
                Plan = subscription.Plan,
                Price = subscription.Price,
                CurrencyCode = "CHF",
                CorrelationId = "cancel-1"
                // MeterAllowances intentionally left null — a legacy document.
            }
        ];
        _due = [subscription];
        _usage
            .Setup(repository => repository.ListCountersAsync(
                TenantId, "sub-1", "M20260801T000000Z", It.IsAny<CancellationToken>()))
            .ReturnsAsync([NewCounter("screening", 700)]);

        await Processor().CloseDuePeriodsAsync(TenantId, CancellationToken.None);

        // No LimitSnapshot on the counter, so the live resolver falls back to the plan's own 500.
        // 700 - 500 = 200 overage, at 10/unit = 2,000 — the same figure this exact scenario priced
        // to before the snapshot existed (see A_canceled_subscriptions_final_window_is_rated_from_its_own_snapshot).
        _createdInvoice!.TotalAmountMinor.Should().Be(2_000,
            "a legacy document with no snapshot must still be rated, live, exactly as before");
    }

    /// <summary>
    /// A rate table authored with a very large unit amount, combined with a large but real
    /// balance, can multiply past <c>long.MaxValue</c> once the tier total is narrowed back down.
    /// There is no HTTP response here to refuse with, so the period is deferred instead of ever
    /// persisting a wrapped (and possibly negative) invoice total.
    /// </summary>
    [Fact]
    public async Task A_period_whose_overage_would_overflow_a_long_is_deferred_rather_than_mispriced()
    {
        var subscription = NewSubscription("sub-1");
        subscription.Plan.Meters[0].RateTables[0].Tiers =
        [
            new MeterTier { UpToQuantity = null, UnitAmountMinor = 5_000_000_000_000_000_000 }
        ];
        _due = [subscription];
        _usage
            .Setup(repository => repository.ListCountersAsync(
                TenantId, "sub-1", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([NewCounter("screening", 503)]); // 3 overage units.

        var closedCount = await Processor().CloseDuePeriodsAsync(TenantId, CancellationToken.None);

        _createdInvoice.Should().BeNull(
            "an invoice that could only be built from a wrapped total must never be persisted");
        _usageInvoices.Verify(
            repository => repository.TryCreateAsync(
                It.IsAny<SubscriptionUsageInvoice>(), It.IsAny<CancellationToken>()),
            Times.Never);

        // Deferred must mean genuinely untouched, not merely "no invoice": the usage clock must
        // not advance past the unbilled period, or the next sweep would never look at it again.
        closedCount.PeriodsClosed.Should().Be(0,
            "a deferred period is not closed — the next sweep must find it still due");
        _subscriptions.Verify(
            repository => repository.TryTransitionAsync(
                TenantId, "sub-1", It.IsAny<SubscriptionTransition>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "advancing the usage clock here would roll the subscription forward past usage that " +
            "was never actually billed");
    }

    /// <summary>
    /// The same overflow, but for a cut-short (PendingUsagePeriod) window on a canceled
    /// subscription. Deferring here must leave every piece of pending-period bookkeeping in
    /// place — the snapshot itself and its closure record — so the next sweep retries the period
    /// exactly as it would any other not-yet-ready one, rather than silently discarding it.
    /// </summary>
    [Fact]
    public async Task A_pending_periods_overflow_leaves_its_snapshot_and_closure_untouched()
    {
        var subscription = NewSubscription("sub-1");
        subscription.Status = SubscriptionStatus.Canceled;
        subscription.Plan.Meters[0].RateTables[0].Tiers =
        [
            new MeterTier { UpToQuantity = null, UnitAmountMinor = 5_000_000_000_000_000_000 }
        ];
        subscription.PendingUsagePeriods =
        [
            new PendingUsagePeriod
            {
                PeriodKey = "M20260801T000000Z",
                PeriodStartUtc = subscription.CurrentUsagePeriodStartUtc,
                PeriodEndUtc = subscription.CurrentUsagePeriodEndUtc,
                Plan = subscription.Plan,
                Price = subscription.Price,
                CurrencyCode = "CHF",
                CorrelationId = "cancel-1",
                MeterAllowances = new Dictionary<string, decimal> { ["screening"] = 0 }
            }
        ];
        _due = [subscription];
        _usage
            .Setup(repository => repository.ListCountersAsync(
                TenantId, "sub-1", "M20260801T000000Z", It.IsAny<CancellationToken>()))
            .ReturnsAsync([NewCounter("screening", 503)]);
        _closures
            .Setup(repository => repository.GetAsync(
                TenantId, "sub-1", "M20260801T000000Z", It.IsAny<CancellationToken>()))
            .ReturnsAsync((UsagePeriodClosure?)null);

        var closedCount = await Processor().CloseDuePeriodsAsync(TenantId, CancellationToken.None);

        closedCount.PeriodsClosed.Should().Be(0,
            "a deferred pending period is not closed — the next sweep must find it still pending");
        _createdInvoice.Should().BeNull();
        _subscriptions.Verify(
            repository => repository.TryRemovePendingUsagePeriodAsync(
                TenantId, "sub-1", "M20260801T000000Z", It.IsAny<CancellationToken>()),
            Times.Never,
            "removing the snapshot here would make the period vanish with no invoice ever created");
        _closures.Verify(
            repository => repository.TryMarkClosedAsync(
                TenantId, "sub-1", "M20260801T000000Z", It.IsAny<CancellationToken>()),
            Times.Never,
            "marking the closure Closed here would stop the next sweep from ever revisiting it");
    }

    /// <summary>
    /// A gross overage total that comfortably fits a <c>long</c> on its own can still overflow
    /// once exclusive tax is added on top — a distinct failure point from the tier-walk overflow
    /// above, which never reaches tax at all. Must be deferred the same way.
    /// </summary>
    [Fact]
    public async Task A_gross_total_that_only_overflows_after_tax_is_deferred_rather_than_mispriced()
    {
        var subscription = NewSubscription("sub-1");
        subscription.Plan.Meters[0].RateTables[0].Tiers =
        [
            new MeterTier { UpToQuantity = null, UnitAmountMinor = 9_000_000_000_000_000_000 }
        ];
        subscription.Price.TaxRateBasisPoints = 10_000; // 100% — doubles the gross once taxed.
        subscription.Price.TaxMode = TaxMode.Exclusive;
        _due = [subscription];
        _usage
            .Setup(repository => repository.ListCountersAsync(
                TenantId, "sub-1", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([NewCounter("screening", 501)]); // 1 overage unit: gross = 9e18, fits a long.

        var closedCount = await Processor().CloseDuePeriodsAsync(TenantId, CancellationToken.None);

        _createdInvoice.Should().BeNull(
            "gross plus tax overflows a long even though gross alone did not, and must never be " +
            "persisted as a wrapped total");
        closedCount.PeriodsClosed.Should().Be(0,
            "a deferred period is not closed — the next sweep must find it still due");
        _subscriptions.Verify(
            repository => repository.TryTransitionAsync(
                TenantId, "sub-1", It.IsAny<SubscriptionTransition>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Tax_is_applied_once_to_the_aggregate_not_per_meter_line()
    {
        var subscription = NewSubscription("sub-1");
        subscription.Price.TaxRateBasisPoints = 1_000; // 10%
        _due = [subscription];
        _usage
            .Setup(repository => repository.ListCountersAsync(
                TenantId, "sub-1", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([NewCounter("screening", 700), NewCounter("envelope", 300)]);

        await Processor().CloseDuePeriodsAsync(TenantId, CancellationToken.None);

        // screening: 200 * 10 = 2,000. envelope: 200 * 20 = 4,000. Subtotal 6,000, +10% tax = 6,600.
        _createdInvoice!.TaxAmountMinor.Should().Be(600);
        _createdInvoice.TotalAmountMinor.Should().Be(6_600);
        _createdInvoice.Lines.Sum(line => line.AmountMinor).Should().Be(6_000,
            "tax is on the aggregate, never split back across individual meter lines");
    }

    [Fact]
    public async Task Overage_on_an_inclusive_price_charges_the_configured_amount_and_finds_the_tax_inside_it()
    {
        // Overage is priced by the same price the subscription was sold on, so it is quoted the same
        // way. Adding tax on top of an inclusive plan's overage would charge more than the meter's
        // published rate says.
        var subscription = NewSubscription("sub-1");
        subscription.Price.TaxRateBasisPoints = 1_000;
        subscription.Price.TaxMode = TaxMode.Inclusive;
        _due = [subscription];
        _usage
            .Setup(repository => repository.ListCountersAsync(
                TenantId, "sub-1", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([NewCounter("screening", 700)]);

        await Processor().CloseDuePeriodsAsync(TenantId, CancellationToken.None);

        // 200 units over at 10 each is 2,000, and 2,000 × 1,000 / 11,000 is 182 of tax inside it.
        _createdInvoice!.TotalAmountMinor.Should().Be(2_000);
        _createdInvoice.TaxAmountMinor.Should().Be(182);
        _createdInvoice.NetAmountMinor.Should().Be(1_818);
    }

    [Fact]
    public async Task An_invoice_records_the_rate_and_mode_it_was_raised_under()
    {
        // Recorded, not recomputed later. The catalogue can be edited the day after this invoice is
        // charged, and a charged invoice has to keep describing itself the way it was charged.
        var subscription = NewSubscription("sub-1");
        subscription.Price.TaxRateBasisPoints = 770;
        subscription.Price.TaxMode = TaxMode.Exclusive;
        _due = [subscription];
        _usage
            .Setup(repository => repository.ListCountersAsync(
                TenantId, "sub-1", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([NewCounter("screening", 700)]);

        await Processor().CloseDuePeriodsAsync(TenantId, CancellationToken.None);

        _createdInvoice!.TaxRateBasisPoints.Should().Be(770);
        _createdInvoice.TaxMode.Should().Be(TaxMode.Exclusive);
        _createdInvoice.NetAmountMinor.Should().Be(2_000);
        _createdInvoice.TaxAmountMinor.Should().Be(154);
        _createdInvoice.TotalAmountMinor.Should().Be(2_150, "21.54 is rounded to the nearest CHF 0.50 (spec 012)");
    }

    [Fact]
    public async Task Overage_is_discounted_by_the_prices_automatic_discount_before_tax()
    {
        // Overage is a charge the price produces, so the price's own discount reaches it. Before tax,
        // because tax is owed on what is actually charged.
        var subscription = NewSubscription("sub-1");
        subscription.Price.AutomaticDiscountBasisPoints = 800;
        subscription.Price.TaxRateBasisPoints = 1_000;
        subscription.Price.TaxMode = TaxMode.Exclusive;
        _due = [subscription];
        _usage
            .Setup(repository => repository.ListCountersAsync(
                TenantId, "sub-1", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([NewCounter("screening", 700)]);

        await Processor().CloseDuePeriodsAsync(TenantId, CancellationToken.None);

        // 2,000 of overage, 8% off is 160, leaving 1,840 to tax at 10%.
        _createdInvoice!.Lines.Sum(line => line.AmountMinor).Should().Be(2_000,
            "the lines say what was used; the discount is on the invoice, not inside a meter");
        _createdInvoice.DiscountAmountMinor.Should().Be(160);
        _createdInvoice.AutomaticDiscountBasisPoints.Should().Be(800);
        _createdInvoice.NetAmountMinor.Should().Be(1_840);
        _createdInvoice.TaxAmountMinor.Should().Be(184);
        _createdInvoice.TotalAmountMinor.Should().Be(2_000, "20.24 is rounded to the nearest CHF 0.50 (spec 012)");

        // No band takes part in metered usage, so the invoice records the rate that applied and no
        // combination — rather than naming one it never used.
        _createdInvoice.AutomaticDiscountBasisPoints.Should().Be(800);
    }

    [Fact]
    public async Task Overage_on_a_price_without_an_automatic_discount_is_unchanged()
    {
        // Every metered plan that exists today is this shape, and its overage invoices must come out
        // to the same figure they always did.
        var subscription = NewSubscription("sub-1");
        _due = [subscription];
        _usage
            .Setup(repository => repository.ListCountersAsync(
                TenantId, "sub-1", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([NewCounter("screening", 700)]);

        await Processor().CloseDuePeriodsAsync(TenantId, CancellationToken.None);

        _createdInvoice!.TotalAmountMinor.Should().Be(2_000);
        _createdInvoice.DiscountAmountMinor.Should().Be(0);
        _createdInvoice.AutomaticDiscountBasisPoints.Should().BeNull();
    }

    [Fact]
    public async Task An_existing_invoice_is_not_recreated()
    {
        _due = [NewSubscription("sub-1")];
        _usageInvoices
            .Setup(repository => repository.GetAsync(
                TenantId, "sub-1", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SubscriptionUsageInvoice());

        await Processor().CloseDuePeriodsAsync(TenantId, CancellationToken.None);

        _usageInvoices.Verify(
            repository => repository.TryCreateAsync(
                It.IsAny<SubscriptionUsageInvoice>(), It.IsAny<CancellationToken>()),
            Times.Never);
        // The period still advances even though the invoice already existed.
        _subscriptions.Verify(
            repository => repository.TryTransitionAsync(
                TenantId, "sub-1", It.IsAny<SubscriptionTransition>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task A_worker_outage_spanning_three_periods_rates_all_three()
    {
        var subscription = NewSubscription("sub-1");
        subscription.CurrentUsagePeriodStartUtc = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        subscription.CurrentUsagePeriodEndUtc = new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc);
        _due = [subscription];

        var closed = await Processor().CloseDuePeriodsAsync(TenantId, CancellationToken.None);

        // June, July and August all close before the September "now" is reached.
        closed.PeriodsClosed.Should().Be(3);
        _usageInvoices.Verify(
            repository => repository.TryCreateAsync(
                It.IsAny<SubscriptionUsageInvoice>(), It.IsAny<CancellationToken>()),
            Times.Exactly(3));
    }

    [Fact]
    public async Task Nothing_due_closes_nothing()
    {
        _due = [];

        var closed = await Processor().CloseDuePeriodsAsync(TenantId, CancellationToken.None);

        closed.PeriodsClosed.Should().Be(0);
        _usageInvoices.Verify(
            repository => repository.TryCreateAsync(
                It.IsAny<SubscriptionUsageInvoice>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task A_lost_compare_and_set_stops_advancing_that_subscription()
    {
        _due = [NewSubscription("sub-1")];
        _subscriptions
            .Setup(repository => repository.TryTransitionAsync(
                TenantId, "sub-1", It.IsAny<SubscriptionTransition>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var closed = await Processor().CloseDuePeriodsAsync(TenantId, CancellationToken.None);

        closed.PeriodsClosed.Should().Be(0);
    }

    [Fact]
    public async Task A_successful_charge_marks_the_invoice_charged_and_emits_an_event()
    {
        _dueInvoices = [NewInvoice()];

        await Processor().ChargeDueInvoicesAsync(TenantId, CancellationToken.None);

        _usageInvoices.Verify(
            repository => repository.TryMarkChargedAsync(
                TenantId, "inv-1", "in_1", It.IsAny<CancellationToken>()),
            Times.Once);
        _subscriptions.Verify(
            repository => repository.TryAppendEventAsync(
                TenantId,
                "sub-1",
                It.Is<SubscriptionOutboxEvent>(e => e.EventType == SubscriptionConstants.UsageRated),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    /// <summary>
    /// Spec 006: a bank-transfer customer's overage is recorded as an invoice, never charged, and
    /// never retried or abandoned for lacking a card.
    /// </summary>
    [Fact]
    public async Task An_offline_overage_is_recorded_as_an_invoice_and_never_charged()
    {
        _dueInvoices = [NewInvoice()];
        var offline = NewSubscription("sub-1");
        offline.CollectionMethod = SubscriptionCollectionMethod.OfflineInvoice;
        _subscriptions
            .Setup(repository => repository.GetByIdAsync(TenantId, "sub-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(offline);
        _usageInvoices
            .Setup(repository => repository.TryMarkRecordedOfflineAsync(
                TenantId, "inv-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var order = new List<string>();
        SubscriptionDocumentSource? recorded = null;
        _subscriptions
            .Setup(repository => repository.TryAppendDocumentSourceAsync(
                TenantId, "sub-1", It.IsAny<SubscriptionDocumentSource>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string _, SubscriptionDocumentSource source, CancellationToken _) =>
            {
                recorded = source;
                order.Add("record");
            })
            .ReturnsAsync(true);
        _usageInvoices
            .Setup(repository => repository.TryMarkRecordedOfflineAsync(
                TenantId, "inv-1", It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("settle"))
            .ReturnsAsync(true);

        await Processor().ChargeDueInvoicesAsync(TenantId, CancellationToken.None);

        _gateway.Verify(
            gateway => gateway.ChargeAsync(
                It.IsAny<SubscriptionChargeRequest>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>()),
            Times.Never,
            "the customer pays this contract by bank transfer, so a card on file is never charged");
        recorded!.ChargeKind.Should().Be(SubscriptionChargeKind.Usage);
        recorded.Amounts!.TotalMinor.Should().Be(2_000);
        order.Should().Equal(
            ["record", "settle"],
            because: "settling first could leave an invoice marked done that nobody ever documents");
        _usageInvoices.Verify(
            repository => repository.TryMarkChargedAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "charged would claim money moved");
    }

    [Fact]
    public async Task A_declined_charge_hands_the_invoice_to_the_subscriptions_dunning()
    {
        _dueInvoices = [NewInvoice()];
        Decline();
        Renewals(UsageChargeFailureOutcome.HandedOver);

        await Processor().ChargeDueInvoicesAsync(TenantId, CancellationToken.None);

        _renewals.Verify(
            renewals => renewals.RecordUsageChargeFailureAsync(
                It.Is<SubscriptionDetail>(subscription => subscription.ItemId == "sub-1"),
                It.Is<SubscriptionUsageInvoice>(invoice => invoice.ItemId == "inv-1"),
                true,
                It.IsAny<CancellationToken>()),
            Times.Once);
        _usageInvoices.Verify(
            repository => repository.TryMarkOutstandingAsync(
                TenantId, "inv-1", "card_declined", It.IsAny<CancellationToken>()),
            Times.Once);
        _usageInvoices.Verify(
            repository => repository.RescheduleAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<DateTime>(),
                It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "the overage no longer has retries of its own; dunning collects it");
        _usageInvoices.Verify(
            repository => repository.TryMarkAbandonedAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task No_payment_method_hands_over_without_calling_the_gateway()
    {
        _dueInvoices = [NewInvoice()];
        _billingAccounts
            .Setup(repository => repository.GetAsync(
                TenantId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BillingAccount { ProviderName = "STRIPE", DefaultPaymentMethodId = null });
        Renewals(UsageChargeFailureOutcome.HandedOver);

        await Processor().ChargeDueInvoicesAsync(TenantId, CancellationToken.None);

        _gateway.Verify(
            gateway => gateway.ChargeAsync(
                It.IsAny<SubscriptionChargeRequest>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _renewals.Verify(
            renewals => renewals.RecordUsageChargeFailureAsync(
                It.IsAny<SubscriptionDetail>(), It.IsAny<SubscriptionUsageInvoice>(), false,
                It.IsAny<CancellationToken>()),
            Times.Once);
        _usageInvoices.Verify(
            repository => repository.TryMarkOutstandingAsync(
                TenantId, "inv-1", "no_payment_method", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task A_handover_that_did_not_stick_charges_again_later_on_a_fresh_key()
    {
        _dueInvoices = [NewInvoice(attemptCount: 1)];
        Decline();
        Renewals(UsageChargeFailureOutcome.Retry);

        await Processor().ChargeDueInvoicesAsync(TenantId, CancellationToken.None);

        _usageInvoices.Verify(
            repository => repository.RescheduleAsync(
                TenantId, "inv-1", 2, _time.GetUtcNow().UtcDateTime.AddHours(24), "card_declined",
                It.IsAny<CancellationToken>()),
            Times.Once);
        _usageInvoices.Verify(
            repository => repository.TryMarkOutstandingAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task A_subscription_that_is_no_longer_live_abandons_and_emits_a_failure_event()
    {
        _dueInvoices = [NewInvoice()];
        Decline();
        Renewals(UsageChargeFailureOutcome.NotCollectable);

        await Processor().ChargeDueInvoicesAsync(TenantId, CancellationToken.None);

        _usageInvoices.Verify(
            repository => repository.TryMarkAbandonedAsync(
                TenantId, "inv-1", It.IsAny<CancellationToken>()),
            Times.Once);
        _subscriptions.Verify(
            repository => repository.TryAppendEventAsync(
                TenantId,
                "sub-1",
                It.Is<SubscriptionOutboxEvent>(e => e.EventType == SubscriptionConstants.UsageRatingFailed),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task An_invoice_already_in_the_settlement_is_never_charged_twice()
    {
        _dueInvoices = [NewInvoice()];
        _subscriptions
            .Setup(repository => repository.GetByIdAsync(
                TenantId, "sub-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var subscription = NewSubscription("sub-1");
                subscription.Status = SubscriptionStatus.PastDue;
                subscription.OutstandingSettlement = new OutstandingSettlement { UsageInvoiceIds = ["inv-1"] };

                return subscription;
            });

        await Processor().ChargeDueInvoicesAsync(TenantId, CancellationToken.None);

        _gateway.Verify(
            gateway => gateway.ChargeAsync(
                It.IsAny<SubscriptionChargeRequest>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "a worker died after handing it over; charging it now would collect the overage twice");
        _usageInvoices.Verify(
            repository => repository.TryMarkOutstandingAsync(
                TenantId, "inv-1", It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Once);
        _renewals.VerifyNoOtherCalls();
    }

    private void Decline() =>
        _gateway
            .Setup(gateway => gateway.ChargeAsync(
                It.IsAny<SubscriptionChargeRequest>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SubscriptionOperationResult<string>.Failure(
                PaymentFailureKind.ProviderRejected, "card_declined", "declined", "corr-1"));

    private void Renewals(UsageChargeFailureOutcome outcome) =>
        _renewals
            .Setup(renewals => renewals.RecordUsageChargeFailureAsync(
                It.IsAny<SubscriptionDetail>(), It.IsAny<SubscriptionUsageInvoice>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(outcome);

    private static SubscriptionUsageInvoice NewInvoice(int attemptCount = 0) => new()
    {
        ItemId = "inv-1",
        TenantId = TenantId,
        OrganizationId = OrganizationId,
        SubscriptionId = "sub-1",
        PeriodKey = "M20260801T000000Z",
        CurrencyCode = "CHF",
        TotalAmountMinor = 2_000,
        AttemptCount = attemptCount,
        State = SubscriptionUsageInvoiceState.Pending,
        CorrelationId = "corr-1"
    };

    private SubscriptionUsageRatingProcessor Processor() => new(
        _subscriptions.Object,
        _usage.Object,
        _usageInvoices.Object,
        _billingAccounts.Object,
        _gateway.Object,
        new SubscriptionOutboxEventFactory(),
        new OptionsStub(),
        NullLogger<SubscriptionUsageRatingProcessor>.Instance,
        _time,
        closures: _closures.Object,
        renewals: _renewals.Object);

    private static SubscriptionDetail NewSubscription(string id) => new()
    {
        ItemId = id,
        TenantId = TenantId,
        OrganizationId = OrganizationId,
        Status = SubscriptionStatus.Active,
        CurrencyCode = "CHF",
        CurrentUsagePeriodStartUtc = new DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc),
        CurrentUsagePeriodEndUtc = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc),
        UsageSchedule = new BillingSchedule
        {
            Interval = BillingInterval.Month,
            IntervalCount = 1,
            AnchorInstantUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            TimeZoneId = "UTC",
            AnchorDayOfMonth = 1
        },
        Plan = new PlanSnapshot
        {
            Meters =
            [
                new PlanMeter
                {
                    MeterKey = "screening",
                    IncludedQuantity = 500,
                    OverageAllowed = true,
                    RateTables =
                    [
                        new MeterRateTable
                        {
                            CurrencyCode = "CHF",
                            Tiers = [new MeterTier { UpToQuantity = null, UnitAmountMinor = 10 }]
                        }
                    ]
                },
                new PlanMeter
                {
                    MeterKey = "envelope",
                    IncludedQuantity = 100,
                    OverageAllowed = true,
                    RateTables =
                    [
                        new MeterRateTable
                        {
                            CurrencyCode = "CHF",
                            Tiers = [new MeterTier { UpToQuantity = null, UnitAmountMinor = 20 }]
                        }
                    ]
                }
            ]
        }
    };

    /// <remarks>
    /// Found testing on dev: every place counts against its own allowance, but rating keyed the
    /// place counters by meter alone — two places on one meter threw, and no invoice was created —
    /// and summed every place against a single place's allowance.
    /// </remarks>
    [Fact]
    public async Task Places_within_their_own_allowances_owe_no_overage_whatever_their_total()
    {
        _due = [UserWise("sub-1")];
        _usage
            .Setup(repository => repository.ListCountersAsync(
                TenantId, "sub-1", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([PlaceCounter(1, 400), PlaceCounter(2, 400), PlaceCounter(3, 400)]);

        await Processor().CloseDuePeriodsAsync(TenantId, CancellationToken.None);

        _createdInvoice!.State.Should().Be(SubscriptionUsageInvoiceState.NoCharge,
            "1,200 used across three places of 500 each is nobody over");
        _createdInvoice.TotalAmountMinor.Should().Be(0);
    }

    [Fact]
    public async Task Overage_is_what_each_place_went_past_its_own_allowance()
    {
        _due = [UserWise("sub-1")];
        _usage
            .Setup(repository => repository.ListCountersAsync(
                TenantId, "sub-1", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            // One written before the counter stored its seat: known by its id alone.
            .ReturnsAsync([PlaceCounter(1, 700), PlaceCounter(2, 300, storedSeat: false)]);

        await Processor().CloseDuePeriodsAsync(TenantId, CancellationToken.None);

        var line = _createdInvoice!.Lines.Should().ContainSingle().Subject;
        line.OverageQuantity.Should().Be(200, "place 1 went 200 past its 500; place 2 is under its own");
        line.PlaceCount.Should().Be(2, "the invoice says the figures are summed over places");
        line.UsedQuantity.Should().Be(1_000);
        line.IncludedQuantity.Should().Be(1_000);
        _createdInvoice.TotalAmountMinor.Should().Be(2_000);
    }

    [Fact]
    public async Task A_place_is_rated_from_the_ledger_when_its_counter_fell_behind()
    {
        _due = [UserWise("sub-1")];
        _usage
            .Setup(repository => repository.ListCountersAsync(
                TenantId, "sub-1", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([PlaceCounter(1, 600)]);
        _usage
            .Setup(repository => repository.SummariseLedgerBySeatAsync(
                TenantId, "sub-1", "screening", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([(1, 700m, 3L)]);

        await Processor().CloseDuePeriodsAsync(TenantId, CancellationToken.None);

        _createdInvoice!.TotalAmountMinor.Should().Be(2_000);
    }

    [Fact]
    public async Task A_period_holding_entries_that_name_no_place_is_rated_from_the_place_counters()
    {
        _due = [UserWise("sub-1")];
        _usage
            .Setup(repository => repository.ListCountersAsync(
                TenantId, "sub-1", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([PlaceCounter(1, 600), PlaceCounter(2, 100)]);
        _usage
            .Setup(repository => repository.SummariseLedgerBySeatAsync(
                TenantId, "sub-1", "screening", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([(null, 700m, 5L), (1, 5m, 1L)]);

        await Processor().CloseDuePeriodsAsync(TenantId, CancellationToken.None);

        _createdInvoice!.Lines.Single().OverageQuantity.Should().Be(100,
            "the ledger cannot say whose the unmarked entries were, so each place's counter answers");
    }

    /// <remarks>
    /// Spec 002: a place's bought credits are allowance. A cut-short window rates every place
    /// against the frozen plan figure, and used to stop there, billing the credits a place had
    /// already paid for a second time as overage.
    /// </remarks>
    [Fact]
    public async Task A_cut_short_window_does_not_bill_a_places_credit_paid_usage_as_overage()
    {
        var subscription = UserWise("sub-1");
        subscription.Status = SubscriptionStatus.Canceled;
        subscription.PendingUsagePeriods =
        [
            new PendingUsagePeriod
            {
                PeriodKey = "M20260801T000000Z",
                PeriodStartUtc = subscription.CurrentUsagePeriodStartUtc,
                PeriodEndUtc = subscription.CurrentUsagePeriodEndUtc,
                Plan = subscription.Plan,
                Price = subscription.Price,
                CurrencyCode = "CHF",
                CorrelationId = "cancel-1",
                MeterAllowances = new Dictionary<string, decimal>(StringComparer.Ordinal)
                {
                    ["screening"] = 500,
                    ["envelope"] = 100
                }
            }
        ];
        _due = [subscription];
        var place = PlaceCounter(1, 550);
        place.LimitSnapshot = 500;
        place.PurchasedConsumed = 50;
        _usage
            .Setup(repository => repository.ListCountersAsync(
                TenantId, "sub-1", "M20260801T000000Z", It.IsAny<CancellationToken>()))
            .ReturnsAsync([place]);

        await Processor().CloseDuePeriodsAsync(TenantId, CancellationToken.None);

        _createdInvoice!.TotalAmountMinor.Should().Be(0,
            "the 50 units past the plan's 500 were paid for with credits the place bought");
    }

    [Fact]
    public async Task A_frozen_allowance_holds_the_plans_figure_without_credits_drawn_so_far()
    {
        var subscription = NewSubscription("sub-1");
        var usage = new Mock<ISubscriptionUsageRepository>();
        usage
            .Setup(repository => repository.ListCountersAsync(
                TenantId, "sub-1", "M20260801T000000Z", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new SubscriptionUsageCounter
            {
                MeterKey = "screening",
                Balance = 540,
                LimitSnapshot = 500,
                PurchasedConsumed = 40
            }]);

        var snapshot = await MeterAllowanceSnapshot.CaptureAsync(
            subscription,
            new BillingPeriod(0, subscription.CurrentUsagePeriodStartUtc, subscription.CurrentUsagePeriodEndUtc, "M20260801T000000Z"),
            usage.Object,
            new MeterAllowanceResolver(usage.Object),
            CancellationToken.None);

        snapshot!["screening"].Should().Be(500,
            "rating adds each counter's credits back at close; freezing them here would count credits drawn so far twice");
    }

    private static SubscriptionDetail UserWise(string id)
    {
        var subscription = NewSubscription(id);
        subscription.Plan.SubscriberScope = SubscriberScope.User;
        return subscription;
    }

    private static SubscriptionUsageCounter PlaceCounter(int seat, long balance, bool storedSeat = true) => new()
    {
        ItemId = SubscriptionUsageCounter.CreateId("sub-1", "screening", "M2026-08", seat),
        MeterKey = "screening",
        SeatNumber = storedSeat ? seat : null,
        Balance = balance
    };

    private static SubscriptionUsageCounter NewCounter(string meterKey, long balance) => new()
    {
        MeterKey = meterKey,
        Balance = balance
    };

    private sealed class OptionsStub : IOptionsMonitor<SubscriptionOptions>
    {
        public SubscriptionOptions CurrentValue { get; } = new();

        public SubscriptionOptions Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<SubscriptionOptions, string?> listener) => null;
    }
}
