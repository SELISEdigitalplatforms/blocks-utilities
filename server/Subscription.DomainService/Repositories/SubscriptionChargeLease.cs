using Blocks.Genesis;
using MongoDB.Driver;
using Subscription.DomainService.Entities;

namespace Subscription.DomainService.Repositories;

public sealed class SubscriptionChargeLease : ISubscriptionChargeLease
{
    private readonly IDbContextProvider _dbContextProvider;

    public SubscriptionChargeLease(IDbContextProvider dbContextProvider) =>
        _dbContextProvider = dbContextProvider;

    public async Task<bool> TryAcquireAsync(
        SubscriptionDetail subscription,
        string leaseId,
        DateTime untilUtc,
        DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subscription);

        var filter = Builders<SubscriptionDetail>.Filter;

        var result = await Subscriptions(subscription.TenantId).UpdateOneAsync(
            filter.And(
                Identity(subscription.TenantId, subscription.ItemId),
                // Null also matches a missing field; an expired lease belongs to a run that died.
                filter.Or(
                    filter.Eq(stored => stored.ChargeLeaseUntilUtc, null),
                    filter.Lt(stored => stored.ChargeLeaseUntilUtc, nowUtc)),
                // Unchanged since the caller read it: transitions do not move Version, so the
                // fields a charge decision rests on are compared directly.
                filter.Eq(stored => stored.Status, subscription.Status),
                filter.Eq(stored => stored.DunningAttemptCount, subscription.DunningAttemptCount),
                filter.Eq(stored => stored.CurrentPeriodEndUtc, subscription.CurrentPeriodEndUtc),
                SettlementAsRead(subscription.OutstandingSettlement)),
            Builders<SubscriptionDetail>.Update
                .Set(stored => stored.ChargeLeaseId, leaseId)
                .Set(stored => stored.ChargeLeaseUntilUtc, untilUtc),
            cancellationToken: cancellationToken);

        return result.ModifiedCount == 1;
    }

    private static FilterDefinition<SubscriptionDetail> SettlementAsRead(OutstandingSettlement? settlement)
    {
        var filter = Builders<SubscriptionDetail>.Filter;

        if (settlement is null)
        {
            return filter.Eq(stored => stored.OutstandingSettlement, null);
        }

        var revision = filter.Eq(stored => stored.OutstandingSettlement!.Revision, settlement.Revision);

        return filter.And(
            filter.Eq(stored => stored.OutstandingSettlement!.SettlementId, settlement.SettlementId),
            // A settlement stored before #882 has no Revision field and reads as 0.
            settlement.Revision == 0
                ? filter.Or(revision, filter.Exists(stored => stored.OutstandingSettlement!.Revision, false))
                : revision);
    }

    public async Task ReleaseAsync(
        string tenantId,
        string subscriptionId,
        string leaseId,
        CancellationToken cancellationToken) =>
        await Subscriptions(tenantId).UpdateOneAsync(
            Builders<SubscriptionDetail>.Filter.And(
                Identity(tenantId, subscriptionId),
                Builders<SubscriptionDetail>.Filter.Eq(stored => stored.ChargeLeaseId, leaseId)),
            Builders<SubscriptionDetail>.Update
                .Unset(stored => stored.ChargeLeaseId)
                .Unset(stored => stored.ChargeLeaseUntilUtc),
            cancellationToken: cancellationToken);

    private static FilterDefinition<SubscriptionDetail> Identity(string tenantId, string subscriptionId) =>
        Builders<SubscriptionDetail>.Filter.And(
            Builders<SubscriptionDetail>.Filter.Eq(stored => stored.TenantId, tenantId),
            Builders<SubscriptionDetail>.Filter.Eq(stored => stored.ItemId, subscriptionId));

    private IMongoCollection<SubscriptionDetail> Subscriptions(string tenantId) =>
        SubscriptionCollections.Of<SubscriptionDetail>(
            _dbContextProvider,
            tenantId,
            SubscriptionCollections.Subscriptions);
}
