using MongoDB.Bson.Serialization.Attributes;

namespace Subscription.DomainService.Entities;

/// <summary>
/// One meter's contribution to a usage invoice's total.
/// </summary>
/// <remarks>
/// Support traceability only — the charge itself is always the invoice's single aggregated
/// total, never one charge per line, so a decline or a dashboard entry doesn't fragment across
/// meters that happened to overage in the same period.
/// </remarks>
[BsonIgnoreExtraElements]
public sealed class UsageInvoiceLine
{
    public string MeterKey { get; set; } = string.Empty;

    public decimal OverageQuantity { get; set; }

    /// <summary>
    /// The window's allowance the overage was measured against -- a trial grant or carried-forward
    /// allowance included -- as rating saw it. Null on lines rated before it was recorded.
    /// </summary>
    /// <remarks>
    /// Kept so the invoice can say what the charge is: usage past what the plan included. Only
    /// rating knows the allowance a window actually had; recomputing it at issue time would read
    /// today's plan and trial, not the terms the overage was priced under.
    /// </remarks>
    public decimal? IncludedQuantity { get; set; }

    /// <summary>Everything used in the window, as rated. Null on lines rated before it was recorded.</summary>
    public decimal? UsedQuantity { get; set; }

    /// <summary>
    /// How many places a user-wise meter was measured across; null for the organization's own.
    /// </summary>
    /// <remarks>
    /// Each place is measured against its own allowance, so the included and used figures above
    /// are sums and the overage is not their difference. Without saying so, "beyond the 200
    /// included (190 used)" read as a charge for usage under the allowance.
    /// </remarks>
    public int? PlaceCount { get; set; }

    /// <summary>
    /// The per-seat amount behind <see cref="IncludedQuantity"/>, when it is exactly that amount
    /// times <see cref="Seats"/> (spec 013); null otherwise and on lines rated before.
    /// </summary>
    public decimal? IncludedPerSeat { get; set; }

    /// <summary>The seats behind <see cref="IncludedQuantity"/>; see <see cref="IncludedPerSeat"/>.</summary>
    public long? Seats { get; set; }

    public long AmountMinor { get; set; }
}
