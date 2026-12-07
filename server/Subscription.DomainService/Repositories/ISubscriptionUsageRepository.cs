using Subscription.DomainService.Entities;

namespace Subscription.DomainService.Repositories;

public interface ISubscriptionUsageRepository
{
    Task EnsureIndexesAsync(string tenantId, CancellationToken cancellationToken);

    /// <summary>
    /// Appends a ledger entry, returning false when this idempotency key has already been used.
    /// </summary>
    /// <remarks>
    /// Written before the counter moves, deliberately. A crash between the two leaves the
    /// counter under-counting, which the repair sweep can correct from the ledger; the other
    /// order would over-count, and there would be nothing left to prove it.
    /// </remarks>
    Task<bool> TryAppendRecordAsync(
        SubscriptionUsageRecord record,
        CancellationToken cancellationToken);

    /// <summary>
    /// Applies a delta to the period's counter and returns the counter as it now stands.
    /// </summary>
    /// <remarks>
    /// One upsert with an atomic increment: no read, no rollover job, and no window in which
    /// two callers can both act on the same figure. Crossing a period boundary simply addresses
    /// a different document.
    /// </remarks>
    /// <summary>
    /// Adds to one minute's bucket on a rolling pace counter and returns the counter as it now
    /// stands, every bucket included.
    /// </summary>
    /// <remarks>
    /// The same single atomic write <see cref="ApplyDeltaAsync"/> is, and returns the document
    /// after the increment for the same reason: the sum the caller goes on to compute already
    /// includes their own use, so two callers at the boundary get different answers and only one
    /// of them is over.
    /// </remarks>
    /// <param name="expiredBuckets">
    /// Bucket names that can no longer affect any answer, dropped in the same write. Passing them
    /// here rather than in a sweep of their own is what stops the map growing without bound, and
    /// costs nothing: the write was happening anyway.
    /// </param>
    Task<SubscriptionUsageCounter> ApplyBucketDeltaAsync(
        SubscriptionUsageCounter seed,
        string bucketName,
        decimal delta,
        IReadOnlyCollection<string> expiredBuckets,
        CancellationToken cancellationToken);

    Task<SubscriptionUsageCounter> ApplyDeltaAsync(
        SubscriptionUsageCounter seed,
        decimal delta,
        CancellationToken cancellationToken);

    /// <summary>
    /// Moves how much of a window's balance credits paid for, and returns the counter after the
    /// move. Null when the counter does not exist.
    /// </summary>
    /// <summary>
    /// Moves how much of a window's balance the organization's standalone credits paid for
    /// (spec 005). Beside, not instead of, <see cref="AddPurchasedConsumedAsync"/>, which carries
    /// the total the allowance arithmetic reads.
    /// </summary>
    Task<SubscriptionUsageCounter?> AddOrganizationCreditsConsumedAsync(
        string tenantId,
        string counterId,
        decimal delta,
        CancellationToken cancellationToken);

    Task<SubscriptionUsageCounter?> AddPurchasedConsumedAsync(
        string tenantId,
        string counterId,
        decimal delta,
        CancellationToken cancellationToken);

    /// <summary>
    /// Forgets that these thresholds were reported, so ones a credit purchase has put back out of
    /// reach can be reported again when crossed.
    /// </summary>
    /// <remarks>
    /// Removes only the named thresholds rather than writing the list back, so a threshold a
    /// concurrent recording marks in between is kept and is not reported a second time.
    /// </remarks>
    Task<bool> TryClearThresholdsAsync(
        string tenantId,
        string counterId,
        IReadOnlyList<int> clearedThresholds,
        CancellationToken cancellationToken);

