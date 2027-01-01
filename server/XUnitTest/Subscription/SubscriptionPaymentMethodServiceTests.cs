using FluentAssertions;
using Moq;
using Payment.DomainService.Entities;
using Payment.DomainService.Enums;
using Payment.DomainService.Repositories;
using Subscription.DomainService.Entities;
using Subscription.DomainService.Repositories;
using Subscription.DomainService.Services;

namespace XUnitTest.Subscription;

/// <summary>The card an organization is charged to, shown whoever saved it.</summary>
public sealed class SubscriptionPaymentMethodServiceTests
{
    private const string TenantId = "tenant-1";
    private const string OrganizationId = "org-1";

    private readonly Mock<ISubscriptionContextResolver> _contextResolver = new();
    private readonly Mock<ISubscriptionRepository> _subscriptions = new();
    private readonly Mock<IBillingAccountRepository> _billingAccounts = new();
    private readonly Mock<IStoredPaymentMethodRepository> _storedMethods = new();

    private readonly SubscriptionDetail _subscription = new()
    {
        TenantId = TenantId,
        OrganizationId = OrganizationId,
        BillingAccountId = "account-1"
    };

    private readonly BillingAccount _account = new() { DefaultPaymentMethodId = "card-1" };

    private readonly StoredPaymentMethod _card = new()
    {
        ItemId = "card-1",
        TenantId = TenantId,
        OrganizationId = OrganizationId,
        ShopperReference = "saved-by-someone-else",
        Brand = "visa",
        LastFour = "1234"
    };

    public SubscriptionPaymentMethodServiceTests()
    {
        _contextResolver
            .Setup(resolver => resolver.ResolveAsync(
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SubscriptionContextResolution.Resolved(
                new SubscriptionContext(TenantId, OrganizationId, "actor-1", "user-1")));
        _subscriptions
            .Setup(repository => repository.GetLiveAsync(
                TenantId, OrganizationId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_subscription);
        _billingAccounts
            .Setup(repository => repository.GetAsync(
                TenantId, "account-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(_account);
        _storedMethods
            .Setup(repository => repository.GetAsync(
                TenantId, "card-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(_card);
    }

    [Fact]
    public async Task A_card_saved_by_someone_else_is_returned()
    {
        var result = await ReadAsync();

        result.IsSuccess.Should().BeTrue();
        result.Value!.PaymentMethodId.Should().Be("card-1");
        result.Value.LastFour.Should().Be("1234");
    }

    [Theory]
    [InlineData(PaymentMethodStatus.Removed)]
    [InlineData(PaymentMethodStatus.RemovalPending)]
    public async Task A_card_that_is_no_longer_active_is_not_returned(PaymentMethodStatus status)
    {
        _card.Status = status;

        await ExpectEmptyAsync();
    }

    [Theory]
    [InlineData("org-2")]
    [InlineData(null)]
    public async Task A_card_of_another_organization_is_never_returned(string? organizationId)
    {
        _card.OrganizationId = organizationId;

        await ExpectEmptyAsync();
    }

    [Fact]
    public async Task An_account_without_a_default_card_answers_empty()
    {
        _account.DefaultPaymentMethodId = null;

        await ExpectEmptyAsync();
    }

    [Fact]
    public async Task An_organization_without_a_subscription_answers_empty()
    {
        _subscriptions
            .Setup(repository => repository.GetLiveAsync(
                TenantId, OrganizationId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SubscriptionDetail?)null);

        await ExpectEmptyAsync();
    }

    [Fact]
    public async Task An_unpaid_subscription_still_names_its_card()
    {
        _subscriptions
            .Setup(repository => repository.GetLiveAsync(
                TenantId, OrganizationId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SubscriptionDetail?)null);
        _subscriptions
            .Setup(repository => repository.GetUnpaidAsync(
                TenantId, OrganizationId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(_subscription);

        (await ReadAsync()).Value!.PaymentMethodId.Should().Be("card-1");
    }

    private async Task ExpectEmptyAsync()
    {
        var result = await ReadAsync();

        result.IsSuccess.Should().BeTrue("no card is an answer, not a failure");
        result.Value.Should().BeNull();
    }

    private Task<SubscriptionOperationResult<global::Payment.DomainService.Responses.StoredPaymentMethodResponse>> ReadAsync() =>
        new SubscriptionPaymentMethodService(
            _contextResolver.Object,
            _subscriptions.Object,
            _billingAccounts.Object,
            _storedMethods.Object)
            .GetCurrentAsync(null, "corr-1", CancellationToken.None);
}
