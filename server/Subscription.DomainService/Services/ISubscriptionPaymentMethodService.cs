using Payment.DomainService.Responses;

namespace Subscription.DomainService.Services;

/// <summary>The card an organization's subscription is charged to.</summary>
public interface ISubscriptionPaymentMethodService
{
    /// <summary>
    /// The card the organization's next renewal charges, whoever saved it. Empty when there is none.
    /// </summary>
    /// <param name="organizationId">
    /// An organization named by the caller, if any. Trusted only for the platform console.
    /// </param>
    Task<SubscriptionOperationResult<StoredPaymentMethodResponse>> GetCurrentAsync(
        string? organizationId,
        string correlationId,
        CancellationToken cancellationToken);
}
