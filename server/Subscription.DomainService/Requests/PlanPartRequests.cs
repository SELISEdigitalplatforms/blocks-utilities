using Subscription.DomainService.Enums;

namespace Subscription.DomainService.Requests;

public sealed class PlanQuantityItemRequest
{
    public string ItemKey { get; set; } = string.Empty;

    /// <summary>The product's own word for the unit: "seat", "user", "workspace".</summary>
    public string UnitLabel { get; set; } = string.Empty;

    public long MinQuantity { get; set; } = 1;

    public long? MaxQuantity { get; set; }

    public long DefaultQuantity { get; set; } = 1;

    /// <summary>
    /// The most units a trialing subscription may hold; units added during the trial up to it are
    /// free. Null: the trial covers the signup quantity and units cannot be added until it ends.
    /// </summary>
    public long? TrialMaxQuantity { get; set; }

    /// <summary>
    /// Whether this quantity is how many people may hold a seat. Required on a user-wise plan
    /// selling more than one quantity, and exactly one item may carry it.
    /// </summary>
    public bool CountsMembers { get; set; }

    /// <summary>Volume bands, ascending, gap-free from <see cref="MinQuantity"/>. Empty for one flat price.</summary>
    public List<QuantityDiscountTierRequest> QuantityDiscountTiers { get; set; } = [];
}

public sealed class QuantityDiscountTierRequest
{
    public long MinimumQuantity { get; set; }

    /// <summary>Null only on the final band.</summary>
    public long? MaximumQuantity { get; set; }

    /// <summary>Out of 10,000. 500 is 5%.</summary>
    public int DiscountBasisPoints { get; set; }
}

public sealed class PlanMeterRequest
{
    public string MeterKey { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    public string UnitLabel { get; set; } = string.Empty;

    public MeterAggregation Aggregation { get; set; } = MeterAggregation.Sum;

    public MeterResetPolicy ResetPolicy { get; set; } = MeterResetPolicy.Periodic;

    /// <summary>
    /// Every cap on how fast this meter may be spent — the pace the plan is sold at, as distinct
    /// from the amount. Empty for the period's allowance alone; at most three.
    /// </summary>
    public List<PlanMeterSubLimitRequest> SubLimits { get; set; } = [];

    /// <summary>
    /// How many decimal places this meter's quantities may carry. Zero — whole units only — unless
    /// the author raises it, which is what keeps a meter counting screenings refusing half of one.
    /// </summary>
    public int QuantityScale { get; set; }

    public decimal IncludedQuantity { get; set; }

    /// <summary>Required when the reset policy carries forward; rejected otherwise.</summary>
    public decimal? CarryForwardCap { get; set; }

    public bool OverageAllowed { get; set; } = true;

    /// <summary>
    /// No allowance: unlimited use, never billed. Requires included quantity zero, no overage, no
    /// rate tables, no thresholds, no carry cap, no top-up, and a resetting policy.
    /// </summary>
    public bool Unlimited { get; set; }

    /// <summary>
    /// The included quantity is per seat (spec 013). Needs an organization plan with exactly one
    /// quantity item marked as counting members, a resetting policy, and not unlimited.
    /// </summary>
    public bool IncludedPerSeat { get; set; }

    /// <summary>Percentages of the allowance that raise an event the first time they are crossed.</summary>
    public List<int> ThresholdPercents { get; set; } = [];

    public List<MeterRateTableRequest> RateTables { get; set; } = [];

    /// <summary>
    /// The terms on which extra credits for this meter may be bought. Null, or not enabled, when
    /// they cannot be.
    /// </summary>
    public MeterTopUpRequest? TopUp { get; set; }
}

/// <summary>Purchasable credits for one meter. See <c>MeterTopUpTerms</c>.</summary>
public sealed class MeterTopUpRequest
{
    public bool Enabled { get; set; }

    /// <summary>One price per currency, required when enabled.</summary>
    public List<MeterTopUpPriceRequest> UnitPrices { get; set; } = [];

    /// <summary>Whole credits. At least one.</summary>
    public decimal MinQuantity { get; set; } = 1;

    /// <summary>Whole credits. Required when enabled, and not below the minimum.</summary>
    public decimal MaxQuantity { get; set; }

    /// <summary>Periodic expires with the usage window, CarryForward rolls until a plan change, Never does not expire.</summary>
    public MeterResetPolicy ExpiryPolicy { get; set; } = MeterResetPolicy.Periodic;

    /// <summary>
    /// A fixed lifetime from issue — "30 days", "1 year" — or null for none. Combined with the
    /// policy, the earlier end wins.
    /// </summary>
    public CreditExpiryDurationRequest? ExpiresAfter { get; set; }

    /// <summary>Basis points out of 10,000. Null or zero is untaxed.</summary>
    public int? TaxRateBasisPoints { get; set; }

    /// <summary>Required with a positive rate.</summary>
    public TaxMode? TaxMode { get; set; }
}

public sealed class CreditExpiryDurationRequest
{
    /// <summary>At least one.</summary>
    public int Count { get; set; }

    public CreditExpiryUnit Unit { get; set; }
}

public sealed class MeterTopUpPriceRequest
{
    public string CurrencyCode { get; set; } = string.Empty;

    /// <summary>What one credit costs, in minor units. Positive.</summary>
    public long UnitAmountMinor { get; set; }
}

/// <summary>One pace: so much per window.</summary>
public sealed class PlanMeterSubLimitRequest
{
    public UsageWindow Window { get; set; }

    /// <summary>How many of <see cref="Window"/> the limit spans. One unless stated.</summary>
    public int WindowCount { get; set; } = 1;

    /// <summary>Looks back from now rather than counting within a block on the clock.</summary>
    public bool Rolling { get; set; }

    public decimal Quantity { get; set; }

    /// <summary>Whether going past it refuses the use or only reports it.</summary>
    public MeterSubLimitBehaviour Behaviour { get; set; } = MeterSubLimitBehaviour.Refuse;
}

public sealed class MeterRateTableRequest
{
    public string CurrencyCode { get; set; } = string.Empty;

    public List<MeterTierRequest> Tiers { get; set; } = [];
}

public sealed class MeterTierRequest
{
    /// <summary>Upper bound of the band. Null is the final, unbounded one.</summary>
    public decimal? UpToQuantity { get; set; }

    public long UnitAmountMinor { get; set; }
}

public sealed class PlanEntitlementRequest
{
    public string Key { get; set; } = string.Empty;

    public EntitlementLimitKind LimitKind { get; set; } = EntitlementLimitKind.Boolean;

    public decimal? Limit { get; set; }

    public string? MeterKey { get; set; }

    public string? UnitLabel { get; set; }
}

public sealed class TrialGrantRequest
{
    public string MeterKey { get; set; } = string.Empty;

    public decimal IncludedQuantity { get; set; }
}
