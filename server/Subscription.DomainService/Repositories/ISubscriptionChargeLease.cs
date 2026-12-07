using Subscription.DomainService.Entities;

namespace Subscription.DomainService.Repositories;

/// <summary>
/// One charge at a time per subscription (spec 009 Amendment 2). Two runs that read the settlement
/// at different revisions build different idempotency keys, so only this stops both from charging.
/// </summary>
public interface ISubscriptionChargeLease
{
    /// <summary>
    /// Claims the subscription when no live lease is held <b>and</b> it is still stored as
    /// <paramref name="subscription"/> shows it: same status, dunning count, period end and
    /// settlement. Otherwise another run moved it since the caller read it, and the caller's
    /// decision to charge may be stale.
    /// </summary>
    /// <returns>False when another run holds the lease or changed the subscription.</returns>
    Task<bool> TryAcquireAsync(
        SubscriptionDetail subscription,
        string leaseId,
        DateTime untilUtc,
        DateTime nowUtc,
        CancellationToken cancellationToken);

    /// <summary>Releases the lease, only if it is still this one.</summary>
    Task ReleaseAsync(
        string tenantId,
        string subscriptionId,
        string leaseId,
        CancellationToken cancellationToken);
}
