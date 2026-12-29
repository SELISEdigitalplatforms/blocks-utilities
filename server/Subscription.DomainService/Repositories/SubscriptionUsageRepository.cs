using System.Collections.Concurrent;
using Blocks.Genesis;
using MongoDB.Driver;
using Subscription.DomainService.Entities;

namespace Subscription.DomainService.Repositories;

public sealed class SubscriptionUsageRepository : ISubscriptionUsageRepository
{
    private readonly IDbContextProvider _dbContextProvider;
    private readonly ConcurrentDictionary<string, byte> _indexedTenants = new();

    public SubscriptionUsageRepository(IDbContextProvider dbContextProvider) =>
        _dbContextProvider = dbContextProvider;

    public async Task EnsureIndexesAsync(
        string tenantId,
        CancellationToken cancellationToken)
    {
        if (_indexedTenants.ContainsKey(tenantId))
        {
            return;
        }

        await Records(tenantId).Indexes.CreateManyAsync(
            SubscriptionIndexDefinitions.CreateUsageRecordIndexes(),
            cancellationToken).ConfigureAwait(false);

        await Counters(tenantId).Indexes.CreateManyAsync(
            SubscriptionIndexDefinitions.CreateUsageCounterIndexes(),
            cancellationToken).ConfigureAwait(false);

        _indexedTenants.TryAdd(tenantId, 0);
    }

    public async Task<bool> TryAppendRecordAsync(
        SubscriptionUsageRecord record,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);

