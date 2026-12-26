using MongoDB.Bson.Serialization.Attributes;

namespace Subscription.DomainService.Entities;

/// <summary>
/// The running total for one subscription, meter and usage period.
/// </summary>
/// <remarks>
/// A derived read model, kept so entitlement is a point read rather than an aggregation over
/// the ledger. The ledger stays authoritative: if the two ever disagree the counter is rebuilt,
/// never the other way round.
/// <para>
/// The identifier is composed rather than random, so the counter for a given period can be
/// found — and created — by a single upsert with no prior read, and so crossing a period
/// boundary simply addresses a different document instead of needing a rollover job.
/// </para>
/// </remarks>
[BsonIgnoreExtraElements]
public sealed class SubscriptionUsageCounter
{
    /// <summary><c>{subscriptionId}:{meterKey}:{periodKey}</c>.</summary>
    [BsonId]
    public string ItemId { get; set; } = string.Empty;

    public string TenantId { get; set; } = string.Empty;

    public string OrganizationId { get; set; } = string.Empty;

    public string SubscriptionId { get; set; } = string.Empty;

    public string MeterKey { get; set; } = string.Empty;

    public string PeriodKey { get; set; } = string.Empty;

    /// <summary>
    /// Which seat this counts for, or null when it counts the subscription's own usage.
    /// </summary>
    /// <remarks>
    /// Null on every counter written before seats existed, and on every organization-wise
    /// subscription for as long as they exist — neither has seats, and neither changes.
    /// </remarks>
    public int? SeatNumber { get; set; }

    public decimal Balance { get; set; }

    /// <summary>
    /// What a rolling sub-limit has spent, split into the minutes it was spent in.
    /// </summary>
    /// <remarks>
    /// Only ever populated on a rolling pace counter. A rolling window ends now and begins a span
    /// before now, so a single balance cannot express it — what falls out of the span has to stop
    /// counting, and only a per-minute split knows when that is.
    /// <para>
    /// Incremented one field at a time, so a recording is still the single atomic write the
    /// period's own balance is, and the document that comes back already includes the caller's own
    /// use. That is what keeps a rolling limit an enforcement point rather than a check two callers
    /// can both pass.
    /// </para>
    /// </remarks>
    public Dictionary<string, decimal>? Buckets { get; set; }

    /// <summary>
    /// How many ledger entries are reflected in the balance. Disagreement with the ledger's own
    /// count is what tells the repair sweep this counter needs recomputing.
    /// </summary>
    public long AppliedRecordCount { get; set; }

    /// <summary>
    /// The allowance as it stood when this period opened. Copied so that editing a plan
    /// mid-period cannot re-fire thresholds that have already been reported.
    /// </summary>
    public decimal? LimitSnapshot { get; set; }

    /// <summary>
    /// The seats <see cref="LimitSnapshot"/> was frozen with, on a per-seat meter's window; null on
    /// every other counter and on every counter written before spec 013.
    /// </summary>
    /// <remarks>
    /// A seat increase raises the window only from this value, and only where it is set, so a
    /// retried raise changes nothing and a window that opened before the meter became per seat is
    /// never raised (spec 013, Amendment 1).
    /// </remarks>
    public long? SeatsSnapshot { get; set; }

    /// <summary>
    /// How much of this window's balance was paid for with bought or granted credits rather than
    /// the plan's allowance. Zero on every counter written before credits existed.
    /// </summary>
    /// <remarks>
    /// Raised by the recording that drew on a credit grant, in a write of its own after the balance
    /// moved, and lowered again if that recording is refused. It is what keeps the bought share of
    /// the balance from being billed a second time as overage: see
    /// <see cref="Utilities.MeterAllowance.Effective"/>, which adds it to the frozen allowance for
    /// every caller that measures overage.
    /// <para>
    /// Kept apart from <see cref="LimitSnapshot"/> because the two mean different things to a carry-
    /// forward meter. Only the plan's own unused allowance rolls into the next window; credits are
    /// carried by their grants, never by the counter.
    /// </para>
    /// </remarks>
    public decimal PurchasedConsumed { get; set; }

    /// <summary>
    /// The part of <see cref="PurchasedConsumed"/> that the organization's own standalone credits
    /// paid for (spec 005). Reporting only: the allowance arithmetic reads the total.
    /// </summary>
    public decimal OrganizationCreditsConsumed { get; set; }

    /// <summary>Threshold percentages already reported. The deduplication authority for alerts.</summary>
    public List<int> NotifiedThresholds { get; set; } = [];

    public DateTime PeriodStartUtc { get; set; }

    public DateTime PeriodEndUtc { get; set; }

    /// <summary>When this derived document may be discarded. The ledger behind it is kept.</summary>
    public DateTime ExpiresAtUtc { get; set; }

    public DateTime LastUpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public static string CreateId(
        string subscriptionId,
        string meterKey,
        string periodKey) =>
        $"{subscriptionId}:{meterKey}:{periodKey}";

    /// <summary>
    /// The counter for one seat's own window, or the subscription's own when there is no seat.
    /// </summary>
    /// <remarks>
    /// A seat carries its own allowance, so it has to count separately: five seats on a plan
    /// including ten million tokens is ten million each, and one person cannot spend what the other
    /// four were bought.
    /// <para>
    /// A null seat composes exactly the three-part id above, which is what an organization's own
    /// subscription has always used. Every counter already stored keeps its identity, so nothing
    /// needs migrating and no balance moves.
    /// </para>
    /// </remarks>
    public static string CreateId(
        string subscriptionId,
        string meterKey,
        string periodKey,
        int? seatNumber) =>
        seatNumber is { } seat
            ? $"{CreateId(subscriptionId, meterKey, periodKey)}:s{seat}"
            : CreateId(subscriptionId, meterKey, periodKey);
}
