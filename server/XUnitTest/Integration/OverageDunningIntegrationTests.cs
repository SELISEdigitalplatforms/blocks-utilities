using FluentAssertions;
using MongoDB.Driver;
using Subscription.DomainService.Entities;
using Subscription.DomainService.Enums;
using Subscription.DomainService.Repositories;

namespace XUnitTest.Integration;

/// <summary>
/// The usage invoice writes spec 009 Amendment 1 depends on, against a real database.
/// </summary>
/// <remarks>
/// Guards a failed overage from being charged on its own once it belongs to the subscription's
/// settlement, and from being marked charged by anything but the settlement's payment.
/// </remarks>
[Collection(MongoIntegrationCollection.Name)]
public sealed class OverageDunningIntegrationTests
{
    private readonly MongoIntegrationFixture _fixture;
    private readonly SubscriptionUsageInvoiceRepository _usageInvoices;
    private readonly SubscriptionRepository _subscriptions;

    public OverageDunningIntegrationTests(MongoIntegrationFixture fixture)
    {
        _fixture = fixture;
        _usageInvoices = new SubscriptionUsageInvoiceRepository(fixture.DbContextProvider);
        _subscriptions = new SubscriptionRepository(fixture.DbContextProvider);
    }

    [Fact]
    public async Task Settlement_writes_apply_only_to_the_revision_they_read()
    {
        var tenantId = MongoIntegrationFixture.NewTenantId();
        var subscription = NewSubscription(tenantId);
        await _subscriptions.TryCreateAsync(subscription, CancellationToken.None);

        (await Write(tenantId, subscription.ItemId, Opening(amountMinor: 1_000)))
            .Should().BeTrue();
        (await Write(tenantId, subscription.ItemId, Opening(amountMinor: 5_000)))
            .Should().BeFalse(because: "a settlement is already open");

        (await Write(tenantId, subscription.ItemId, Adding(revision: 1, amountMinor: 3_000)))
            .Should().BeTrue();
        (await Write(tenantId, subscription.ItemId, Adding(revision: 1, amountMinor: 9_999)))
            .Should().BeFalse(because: "it read revision 1, which is no longer stored");

        (await Write(tenantId, subscription.ItemId, Clearing(revision: 1)))
            .Should().BeFalse(because: "a retry that charged revision 1 must not clear revision 2");
        var stored = await _subscriptions.GetByIdAsync(tenantId, subscription.ItemId, CancellationToken.None);
        stored!.OutstandingSettlement!.AmountMinor.Should().Be(3_000);
        stored.OutstandingSettlement.Revision.Should().Be(2);

        (await Write(tenantId, subscription.ItemId, Clearing(revision: 2)))
            .Should().BeTrue();
        (await _subscriptions.GetByIdAsync(tenantId, subscription.ItemId, CancellationToken.None))!
            .OutstandingSettlement.Should().BeNull();
    }

    [Fact]
    public async Task A_settlement_stored_before_revisions_existed_reads_as_revision_zero()
    {
        var tenantId = MongoIntegrationFixture.NewTenantId();
        var subscription = NewSubscription(tenantId);
        subscription.OutstandingSettlement = new OutstandingSettlement { SettlementId = "settle-1", AmountMinor = 1_000 };
        await _subscriptions.TryCreateAsync(subscription, CancellationToken.None);
        await _fixture.Collection<SubscriptionDetail>("Subscriptions").UpdateOneAsync(
            MongoDB.Driver.Builders<SubscriptionDetail>.Filter.Eq(stored => stored.ItemId, subscription.ItemId),
            MongoDB.Driver.Builders<SubscriptionDetail>.Update.Unset(stored => stored.OutstandingSettlement!.Revision),
            cancellationToken: CancellationToken.None);
        (await _fixture.Collection<MongoDB.Bson.BsonDocument>("Subscriptions")
                .Find(MongoDB.Driver.Builders<MongoDB.Bson.BsonDocument>.Filter.Eq("_id", subscription.ItemId))
                .FirstAsync())["OutstandingSettlement"].AsBsonDocument.Contains("Revision")
            .Should().BeFalse(because: "this test is only meaningful against a document without the field");

        (await Write(tenantId, subscription.ItemId, Clearing(revision: 0)))
            .Should().BeTrue(because: "an old settlement has no revision field at all");
    }

    // ---- Spec 009 Amendment 2: the charge lease -------------------------------------------------

