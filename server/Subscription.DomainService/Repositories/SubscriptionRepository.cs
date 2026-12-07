using System.Collections.Concurrent;
using Blocks.Genesis;
using MongoDB.Bson;
using MongoDB.Driver;
using Subscription.DomainService.Entities;
using Subscription.DomainService.Enums;

namespace Subscription.DomainService.Repositories;

public sealed class SubscriptionRepository : ISubscriptionRepository
{
    /// <summary>
    /// Statuses that grant something and that entitlement treats as current. The signup
    /// reservation index additionally includes Incomplete, since checkout must be exclusive
    /// before either customer pays.
    /// </summary>
    private static readonly SubscriptionStatus[] LiveStatuses =
    [
        SubscriptionStatus.Trialing,
        SubscriptionStatus.Active,
        SubscriptionStatus.PastDue
    ];

    /// <summary>
    /// The key every signup reservation index has ever been built on, superseded or current.
    /// </summary>
    /// <remarks>
    /// Matched on field names alone rather than on the full key document, so a variant that
    /// differs only in sort direction is still recognised: uniqueness does not depend on
    /// direction, so such an index would enforce the same rule and has to be treated the same.
    /// </remarks>
    private static readonly string[] ReservationIndexKeyFields =
    [
        nameof(SubscriptionDetail.TenantId),
        nameof(SubscriptionDetail.OrganizationId)
    ];

    private readonly IDbContextProvider _dbContextProvider;
    private readonly ConcurrentDictionary<string, byte> _indexedTenants = new();

    public SubscriptionRepository(IDbContextProvider dbContextProvider) =>
        _dbContextProvider = dbContextProvider;

    public async Task EnsureIndexesAsync(
        string tenantId,
        CancellationToken cancellationToken)
    {
        if (_indexedTenants.ContainsKey(tenantId))
        {
            return;
        }

        var subscriptions = Subscriptions(tenantId);

        // Three steps whose order is the whole safety of this method.
        //
        // The backfill first, because the reservation index's partial filter asks for an
        // organization-wise scope and a partial filter cannot match a document that lacks the
        // field. Built before every subscription carries it, the index would silently cover none
        // of them.
        //
        // Then the new index, and only then the old one dropped. The old index is what currently
        // guarantees one subscription per organization; dropping it first would leave a window
        // with no such guarantee at all, and because this runs on the first touch of every tenant
        // in every process, that window would open on every deploy and every restart.
        await BackfillPlanSubscriberScopeAsync(subscriptions, cancellationToken);

        await subscriptions.Indexes.CreateManyAsync(
            SubscriptionIndexDefinitions.CreateSubscriptionIndexes(),
            cancellationToken);

        await DropSupersededReservationIndexesAsync(subscriptions, cancellationToken);

        _indexedTenants.TryAdd(tenantId, 0);
    }

    /// <summary>
    /// Writes the scope onto the plan snapshot of subscriptions saved before it was carried there.
    /// </summary>
    /// <remarks>
    /// Every one of them was sold on an organization-wise plan, because no other kind has ever
    /// existed — so this records what they already are rather than deciding anything.
    /// <para>
    /// It has to complete on a tenant before that tenant's reservation index can be narrowed to
    /// organization-wise subscriptions. A partial filter on
    /// <see cref="SubscriberScope.Organization"/> does not match a document that lacks the field, so
    /// an unmigrated subscription would fall outside the index and the organization could open a
    /// second one. That narrowing is a later change, deliberately: while the index still spans every
    /// subscription this is inert groundwork, and the guarantee live customers rely on is untouched.
    /// </para>
    /// <para>
    /// <b>Sets one field and nothing else.</b> Not <c>Version</c>, which
    /// <see cref="TryChangePlanAsync"/> and <see cref="TryApplyQuantityChangeAsync"/> compare-and-set
    /// against, and not <c>LastUpdatedDateUtc</c>. Moving either here would make every plan or
    /// quantity change in flight at the moment this ran fail its guard and report a conflict the
    /// caller did nothing to cause.
    /// </para>
    /// </remarks>
    private static async Task BackfillPlanSubscriberScopeAsync(
        IMongoCollection<SubscriptionDetail> subscriptions,
        CancellationToken cancellationToken) =>
        await subscriptions.UpdateManyAsync(
            Builders<SubscriptionDetail>.Filter.Exists(
                subscription => subscription.Plan.SubscriberScope, false),
            Builders<SubscriptionDetail>.Update.Set(
                subscription => subscription.Plan.SubscriberScope,
                SubscriberScope.Organization),
            cancellationToken: cancellationToken);

    /// <summary>
    /// Removes signup reservation indexes that an earlier rename left behind.
    /// </summary>
    /// <remarks>
    /// MongoDB cannot change a named index's partial filter in place, so widening the reservation
    /// filter meant creating a new index under a new name. Nothing ever dropped the old one, and
    /// the constant naming it was replaced rather than kept — so
    /// <c>ux_subscription_tenant_org_live</c> still exists in tenant databases created before that
    /// change while appearing nowhere in this repository. It was found on one of the three
    /// subscription-holding tenant databases on dev.
    /// <para>
    /// Dropping it changes no behaviour today. It shares its key with
    /// <see cref="SubscriptionIndexDefinitions.SubscriptionReservationIndexName"/>, whose partial
    /// filter is a strict superset -- it additionally covers <see cref="SubscriptionStatus.Incomplete"/>
    /// -- so every write the superseded index would reject is already rejected by the current one,
    /// and rejected earlier, before the customer pays. What it removes is a latent hazard: the
    /// moment the current index is replaced by one keyed on a wider subscriber, a leftover keyed on
    /// the organization alone would go on enforcing one subscription per organization, and because
    /// it does not cover Incomplete the conflict would surface at activation, after money had moved.
    /// </para>
    /// <para>
    /// Matched by shape rather than by name on purpose. A name list only removes the names we know,
    /// which is exactly how the one above survived; the shape cannot match the current index, which
    /// is excluded explicitly, nor the non-unique organization read index.
    /// </para>
    /// <para>
    /// <b>Called after the indexes are created, and it must stay that way.</b> What this drops now
    /// includes the index that was enforcing one subscription per organization until a moment ago,
    /// so running it first would leave a window with no such guarantee — on the first touch of every
    /// tenant in every process, which is every deploy and every restart. Two concurrent signups for
    /// one organization would both reach checkout, which is the failure that index exists to stop.
    /// </para>
    /// </remarks>
    private static async Task DropSupersededReservationIndexesAsync(
        IMongoCollection<SubscriptionDetail> subscriptions,
        CancellationToken cancellationToken)
    {
        List<BsonDocument> existing;

        try
        {
            using var cursor = await subscriptions.Indexes.ListAsync(cancellationToken);
            existing = await cursor.ToListAsync(cancellationToken);
        }
        catch (MongoCommandException exception) when (exception.Code is 26)
        {
            // NamespaceNotFound: a tenant whose collection does not exist yet has nothing to drop,
            // and CreateManyAsync below is what brings it into being.
            return;
        }

        string[] supersededNames =
        [
            SubscriptionIndexDefinitions.SubscriptionSubscriberReservationLegacyIndexName,
            SubscriptionIndexDefinitions.SubscriptionReservationLegacyIndexName
        ];

        var supersededByName = existing
            .Where(index => supersededNames.Contains(index["name"].AsString));

        foreach (var index in existing.Where(IsSupersededReservationIndex).Concat(supersededByName))
        {
            try
            {
                await subscriptions.Indexes.DropOneAsync(
                    index["name"].AsString, cancellationToken);
            }
            catch (MongoCommandException exception) when (exception.Code is 27 or 26)
            {
                // IndexNotFound (27) or NamespaceNotFound (26): another host reached this tenant
                // first. Both mean the index is gone, which is all this is trying to achieve.
            }
        }
    }

    /// <summary>
    /// Whether an index enforces the superseded one-subscription-per-organization reservation.
    /// </summary>
    /// <remarks>
    /// Uniqueness is what makes a leftover dangerous, so a non-unique index on the same fields --
    /// <c>ix_subscription_tenant_org_status</c>, which the renewal and listing queries read --
    /// is deliberately left alone.
    /// </remarks>
    private static bool IsSupersededReservationIndex(BsonDocument index) =>
        index.GetValue("unique", BsonBoolean.False).ToBoolean()
        && index["name"].AsString != SubscriptionIndexDefinitions.SubscriptionReservationIndexName
        && index["key"].AsBsonDocument.Names.SequenceEqual(ReservationIndexKeyFields);

    public async Task<bool> TryCreateAsync(
        SubscriptionDetail subscription,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subscription);

