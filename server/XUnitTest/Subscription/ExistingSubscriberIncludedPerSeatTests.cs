using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Subscription.DomainService.Entities;
using Subscription.DomainService.Enums;
using Subscription.DomainService.Repositories;
using Subscription.DomainService.Services;
using Subscription.DomainService.Utilities;
using XUnitTest.Payment;

namespace XUnitTest.Subscription;

/// <summary>
/// "Included per seat" reaching subscribers already on a plan, from their next window (spec 013).
/// </summary>
public sealed class ExistingSubscriberIncludedPerSeatTests
{
    private const string TenantId = "tenant-1";
    private const string PlanId = "plan-1";

    private readonly Mock<ISubscriptionRepository> _subscriptions = new();
    private readonly Mock<ISubscriptionUsageRepository> _usage = new();
    private readonly Mock<ISubscriptionAuditTrail> _audit = new();
    private readonly ControlledTimeProvider _time =
        new(new DateTimeOffset(2026, 8, 14, 12, 0, 0, TimeSpan.Zero));

    private List<SubscriptionDetail> _onPlan = [];

    public ExistingSubscriberIncludedPerSeatTests()
    {
        _subscriptions
            .Setup(repository => repository.ListRenewableOnPlanAsync(
                TenantId, PlanId, It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _onPlan);
        _subscriptions
            .Setup(repository => repository.TrySetMeterIncludedPerSeatAsync(
                TenantId, It.IsAny<string>(), It.IsAny<int>(), PlanId, "signature", It.IsAny<bool>(),
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
    }

    [Fact]
    public async Task Switching_on_marks_the_seat_item_freezes_the_running_window_and_records_it()
    {
        // AC-12: the subscriber's copy predates the tick on the plan, so the seat item is marked too;
        // the running window is opened at what it has now (6, no seats) so it is not raised.
        _onPlan = [Subscriber(perSeat: false, marked: false)];

        var result = await ApplyAsync(PlanWith(perSeat: true));

        result.Scheduled.Should().Be(1);
        _subscriptions.Verify(repository => repository.TrySetMeterIncludedPerSeatAsync(
            TenantId, "sub-1", 7, PlanId, "signature", true, "seat", It.IsAny<CancellationToken>()), Times.Once);
        _usage.Verify(repository => repository.OpenWindowAsync(
            It.Is<SubscriptionUsageCounter>(seed =>
                seed.LimitSnapshot == 6 && seed.SeatsSnapshot == null && seed.Balance == 0 &&
                seed.ItemId == SubscriptionUsageCounter.CreateId("sub-1", "signature", seed.PeriodKey, null)),
            It.IsAny<CancellationToken>()), Times.Once);
        _audit.Verify(trail => trail.RecordAsync(
            It.Is<SubscriptionAuditEvent>(recorded =>
                recorded.Operation == "IncludedPerSeatApplied" && recorded.SubscriptionId == "sub-1"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_subscriber_already_in_step_is_skipped_without_a_write()
    {
        _onPlan = [Subscriber(perSeat: true, marked: true)];

        var result = await ApplyAsync(PlanWith(perSeat: true));

        result.Skipped.Should().Be(1);
        _subscriptions.Verify(repository => repository.TrySetMeterIncludedPerSeatAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        _usage.Verify(repository => repository.OpenWindowAsync(
            It.IsAny<SubscriptionUsageCounter>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Only_a_missing_mark_is_written_without_touching_the_window()
    {
        _onPlan = [Subscriber(perSeat: true, marked: false)];

        await ApplyAsync(PlanWith(perSeat: true));

        _subscriptions.Verify(repository => repository.TrySetMeterIncludedPerSeatAsync(
            TenantId, "sub-1", 7, PlanId, "signature", true, "seat", It.IsAny<CancellationToken>()), Times.Once);
        _usage.Verify(repository => repository.OpenWindowAsync(
            It.IsAny<SubscriptionUsageCounter>(), It.IsAny<CancellationToken>()), Times.Never,
            "the allowance did not change, so there is nothing to hold back");
    }

    [Fact]
    public async Task A_lost_race_is_retried_once_on_a_fresh_read()
    {
        var stale = Subscriber(perSeat: false, marked: false);
        var fresh = Subscriber(perSeat: false, marked: false);
        fresh.Version = 8;
        _onPlan = [stale];
        _subscriptions
            .Setup(repository => repository.TrySetMeterIncludedPerSeatAsync(
                TenantId, "sub-1", 7, PlanId, "signature", true, "seat", It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        _subscriptions
            .Setup(repository => repository.GetByIdAsync(TenantId, "sub-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(fresh);

        var result = await ApplyAsync(PlanWith(perSeat: true));

        result.Scheduled.Should().Be(1);
        _subscriptions.Verify(repository => repository.TrySetMeterIncludedPerSeatAsync(
            TenantId, "sub-1", 8, PlanId, "signature", true, "seat", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_subscriber_moved_to_another_plan_is_skipped()
    {
        var moved = Subscriber(perSeat: false, marked: false);
        moved.Plan.PlanId = "plan-2";
        _onPlan = [moved];

        var result = await ApplyAsync(PlanWith(perSeat: true));

        result.Skipped.Should().Be(1);
    }

    private Task<PriceTermsExtension> ApplyAsync(Plan plan)
    {
        var options = new Mock<IOptionsMonitor<SubscriptionOptions>>();
        options.Setup(monitor => monitor.CurrentValue).Returns(new SubscriptionOptions());

        return new ExistingSubscriberIncludedPerSeat(
                _subscriptions.Object,
                _usage.Object,
                new MeterAllowanceResolver(_usage.Object),
                options.Object,
                _time,
                NullLogger<ExistingSubscriberIncludedPerSeat>.Instance,
                _audit.Object)
            .ApplyAsync(plan, "signature", actorId: null, userId: null, "corr-1", CancellationToken.None);
    }

    private static Plan PlanWith(bool perSeat) => new()
    {
        ItemId = PlanId,
        TenantId = TenantId,
        QuantityItems = [new PlanQuantityItem { ItemKey = "seat", UnitLabel = "seat", CountsMembers = true }],
        Meters = [new PlanMeter { MeterKey = "signature", IncludedQuantity = 6, IncludedPerSeat = perSeat }]
    };

    private static SubscriptionDetail Subscriber(bool perSeat, bool marked) => new()
    {
        ItemId = "sub-1",
        TenantId = TenantId,
        OrganizationId = "org-1",
        Status = SubscriptionStatus.Active,
        Version = 7,
        QuantityItems = [new SubscriptionQuantityItem { ItemKey = "seat", UnitLabel = "seat", Quantity = 2, CountsMembers = marked }],
        Plan = new PlanSnapshot
        {
            PlanId = PlanId,
            Code = "signature",
            Meters = [new PlanMeter { MeterKey = "signature", IncludedQuantity = 6, IncludedPerSeat = perSeat }]
        },
        UsageSchedule = new BillingSchedule
        {
            Interval = BillingInterval.Month,
            IntervalCount = 1,
            AnchorInstantUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            TimeZoneId = "UTC",
            AnchorDayOfMonth = 1
        }
    };
}
