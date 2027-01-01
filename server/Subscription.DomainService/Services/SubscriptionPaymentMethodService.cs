using Payment.DomainService.Enums;
using Payment.DomainService.Repositories;
using Payment.DomainService.Responses;
using Payment.DomainService.Services;
using Subscription.DomainService.Repositories;

namespace Subscription.DomainService.Services;

/// <inheritdoc cref="ISubscriptionPaymentMethodService"/>
/// <remarks>
/// <c>GET /payments/payment-methods</c> lists only the cards the caller saved. Renewals charge the
/// billing account's default card, which another administrator or the console may have saved, so an
/// owner whose subscription was paid by someone else was told there was no card on file.
/// </remarks>
public sealed class SubscriptionPaymentMethodService : ISubscriptionPaymentMethodService
{
    private readonly ISubscriptionContextResolver _contextResolver;
    private readonly ISubscriptionRepository _subscriptions;
    private readonly IBillingAccountRepository _billingAccounts;
    private readonly IStoredPaymentMethodRepository _storedMethods;
    private readonly TimeProvider _time;

    public SubscriptionPaymentMethodService(
        ISubscriptionContextResolver contextResolver,
        ISubscriptionRepository subscriptions,
        IBillingAccountRepository billingAccounts,
        IStoredPaymentMethodRepository storedMethods,
        TimeProvider? time = null)
    {
        _contextResolver = contextResolver;
        _subscriptions = subscriptions;
        _billingAccounts = billingAccounts;
        _storedMethods = storedMethods;
        _time = time ?? TimeProvider.System;
    }

    public async Task<SubscriptionOperationResult<StoredPaymentMethodResponse>> GetCurrentAsync(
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
            return resolution.ToFailure<StoredPaymentMethodResponse>(correlationId);
        }

        var context = resolution.Context!;

        // The same order GET /subscriptions/current answers in, so both describe one subscription.
        var subscription =
            await _subscriptions.GetLiveAsync(
                context.TenantId,
                context.OrganizationId,
                _time.GetUtcNow().UtcDateTime,
                cancellationToken)
            ?? await _subscriptions.GetIncompleteAsync(
                context.TenantId, context.OrganizationId, cancellationToken)
            ?? await _subscriptions.GetUnpaidAsync(
                context.TenantId, context.OrganizationId, cancellationToken);

        if (subscription is null)
        {
            return SubscriptionOperationResult<StoredPaymentMethodResponse>.Empty(correlationId);
        }

        var account = await _billingAccounts.GetAsync(
            context.TenantId, subscription.BillingAccountId, cancellationToken);

        if (account?.DefaultPaymentMethodId is not { Length: > 0 } methodId)
        {
            return SubscriptionOperationResult<StoredPaymentMethodResponse>.Empty(correlationId);
        }

        var method = await _storedMethods.GetAsync(
            context.TenantId, methodId, cancellationToken);

        // The organization is checked because billing accounts have pointed at another
        // organization's card before (see BillingAccountCardAdopter): never show a stranger's card.
        return method is { Status: PaymentMethodStatus.Active } &&
               string.Equals(
                   method.OrganizationId, context.OrganizationId, StringComparison.Ordinal)
            ? SubscriptionOperationResult<StoredPaymentMethodResponse>.Success(
                StoredPaymentMethodQueryService.Map(method), correlationId)
            : SubscriptionOperationResult<StoredPaymentMethodResponse>.Empty(correlationId);
    }
}
