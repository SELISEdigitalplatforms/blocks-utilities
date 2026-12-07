namespace Subscription.DomainService.Enums;

/// <summary>How far a usage period's overage invoice has been carried toward being charged.</summary>
public enum SubscriptionUsageInvoiceState
{
    /// <summary>Priced, not yet charged — or a retry is still due.</summary>
    Pending = 0,

    /// <summary>Charged successfully. Terminal.</summary>
    Charged = 1,

    /// <summary>The period had no overage; nothing was ever owed. Terminal.</summary>
    NoCharge = 2,

    /// <summary>
    /// Nothing left to collect against: the subscription is gone or no longer live. Terminal. Before
    /// spec 009 Amendment 1 also written when every overage retry was spent.
    /// </summary>
    Abandoned = 3,

    /// <summary>
    /// Owed by an invoice-billed subscription: recorded as an Unpaid invoice, never charged.
    /// Terminal. Distinct from <see cref="Charged"/>, which would claim money moved, and from
    /// <see cref="NoCharge"/>, which would claim nothing was owed.
    /// </summary>
    RecordedOffline = 4,

    /// <summary>
    /// The charge failed and the amount now sits in the subscription's outstanding settlement, which
    /// the dunning cycle collects (spec 009 Amendment 1). Never charged again on its own; moves to
    /// <see cref="Charged"/> only when that settlement is paid.
    /// </summary>
    Outstanding = 5
}