    /// <summary>Stored, then read back, so the lease compares against what the database holds.</summary>
    private async Task<SubscriptionDetail> StoredSubscription(string tenantId)
    {
        var subscription = NewSubscription(tenantId);
        subscription.CurrentPeriodEndUtc = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        subscription.DunningAttemptCount = 1;
        subscription.OutstandingSettlement = new OutstandingSettlement { SettlementId = "settle-1", Revision = 3 };
        await _subscriptions.TryCreateAsync(subscription, CancellationToken.None);

        return (await _subscriptions.GetByIdAsync(tenantId, subscription.ItemId, CancellationToken.None))!;
    }

    [Fact]
    public async Task Only_one_run_holds_the_charge_lease_until_it_expires()
    {
        var leases = new SubscriptionChargeLease(_fixture.DbContextProvider);
        var subscription = await StoredSubscription(MongoIntegrationFixture.NewTenantId());
        var now = DateTime.UtcNow;

        (await leases.TryAcquireAsync(subscription, "run-a", now.AddMinutes(5), now, CancellationToken.None))
            .Should().BeTrue();
        (await leases.TryAcquireAsync(subscription, "run-b", now.AddMinutes(5), now, CancellationToken.None))
            .Should().BeFalse(because: "run-a still holds it");
        (await leases.TryAcquireAsync(
                subscription, "run-b", now.AddMinutes(15), now.AddMinutes(6), CancellationToken.None))
            .Should().BeTrue(because: "run-a's lease expired, as it would if run-a had crashed");
    }

    [Fact]
    public async Task A_run_releases_only_its_own_charge_lease()
    {
        var leases = new SubscriptionChargeLease(_fixture.DbContextProvider);
        var subscription = await StoredSubscription(MongoIntegrationFixture.NewTenantId());
        var now = DateTime.UtcNow;
        await leases.TryAcquireAsync(subscription, "run-a", now.AddMinutes(5), now, CancellationToken.None);

        await leases.ReleaseAsync(subscription.TenantId, subscription.ItemId, "run-old", CancellationToken.None);
        (await leases.TryAcquireAsync(subscription, "run-b", now.AddMinutes(5), now, CancellationToken.None))
            .Should().BeFalse(because: "a stale run's release must not free run-a's lease");

        await leases.ReleaseAsync(subscription.TenantId, subscription.ItemId, "run-a", CancellationToken.None);
        (await leases.TryAcquireAsync(subscription, "run-b", now.AddMinutes(5), now, CancellationToken.None))
            .Should().BeTrue();
    }

    [Fact]
    public async Task The_charge_lease_is_refused_when_the_subscription_moved_since_it_was_read()
    {
        var leases = new SubscriptionChargeLease(_fixture.DbContextProvider);
        var subscription = await StoredSubscription(MongoIntegrationFixture.NewTenantId());
        var now = DateTime.UtcNow;

        // Another run adds to the settlement, which moves its revision.
        (await Write(subscription.TenantId, subscription.ItemId,
                new SubscriptionTransition(SubscriptionStatus.PastDue, SubscriptionStatus.PastDue)
                {
                    OutstandingSettlement = new OutstandingSettlement { SettlementId = "settle-1", Revision = 4 },
                    ExpectedOutstandingSettlementId = "settle-1",
                    ExpectedOutstandingRevision = 3
                }))
            .Should().BeTrue();

        (await leases.TryAcquireAsync(subscription, "run-a", now.AddMinutes(5), now, CancellationToken.None))
            .Should().BeFalse(because: "a charge built from revision 3 would use a different key than one from 4");

        var fresh = await _subscriptions.GetByIdAsync(subscription.TenantId, subscription.ItemId, CancellationToken.None);
        (await leases.TryAcquireAsync(fresh!, "run-a", now.AddMinutes(5), now, CancellationToken.None))
            .Should().BeTrue();
    }

    private Task<bool> Write(string tenantId, string subscriptionId, SubscriptionTransition transition) =>
        _subscriptions.TryTransitionAsync(tenantId, subscriptionId, transition, CancellationToken.None);

    private static SubscriptionTransition Opening(long amountMinor) =>
        new(SubscriptionStatus.PastDue, SubscriptionStatus.PastDue)
        {
            RequireNoOutstandingSettlement = true,
            OutstandingSettlement = new OutstandingSettlement
            {
                SettlementId = "settle-1",
                AmountMinor = amountMinor,
                Revision = 1
            }
        };

    private static SubscriptionTransition Adding(int revision, long amountMinor) =>
        new(SubscriptionStatus.PastDue, SubscriptionStatus.PastDue)
        {
            ExpectedOutstandingSettlementId = "settle-1",
            ExpectedOutstandingRevision = revision,
            OutstandingSettlement = new OutstandingSettlement
            {
                SettlementId = "settle-1",
                AmountMinor = amountMinor,
                Revision = revision + 1
            }
        };

