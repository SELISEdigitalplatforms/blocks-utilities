namespace Subscription.DomainService.Responses;

/// <summary>
/// The state of one meter after a usage call.
/// </summary>
public sealed class UsageResponse
{
    /// <summary>
    /// Whether the caller may proceed. Reflects the balance <em>including</em> this call, which
    /// is what makes it an answer rather than an estimate.
    /// </summary>
    public bool Allowed { get; init; }

    /// <summary>
    /// Empty for the organization's own total — what this field has always meant on every entry this
    /// endpoint has ever returned. Set only on the additional per-user entries a current-usage read
    /// now also includes, one per user who has recorded usage against this meter and period.
    /// </summary>
    public string UserId { get; init; } = string.Empty;

    public string MeterKey { get; init; } = string.Empty;

    public string UnitLabel { get; init; } = string.Empty;

    public string PeriodKey { get; init; } = string.Empty;

    public DateTime PeriodStartUtc { get; init; }

    public DateTime PeriodEndUtc { get; init; }

    /// <summary>
    /// How many decimal places this meter's quantities may carry. Zero means whole units only, and
    /// is what every meter reports unless its plan raised it.
    /// </summary>
    /// <remarks>
    /// Reported so a caller can render the figures below and choose an input step without a second
    /// call to read the plan's terms. Identical on both read paths.
    /// </remarks>
    public int QuantityScale { get; init; }

    public decimal Included { get; init; }

    /// <summary>
    /// The per-seat amount behind <see cref="Included"/> when it is exactly that times
    /// <see cref="Seats"/>, for "12 included (6 × 2 seats)" (spec 013); null otherwise.
    /// </summary>
    public decimal? IncludedPerSeat { get; init; }

    /// <summary>The seats behind <see cref="Included"/>; see <see cref="IncludedPerSeat"/>.</summary>
    public long? Seats { get; init; }

    public decimal Used { get; init; }

    /// <summary>How much of the allowance is left. Never below zero.</summary>
    public decimal Remaining { get; init; }

    /// <summary>How much has been used beyond the allowance.</summary>
    public decimal Overage { get; init; }

    /// <summary>
    /// How much of <see cref="Used"/> bought or granted credits paid for in this window. Already
    /// counted inside <see cref="Included"/>, so overage is never charged for it.
    /// </summary>
    public decimal PurchasedConsumed { get; init; }

    /// <summary>
    /// Credits this recorder can still spend once the plan's allowance runs out. Reported on a
    /// recording for a meter that sells credits, and null otherwise. The full breakdown is on
    /// <c>GET /subscriptions/{id}/credits</c>.
    /// </summary>
    public decimal? PurchasedRemaining { get; init; }

    /// <summary>
    /// What the organization's standalone credits (spec 005) paid for in this window. Zero when
    /// the organization holds none.
    /// </summary>
    public decimal OrganizationCreditsConsumed { get; init; }

    /// <summary>
    /// What the organization could still spend from its standalone credits for this meter, or
    /// null when no credit offer exists for it.
    /// </summary>
    public decimal? OrganizationCreditsRemaining { get; init; }

    /// <summary>True when this call repeated one already recorded and changed nothing.</summary>
    public bool Replayed { get; init; }

    /// <summary>
    /// Whether this use went past the meter's short-window cap, on a plan that reports rather than
    /// refuses.
    /// </summary>
    /// <remarks>
    /// False on every meter with no such cap, and on every one that refuses instead — a refusal
    /// arrives as <c>Allowed</c> false and needs no second flag.
    /// <para>
    /// This is how throttling reaches the consumer. Nothing here can slow a caller down, so it
    /// reports the pace being exceeded and the caller decides: wait, or drop to something cheaper.
    /// </para>
    /// </remarks>
    public bool SubLimitExceeded { get; init; }

    /// <summary>
    /// Every limit this use went past, refusing or reporting — so a caller can say which one:
    /// "over the five-hour pace" is a different message from "the week's cap is reached". Empty
    /// when none was, and on every read.
    /// </summary>
    public List<PlanMeterSubLimitResponse> ExceededSubLimits { get; init; } = [];

    /// <summary>
    /// Whether the read model describing this meter was published before this response was returned.
    /// </summary>
    /// <remarks>
    /// Additive and purely diagnostic. The usage in this response is authoritative whatever this says:
    /// the counter recorded it, and a read model that could fail a committed billing write would be an
    /// authority rather than a projection of one. A caller that does not read the projection can
    /// ignore this field entirely.
    /// <para>
    /// <c>Pending</c> means the usage is recorded but the projection could not be written, and a
    /// repair has been scheduled. A consumer reading the projection directly will see the previous
    /// figure until that repair runs.
    /// </para>
    /// </remarks>
    public UsageProjectionState Projection { get; init; } = UsageProjectionState.Published;
}

/// <summary>The projection's state at the moment a usage response was produced.</summary>
public enum UsageProjectionState
{
    /// <summary>Published, or already ahead of this call because a later recording won the race.</summary>
    Published = 0,

    /// <summary>Not written; a repair is scheduled. The usage itself is recorded.</summary>
    Pending = 1
}