        try
        {
            await EnsureIndexesAsync(subscription.TenantId, cancellationToken);

            await Subscriptions(subscription.TenantId)
                .InsertOneAsync(subscription, cancellationToken: cancellationToken);

            return true;
        }
        catch (MongoWriteException exception)
            when (exception.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            return false;
        }
    }

    public async Task<SubscriptionDetail?> GetAsync(
        string tenantId,
        string organizationId,
        string subscriptionId,
        CancellationToken cancellationToken) =>
        await Subscriptions(tenantId)
            .Find(Builders<SubscriptionDetail>.Filter.And(
                TenantFilter(tenantId),
                Builders<SubscriptionDetail>.Filter.Eq(
                    subscription => subscription.OrganizationId,
                    organizationId),
                Builders<SubscriptionDetail>.Filter.Eq(
                    subscription => subscription.ItemId,
                    subscriptionId)))
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<SubscriptionDetail?> GetByIdAsync(
        string tenantId,
        string subscriptionId,
        CancellationToken cancellationToken) =>
        await Subscriptions(tenantId)
            .Find(Builders<SubscriptionDetail>.Filter.And(
                TenantFilter(tenantId),
                Builders<SubscriptionDetail>.Filter.Eq(
                    subscription => subscription.ItemId,
                    subscriptionId)))
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<SubscriptionDetail?> GetLiveAsync(
        string tenantId,
        string organizationId,
        DateTime nowUtc,
        CancellationToken cancellationToken) =>
        await Subscriptions(tenantId)
            .Find(Builders<SubscriptionDetail>.Filter.And(
                BuildLiveFilter(tenantId, organizationId, nowUtc),
                OrganizationScopeFilter()))
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<IReadOnlyList<SubscriptionDetail>> ListLiveMemberBasedAsync(
        string tenantId,
        string organizationId,
        DateTime nowUtc,
        CancellationToken cancellationToken) =>
        await Subscriptions(tenantId)
            .Find(Builders<SubscriptionDetail>.Filter.And(
                Builders<SubscriptionDetail>.Filter.Or(
                    BuildLiveFilter(tenantId, organizationId, nowUtc),
                    Builders<SubscriptionDetail>.Filter.And(
                        TenantFilter(tenantId),
                        Builders<SubscriptionDetail>.Filter.Eq(
                            subscription => subscription.OrganizationId,
                            organizationId),
                        Builders<SubscriptionDetail>.Filter.Eq(
                            subscription => subscription.Status,
                            SubscriptionStatus.Incomplete))),
                Builders<SubscriptionDetail>.Filter.Eq(
                    subscription => subscription.Plan.SubscriberScope,
                    SubscriberScope.User)))
            .SortBy(subscription => subscription.CreatedAtUtc)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<SubscriptionDetail>> ListLiveByIdsAsync(
        string tenantId,
        IReadOnlyCollection<string> subscriptionIds,
        DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subscriptionIds);

        if (subscriptionIds.Count == 0)
        {
            // Short-circuited rather than sent as an empty $in, which is a round trip to be told
            // what the caller already knows. Most callers hold no seats at all.
            return [];
        }

        return await Subscriptions(tenantId)
            .Find(Builders<SubscriptionDetail>.Filter.And(
                TenantFilter(tenantId),
                Builders<SubscriptionDetail>.Filter.In(
                    subscription => subscription.ItemId,
                    subscriptionIds),
                Builders<SubscriptionDetail>.Filter.In(
                    subscription => subscription.Status,
                    LiveStatuses),
                Builders<SubscriptionDetail>.Filter.Or(
                    Builders<SubscriptionDetail>.Filter.Ne(
                        subscription => subscription.CancelAtPeriodEnd,
                        true),
                    Builders<SubscriptionDetail>.Filter.Gt(
                        subscription => subscription.CurrentPeriodEndUtc,
                        nowUtc))))
            .ToListAsync(cancellationToken);
    }

    public async Task<SubscriptionDetail?> GetIncompleteAsync(
        string tenantId,
        string organizationId,
        CancellationToken cancellationToken) =>
        await Subscriptions(tenantId)
            .Find(Builders<SubscriptionDetail>.Filter.And(
                TenantFilter(tenantId),
                Builders<SubscriptionDetail>.Filter.Eq(
                    subscription => subscription.OrganizationId,
                    organizationId),
                Builders<SubscriptionDetail>.Filter.Eq(
                    subscription => subscription.Status,
                    SubscriptionStatus.Incomplete),
                OrganizationScopeFilter()))
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<SubscriptionDetail?> GetUnpaidAsync(
        string tenantId,
        string organizationId,
        CancellationToken cancellationToken) =>
        await Subscriptions(tenantId)
            .Find(Builders<SubscriptionDetail>.Filter.And(
                TenantFilter(tenantId),
                Builders<SubscriptionDetail>.Filter.Eq(
                    subscription => subscription.OrganizationId,
                    organizationId),
                Builders<SubscriptionDetail>.Filter.Eq(
                    subscription => subscription.Status,
                    SubscriptionStatus.Unpaid),
                OrganizationScopeFilter()))
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<SubscriptionDetail?> GetByOrderIdAsync(
        string tenantId,
        string orderId,
        CancellationToken cancellationToken) =>
        await Subscriptions(tenantId)
            .Find(Builders<SubscriptionDetail>.Filter.And(
                TenantFilter(tenantId),
                Builders<SubscriptionDetail>.Filter.Eq(
                    subscription => subscription.OrderId,
                    orderId)))
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<long> AdoptMeterTopUpAsync(
        string tenantId,
        string planId,
        string meterKey,
        MeterTopUpTerms terms,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(terms);

        // "TopUp == null" matches a snapshot that holds an explicit null and one written before
        // the field existed, which is what makes this safe to run on every edit: a meter whose
        // terms are already recorded is never selected, so nothing recorded is ever overwritten.
        var filter = Builders<SubscriptionDetail>.Filter.And(
            TenantFilter(tenantId),
            Builders<SubscriptionDetail>.Filter.Eq(
                subscription => subscription.Plan.PlanId,
                planId),
            Builders<SubscriptionDetail>.Filter.In(
                subscription => subscription.Status,
                LiveStatuses),
            Builders<SubscriptionDetail>.Filter.ElemMatch(
                subscription => subscription.Plan.Meters,
                meter => meter.MeterKey == meterKey && meter.TopUp == null));

        var update = Builders<SubscriptionDetail>.Update
            .Set("Plan.Meters.$[meter].TopUp", terms.Clone())
            .Inc(subscription => subscription.Version, 1)
            .Set(subscription => subscription.LastUpdatedDateUtc, DateTime.UtcNow);

        var options = new UpdateOptions
        {
            ArrayFilters =
            [
                new BsonDocumentArrayFilterDefinition<PlanMeter>(
                    new BsonDocument("meter.MeterKey", meterKey))
            ]
        };

        var result = await Subscriptions(tenantId).UpdateManyAsync(
            filter,
            update,
            options,
            cancellationToken);

        return result.ModifiedCount;
    }

    public async Task<bool> AnySubscriberAsync(
        string tenantId,
        string planId,
        CancellationToken cancellationToken) =>
        await Subscriptions(tenantId)
            .Find(Builders<SubscriptionDetail>.Filter.And(
                TenantFilter(tenantId),
                Builders<SubscriptionDetail>.Filter.Eq(
                    subscription => subscription.Plan.PlanId,
                    planId)))
            .Project(subscription => subscription.ItemId)
            .Limit(1)
            .FirstOrDefaultAsync(cancellationToken) is not null;

    public async Task<bool> TryTransitionAsync(
        string tenantId,
        string subscriptionId,
        SubscriptionTransition transition,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transition);

        var filter = Builders<SubscriptionDetail>.Filter.And(
            TenantFilter(tenantId),
            Builders<SubscriptionDetail>.Filter.Eq(
                subscription => subscription.ItemId,
                subscriptionId),
            Builders<SubscriptionDetail>.Filter.Eq(
                subscription => subscription.Status,
                transition.ExpectedStatus));

        if (transition.RequireNoSettlementReservation)
        {
            filter = Builders<SubscriptionDetail>.Filter.And(filter, NoSettlementReservationFilter());
        }

        if (transition.RequireNoOutstandingSettlement)
        {
            filter = Builders<SubscriptionDetail>.Filter.And(
                filter,
                Builders<SubscriptionDetail>.Filter.Eq(subscription => subscription.OutstandingSettlement, null));
        }

        if (transition is { ExpectedOutstandingSettlementId: { } settlementId, ExpectedOutstandingRevision: { } revision })
        {
            var revisionFilter = Builders<SubscriptionDetail>.Filter.Eq(
                subscription => subscription.OutstandingSettlement!.Revision, revision);

            filter = Builders<SubscriptionDetail>.Filter.And(
                filter,
                Builders<SubscriptionDetail>.Filter.Eq(
                    subscription => subscription.OutstandingSettlement!.SettlementId, settlementId),
                revision == 0
                    // Stored before revisions existed: the field is simply missing.
                    ? Builders<SubscriptionDetail>.Filter.Or(
                        revisionFilter,
                        Builders<SubscriptionDetail>.Filter.Exists(
                            subscription => subscription.OutstandingSettlement!.Revision, false))
                    : revisionFilter);
        }

        if (transition.RequireCancellationNotAlreadyScheduled)
        {
            filter = Builders<SubscriptionDetail>.Filter.And(
                filter,
                Builders<SubscriptionDetail>.Filter.Eq(
                    subscription => subscription.CancelAtPeriodEnd,
                    false));
        }

        var result = await Subscriptions(tenantId).UpdateOneAsync(
            filter,
            BuildTransitionUpdate(transition),
            cancellationToken: cancellationToken);

        return result.ModifiedCount == 1;
    }

    public async Task<bool> TryUpdateQuantityAsync(
        string tenantId,
        string subscriptionId,
        int expectedVersion,
        string itemKey,
        long quantity,
        CancellationToken cancellationToken)
    {
        var filter = Builders<SubscriptionDetail>.Filter.And(
            TenantFilter(tenantId),
            Builders<SubscriptionDetail>.Filter.Eq(
                subscription => subscription.ItemId,
                subscriptionId),
            Builders<SubscriptionDetail>.Filter.Eq(
                subscription => subscription.Version,
                expectedVersion),
            Builders<SubscriptionDetail>.Filter.ElemMatch(
                subscription => subscription.QuantityItems,
                item => item.ItemKey == itemKey));

        var update = Builders<SubscriptionDetail>.Update
            .Set("QuantityItems.$[item].Quantity", quantity)
            .Inc(subscription => subscription.Version, 1)
            .Set(subscription => subscription.LastUpdatedDateUtc, DateTime.UtcNow);

        var options = new UpdateOptions
        {
            ArrayFilters =
            [
                new BsonDocumentArrayFilterDefinition<SubscriptionQuantityItem>(
                    new BsonDocument("item.ItemKey", itemKey))
            ]
        };

        var result = await Subscriptions(tenantId).UpdateOneAsync(
            filter,
            update,
            options,
            cancellationToken);

        return result.ModifiedCount == 1;
    }

    public async Task<bool> TryChangePlanAsync(
        string tenantId,
        string subscriptionId,
        int expectedVersion,
        string? reservationId,
        PlanSnapshot newPlan,
        PriceSnapshot newPrice,
        List<SubscriptionQuantityItem> newQuantityItems,
        SubscriptionPlanSchedule newSchedule,
        PendingUsagePeriod outgoingUsagePeriod,
        long newCreditBalanceMinor,
        string? planChangePaymentDetailId,
        SubscriptionOutboxEvent outboxEvent,
        CancellationToken cancellationToken,
        SubscriptionDocumentSource? documentSource = null,
        PendingAnnualPeriod? replacementPendingAnnualPeriod = null)
    {
        ArgumentNullException.ThrowIfNull(newPlan);
        ArgumentNullException.ThrowIfNull(newPrice);
        ArgumentNullException.ThrowIfNull(newQuantityItems);
        ArgumentNullException.ThrowIfNull(newSchedule);
        ArgumentNullException.ThrowIfNull(outgoingUsagePeriod);
        ArgumentNullException.ThrowIfNull(outboxEvent);

        // Addressed by the reservation when one is being promoted: the money has already moved,
        // so a concurrent change that happens to bump the version must not be able to strand terms
        // the subscriber has paid for. Addressed by version otherwise, and then only while no
        // reservation is held — a settlement in flight has already half-changed this subscription.
        var filter = reservationId is { Length: > 0 }
            ? ReservationFilter(tenantId, subscriptionId, reservationId)
            : Builders<SubscriptionDetail>.Filter.And(
                VersionedFilter(tenantId, subscriptionId, expectedVersion),
                NoSettlementReservationFilter());

        var update = Builders<SubscriptionDetail>.Update
            .Set(subscription => subscription.SettlementReservation, null)
            .Set(subscription => subscription.Plan, newPlan)
            .Set(subscription => subscription.Price, newPrice)
            .Set(subscription => subscription.QuantityItems, newQuantityItems)
            .Set(subscription => subscription.FeeSchedule, newSchedule.FeeSchedule)
            .Set(subscription => subscription.CurrentPeriodStartUtc, newSchedule.CurrentPeriodStartUtc)
            .Set(subscription => subscription.CurrentPeriodEndUtc, newSchedule.CurrentPeriodEndUtc)
            .Set(subscription => subscription.NextFeeBillingAtUtc, newSchedule.NextFeeBillingAtUtc)
            .Set(subscription => subscription.UsageSchedule, newSchedule.UsageSchedule)
            .Set(subscription => subscription.CurrentUsagePeriodStartUtc, newSchedule.CurrentUsagePeriodStartUtc)
            .Set(subscription => subscription.CurrentUsagePeriodEndUtc, newSchedule.CurrentUsagePeriodEndUtc)
            .Set(subscription => subscription.NextUsageBillingAtUtc, newSchedule.NextUsageBillingAtUtc)
            .Set(subscription => subscription.CreditBalanceMinor, newCreditBalanceMinor)
            .Push(subscription => subscription.PendingUsagePeriods, outgoingUsagePeriod)
            .Inc(subscription => subscription.Version, 1)
            .Set(subscription => subscription.LastUpdatedDateUtc, DateTime.UtcNow)
            .Push(subscription => subscription.OutboxEvents, outboxEvent);

        if (documentSource is not null)
        {
            // In this write or nowhere. A downgrade banks its credit here and charges nothing, so
            // there is no payment left behind to reconstruct the credit note from and no balance
            // that can say which change moved it - the obligation has to be as atomic as the credit.
            update = update.Push(
                subscription => subscription.PendingDocumentSources,
                documentSource);
        }

        if (planChangePaymentDetailId is { Length: > 0 })
        {
            update = update.Set(
                subscription => subscription.LastRenewalPaymentDetailId,
                planChangePaymentDetailId);
        }

        // Only an opening-stub upgrade passes this, replacing the prepaid annual period it just
        // settled alongside its stub. Every other plan change omits it and leaves whatever annual
        // period the subscription already carries exactly as it was — an ordinary change has none
        // to touch, and this write must never be the thing that silently clears one.
        if (replacementPendingAnnualPeriod is not null)
        {
            update = update.Set(
                subscription => subscription.PendingAnnualPeriod,
                replacementPendingAnnualPeriod);
        }

        var result = await Subscriptions(tenantId).UpdateOneAsync(
            filter,
            update,
            cancellationToken: cancellationToken);

        return result.ModifiedCount == 1;
    }

    public async Task<bool> TryApplyQuantityChangeAsync(
        string tenantId,
        string subscriptionId,
        int expectedVersion,
        List<SubscriptionQuantityItem> newQuantityItems,
        long newCreditBalanceMinor,
        string? quantityChangePaymentDetailId,
        SubscriptionOutboxEvent outboxEvent,
        CancellationToken cancellationToken,
        SubscriptionDocumentSource? documentSource = null,
        PendingAnnualPeriod? replacementPendingAnnualPeriod = null)
    {
        ArgumentNullException.ThrowIfNull(newQuantityItems);
        ArgumentNullException.ThrowIfNull(outboxEvent);

        var update = Builders<SubscriptionDetail>.Update
            .Set(subscription => subscription.QuantityItems, newQuantityItems)
            .Set(subscription => subscription.CreditBalanceMinor, newCreditBalanceMinor)
            // An applied change supersedes anything scheduled: the quantity it was scheduled
            // against no longer exists.
            .Set(subscription => subscription.PendingQuantityChange, null)
            .Inc(subscription => subscription.Version, 1)
            .Set(subscription => subscription.LastUpdatedDateUtc, DateTime.UtcNow)
            .Push(subscription => subscription.OutboxEvents, outboxEvent);

        if (documentSource is not null)
        {
            // Same reason as the plan change: a decrease banks credit and takes no payment, so this
            // is the only write that can carry the credit note's obligation.
            update = update.Push(
                subscription => subscription.PendingDocumentSources,
                documentSource);
        }

        if (quantityChangePaymentDetailId is { Length: > 0 })
        {
            update = update.Set(
                subscription => subscription.LastRenewalPaymentDetailId,
                quantityChangePaymentDetailId);
        }

        // Only an increase taken during a prepaid opening stub passes this, replacing the annual
        // period it just settled at the new quantity alongside its stub.
        if (replacementPendingAnnualPeriod is not null)
        {
            update = update.Set(
                subscription => subscription.PendingAnnualPeriod,
                replacementPendingAnnualPeriod);
        }

        var result = await Subscriptions(tenantId).UpdateOneAsync(
            Builders<SubscriptionDetail>.Filter.And(
                VersionedFilter(tenantId, subscriptionId, expectedVersion),
                NoSettlementReservationFilter()),
            update,
            cancellationToken: cancellationToken);

        return result.ModifiedCount == 1;
    }

    public async Task<bool> TryReserveSettlementAsync(
        string tenantId,
        string subscriptionId,
        int expectedVersion,
        SettlementReservation claim,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claim);

        var result = await Subscriptions(tenantId).UpdateOneAsync(
            Builders<SubscriptionDetail>.Filter.And(
                VersionedFilter(tenantId, subscriptionId, expectedVersion),
                // One claim at a time: a second increase must not reserve units on top of an
                // increase that is already holding some and may yet be paid for.
                Builders<SubscriptionDetail>.Filter.Eq(
                    subscription => subscription.SettlementReservation,
                    null)),
            Builders<SubscriptionDetail>.Update
                .Set(subscription => subscription.SettlementReservation, claim)
                .Inc(subscription => subscription.Version, 1)
                .Set(subscription => subscription.LastUpdatedDateUtc, DateTime.UtcNow),
            cancellationToken: cancellationToken);

        return result.ModifiedCount == 1;
    }

    public async Task<bool> TryPromoteQuantityReservationAsync(
        string tenantId,
        string subscriptionId,
        string reservationId,
        List<SubscriptionQuantityItem> newQuantityItems,
        long newCreditBalanceMinor,
        string? quantityChangePaymentDetailId,
        SubscriptionOutboxEvent outboxEvent,
        CancellationToken cancellationToken,
        PendingAnnualPeriod? replacementPendingAnnualPeriod = null)
    {
        ArgumentNullException.ThrowIfNull(newQuantityItems);
        ArgumentNullException.ThrowIfNull(outboxEvent);

        var update = Builders<SubscriptionDetail>.Update
            .Set(subscription => subscription.QuantityItems, newQuantityItems)
            .Set(subscription => subscription.CreditBalanceMinor, newCreditBalanceMinor)
            // An applied change supersedes anything scheduled: the quantity it was scheduled
            // against no longer exists.
            .Set(subscription => subscription.PendingQuantityChange, null)
            .Set(subscription => subscription.SettlementReservation, null)
            .Inc(subscription => subscription.Version, 1)
            .Set(subscription => subscription.LastUpdatedDateUtc, DateTime.UtcNow)
            .Push(subscription => subscription.OutboxEvents, outboxEvent);

        if (quantityChangePaymentDetailId is { Length: > 0 })
        {
            update = update.Set(
                subscription => subscription.LastRenewalPaymentDetailId,
                quantityChangePaymentDetailId);
        }

        if (replacementPendingAnnualPeriod is not null)
        {
            update = update.Set(
                subscription => subscription.PendingAnnualPeriod,
                replacementPendingAnnualPeriod);
        }

        var result = await Subscriptions(tenantId).UpdateOneAsync(
            ReservationFilter(tenantId, subscriptionId, reservationId),
            update,
            cancellationToken: cancellationToken);

        return result.ModifiedCount == 1;
    }

    public async Task<bool> TryReleaseSettlementAsync(
        string tenantId,
        string subscriptionId,
        string reservationId,
        CancellationToken cancellationToken)
    {
        var result = await Subscriptions(tenantId).UpdateOneAsync(
            ReservationFilter(tenantId, subscriptionId, reservationId),
            Builders<SubscriptionDetail>.Update
                .Set(subscription => subscription.SettlementReservation, null)
                .Inc(subscription => subscription.Version, 1)
                .Set(subscription => subscription.LastUpdatedDateUtc, DateTime.UtcNow),
            cancellationToken: cancellationToken);

        return result.ModifiedCount == 1;
    }

    public async Task<IReadOnlyList<SubscriptionDetail>> ListStaleSettlementsAsync(
        string tenantId,
        DateTime olderThanUtc,
        int limit,
        CancellationToken cancellationToken) =>
        await Subscriptions(tenantId)
            .Find(Builders<SubscriptionDetail>.Filter.And(
                TenantFilter(tenantId),
                Builders<SubscriptionDetail>.Filter.Ne(
                    subscription => subscription.SettlementReservation,
                    null),
                Builders<SubscriptionDetail>.Filter.Lt(
                    subscription => subscription.SettlementReservation!.ReservedAtUtc,
                    olderThanUtc)))
            .Limit(limit)
            .ToListAsync(cancellationToken);

    /// <summary>
    /// No quantity increase is mid-settlement.
    /// </summary>
    /// <remarks>
    /// Applied to <see cref="TryTransitionAsync"/> only when the transition asks for it — see
    /// <see cref="SubscriptionTransition.RequireNoSettlementReservation"/>, which renewals and
    /// cancellation set and activation and usage rating do not. A blanket lock there would let one
    /// unresolvable reservation stall a subscription's whole lifecycle.
    /// </remarks>
    private static FilterDefinition<SubscriptionDetail> NoSettlementReservationFilter() =>
        Builders<SubscriptionDetail>.Filter.Eq(
            subscription => subscription.SettlementReservation,
            null);

    /// <summary>One subscription holding one exact claim — the address a settled claim promotes at.</summary>
    private static FilterDefinition<SubscriptionDetail> ReservationFilter(
        string tenantId,
        string subscriptionId,
        string reservationId) =>
        Builders<SubscriptionDetail>.Filter.And(
            TenantFilter(tenantId),
            Builders<SubscriptionDetail>.Filter.Eq(
                subscription => subscription.ItemId,
                subscriptionId),
            Builders<SubscriptionDetail>.Filter.Eq(
                subscription => subscription.SettlementReservation!.ReservationId,
                reservationId));

    public async Task<bool> TrySetPendingQuantityChangeAsync(
        string tenantId,
        string subscriptionId,
        int expectedVersion,
        PendingQuantityChange pending,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pending);

        var result = await Subscriptions(tenantId).UpdateOneAsync(
            Builders<SubscriptionDetail>.Filter.And(
                VersionedFilter(tenantId, subscriptionId, expectedVersion),
                NoSettlementReservationFilter()),
            Builders<SubscriptionDetail>.Update
                .Set(subscription => subscription.PendingQuantityChange, pending)
                .Inc(subscription => subscription.Version, 1)
                .Set(subscription => subscription.LastUpdatedDateUtc, DateTime.UtcNow),
            cancellationToken: cancellationToken);

        return result.ModifiedCount == 1;
    }

    public async Task<bool> TryClearPendingQuantityChangeAsync(
        string tenantId,
        string subscriptionId,
        int expectedVersion,
        CancellationToken cancellationToken)
    {
        var result = await Subscriptions(tenantId).UpdateOneAsync(
            VersionedFilter(tenantId, subscriptionId, expectedVersion),
            Builders<SubscriptionDetail>.Update
                .Set(subscription => subscription.PendingQuantityChange, null)
                .Inc(subscription => subscription.Version, 1)
                .Set(subscription => subscription.LastUpdatedDateUtc, DateTime.UtcNow),
            cancellationToken: cancellationToken);

        return result.ModifiedCount == 1;
    }

    public async Task<bool> TrySetPendingPlanChangeAsync(
        string tenantId,
        string subscriptionId,
        int expectedVersion,
        PendingPlanChange pending,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pending);

        var update = Builders<SubscriptionDetail>.Update
            .Set(subscription => subscription.PendingPlanChange, pending)
            .Inc(subscription => subscription.Version, 1)
            .Set(subscription => subscription.LastUpdatedDateUtc, DateTime.UtcNow);

        var result = await Subscriptions(tenantId).UpdateOneAsync(
            Builders<SubscriptionDetail>.Filter.And(
                VersionedFilter(tenantId, subscriptionId, expectedVersion),
                NoSettlementReservationFilter(),
                // Never over a scheduled quantity change. Both reprice the period the next renewal
                // charges for, so holding two would leave the boundary with two answers to one
                // question. The service refuses this by name first; this is what holds when two
                // callers pass that check at the same instant.
                Builders<SubscriptionDetail>.Filter.Eq(
                    subscription => subscription.PendingQuantityChange, null)),
            update,
            cancellationToken: cancellationToken);

        return result.ModifiedCount == 1;
    }

    public Task<IReadOnlyList<SubscriptionDetail>> ListRenewableOnPriceAsync(
        string tenantId,
        string priceId,
        string? afterId,
        int limit,
        CancellationToken cancellationToken) =>
        ListRenewableAsync(
            tenantId,
            Builders<SubscriptionDetail>.Filter.Eq(subscription => subscription.Price.PriceId, priceId),
            afterId,
            limit,
            cancellationToken);

    public Task<IReadOnlyList<SubscriptionDetail>> ListRenewableOnPlanAsync(
        string tenantId,
        string planId,
        string? afterId,
        int limit,
        CancellationToken cancellationToken) =>
        ListRenewableAsync(
            tenantId,
            Builders<SubscriptionDetail>.Filter.Eq(subscription => subscription.Plan.PlanId, planId),
            afterId,
            limit,
            cancellationToken);

    private async Task<IReadOnlyList<SubscriptionDetail>> ListRenewableAsync(
        string tenantId,
        FilterDefinition<SubscriptionDetail> scope,
        string? afterId,
        int limit,
        CancellationToken cancellationToken)
    {
        var filter = Builders<SubscriptionDetail>.Filter.And(
            TenantFilter(tenantId),
            scope,
            Builders<SubscriptionDetail>.Filter.In(
                subscription => subscription.Status,
                new[]
                {
                    SubscriptionStatus.Trialing,
                    SubscriptionStatus.Active,
                    SubscriptionStatus.PastDue,
                    SubscriptionStatus.Unpaid
                }));

        if (!string.IsNullOrWhiteSpace(afterId))
        {
            // Keyset paging, for the reason ListLivePageAsync gives.
            filter &= Builders<SubscriptionDetail>.Filter.Gt(
                subscription => subscription.ItemId,
                afterId);
        }

        return await Subscriptions(tenantId)
            .Find(filter)
            .SortBy(subscription => subscription.ItemId)
            .Limit(limit)
            .ToListAsync(cancellationToken);
    }

    public async Task<bool> TrySetPendingPriceTermsAsync(
        string tenantId,
        string subscriptionId,
        int expectedVersion,
        PendingPriceTerms pending,
        SubscriptionOutboxEvent outboxEvent,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pending);
        ArgumentNullException.ThrowIfNull(outboxEvent);

        var result = await Subscriptions(tenantId).UpdateOneAsync(
            Builders<SubscriptionDetail>.Filter.And(
                VersionedFilter(tenantId, subscriptionId, expectedVersion),
                Builders<SubscriptionDetail>.Filter.Eq(
                    subscription => subscription.Price.PriceId,
                    pending.PriceId)),
            Builders<SubscriptionDetail>.Update
                .Set(subscription => subscription.PendingPriceTerms, pending)
                .Inc(subscription => subscription.Version, 1)
                .Set(subscription => subscription.LastUpdatedDateUtc, DateTime.UtcNow)
                .Push(subscription => subscription.OutboxEvents, outboxEvent),
            cancellationToken: cancellationToken);

        return result.ModifiedCount == 1;
    }

    public async Task<bool> TrySetMeterIncludedPerSeatAsync(
        string tenantId,
        string subscriptionId,
        int expectedVersion,
        string planId,
        string meterKey,
        bool includedPerSeat,
        string? seatItemKey,
        CancellationToken cancellationToken)
    {
        var update = Builders<SubscriptionDetail>.Update
            .Set("Plan.Meters.$[meter].IncludedPerSeat", includedPerSeat)
            .Inc(subscription => subscription.Version, 1)
            .Set(subscription => subscription.LastUpdatedDateUtc, DateTime.UtcNow);

        List<ArrayFilterDefinition> filters =
        [
            new BsonDocumentArrayFilterDefinition<PlanMeter>(new BsonDocument("meter.MeterKey", meterKey))
        ];

        if (seatItemKey is not null)
        {
            // Spec 013 decision 15: the seat count is read from the marked item on the
            // subscription's own copy, which was made before the plan was marked.
            update = update
                .Set("QuantityItems.$[item].CountsMembers", true)
                .Set("Plan.QuantityItems.$[item].CountsMembers", true);
            filters.Add(new BsonDocumentArrayFilterDefinition<SubscriptionQuantityItem>(
                new BsonDocument("item.ItemKey", seatItemKey)));
        }

        var result = await Subscriptions(tenantId).UpdateOneAsync(
            Builders<SubscriptionDetail>.Filter.And(
                VersionedFilter(tenantId, subscriptionId, expectedVersion),
                Builders<SubscriptionDetail>.Filter.Eq(subscription => subscription.Plan.PlanId, planId)),
            update,
            new UpdateOptions { ArrayFilters = filters },
            cancellationToken);

        return result.ModifiedCount == 1;
    }

    public async Task<bool> TrySetMeterTopUpAsync(
        string tenantId,
        string subscriptionId,
        int expectedVersion,
        string planId,
        string meterKey,
        MeterTopUpTerms? terms,
        SubscriptionOutboxEvent? outboxEvent,
        CancellationToken cancellationToken)
    {
        var update = Builders<SubscriptionDetail>.Update
            .Set("Plan.Meters.$[meter].TopUp", terms?.Clone())
            .Inc(subscription => subscription.Version, 1)
            .Set(subscription => subscription.LastUpdatedDateUtc, DateTime.UtcNow);

        if (outboxEvent is not null)
        {
            update = update.Push(subscription => subscription.OutboxEvents, outboxEvent);
        }

        var result = await Subscriptions(tenantId).UpdateOneAsync(
            Builders<SubscriptionDetail>.Filter.And(
                VersionedFilter(tenantId, subscriptionId, expectedVersion),
                Builders<SubscriptionDetail>.Filter.Eq(
                    subscription => subscription.Plan.PlanId,
                    planId)),
            update,
            new UpdateOptions
            {
                ArrayFilters =
                [
                    new BsonDocumentArrayFilterDefinition<PlanMeter>(
                        new BsonDocument("meter.MeterKey", meterKey))
                ]
            },
            cancellationToken);

        return result.ModifiedCount == 1;
    }

    public async Task<bool> TrySetMeterRatesAsync(
        string tenantId,
        string subscriptionId,
        int expectedVersion,
        string planId,
        string meterKey,
        List<MeterRateTable> rateTables,
        SubscriptionOutboxEvent? outboxEvent,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rateTables);

        var update = Builders<SubscriptionDetail>.Update
            .Set("Plan.Meters.$[meter].RateTables", rateTables)
            .Inc(subscription => subscription.Version, 1)
            .Set(subscription => subscription.LastUpdatedDateUtc, DateTime.UtcNow);

        if (outboxEvent is not null)
        {
            update = update.Push(subscription => subscription.OutboxEvents, outboxEvent);
        }

        var result = await Subscriptions(tenantId).UpdateOneAsync(
            Builders<SubscriptionDetail>.Filter.And(
                VersionedFilter(tenantId, subscriptionId, expectedVersion),
                Builders<SubscriptionDetail>.Filter.Eq(
                    subscription => subscription.Plan.PlanId,
                    planId)),
            update,
            new UpdateOptions
            {
                ArrayFilters =
                [
                    new BsonDocumentArrayFilterDefinition<PlanMeter>(
                        new BsonDocument("meter.MeterKey", meterKey))
                ]
            },
            cancellationToken);

        return result.ModifiedCount == 1;
    }

    public async Task<bool> TryClearPendingPlanChangeAsync(
        string tenantId,
        string subscriptionId,
        int expectedVersion,
        CancellationToken cancellationToken)
    {
        var result = await Subscriptions(tenantId).UpdateOneAsync(
            VersionedFilter(tenantId, subscriptionId, expectedVersion),
            Builders<SubscriptionDetail>.Update
                .Set(subscription => subscription.PendingPlanChange, null)
                .Inc(subscription => subscription.Version, 1)
                .Set(subscription => subscription.LastUpdatedDateUtc, DateTime.UtcNow),
            cancellationToken: cancellationToken);

        return result.ModifiedCount == 1;
    }

    public async Task<bool> TryWithdrawScheduledCancellationAsync(
        string tenantId,
        string subscriptionId,
        int expectedVersion,
        DateTime restoredNextFeeBillingAtUtc,
        SubscriptionOutboxEvent outboxEvent,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outboxEvent);

        var filter = Builders<SubscriptionDetail>.Filter.And(
            VersionedFilter(tenantId, subscriptionId, expectedVersion),
            Builders<SubscriptionDetail>.Filter.Eq(
                subscription => subscription.CancelAtPeriodEnd,
                true),
            Builders<SubscriptionDetail>.Filter.Gt(
                subscription => subscription.CurrentPeriodEndUtc,
                DateTime.UtcNow));

        var update = Builders<SubscriptionDetail>.Update
            .Set(subscription => subscription.CancelAtPeriodEnd, false)
            .Set(subscription => subscription.CanCancelImmediately, false)
            .Set(subscription => subscription.CanceledAtUtc, (DateTime?)null)
            .Set(subscription => subscription.CancellationReason, (string?)null)
            .Set(subscription => subscription.CancellationRequestedByName, (string?)null)
            // Restores the renewal the cancellation cleared. The caller already holds this
            // subscription's own CurrentPeriodEndUtc, so it is passed in rather than read back
            // through a pipeline update.
            .Set(subscription => subscription.NextFeeBillingAtUtc, restoredNextFeeBillingAtUtc)
            .Inc(subscription => subscription.Version, 1)
            .Set(subscription => subscription.LastUpdatedDateUtc, DateTime.UtcNow)
            .Push(subscription => subscription.OutboxEvents, outboxEvent);

        var result = await Subscriptions(tenantId).UpdateOneAsync(
            filter,
            update,
            cancellationToken: cancellationToken);

        return result.ModifiedCount == 1;
    }

    public async Task<bool> TryBumpPaymentMethodSetupAttemptAsync(
        string tenantId,
        string subscriptionId,
        int expectedAttempt,
        CancellationToken cancellationToken)
    {
        var result = await Subscriptions(tenantId).UpdateOneAsync(
            Builders<SubscriptionDetail>.Filter.And(
                TenantFilter(tenantId),
                Builders<SubscriptionDetail>.Filter.Eq(
                    subscription => subscription.ItemId,
                    subscriptionId),
                // Every status the setup endpoint accepts: a replacement card on a running
                // subscription bumps too, not only the signup-time setup.
                Builders<SubscriptionDetail>.Filter.Nin(
                    subscription => subscription.Status,
                    [SubscriptionStatus.Canceled, SubscriptionStatus.IncompleteExpired]),
                Builders<SubscriptionDetail>.Filter.Eq(
                    subscription => subscription.PaymentMethodSetupAttempt,
                    expectedAttempt)),
            Builders<SubscriptionDetail>.Update
                .Set(subscription => subscription.PaymentMethodSetupAttempt, expectedAttempt + 1)
                .Set(subscription => subscription.LastUpdatedDateUtc, DateTime.UtcNow),
            cancellationToken: cancellationToken);

        return result.ModifiedCount == 1;
    }

    /// <summary>One subscription at one exact version — the compare half of a compare-and-set.</summary>
    private static FilterDefinition<SubscriptionDetail> VersionedFilter(
        string tenantId,
        string subscriptionId,
        int expectedVersion) =>
        Builders<SubscriptionDetail>.Filter.And(
            TenantFilter(tenantId),
            Builders<SubscriptionDetail>.Filter.Eq(
                subscription => subscription.ItemId,
                subscriptionId),
            Builders<SubscriptionDetail>.Filter.Eq(
                subscription => subscription.Version,
                expectedVersion));

    public async Task<bool> TryRemovePendingUsagePeriodAsync(
        string tenantId,
        string subscriptionId,
        string periodKey,
        CancellationToken cancellationToken)
    {
        var result = await Subscriptions(tenantId).UpdateOneAsync(
            Builders<SubscriptionDetail>.Filter.And(
                TenantFilter(tenantId),
                Builders<SubscriptionDetail>.Filter.Eq(subscription => subscription.ItemId, subscriptionId)),
            Builders<SubscriptionDetail>.Update.PullFilter(
                subscription => subscription.PendingUsagePeriods,
                pending => pending.PeriodKey == periodKey),
            cancellationToken: cancellationToken);

        return result.ModifiedCount == 1;
    }

    public async Task<IReadOnlyList<SubscriptionDetail>> ListLivePageAsync(
        string tenantId,
        string? afterId,
        int limit,
        CancellationToken cancellationToken)
    {
        var filter = Builders<SubscriptionDetail>.Filter.And(
            TenantFilter(tenantId),
            Builders<SubscriptionDetail>.Filter.In(
                subscription => subscription.Status,
                new[]
                {
                    SubscriptionStatus.Trialing,
                    SubscriptionStatus.Active,
                    SubscriptionStatus.PastDue
                }));

        if (!string.IsNullOrWhiteSpace(afterId))
        {
            // Keyset paging on the id: strictly after the last one seen, in id order. A skip would
            // re-read every document before the offset on every page, and would also miss or repeat
            // rows as subscriptions are created and ended underneath a multi-pass sweep.
            filter &= Builders<SubscriptionDetail>.Filter.Gt(
                subscription => subscription.ItemId,
                afterId);
        }

        return await Subscriptions(tenantId)
            .Find(filter)
            .SortBy(subscription => subscription.ItemId)
            .Limit(limit)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<SubscriptionDetail>> ListStaleAsync(
        string tenantId,
        SubscriptionStatus status,
        DateTime olderThanUtc,
        int limit,
        CancellationToken cancellationToken) =>
        await Subscriptions(tenantId)
            .Find(Builders<SubscriptionDetail>.Filter.And(
                TenantFilter(tenantId),
                Builders<SubscriptionDetail>.Filter.Eq(
                    subscription => subscription.Status,
                    status),
                Builders<SubscriptionDetail>.Filter.Lt(
                    subscription => subscription.CreatedAtUtc,
                    olderThanUtc)))
            .Limit(limit)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<SubscriptionDetail>> ListDueForRenewalAsync(
        string tenantId,
        DateTime asOfUtc,
        int limit,
        CancellationToken cancellationToken) =>
        await Subscriptions(tenantId)
            .Find(Builders<SubscriptionDetail>.Filter.And(
                TenantFilter(tenantId),
                Builders<SubscriptionDetail>.Filter.In(
                    subscription => subscription.Status,
                    LiveStatuses),
                // Explicitly excludes null rather than relying on how $lte treats it: a
                // cancel-at-period-end subscription clears this field on purpose, and a
                // cross-type comparison including null in the range would renew it anyway.
                Builders<SubscriptionDetail>.Filter.Ne(
                    subscription => subscription.NextFeeBillingAtUtc,
                    null),
                Builders<SubscriptionDetail>.Filter.Lte(
                    subscription => subscription.NextFeeBillingAtUtc,
                    asOfUtc)))
            .Limit(limit)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<SubscriptionDetail>> ListDueForCancellationAsync(
        string tenantId,
        DateTime asOfUtc,
        int limit,
        CancellationToken cancellationToken) =>
        await Subscriptions(tenantId)
            .Find(Builders<SubscriptionDetail>.Filter.And(
                TenantFilter(tenantId),
                Builders<SubscriptionDetail>.Filter.In(
                    subscription => subscription.Status,
                    LiveStatuses),
                Builders<SubscriptionDetail>.Filter.Eq(
                    subscription => subscription.CancelAtPeriodEnd,
                    true),
                Builders<SubscriptionDetail>.Filter.Lte(
                    subscription => subscription.CurrentPeriodEndUtc,
                    asOfUtc)))
            .Limit(limit)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<SubscriptionDetail>> ListDueForUsageRatingAsync(
        string tenantId,
        DateTime asOfUtc,
        int limit,
        CancellationToken cancellationToken) =>
        await Subscriptions(tenantId)
            .Find(Builders<SubscriptionDetail>.Filter.And(
                TenantFilter(tenantId),
                Builders<SubscriptionDetail>.Filter.Or(
                    Builders<SubscriptionDetail>.Filter.And(
                        Builders<SubscriptionDetail>.Filter.In(
                            subscription => subscription.Status,
                            LiveStatuses),
                        // Explicitly excludes null rather than relying on how $lte treats it —
                        // same reasoning as the renewal due-query: an immediately-canceled
                        // subscription clears this field on purpose.
                        Builders<SubscriptionDetail>.Filter.Or(
                            Builders<SubscriptionDetail>.Filter.SizeGt(
                                subscription => subscription.PendingUsagePeriods, 0),
                            Builders<SubscriptionDetail>.Filter.And(
                                Builders<SubscriptionDetail>.Filter.Ne(
                                    subscription => subscription.NextUsageBillingAtUtc, null),
                                Builders<SubscriptionDetail>.Filter.Lte(
                                    subscription => subscription.NextUsageBillingAtUtc, asOfUtc)))),
                    // A subscription that has already ended keeps showing up here for exactly as
                    // long as it still holds a final window nothing else will ever rate — the
                    // live branch above stops matching it the instant it leaves LiveStatuses, and
                    // there is no other sweep watching a Canceled subscription for unrated usage.
                    Builders<SubscriptionDetail>.Filter.And(
                        Builders<SubscriptionDetail>.Filter.Eq(
                            subscription => subscription.Status,
                            SubscriptionStatus.Canceled),
                        Builders<SubscriptionDetail>.Filter.SizeGt(
                            subscription => subscription.PendingUsagePeriods, 0)))))
            .Limit(limit)
            .ToListAsync(cancellationToken);

    public async Task<bool> TryAppendEventAsync(
        string tenantId,
        string subscriptionId,
        SubscriptionOutboxEvent outboxEvent,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outboxEvent);

        var filter = Builders<SubscriptionDetail>.Filter.And(
            TenantFilter(tenantId),
            Builders<SubscriptionDetail>.Filter.Eq(
                subscription => subscription.ItemId,
                subscriptionId),
            NotAlreadyEmitted(outboxEvent.DeduplicationKey));

        var result = await Subscriptions(tenantId).UpdateOneAsync(
            filter,
            Builders<SubscriptionDetail>.Update.Push(
                subscription => subscription.OutboxEvents,
                outboxEvent),
            cancellationToken: cancellationToken);

        return result.ModifiedCount == 1;
    }

    public async Task<SubscriptionOutboxEvent?> TryClaimEventAsync(
        string tenantId,
        string subscriptionId,
        string eventId,
        string leaseId,
        DateTime leaseExpiresAtUtc,
        CancellationToken cancellationToken)
    {
        var filter = Builders<SubscriptionDetail>.Filter.And(
            TenantFilter(tenantId),
            Builders<SubscriptionDetail>.Filter.Eq(
                subscription => subscription.ItemId,
                subscriptionId),
            Builders<SubscriptionDetail>.Filter.ElemMatch(
                subscription => subscription.OutboxEvents,
                outboxEvent =>
                    outboxEvent.EventId == eventId &&
                    outboxEvent.Status != SubscriptionOutboxStatus.Published &&
                    outboxEvent.Status != SubscriptionOutboxStatus.Abandoned &&
                    (outboxEvent.LeaseExpiresAtUtc == null ||
                     outboxEvent.LeaseExpiresAtUtc <= DateTime.UtcNow)));

        var update = Builders<SubscriptionDetail>.Update
            .Set("OutboxEvents.$[evt].Status", SubscriptionOutboxStatus.Processing)
            .Set("OutboxEvents.$[evt].LeaseId", leaseId)
            .Set("OutboxEvents.$[evt].LeaseExpiresAtUtc", leaseExpiresAtUtc);

        var updated = await Subscriptions(tenantId).FindOneAndUpdateAsync(
            filter,
            update,
            new FindOneAndUpdateOptions<SubscriptionDetail>
            {
                ArrayFilters = EventArrayFilter(eventId),
                ReturnDocument = ReturnDocument.After
            },
            cancellationToken);

        return updated?.OutboxEvents
            .FirstOrDefault(outboxEvent =>
                string.Equals(outboxEvent.EventId, eventId, StringComparison.Ordinal));
    }

    public async Task<IReadOnlyList<SubscriptionDetail>> ListWithDueEventsAsync(
        string tenantId,
        DateTime dueAtUtc,
        int limit,
        CancellationToken cancellationToken) =>
        await Subscriptions(tenantId)
            .Find(Builders<SubscriptionDetail>.Filter.And(
                TenantFilter(tenantId),
                Builders<SubscriptionDetail>.Filter.ElemMatch(
                    subscription => subscription.OutboxEvents,
                    outboxEvent =>
                        outboxEvent.Status != SubscriptionOutboxStatus.Published &&
                        outboxEvent.Status != SubscriptionOutboxStatus.Abandoned &&
                        (outboxEvent.NextAttemptAtUtc == null ||
                         outboxEvent.NextAttemptAtUtc <= dueAtUtc))))
            .Limit(limit)
            .ToListAsync(cancellationToken);

    public async Task MarkEventPublishedAsync(
        string tenantId,
        string subscriptionId,
        string eventId,
        string leaseId,
        DateTime publishedAtUtc,
        bool clearPayload,
        CancellationToken cancellationToken)
    {
        var update = Builders<SubscriptionDetail>.Update
            .Set("OutboxEvents.$[evt].Status", SubscriptionOutboxStatus.Published)
            .Set("OutboxEvents.$[evt].PublishedAtUtc", publishedAtUtc)
            .Set("OutboxEvents.$[evt].LeaseId", (string?)null)
            .Set("OutboxEvents.$[evt].LeaseExpiresAtUtc", (DateTime?)null);

        if (clearPayload)
        {
            // In the same write that marks it published: nothing reads a payload after that, and
            // a separate write could fail and leave it behind for good.
            update = update.Set("OutboxEvents.$[evt].Payload", string.Empty);
        }

        await Subscriptions(tenantId).UpdateOneAsync(
            LeasedEventFilter(tenantId, subscriptionId, eventId, leaseId),
            update,
            new UpdateOptions { ArrayFilters = EventArrayFilter(eventId) },
            cancellationToken);
    }

    public async Task MarkEventFailedAsync(
        string tenantId,
        string subscriptionId,
        string eventId,
        string leaseId,
        SubscriptionOutboxStatus status,
        int attemptCount,
        DateTime nextAttemptAtUtc,
        string failureReason,
        CancellationToken cancellationToken) =>
        await Subscriptions(tenantId).UpdateOneAsync(
            LeasedEventFilter(tenantId, subscriptionId, eventId, leaseId),
            Builders<SubscriptionDetail>.Update
                .Set("OutboxEvents.$[evt].Status", status)
                .Set("OutboxEvents.$[evt].AttemptCount", attemptCount)
                .Set("OutboxEvents.$[evt].NextAttemptAtUtc", nextAttemptAtUtc)
                .Set("OutboxEvents.$[evt].LastError", Shorten(failureReason))
                .Set("OutboxEvents.$[evt].LeaseId", (string?)null)
                .Set("OutboxEvents.$[evt].LeaseExpiresAtUtc", (DateTime?)null),
            new UpdateOptions { ArrayFilters = EventArrayFilter(eventId) },
            cancellationToken);

    /// <summary>
    /// The live-subscription filter, exposed so tenant and organization scoping can be tested
    /// without a database. A wrong scope still returns plausible rows, which is exactly the
    /// kind of mistake an integration test will not notice.
    /// </summary>
    /// <remarks>
    /// Mirrors <see cref="Utilities.SubscriptionLiveness.IsEffectivelyLive"/> — a scheduled
    /// cancellation stops matching the instant its promised <c>CurrentPeriodEndUtc</c> passes
    /// <paramref name="nowUtc"/>, independent of whether the finalizing worker has run yet.
    /// </remarks>
    /// <summary>
    /// Narrows a lookup to the subscription an organization holds for itself.
    /// </summary>
    /// <remarks>
    /// Expressed as "not user-wise" rather than "is organization-wise", and that is the whole
    /// point. A query's <c>$ne</c> matches a document where the field is absent, so every
    /// subscription written before the scope was snapshotted still answers here — which is every
    /// subscription a live customer holds. <c>$eq</c> would exclude them all and an organization
    /// would appear to have no subscription at all.
    /// <para>
    /// The partial filter on the reservation index cannot use this trick — a partial filter may not
    /// use <c>$ne</c> — which is exactly why narrowing that index has to wait for the backfill and
    /// this does not.
    /// </para>
    /// </remarks>
    private static FilterDefinition<SubscriptionDetail> OrganizationScopeFilter() =>
        Builders<SubscriptionDetail>.Filter.Ne(
            subscription => subscription.Plan.SubscriberScope,
            SubscriberScope.User);

    public static FilterDefinition<SubscriptionDetail> BuildLiveFilter(
        string tenantId,
        string organizationId,
        DateTime nowUtc) =>
        Builders<SubscriptionDetail>.Filter.And(
            TenantFilter(tenantId),
            Builders<SubscriptionDetail>.Filter.Eq(
                subscription => subscription.OrganizationId,
                organizationId),
            Builders<SubscriptionDetail>.Filter.In(
                subscription => subscription.Status,
                LiveStatuses),
            Builders<SubscriptionDetail>.Filter.Or(
                Builders<SubscriptionDetail>.Filter.Ne(
                    subscription => subscription.CancelAtPeriodEnd,
                    true),
                Builders<SubscriptionDetail>.Filter.Gt(
                    subscription => subscription.CurrentPeriodEndUtc,
                    nowUtc)));

    private static UpdateDefinition<SubscriptionDetail> BuildTransitionUpdate(
        SubscriptionTransition transition)
    {
        var update = Builders<SubscriptionDetail>.Update
            .Set(subscription => subscription.Status, transition.NewStatus)
            .Set(subscription => subscription.LastUpdatedDateUtc, DateTime.UtcNow)
            .Inc(subscription => subscription.Version, 1);

        if (transition.QuantityItems is { } quantityItems)
        {
            update = update.Set(
                subscription => subscription.QuantityItems,
                quantityItems);
        }

        if (transition.ClearPendingQuantityChange)
        {
            update = update.Set(subscription => subscription.PendingQuantityChange, null);
        }

        if (transition.Plan is { } plan)
        {
            update = update.Set(subscription => subscription.Plan, plan);
        }

        if (transition.Price is { } price)
        {
            update = update.Set(subscription => subscription.Price, price);
        }

        if (transition.FeeSchedule is { } feeSchedule)
        {
            update = update.Set(subscription => subscription.FeeSchedule, feeSchedule);
        }

        if (transition.UsageSchedule is { } usageSchedule)
        {
            update = update.Set(subscription => subscription.UsageSchedule, usageSchedule);
        }

        if (transition.ClearPendingPlanChange)
        {
            update = update.Set(subscription => subscription.PendingPlanChange, null);
        }

        if (transition.ClearPendingPriceTerms)
        {
            update = update.Set(subscription => subscription.PendingPriceTerms, null);
        }

        if (transition.ActivatedAtUtc is { } activatedAt)
        {
            update = update.Set(
                subscription => subscription.ActivatedAtUtc,
                activatedAt);
        }

        if (transition.CanceledAtUtc is { } canceledAt)
        {
            update = update.Set(
                subscription => subscription.CanceledAtUtc,
                canceledAt);
        }

        if (transition.EndedAtUtc is { } endedAt)
        {
            update = update.Set(subscription => subscription.EndedAtUtc, endedAt);
        }

        if (transition.CancelAtPeriodEnd is { } cancelAtPeriodEnd)
        {
            update = update.Set(
                subscription => subscription.CancelAtPeriodEnd,
                cancelAtPeriodEnd);
        }

        if (transition.CanCancelImmediately is { } canCancelImmediately)
        {
            update = update.Set(
                subscription => subscription.CanCancelImmediately,
                canCancelImmediately);
        }

        if (transition.OutgoingUsagePeriod is { } outgoingUsagePeriod)
        {
            update = update.Push(
                subscription => subscription.PendingUsagePeriods,
                outgoingUsagePeriod);
        }

        if (transition.CancellationReason is { } reason)
        {
            update = update.Set(
                subscription => subscription.CancellationReason,
                Shorten(reason));
        }

        if (transition.CancellationRequestedByName is { } requestedByName)
        {
            update = update.Set(
                subscription => subscription.CancellationRequestedByName,
                Shorten(requestedByName));
        }

        if (transition.InitialPaymentDetailId is { } paymentDetailId)
        {
            update = update.Set(
                subscription => subscription.InitialPaymentDetailId,
                paymentDetailId);
        }

        if (transition.LastRenewalPaymentDetailId is { } renewalPaymentDetailId)
        {
            update = update.Set(
                subscription => subscription.LastRenewalPaymentDetailId,
                renewalPaymentDetailId);
        }

        if (transition.DunningAttemptCount is { } dunningAttemptCount)
        {
            update = update.Set(
                subscription => subscription.DunningAttemptCount,
                dunningAttemptCount);
        }

        if (transition.DiscountPeriodsApplied is { } discountPeriodsApplied)
        {
            update = update.Set(
                subscription => subscription.DiscountPeriodsApplied,
                discountPeriodsApplied);
        }

        if (transition.InitialChargeAmountMinor is { } initialChargeAmountMinor)
        {
            update = update.Set(
                subscription => subscription.InitialChargeAmountMinor,
                initialChargeAmountMinor);
        }

        if (transition.InitialChargeProrated is { } initialChargeProrated)
        {
            update = update.Set(
                subscription => subscription.InitialChargeProrated,
                initialChargeProrated);
        }

        if (transition.InitialChargeDiscountApplied is { } initialChargeDiscountApplied)
        {
            update = update.Set(
                subscription => subscription.InitialChargeDiscountApplied,
                initialChargeDiscountApplied);
        }

        // Written as a pair, and only alongside a prorated first charge — the fraction is
        // meaningless without both halves of it.
        if (transition.ProrationDays is { } prorationDays &&
            transition.ProrationTotalDays is { } prorationTotalDays)
        {
            update = update
                .Set(subscription => subscription.ProrationDays, prorationDays)
                .Set(subscription => subscription.ProrationTotalDays, prorationTotalDays);
        }

        if (transition.OutstandingSettlement is { } outstandingSettlement)
        {
            update = update.Set(
                subscription => subscription.OutstandingSettlement,
                outstandingSettlement);
        }
        else if (transition.ClearOutstandingSettlement)
        {
            update = update.Set(
                subscription => subscription.OutstandingSettlement,
                null);
        }

        if (transition.ClearPendingAnnualPeriod)
        {
            update = update.Set(subscription => subscription.PendingAnnualPeriod, null);
        }
        else if (transition.PendingAnnualPeriod is { } pendingAnnualPeriod)
        {
            update = update.Set(
                subscription => subscription.PendingAnnualPeriod,
                pendingAnnualPeriod);
        }
        else if (transition.MarkPendingAnnualPeriodPrepaid)
        {
            // Only the flag, so a concurrent writer that changed something else about the year
            // does not have its work replaced by a stale copy of the whole document.
            update = update.Set(
                subscription => subscription.PendingAnnualPeriod!.IsPrepaid,
                true);
        }

        if (transition.CreditBalanceMinor is { } creditBalanceMinor)
        {
            update = update.Set(
                subscription => subscription.CreditBalanceMinor,
                creditBalanceMinor);
        }

        if (transition.ClearPastDueSinceAt)
        {
            update = update.Set(subscription => subscription.PastDueSinceUtc, null);
        }
        else if (transition.PastDueSinceUtc is { } pastDueSince)
        {
            update = update.Set(subscription => subscription.PastDueSinceUtc, pastDueSince);
        }

        if (transition.CurrentPeriodStartUtc is { } periodStart)
        {
            update = update.Set(
                subscription => subscription.CurrentPeriodStartUtc,
                periodStart);
        }

        if (transition.CurrentPeriodEndUtc is { } periodEnd)
        {
            update = update.Set(
                subscription => subscription.CurrentPeriodEndUtc,
                periodEnd);
        }

        if (transition.ClearNextFeeBillingAt)
        {
            update = update.Set(
                subscription => subscription.NextFeeBillingAtUtc,
                null);
        }
        else if (transition.NextFeeBillingAtUtc is { } nextBilling)
        {
            update = update.Set(
                subscription => subscription.NextFeeBillingAtUtc,
                nextBilling);
        }

        if (transition.CurrentUsagePeriodStartUtc is { } usagePeriodStart)
        {
            update = update.Set(
                subscription => subscription.CurrentUsagePeriodStartUtc,
                usagePeriodStart);
        }

        if (transition.CurrentUsagePeriodEndUtc is { } usagePeriodEnd)
        {
            update = update.Set(
                subscription => subscription.CurrentUsagePeriodEndUtc,
                usagePeriodEnd);
        }

        if (transition.ClearNextUsageBillingAt)
        {
            update = update.Set(
                subscription => subscription.NextUsageBillingAtUtc,
                null);
        }
        else if (transition.NextUsageBillingAtUtc is { } nextUsageBilling)
        {
            update = update.Set(
                subscription => subscription.NextUsageBillingAtUtc,
                nextUsageBilling);
        }

        if (transition.DocumentSource is { } documentSource)
        {
            update = update.Push(
                subscription => subscription.PendingDocumentSources,
                documentSource);
        }

        List<SubscriptionOutboxEvent> events = transition.Event is null
            ? [.. transition.AdditionalEvents]
            : [transition.Event, .. transition.AdditionalEvents];

        return events.Count == 0
            ? update
            : update.PushEach(subscription => subscription.OutboxEvents, events);
    }

    public async Task<bool> TryAppendDocumentSourceAsync(
        string tenantId,
        string subscriptionId,
        SubscriptionDocumentSource documentSource,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(documentSource);

        var result = await Subscriptions(tenantId).UpdateOneAsync(
            Builders<SubscriptionDetail>.Filter.And(
                TenantFilter(tenantId),
                Builders<SubscriptionDetail>.Filter.Eq(
                    subscription => subscription.ItemId,
                    subscriptionId),
                NoSourceFor(documentSource.SourceKey)),
            Builders<SubscriptionDetail>.Update.Push(
                subscription => subscription.PendingDocumentSources,
                documentSource),
            cancellationToken: cancellationToken);

        return result.ModifiedCount == 1;
    }

    public async Task<bool> TryConsumeDocumentSourceAsync(
        string tenantId,
        string subscriptionId,
        string sourceKey,
        CancellationToken cancellationToken)
    {
        var result = await Subscriptions(tenantId).UpdateOneAsync(
            Builders<SubscriptionDetail>.Filter.And(
                TenantFilter(tenantId),
                Builders<SubscriptionDetail>.Filter.Eq(
                    subscription => subscription.ItemId,
                    subscriptionId)),
            Builders<SubscriptionDetail>.Update.PullFilter(
                subscription => subscription.PendingDocumentSources,
                source => source.SourceKey == sourceKey),
            cancellationToken: cancellationToken);

        return result.ModifiedCount == 1;
    }

    public async Task<bool> RecordDocumentSourceFailureAsync(
        string tenantId,
        string subscriptionId,
        string sourceKey,
        string errorCode,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(errorCode);

        var result = await Subscriptions(tenantId).UpdateOneAsync(
            Builders<SubscriptionDetail>.Filter.And(
                TenantFilter(tenantId),
                Builders<SubscriptionDetail>.Filter.Eq(
                    subscription => subscription.ItemId,
                    subscriptionId),
                Builders<SubscriptionDetail>.Filter.ElemMatch(
                    subscription => subscription.PendingDocumentSources,
                    source => source.SourceKey == sourceKey)),
            Builders<SubscriptionDetail>.Update
                .Inc("PendingDocumentSources.$[src].AttemptCount", 1)
                .Set("PendingDocumentSources.$[src].LastError", Shorten(errorCode)),
            new UpdateOptions
            {
                ArrayFilters =
                [
                    new BsonDocumentArrayFilterDefinition<SubscriptionDocumentSource>(
                        new BsonDocument("src.SourceKey", sourceKey))
                ]
            },
            cancellationToken);

        return result.ModifiedCount == 1;
    }

    public async Task<IReadOnlyList<SubscriptionDetail>> ListTrialsStartedSinceAsync(
        string tenantId,
        DateTime sinceUtc,
        string? afterId,
        int limit,
        CancellationToken cancellationToken)
    {
        // A keyset page over (trial start, id). An instant alone cannot name a position: trials begin
        // in batches, and a page that filled up would be re-read forever or stepped over.
        var position = afterId is { Length: > 0 }
            ? Builders<SubscriptionDetail>.Filter.Or(
                Builders<SubscriptionDetail>.Filter.Gt("Trial.StartsAtUtc", sinceUtc),
                Builders<SubscriptionDetail>.Filter.And(
                    Builders<SubscriptionDetail>.Filter.Eq("Trial.StartsAtUtc", sinceUtc),
                    Builders<SubscriptionDetail>.Filter.Gt(
                        subscription => subscription.ItemId,
                        afterId)))
            : Builders<SubscriptionDetail>.Filter.Gte("Trial.StartsAtUtc", sinceUtc);

        var filter = Builders<SubscriptionDetail>.Filter.And(
            TenantFilter(tenantId),
            Builders<SubscriptionDetail>.Filter.Ne(subscription => subscription.Trial, null),
            position);

        return await Subscriptions(tenantId)
            .Find(filter)
            .Sort(Builders<SubscriptionDetail>.Sort
                .Ascending("Trial.StartsAtUtc")
                .Ascending(subscription => subscription.ItemId))
            .Limit(Math.Max(1, limit))
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<SubscriptionDetail>> ListWithPendingDocumentSourcesAsync(
        string tenantId,
        int maximumAttempts,
        int limit,
        CancellationToken cancellationToken)
    {
        var attempts = Math.Max(1, maximumAttempts);

        var filter = Builders<SubscriptionDetail>.Filter.And(
            TenantFilter(tenantId),
            Builders<SubscriptionDetail>.Filter.ElemMatch(
                subscription => subscription.PendingDocumentSources,
                source => source.AttemptCount < attempts));

        // Oldest first, so a backlog drains in the order the events happened rather than letting a
        // busy subscription's newest obligation jump one that has been waiting since the outage.
        return await Subscriptions(tenantId)
            .Find(filter)
            .SortBy(subscription => subscription.LastUpdatedDateUtc)
            .Limit(Math.Max(1, limit))
            .ToListAsync(cancellationToken);
    }

    private static FilterDefinition<SubscriptionDetail> NoSourceFor(string sourceKey) =>
        Builders<SubscriptionDetail>.Filter.Not(
            Builders<SubscriptionDetail>.Filter.ElemMatch(
                subscription => subscription.PendingDocumentSources,
                source => source.SourceKey == sourceKey));

    private static FilterDefinition<SubscriptionDetail> LeasedEventFilter(
        string tenantId,
        string subscriptionId,
        string eventId,
        string leaseId) =>
        Builders<SubscriptionDetail>.Filter.And(
            TenantFilter(tenantId),
            Builders<SubscriptionDetail>.Filter.Eq(
                subscription => subscription.ItemId,
                subscriptionId),
            Builders<SubscriptionDetail>.Filter.ElemMatch(
                subscription => subscription.OutboxEvents,
                outboxEvent =>
                    outboxEvent.EventId == eventId &&
                    outboxEvent.LeaseId == leaseId));

    private static FilterDefinition<SubscriptionDetail> NotAlreadyEmitted(
        string deduplicationKey) =>
        Builders<SubscriptionDetail>.Filter.Not(
            Builders<SubscriptionDetail>.Filter.ElemMatch(
                subscription => subscription.OutboxEvents,
                outboxEvent => outboxEvent.DeduplicationKey == deduplicationKey));

    private static FilterDefinition<SubscriptionDetail> TenantFilter(string tenantId) =>
        Builders<SubscriptionDetail>.Filter.Eq(
            subscription => subscription.TenantId,
            tenantId);

    private static List<ArrayFilterDefinition> EventArrayFilter(string eventId) =>
    [
        new BsonDocumentArrayFilterDefinition<SubscriptionOutboxEvent>(
            new BsonDocument("evt.EventId", eventId))
    ];

    private static string Shorten(string value) =>
        value.Length <= 500 ? value : value[..500];

    private IMongoCollection<SubscriptionDetail> Subscriptions(string tenantId) =>
        SubscriptionCollections.Of<SubscriptionDetail>(
            _dbContextProvider,
            tenantId,
            SubscriptionCollections.Subscriptions);
}
