using FluentAssertions;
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

    public OverageDunningIntegrationTests(MongoIntegrationFixture fixture)
    {
        _fixture = fixture;
        _usageInvoices = new SubscriptionUsageInvoiceRepository(fixture.DbContextProvider);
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