    private static SubscriptionTransition Clearing(int revision) =>
        new(SubscriptionStatus.PastDue, SubscriptionStatus.Active)
        {
            ClearOutstandingSettlement = true,
            ExpectedOutstandingSettlementId = "settle-1",
            ExpectedOutstandingRevision = revision
        };

    private static SubscriptionDetail NewSubscription(string tenantId)
    {
        var id = Guid.NewGuid().ToString();

        return new SubscriptionDetail
        {
            ItemId = id,
            TenantId = tenantId,
            OrganizationId = "org-race",
            BillingAccountId = "acct-1",
            Status = SubscriptionStatus.PastDue,
            CurrencyCode = "CHF",
            OrderId = $"sub:{id}"
        };
    }

    [Fact]
    public async Task An_outstanding_overage_leaves_the_charge_sweep_and_is_charged_only_by_its_settlement()
    {
        var tenantId = MongoIntegrationFixture.NewTenantId();
        var invoice = new SubscriptionUsageInvoice
        {
            TenantId = tenantId,
            OrganizationId = "org-dunning",
            SubscriptionId = "sub-dunning",
            PeriodKey = "M20260801T000000Z",
            CurrencyCode = "CHF",
            TotalAmountMinor = 2_000,
            State = SubscriptionUsageInvoiceState.Pending,
            NextAttemptAtUtc = DateTime.UtcNow.AddMinutes(-1)
        };

        // Inserted directly for the same reason as OfflineSubscriptionIntegrationTests: TryCreateAsync
        // builds a unique index the shared fixture database refuses.
        await _fixture.Collection<SubscriptionUsageInvoice>("SubscriptionUsageInvoices")
            .InsertOneAsync(invoice, cancellationToken: CancellationToken.None);

        (await _usageInvoices.TryMarkOutstandingAsync(tenantId, invoice.ItemId, "card_declined", CancellationToken.None))
            .Should().BeTrue();
        (await _usageInvoices.TryMarkOutstandingAsync(tenantId, invoice.ItemId, "card_declined", CancellationToken.None))
            .Should().BeFalse(because: "a second worker must find it already handed over");
        (await _usageInvoices.TryMarkChargedAsync(tenantId, invoice.ItemId, "pay-2", CancellationToken.None))
            .Should().BeFalse(because: "only the settlement may collect it now");
        (await _usageInvoices.ListDueAsync(tenantId, DateTime.UtcNow, 10, CancellationToken.None))
            .Should().BeEmpty(because: "the charge sweep must never pick it up again");

        (await _usageInvoices.TryMarkSettledAsync(tenantId, invoice.ItemId, "pay-1", CancellationToken.None))
            .Should().BeTrue();
        (await _usageInvoices.TryMarkSettledAsync(tenantId, invoice.ItemId, "pay-1", CancellationToken.None))
            .Should().BeFalse(because: "a settled invoice is not settled twice");

        var stored = await _usageInvoices.GetByIdAsync(tenantId, invoice.ItemId, CancellationToken.None);

        stored!.State.Should().Be(SubscriptionUsageInvoiceState.Charged);
        stored.PaymentDetailId.Should().Be("pay-1");
        stored.LastError.Should().Be("card_declined");
    }

    [Fact]
    public async Task A_settlement_paid_before_its_invoice_was_marked_still_closes_it()
    {
        var tenantId = MongoIntegrationFixture.NewTenantId();
        var invoice = new SubscriptionUsageInvoice
        {
            TenantId = tenantId,
            SubscriptionId = "sub-crash",
            PeriodKey = "M20260801T000000Z",
            CurrencyCode = "CHF",
            TotalAmountMinor = 2_000,
            State = SubscriptionUsageInvoiceState.Pending,
            NextAttemptAtUtc = DateTime.UtcNow.AddMinutes(-1)
        };
        await _fixture.Collection<SubscriptionUsageInvoice>("SubscriptionUsageInvoices")
            .InsertOneAsync(invoice, cancellationToken: CancellationToken.None);

        (await _usageInvoices.TryMarkSettledAsync(tenantId, invoice.ItemId, "pay-1", CancellationToken.None))
            .Should().BeTrue(because: "the worker died before marking it, but its settlement is paid");
        (await _usageInvoices.ListDueAsync(tenantId, DateTime.UtcNow, 10, CancellationToken.None))
            .Should().BeEmpty(because: "charging it again would collect the overage twice");
    }
}
