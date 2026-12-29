using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Subscription.DomainService.Entities;
using Subscription.DomainService.Enums;
using Subscription.DomainService.Repositories;
using Subscription.DomainService.Scheduling;
using Subscription.DomainService.Services;
using XUnitTest.Payment;

namespace XUnitTest.Subscription;

/// <summary>
/// A seat added mid-window raises the running window at once (spec 013, Amendment 1).
/// </summary>
public sealed class PerSeatAllowanceRaiserTests
{
    private const string TenantId = "tenant-1";

    private readonly Mock<ISubscriptionUsageRepository> _usage = new();
    private readonly Mock<ISubscriptionWorkScheduler> _scheduler = new();
    private readonly ControlledTimeProvider _time =
        new(new DateTimeOffset(2026, 8, 14, 12, 0, 0, TimeSpan.Zero));

    private SubscriptionUsageCounter? _counter;

    public PerSeatAllowanceRaiserTests()
    {
        _usage
            .Setup(repository => repository.GetCounterAsync(TenantId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _counter);
        _usage
            .Setup(repository => repository.TryRaiseSeatsAsync(
                TenantId, It.IsAny<string>(), It.IsAny<long>(), It.IsAny<long>(), It.IsAny<decimal>(),
                It.IsAny<IReadOnlyList<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string _, long _, long newSeats, decimal added, IReadOnlyList<int> _, CancellationToken _) =>
                new SubscriptionUsageCounter
                {
                    ItemId = _counter!.ItemId,
                    Balance = _counter.Balance,
                    LimitSnapshot = _counter.LimitSnapshot + added,
                    SeatsSnapshot = newSeats
                });
    }

    [Fact]
    public async Task An_added_seat_raises_the_running_window_by_the_per_seat_amount()
    {
        // AC-3: 1 seat, 5 of 6 used; a second seat makes it 12 at once.
        _counter = Counter(seats: 1, limit: 6, balance: 5);

        await Raiser().RaiseOpenWindowsAsync(Subscription(), Seats(2), "corr-1", CancellationToken.None);

        _usage.Verify(repository => repository.TryRaiseSeatsAsync(
            TenantId, _counter.ItemId, 1, 2, 6, It.Is<IReadOnlyList<int>>(cleared => cleared.Count == 0),
            It.IsAny<CancellationToken>()), Times.Once);
        _scheduler.Verify(work => work.ScheduleUsageProjectionRefreshAsync(
            TenantId, "org-1", "sub-1", "corr-1", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Alerts_the_subscriber_is_now_below_are_re_armed()
    {
        // AC-4: 80% was sent at 5 of 6; at 5 of 12 (42%) it is no longer crossed, so it can fire
        // again. 40% is still crossed and stays sent.
        _counter = Counter(seats: 1, limit: 6, balance: 5);
        _counter.NotifiedThresholds = [40, 80];

        await Raiser().RaiseOpenWindowsAsync(Subscription(), Seats(2), "corr-1", CancellationToken.None);

        _usage.Verify(repository => repository.TryRaiseSeatsAsync(
            TenantId, It.IsAny<string>(), 1, 2, 6,
            It.Is<IReadOnlyList<int>>(cleared => cleared.SequenceEqual(new[] { 80 })),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(3L, 3L)] // no change
    [InlineData(3L, 2L)] // a decrease waits for the next window (AC-5)
    public async Task Only_an_increase_raises(long frozen, long applied)
    {
        _counter = Counter(seats: frozen, limit: 6 * frozen, balance: 1);

        await Raiser().RaiseOpenWindowsAsync(Subscription(), Seats(applied), "corr-1", CancellationToken.None);

        VerifyNoRaise();
    }

    [Fact]
    public async Task A_window_frozen_without_seats_is_never_raised()
    {
        // Opened before the meter became per seat (decision 5), or on a trial grant (decision 4).
        _counter = Counter(seats: null, limit: 6, balance: 1);

        await Raiser().RaiseOpenWindowsAsync(Subscription(), Seats(4), "corr-1", CancellationToken.None);

        VerifyNoRaise();
    }

    [Fact]
    public async Task A_window_that_has_not_opened_needs_nothing()
    {
        _counter = null;

        await Raiser().RaiseOpenWindowsAsync(Subscription(), Seats(4), "corr-1", CancellationToken.None);

        VerifyNoRaise();
        _scheduler.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_failed_raise_never_fails_the_seat_change()
    {
        _counter = Counter(seats: 1, limit: 6, balance: 1);
        _usage
            .Setup(repository => repository.TryRaiseSeatsAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<long>(), It.IsAny<decimal>(),
                It.IsAny<IReadOnlyList<int>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException());

        var act = () => Raiser().RaiseOpenWindowsAsync(Subscription(), Seats(2), "corr-1", CancellationToken.None);

        await act.Should().NotThrowAsync("the seats are already applied; the next use catches up");
    }

    [Fact]
    public async Task Catch_up_raises_a_window_whose_raise_was_lost()
    {
        _counter = Counter(seats: 1, limit: 6, balance: 5);

        var counter = await Raiser().CatchUpAsync(Subscription(seats: 2), Meter(), _counter, CancellationToken.None);

        counter.LimitSnapshot.Should().Be(12);
        counter.SeatsSnapshot.Should().Be(2);
    }

    [Fact]
    public async Task Catch_up_that_loses_a_race_reads_what_the_winner_wrote()
    {
        var stale = Counter(seats: 1, limit: 6, balance: 5);
        _counter = Counter(seats: 2, limit: 12, balance: 5);
        _usage
            .Setup(repository => repository.TryRaiseSeatsAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<long>(), It.IsAny<decimal>(),
                It.IsAny<IReadOnlyList<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SubscriptionUsageCounter?)null);

        var counter = await Raiser().CatchUpAsync(Subscription(seats: 2), Meter(), stale, CancellationToken.None);

        counter.LimitSnapshot.Should().Be(12, "the raise already happened; adding again would count the seat twice");
    }

    private void VerifyNoRaise() =>
        _usage.Verify(repository => repository.TryRaiseSeatsAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<long>(), It.IsAny<decimal>(),
            It.IsAny<IReadOnlyList<int>>(), It.IsAny<CancellationToken>()), Times.Never);

    private PerSeatAllowanceRaiser Raiser() =>
        new(_usage.Object, NullLogger<PerSeatAllowanceRaiser>.Instance, _scheduler.Object, _time);

    private static List<SubscriptionQuantityItem> Seats(long seats) =>
        [new SubscriptionQuantityItem { ItemKey = "seat", UnitLabel = "seat", Quantity = seats, CountsMembers = true }];

    private static SubscriptionUsageCounter Counter(long? seats, decimal limit, decimal balance) => new()
    {
        ItemId = "counter-1",
        TenantId = TenantId,
        MeterKey = "signature",
        SeatsSnapshot = seats,
        LimitSnapshot = limit,
        Balance = balance
    };

    private static PlanMeter Meter() => new()
    {
        MeterKey = "signature",
        IncludedQuantity = 6,
        IncludedPerSeat = true
    };

    private static SubscriptionDetail Subscription(long seats = 1) => new()
    {
        ItemId = "sub-1",
        TenantId = TenantId,
        OrganizationId = "org-1",
        Status = SubscriptionStatus.Active,
        QuantityItems = Seats(seats),
        Plan = new PlanSnapshot { Code = "signature", Meters = [Meter()] },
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