    Task<SubscriptionUsageCounter?> GetCounterAsync(
        string tenantId,
        string counterId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Reads several counters by their composed ids in one round trip.
    /// </summary>
    /// <remarks>
    /// For the current-usage read, which needs one counter per meter. Not expressible through
    /// <see cref="ListCountersAsync"/>: that takes a single period key, and the meters of one
    /// subscription do not share one. A never-reset capacity meter is addressed under
    /// <c>MeterPeriodResolver.LifetimePeriodKey</c> while its periodic neighbours use the billing
    /// schedule's key, so filtering by any single period would silently omit whichever meters do not
    /// use it and report them as unused.
    /// <para>
    /// Missing ids are simply absent from the result. A counter that does not exist yet means no usage
    /// has been recorded in that window, which is a balance of zero rather than an error.
    /// </para>
    /// </remarks>
    Task<IReadOnlyDictionary<string, SubscriptionUsageCounter>> GetCountersAsync(
        string tenantId,
        IReadOnlyCollection<string> counterIds,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<SubscriptionUsageCounter>> ListCountersAsync(
        string tenantId,
        string subscriptionId,
        string periodKey,
        CancellationToken cancellationToken);

    /// <summary>
    /// Records that a threshold has been reported, returning true only for the caller that got
    /// there first — which is the one that should raise the event.
    /// </summary>
    Task<bool> TryMarkThresholdNotifiedAsync(
        string tenantId,
        string counterId,
        int thresholdPercent,
        CancellationToken cancellationToken);

    /// <summary>Stores which credit grants a ledger entry drew from. See <see cref="SubscriptionUsageRecord.CreditTakes"/>.</summary>
    Task SetCreditTakesAsync(
        string tenantId,
        string recordId,
        IReadOnlyList<UsageCreditTake> takes,
        CancellationToken cancellationToken);

    Task<SubscriptionUsageRecord?> FindRecordByKeyAsync(
        string tenantId,
        string subscriptionId,
        string idempotencyKey,
        CancellationToken cancellationToken);

    /// <summary>
    /// The ledger's view of a period split by the place each entry counted against — null for
    /// the organization's own allowance, and for entries written before places were recorded.
    /// </summary>
    Task<IReadOnlyList<(int? Seat, decimal Balance, long RecordCount)>> SummariseLedgerBySeatAsync(
        string tenantId,
        string subscriptionId,
        string meterKey,
        string periodKey,
        CancellationToken cancellationToken);

    /// <summary>The ledger's own view of a period, used to rebuild a counter that has drifted.</summary>
    Task<(decimal Balance, long RecordCount)> SummariseLedgerAsync(
        string tenantId,
        string subscriptionId,
        string meterKey,
        string periodKey,
        CancellationToken cancellationToken);

    /// <summary>
    /// The ledger's own view of one user's entries in a period, used to rebuild that user's row when
    /// it has drifted or was never written.
    /// </summary>
    Task<(decimal Balance, long RecordCount)> SummariseLedgerByUserAsync(
        string tenantId,
        string subscriptionId,
        string meterKey,
        string periodKey,
        string userId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Every user who has recorded usage against a meter and period, from the ledger rather than from
    /// the per-user projection rows.
    /// </summary>
    /// <remarks>
    /// What lets the per-user projection be completed rather than merely kept level: a row that was
    /// never written at all has nothing in <c>SubscriptionUsageCurrent</c> to compare a version
    /// against, the same reason <c>UsageProjectionReconciler</c>'s backfill walks live subscriptions
    /// instead of the projection collection for the aggregate row's own missing-document case.
    /// </remarks>
    Task<IReadOnlyList<string>> ListDistinctUsersAsync(
        string tenantId,
        string subscriptionId,
        string meterKey,
        string periodKey,
        CancellationToken cancellationToken);

    Task<bool> TryRepairCounterAsync(
        string tenantId,
        string counterId,
        decimal balance,
        long appliedRecordCount,
        CancellationToken cancellationToken);

    /// <summary>
    /// Re-freezes an open window's allowance, for the one event that must move it after the window
    /// opened: a trial converting to paid, where the opening allowance now resolves to the plan's
    /// quantity instead of the trial's grant.
    /// </summary>
    /// <remarks>
    /// Guarded so it is idempotent and cannot touch a window that has already closed: filtered on
    /// <c>LimitSnapshot != allowance</c> and <c>PeriodEndUtc &gt; now</c>. <paramref name="retainedThresholds"/>
    /// replaces <c>NotifiedThresholds</c> outright — the caller has already recomputed which of the
    /// previously-notified thresholds are still crossed at the new allowance, so a customer who was
    /// notified at every threshold of a small trial grant is not left permanently unnotified once the
    /// grant is replaced by a much larger plan quantity.
    /// </remarks>
    Task<bool> TryResnapshotAllowanceAsync(
        string tenantId,
        string counterId,
        decimal allowance,
        IReadOnlyList<int> retainedThresholds,
        long? seatsSnapshot,
        CancellationToken cancellationToken);

    /// <summary>
    /// Raises an open per-seat window for a seat increase (spec 013, Amendment 1), returning the
    /// counter after the raise, or null when nothing matched.
    /// </summary>
    /// <remarks>
    /// Filtered on <c>SeatsSnapshot == expectedSeats</c> and an open window, so a retry, the
    /// recovery sweep or a concurrent raise that already moved the seats matches nothing. Adds
    /// <paramref name="addedAllowance"/> rather than writing a total, so nothing else written to the
    /// snapshot in between is lost; removes only the named thresholds, like
    /// <see cref="TryClearThresholdsAsync"/>.
    /// </remarks>
    Task<SubscriptionUsageCounter?> TryRaiseSeatsAsync(
        string tenantId,
        string counterId,
        long expectedSeats,
        long newSeats,
        decimal addedAllowance,
        IReadOnlyList<int> clearedThresholds,
        CancellationToken cancellationToken);

    /// <summary>
    /// Opens a window with nothing recorded in it, freezing <c>seed.LimitSnapshot</c>; does nothing
    /// when the window is already open. Unlike <see cref="ApplyDeltaAsync"/> it counts no record, so
    /// the ledger repair sweep still agrees with it.
    /// </summary>
    Task OpenWindowAsync(SubscriptionUsageCounter seed, CancellationToken cancellationToken);

    Task<IReadOnlyList<SubscriptionUsageRecord>> ListRecordsAsync(
        string tenantId,
        string subscriptionId,
        string? meterKey,
        string? periodKey,
        int limit,
        CancellationToken cancellationToken);
}