        try
        {
            await EnsureIndexesAsync(record.TenantId, cancellationToken).ConfigureAwait(false);

            await Records(record.TenantId)
                .InsertOneAsync(record, cancellationToken: cancellationToken).ConfigureAwait(false);

            return true;
        }
        catch (MongoWriteException exception)
            when (exception.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            return false;
        }
    }

    public async Task<SubscriptionUsageCounter> ApplyBucketDeltaAsync(
        SubscriptionUsageCounter seed,
        string bucketName,
        decimal delta,
        IReadOnlyCollection<string> expiredBuckets,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(seed);
        ArgumentException.ThrowIfNullOrWhiteSpace(bucketName);

        var updates = new List<UpdateDefinition<SubscriptionUsageCounter>>
        {
            // A dotted path into the map, which is what makes this one field's increment rather
            // than a read, a merge and a write of the whole map.
            Builders<SubscriptionUsageCounter>.Update.Inc($"Buckets.{bucketName}", delta),
            Builders<SubscriptionUsageCounter>.Update.Inc(counter => counter.AppliedRecordCount, 1),
            Builders<SubscriptionUsageCounter>.Update.Set(
                counter => counter.LastUpdatedAtUtc, DateTime.UtcNow),
            Builders<SubscriptionUsageCounter>.Update.SetOnInsert(
                counter => counter.TenantId, seed.TenantId),
            Builders<SubscriptionUsageCounter>.Update.SetOnInsert(
                counter => counter.OrganizationId, seed.OrganizationId),
            Builders<SubscriptionUsageCounter>.Update.SetOnInsert(
                counter => counter.SubscriptionId, seed.SubscriptionId),
            Builders<SubscriptionUsageCounter>.Update.SetOnInsert(
                counter => counter.MeterKey, seed.MeterKey),
            Builders<SubscriptionUsageCounter>.Update.SetOnInsert(
                counter => counter.SeatNumber, seed.SeatNumber),
            Builders<SubscriptionUsageCounter>.Update.SetOnInsert(
                counter => counter.PeriodKey, seed.PeriodKey),
            Builders<SubscriptionUsageCounter>.Update.SetOnInsert(
                counter => counter.PeriodStartUtc, seed.PeriodStartUtc),
            Builders<SubscriptionUsageCounter>.Update.SetOnInsert(
                counter => counter.PeriodEndUtc, seed.PeriodEndUtc),
            Builders<SubscriptionUsageCounter>.Update.SetOnInsert(
                counter => counter.LimitSnapshot, seed.LimitSnapshot),
            Builders<SubscriptionUsageCounter>.Update.SetOnInsert(
                counter => counter.SeatsSnapshot, seed.SeatsSnapshot),
            Builders<SubscriptionUsageCounter>.Update.SetOnInsert(
                counter => counter.NotifiedThresholds, []),
            // Pushed forward on every write, not set once: a rolling counter has no window whose
            // end could retire it, so its life is measured from the last use it saw.
            Builders<SubscriptionUsageCounter>.Update.Set(
                counter => counter.ExpiresAtUtc, seed.ExpiresAtUtc)
        };

        foreach (var expired in expiredBuckets ?? [])
        {
            // Never the bucket being written. A name that is both expired and current can only come
            // from a clock that moved backwards, and unsetting it would discard the use in flight.
            if (!string.Equals(expired, bucketName, StringComparison.Ordinal))
            {
                updates.Add(Builders<SubscriptionUsageCounter>.Update.Unset($"Buckets.{expired}"));
            }
        }

        return await Counters(seed.TenantId).FindOneAndUpdateAsync(
            Builders<SubscriptionUsageCounter>.Filter.Eq(counter => counter.ItemId, seed.ItemId),
            Builders<SubscriptionUsageCounter>.Update.Combine(updates),
            new FindOneAndUpdateOptions<SubscriptionUsageCounter>
            {
                IsUpsert = true,
                ReturnDocument = ReturnDocument.After
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<SubscriptionUsageCounter> ApplyDeltaAsync(
        SubscriptionUsageCounter seed,
        decimal delta,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(seed);

        var update = Builders<SubscriptionUsageCounter>.Update
            .Inc(counter => counter.Balance, delta)
            .Inc(counter => counter.AppliedRecordCount, 1)
            .Set(counter => counter.LastUpdatedAtUtc, DateTime.UtcNow)
            // Set on every write rather than on insert: it is part of the id, so rewriting it
            // changes nothing, and a counter opened before it was stored gains it on its next use.
            // Without it the document handed back names no seat, and whatever reads the seat from
            // it — the projection's row id, above all — treats a place as the whole subscription.
            .Set(counter => counter.SeatNumber, seed.SeatNumber)
            .SetOnInsert(counter => counter.TenantId, seed.TenantId)
            .SetOnInsert(counter => counter.OrganizationId, seed.OrganizationId)
            .SetOnInsert(counter => counter.SubscriptionId, seed.SubscriptionId)
            .SetOnInsert(counter => counter.MeterKey, seed.MeterKey)
            .SetOnInsert(counter => counter.PeriodKey, seed.PeriodKey)
            .SetOnInsert(counter => counter.PeriodStartUtc, seed.PeriodStartUtc)
            .SetOnInsert(counter => counter.PeriodEndUtc, seed.PeriodEndUtc)
            .SetOnInsert(counter => counter.ExpiresAtUtc, seed.ExpiresAtUtc)
            .SetOnInsert(counter => counter.LimitSnapshot, seed.LimitSnapshot)
            .SetOnInsert(counter => counter.SeatsSnapshot, seed.SeatsSnapshot)
            .SetOnInsert(counter => counter.NotifiedThresholds, []);

        // ReturnDocument.After is what makes this an enforcement point rather than a check:
        // the balance that comes back already includes this caller's delta, so two callers at
        // the boundary get different answers and only one of them is over.
        return await Counters(seed.TenantId).FindOneAndUpdateAsync(
            Builders<SubscriptionUsageCounter>.Filter.Eq(
                counter => counter.ItemId,
                seed.ItemId),
            update,
            new FindOneAndUpdateOptions<SubscriptionUsageCounter>
            {
                IsUpsert = true,
                ReturnDocument = ReturnDocument.After
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<SubscriptionUsageCounter?> GetCounterAsync(
        string tenantId,
        string counterId,
        CancellationToken cancellationToken) =>
        await Counters(tenantId)
            .Find(Builders<SubscriptionUsageCounter>.Filter.Eq(
                counter => counter.ItemId,
                counterId))
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyDictionary<string, SubscriptionUsageCounter>> GetCountersAsync(
        string tenantId,
        IReadOnlyCollection<string> counterIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(counterIds);

        if (counterIds.Count == 0)
        {
            return new Dictionary<string, SubscriptionUsageCounter>(StringComparer.Ordinal);
        }

        var counters = await Counters(tenantId)
            .Find(Builders<SubscriptionUsageCounter>.Filter.And(
                Builders<SubscriptionUsageCounter>.Filter.Eq(
                    counter => counter.TenantId,
                    tenantId),
                Builders<SubscriptionUsageCounter>.Filter.In(
                    counter => counter.ItemId,
                    counterIds)))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        // Keyed on the id the caller asked with, so a caller holding a meter and period can find its
        // counter without re-composing anything.
        return counters.ToDictionary(
            counter => counter.ItemId,
            counter => counter,
            StringComparer.Ordinal);
    }

    public async Task<IReadOnlyList<SubscriptionUsageCounter>> ListCountersAsync(
        string tenantId,
        string subscriptionId,
        string periodKey,
        CancellationToken cancellationToken) =>
        await Counters(tenantId)
            .Find(Builders<SubscriptionUsageCounter>.Filter.And(
                Builders<SubscriptionUsageCounter>.Filter.Eq(
                    counter => counter.TenantId,
                    tenantId),
                Builders<SubscriptionUsageCounter>.Filter.Eq(
                    counter => counter.SubscriptionId,
                    subscriptionId),
                Builders<SubscriptionUsageCounter>.Filter.Eq(
                    counter => counter.PeriodKey,
                    periodKey)))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

    public async Task<SubscriptionUsageCounter?> AddOrganizationCreditsConsumedAsync(
        string tenantId,
        string counterId,
        decimal delta,
        CancellationToken cancellationToken) =>
        await Counters(tenantId).FindOneAndUpdateAsync(
            Builders<SubscriptionUsageCounter>.Filter.Eq(counter => counter.ItemId, counterId),
            Builders<SubscriptionUsageCounter>.Update
                .Inc(counter => counter.OrganizationCreditsConsumed, delta)
                .Set(counter => counter.LastUpdatedAtUtc, DateTime.UtcNow),
            new FindOneAndUpdateOptions<SubscriptionUsageCounter>
            {
                ReturnDocument = ReturnDocument.After
            },
            cancellationToken).ConfigureAwait(false);

    public async Task<SubscriptionUsageCounter?> AddPurchasedConsumedAsync(
        string tenantId,
        string counterId,
        decimal delta,
        CancellationToken cancellationToken) =>
        await Counters(tenantId).FindOneAndUpdateAsync(
            Builders<SubscriptionUsageCounter>.Filter.Eq(counter => counter.ItemId, counterId),
            Builders<SubscriptionUsageCounter>.Update
                .Inc(counter => counter.PurchasedConsumed, delta)
                .Set(counter => counter.LastUpdatedAtUtc, DateTime.UtcNow),
            new FindOneAndUpdateOptions<SubscriptionUsageCounter>
            {
                ReturnDocument = ReturnDocument.After
            },
            cancellationToken).ConfigureAwait(false);

    public async Task<bool> TryClearThresholdsAsync(
        string tenantId,
        string counterId,
        IReadOnlyList<int> clearedThresholds,
        CancellationToken cancellationToken)
    {
        var result = await Counters(tenantId).UpdateOneAsync(
            Builders<SubscriptionUsageCounter>.Filter.Eq(counter => counter.ItemId, counterId),
            Builders<SubscriptionUsageCounter>.Update
                .PullAll(counter => counter.NotifiedThresholds, clearedThresholds)
                .Set(counter => counter.LastUpdatedAtUtc, DateTime.UtcNow),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return result.ModifiedCount == 1;
    }

    public async Task<bool> TryMarkThresholdNotifiedAsync(
        string tenantId,
        string counterId,
        int thresholdPercent,
        CancellationToken cancellationToken)
    {
        // The filter asserting the threshold is absent is what makes this a race the database
        // settles: every process attempts it, exactly one modifies a document.
        var filter = Builders<SubscriptionUsageCounter>.Filter.And(
            Builders<SubscriptionUsageCounter>.Filter.Eq(
                counter => counter.ItemId,
                counterId),
            Builders<SubscriptionUsageCounter>.Filter.Ne(
                counter => counter.NotifiedThresholds,
                null),
            Builders<SubscriptionUsageCounter>.Filter.Not(
                Builders<SubscriptionUsageCounter>.Filter.AnyEq(
                    counter => counter.NotifiedThresholds,
                    thresholdPercent)));

        var result = await Counters(tenantId).UpdateOneAsync(
            filter,
            Builders<SubscriptionUsageCounter>.Update.Push(
                counter => counter.NotifiedThresholds,
                thresholdPercent),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return result.ModifiedCount == 1;
    }

    public Task SetCreditTakesAsync(
        string tenantId,
        string recordId,
        IReadOnlyList<UsageCreditTake> takes,
        CancellationToken cancellationToken) =>
        Records(tenantId).UpdateOneAsync(
            Builders<SubscriptionUsageRecord>.Filter.Eq(record => record.ItemId, recordId),
            Builders<SubscriptionUsageRecord>.Update.Set(record => record.CreditTakes, [.. takes]),
            cancellationToken: cancellationToken);

    public async Task<SubscriptionUsageRecord?> FindRecordByKeyAsync(
        string tenantId,
        string subscriptionId,
        string idempotencyKey,
        CancellationToken cancellationToken) =>
        await Records(tenantId)
            .Find(Builders<SubscriptionUsageRecord>.Filter.And(
                Builders<SubscriptionUsageRecord>.Filter.Eq(
                    record => record.TenantId,
                    tenantId),
                Builders<SubscriptionUsageRecord>.Filter.Eq(
                    record => record.SubscriptionId,
                    subscriptionId),
                Builders<SubscriptionUsageRecord>.Filter.Eq(
                    record => record.IdempotencyKey,
                    idempotencyKey)))
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    public async Task<(decimal Balance, long RecordCount)> SummariseLedgerAsync(
        string tenantId,
        string subscriptionId,
        string meterKey,
        string periodKey,
        CancellationToken cancellationToken)
    {
        var records = await Records(tenantId)
            .Find(Builders<SubscriptionUsageRecord>.Filter.And(
                Builders<SubscriptionUsageRecord>.Filter.Eq(
                    record => record.TenantId,
                    tenantId),
                Builders<SubscriptionUsageRecord>.Filter.Eq(
                    record => record.SubscriptionId,
                    subscriptionId),
                Builders<SubscriptionUsageRecord>.Filter.Eq(
                    record => record.MeterKey,
                    meterKey),
                Builders<SubscriptionUsageRecord>.Filter.Eq(
                    record => record.PeriodKey,
                    periodKey)))
            .Project(record => record.Delta)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return (records.Sum(), records.Count);
    }

    public async Task<IReadOnlyList<(int? Seat, decimal Balance, long RecordCount)>> SummariseLedgerBySeatAsync(
        string tenantId,
        string subscriptionId,
        string meterKey,
        string periodKey,
        CancellationToken cancellationToken)
    {
        var records = await Records(tenantId)
            .Find(Builders<SubscriptionUsageRecord>.Filter.And(
                Builders<SubscriptionUsageRecord>.Filter.Eq(record => record.TenantId, tenantId),
                Builders<SubscriptionUsageRecord>.Filter.Eq(record => record.SubscriptionId, subscriptionId),
                Builders<SubscriptionUsageRecord>.Filter.Eq(record => record.MeterKey, meterKey),
                Builders<SubscriptionUsageRecord>.Filter.Eq(record => record.PeriodKey, periodKey)))
            .Project(record => new { record.SeatNumber, record.Delta })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return [.. records
            .GroupBy(record => record.SeatNumber)
            .Select(group => (group.Key, group.Sum(record => record.Delta), (long)group.Count()))];
    }

    public async Task<(decimal Balance, long RecordCount)> SummariseLedgerByUserAsync(
        string tenantId,
        string subscriptionId,
        string meterKey,
        string periodKey,
        string userId,
        CancellationToken cancellationToken)
    {
        var records = await Records(tenantId)
            .Find(Builders<SubscriptionUsageRecord>.Filter.And(
                Builders<SubscriptionUsageRecord>.Filter.Eq(
                    record => record.TenantId,
                    tenantId),
                Builders<SubscriptionUsageRecord>.Filter.Eq(
                    record => record.SubscriptionId,
                    subscriptionId),
                Builders<SubscriptionUsageRecord>.Filter.Eq(
                    record => record.MeterKey,
                    meterKey),
                Builders<SubscriptionUsageRecord>.Filter.Eq(
                    record => record.PeriodKey,
                    periodKey),
                Builders<SubscriptionUsageRecord>.Filter.Eq(
                    record => record.RecordedByUserId,
                    userId)))
            .Project(record => record.Delta)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return (records.Sum(), records.Count);
    }

    public async Task<IReadOnlyList<string>> ListDistinctUsersAsync(
        string tenantId,
        string subscriptionId,
        string meterKey,
        string periodKey,
        CancellationToken cancellationToken)
    {
        var userIds = await Records(tenantId).DistinctAsync(
            record => record.RecordedByUserId,
            Builders<SubscriptionUsageRecord>.Filter.And(
                Builders<SubscriptionUsageRecord>.Filter.Eq(
                    record => record.TenantId,
                    tenantId),
                Builders<SubscriptionUsageRecord>.Filter.Eq(
                    record => record.SubscriptionId,
                    subscriptionId),
                Builders<SubscriptionUsageRecord>.Filter.Eq(
                    record => record.MeterKey,
                    meterKey),
                Builders<SubscriptionUsageRecord>.Filter.Eq(
                    record => record.PeriodKey,
                    periodKey),
                Builders<SubscriptionUsageRecord>.Filter.Ne(record => record.RecordedByUserId, null)),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var result = await userIds.ToListAsync(cancellationToken).ConfigureAwait(false);

        // Whoever recorded with no user in context wrote it as null, not empty — RecordedByUserId is
        // nullable and Ne(null) above lets an empty string through if one was ever stored. Filtered
        // here too so a caller of this method never has to special-case the aggregate's own sentinel.
        return result
            .Where(userId => !string.IsNullOrEmpty(userId))
            .Select(userId => userId!)
            .ToList();
    }

    public async Task<bool> TryRepairCounterAsync(
        string tenantId,
        string counterId,
        decimal balance,
        long appliedRecordCount,
        CancellationToken cancellationToken)
    {
        var result = await Counters(tenantId).UpdateOneAsync(
            Builders<SubscriptionUsageCounter>.Filter.And(
                Builders<SubscriptionUsageCounter>.Filter.Eq(
                    counter => counter.ItemId,
                    counterId),
                Builders<SubscriptionUsageCounter>.Filter.Lt(
                    counter => counter.AppliedRecordCount,
                    appliedRecordCount)),
            Builders<SubscriptionUsageCounter>.Update
                .Set(counter => counter.Balance, balance)
                .Set(counter => counter.AppliedRecordCount, appliedRecordCount)
                .Set(counter => counter.LastUpdatedAtUtc, DateTime.UtcNow),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return result.ModifiedCount == 1;
    }

    public async Task<bool> TryResnapshotAllowanceAsync(
        string tenantId,
        string counterId,
        decimal allowance,
        IReadOnlyList<int> retainedThresholds,
        long? seatsSnapshot,
        CancellationToken cancellationToken)
    {
        var result = await Counters(tenantId).UpdateOneAsync(
            Builders<SubscriptionUsageCounter>.Filter.And(
                Builders<SubscriptionUsageCounter>.Filter.Eq(
                    counter => counter.ItemId,
                    counterId),
                Builders<SubscriptionUsageCounter>.Filter.Ne(
                    counter => counter.LimitSnapshot,
                    allowance),
                Builders<SubscriptionUsageCounter>.Filter.Gt(
                    counter => counter.PeriodEndUtc,
                    DateTime.UtcNow)),
            Builders<SubscriptionUsageCounter>.Update
                .Set(counter => counter.LimitSnapshot, allowance)
                .Set(counter => counter.NotifiedThresholds, retainedThresholds.ToList())
                // Spec 013: the seats behind the new allowance, so a later seat increase can raise it.
                .Set(counter => counter.SeatsSnapshot, seatsSnapshot)
                .Set(counter => counter.LastUpdatedAtUtc, DateTime.UtcNow),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return result.ModifiedCount == 1;
    }

    public async Task OpenWindowAsync(SubscriptionUsageCounter seed, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(seed);

        try
        {
            await Counters(seed.TenantId).UpdateOneAsync(
                Builders<SubscriptionUsageCounter>.Filter.Eq(counter => counter.ItemId, seed.ItemId),
                Builders<SubscriptionUsageCounter>.Update
                    .SetOnInsert(counter => counter.TenantId, seed.TenantId)
                    .SetOnInsert(counter => counter.OrganizationId, seed.OrganizationId)
                    .SetOnInsert(counter => counter.SubscriptionId, seed.SubscriptionId)
                    .SetOnInsert(counter => counter.MeterKey, seed.MeterKey)
                    .SetOnInsert(counter => counter.SeatNumber, seed.SeatNumber)
                    .SetOnInsert(counter => counter.PeriodKey, seed.PeriodKey)
                    .SetOnInsert(counter => counter.PeriodStartUtc, seed.PeriodStartUtc)
                    .SetOnInsert(counter => counter.PeriodEndUtc, seed.PeriodEndUtc)
                    .SetOnInsert(counter => counter.ExpiresAtUtc, seed.ExpiresAtUtc)
                    .SetOnInsert(counter => counter.LimitSnapshot, seed.LimitSnapshot)
                    .SetOnInsert(counter => counter.SeatsSnapshot, seed.SeatsSnapshot)
                    .SetOnInsert(counter => counter.Balance, 0m)
                    .SetOnInsert(counter => counter.AppliedRecordCount, 0L)
                    .SetOnInsert(counter => counter.NotifiedThresholds, [])
                    .SetOnInsert(counter => counter.LastUpdatedAtUtc, DateTime.UtcNow),
                new UpdateOptions { IsUpsert = true },
                cancellationToken).ConfigureAwait(false);
        }
        catch (MongoWriteException exception)
            when (exception.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            // A recording opened it first, at the same frozen figure; that is the outcome wanted.
        }
    }

    public async Task<SubscriptionUsageCounter?> TryRaiseSeatsAsync(
        string tenantId,
        string counterId,
        long expectedSeats,
        long newSeats,
        decimal addedAllowance,
        IReadOnlyList<int> clearedThresholds,
        CancellationToken cancellationToken)
    {
        var update = Builders<SubscriptionUsageCounter>.Update
            .Inc(counter => counter.LimitSnapshot, addedAllowance)
            .Set(counter => counter.SeatsSnapshot, newSeats)
            .Set(counter => counter.LastUpdatedAtUtc, DateTime.UtcNow);

        if (clearedThresholds.Count > 0)
        {
            update = update.PullAll(counter => counter.NotifiedThresholds, clearedThresholds);
        }

        return await Counters(tenantId).FindOneAndUpdateAsync(
            Builders<SubscriptionUsageCounter>.Filter.And(
                Builders<SubscriptionUsageCounter>.Filter.Eq(counter => counter.ItemId, counterId),
                Builders<SubscriptionUsageCounter>.Filter.Eq(counter => counter.SeatsSnapshot, expectedSeats),
                Builders<SubscriptionUsageCounter>.Filter.Gt(counter => counter.PeriodEndUtc, DateTime.UtcNow)),
            update,
            new FindOneAndUpdateOptions<SubscriptionUsageCounter>
            {
                ReturnDocument = ReturnDocument.After
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SubscriptionUsageRecord>> ListRecordsAsync(
        string tenantId,
        string subscriptionId,
        string? meterKey,
        string? periodKey,
        int limit,
        CancellationToken cancellationToken)
    {
        var filter = Builders<SubscriptionUsageRecord>.Filter.And(
            Builders<SubscriptionUsageRecord>.Filter.Eq(
                record => record.TenantId,
                tenantId),
            Builders<SubscriptionUsageRecord>.Filter.Eq(
                record => record.SubscriptionId,
                subscriptionId));

        if (!string.IsNullOrWhiteSpace(meterKey))
        {
            filter &= Builders<SubscriptionUsageRecord>.Filter.Eq(
                record => record.MeterKey,
                meterKey);
        }

        if (!string.IsNullOrWhiteSpace(periodKey))
        {
            filter &= Builders<SubscriptionUsageRecord>.Filter.Eq(
                record => record.PeriodKey,
                periodKey);
        }

        return await Records(tenantId)
            .Find(filter)
            .SortByDescending(record => record.OccurredAtUtc)
            .Limit(limit)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    private IMongoCollection<SubscriptionUsageRecord> Records(string tenantId) =>
        SubscriptionCollections.Of<SubscriptionUsageRecord>(
            _dbContextProvider,
            tenantId,
            SubscriptionCollections.UsageRecords);

    private IMongoCollection<SubscriptionUsageCounter> Counters(string tenantId) =>
        SubscriptionCollections.Of<SubscriptionUsageCounter>(
            _dbContextProvider,
            tenantId,
            SubscriptionCollections.UsageCounters);
}
