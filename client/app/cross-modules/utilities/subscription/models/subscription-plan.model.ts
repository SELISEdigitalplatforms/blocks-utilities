/**
 * Mirrors Subscription.DomainService's request/response enums. There is no
 * JsonStringEnumConverter registered on the server, so every enum field in a *request* body must
 * be sent as this underlying integer — sending the name instead fails model binding. Response
 * DTOs are the opposite: they arrive stringified, because mapper code on the server calls
 * `.ToString()` by hand.
 */
export const BILLING_INTERVAL = {
  Day: 0,
  Week: 1,
  Month: 2,
  Year: 3,
} as const;

export const METER_AGGREGATION = {
  Sum: 0,
  Max: 1,
  LastValue: 2,
} as const;

export const METER_RESET_POLICY = {
  Periodic: 0,
  Never: 1,
  CarryForward: 2,
} as const;

/** The unit a fixed credit lifetime is counted in. Mirrors the server's CreditExpiryUnit. */
export const CREDIT_EXPIRY_UNIT = {
  Hour: 0,
  Day: 1,
  Week: 2,
  Month: 3,
  Year: 4,
} as const;

export type CreditExpiryUnitName = keyof typeof CREDIT_EXPIRY_UNIT;

/**
 * A fourth choice in the credits form only: "after a fixed time". Not a server policy — it is sent
 * as Never plus an `expiresAfter` lifetime, and read back from one.
 */
export const FIXED_CREDIT_EXPIRY = 3;

export const ENTITLEMENT_LIMIT_KIND = {
  Boolean: 0,
  Count: 1,
  Unlimited: 2,
} as const;

/**
 * Who a plan is sold to. The one plan-level enum the response does *not* stringify — it arrives as
 * this number, because the server returns the enum itself rather than a name mapped by hand.
 */
export const SUBSCRIBER_SCOPE = {
  Organization: 0,
  User: 1,
} as const;

export type SubscriberScopeName = keyof typeof SUBSCRIBER_SCOPE;

/** A meter's pace window. Requests send the number; responses the name. */
export const USAGE_WINDOW = {
  Hour: 0,
  Day: 1,
  Week: 2,
} as const;

export const USAGE_WINDOW_NAMES = ["Hour", "Day", "Week"] as const;

export type UsageWindowName = keyof typeof USAGE_WINDOW;

/** "Throttle" is the server's word; it refuses nothing and reports the pace as exceeded. */
export const METER_SUB_LIMIT_BEHAVIOUR = {
  Refuse: 0,
  Throttle: 1,
} as const;

export type MeterSubLimitBehaviourName = keyof typeof METER_SUB_LIMIT_BEHAVIOUR;

/** Indexed by the numeric value a form holds, so a draft can be read the way a response reads. */
export const ENTITLEMENT_LIMIT_KIND_NAMES = ["Boolean", "Count", "Unlimited"] as const;

export const BILLING_INTERVAL_NAMES = ["Day", "Week", "Month", "Year"] as const;

/**
 * Where a price puts its renewal boundary. Sent and returned as the name, never an index: a client
 * that has to know `1` means the calendar is coupled to the server's storage format.
 */
export const BILLING_ALIGNMENT_NAMES = ["Anniversary", "CalendarMonth"] as const;

/** When a calendar-aligned yearly price collects its annual amount. Sent and returned by name. */
export const CALENDAR_ANNUAL_CHARGE_TIMING_NAMES = ["AtBoundary", "AtCheckout"] as const;

export type CalendarAnnualChargeTimingName =
  (typeof CALENDAR_ANNUAL_CHARGE_TIMING_NAMES)[number];

export type BillingAlignmentName = (typeof BILLING_ALIGNMENT_NAMES)[number];

export type BillingIntervalName = keyof typeof BILLING_INTERVAL;
export type MeterAggregationName = keyof typeof METER_AGGREGATION;
export type MeterResetPolicyName = keyof typeof METER_RESET_POLICY;
export type EntitlementLimitKindName = keyof typeof ENTITLEMENT_LIMIT_KIND;

/**
 * A volume band: how much is taken off when the quantity held falls inside it.
 *
 * Volume pricing, not graduated pricing. The band is chosen by the whole quantity and its
 * discount applies to the whole charge — 10 users in a 10% band is 10 users at 10% off, not
 * four at full price and six discounted.
 */
/**
 * What happens when a subscriber holds both a volume band and a promotional code.
 *
 * A commercial choice, not an arithmetic one, which is why it is authored rather than inferred:
 * <code>Stack</code> compounds, and a plan that meant to compound and was quietly reset to
 * <code>BestDiscount</code> gives away a different amount of money every month.
 */
export type QuantityDiscountCombinationPolicyName = "BestDiscount" | "QuantityOnly" | "Stack";

/**
 * How a trial's length is measured. A name on the wire, like every other enum in this module —
 * see the server's `TrialDurationKind` for what each one resolves to.
 */
export type TrialDurationKindName = "Days" | "EndOfCalendarMonth" | "AnniversaryMonths";

export interface QuantityDiscountTier {
  minimumQuantity: number;
  /** Null on the last band of an unbounded item: everything above the minimum falls in it. */
  maximumQuantity: number | null;
  /** 500 is 5%. Basis points on the wire; the builder edits percentages. */
  discountBasisPoints: number;
}

export interface PlanQuantityItem {
  itemKey: string;
  unitLabel: string;
  minQuantity: number;
  maxQuantity: number | null;
  defaultQuantity: number;
  /**
   * The most a trialing subscription may hold; units added during the trial up to it are free.
   * Null: the trial covers the signup quantity only. Absent on older responses.
   */
  trialMaxQuantity?: number | null;
  /** Optional for the same reason trial grants are: plans stored before this lack it. */
  quantityDiscountTiers?: QuantityDiscountTier[];
  /**
   * Whether this quantity is the seat count: how many people a user-wise plan seats, or what a
   * per-seat meter multiplies by. Absent on older responses.
   */
  countsMembers?: boolean;
}

export interface MeterTier {
  upToQuantity: number | null;
  unitAmountMinor: number;
}

export interface MeterRateTable {
  currencyCode: string;
  tiers: MeterTier[];
}

export interface PlanMeter {
  meterKey: string;
  displayName: string;
  unitLabel: string;
  /** Response DTOs carry this as a string name (e.g. "Sum"); requests send the numeric value. */
  aggregation: MeterAggregationName;
  /**
   * Periodic meters reset with the plan window, Never meters keep one lifetime balance, and
   * CarryForward meters reset but open with whatever the previous window left.
   */
  resetPolicy?: MeterResetPolicyName;
  /**
   * How many decimal places this meter's quantities carry. Zero means whole units only.
   *
   * Optional because a plan stored before fractional quantities existed has no such field, and
   * absent has to read the same as zero — a meter that never opted in counts whole units.
   */
  quantityScale?: number;
  /** The most one window may carry in. Present only on a carry-forward meter. */
  carryForwardCap?: number | null;
  includedQuantity: number;
  overageAllowed: boolean;
  /** No allowance at all: counted, never refused, never billed (spec 010). Absent on older plans. */
  unlimited?: boolean;
  /** The included amount is for each seat bought, pooled for the organization (spec 013). Absent on older plans. */
  includedPerSeat?: boolean;
  thresholdPercents: number[];
  /**
   * Empty when overage cannot be priced. Optional rather than required because a plan stored
   * before the response carried this field has no array at all, and reading length off that
   * took the whole detail page down.
   */
  rateTables?: MeterRateTable[];
  /**
   * Every cap on how fast the allowance may be spent. Empty or absent on a meter capped by its
   * period alone. The server reports a plan stored with the old single pace as a list of one.
   */
  subLimits?: PlanMeterSubLimit[];
  /**
   * The terms on which credits for this meter may be bought. Absent on every meter authored before
   * credits existed, and null when none were ever set.
   */
  topUp?: PlanMeterTopUp | null;
}

/** Purchasable credits for one meter, as a plan response carries them: enums by name. */
export interface PlanMeterTopUp {
  enabled: boolean;
  unitPrices: { currencyCode: string; unitAmountMinor: number }[];
  minQuantity: number;
  maxQuantity: number;
  expiryPolicy: MeterResetPolicyName;
  /** A fixed lifetime from purchase, or null when the policy alone decides. */
  expiresAfter?: { count: number; unit: CreditExpiryUnitName } | null;
  taxRateBasisPoints: number | null;
  taxMode: "Exclusive" | "Inclusive" | null;
}

/** One pace, as a response carries it: enums by name. */
export interface PlanMeterSubLimit {
  window: UsageWindowName;
  windowCount: number;
  rolling: boolean;
  quantity: number;
  behaviour: MeterSubLimitBehaviourName;
}

export interface PlanEntitlement {
  key: string;
  /** Response DTOs carry this as a string name (e.g. "Count"); requests send the numeric value. */
  limitKind: EntitlementLimitKindName;
  limit: number | null;
  meterKey: string | null;
  unitLabel: string | null;
}

export interface PlanPrice {
  priceId: string;
  currencyCode: string;
  unitAmountMinor: number;
  /** Response DTOs carry this as a string name (e.g. "Month"); requests send the numeric value. */
  interval: BillingIntervalName;
  intervalCount: number;
  /**
   * "Anniversary" renews on the day the subscriber signed up; "CalendarMonth" renews on the 1st
   * after a prorated opening period. Absent on responses from a server that predates alignment,
   * which only ever sold anniversary prices.
   */
  billingAlignment?: BillingAlignmentName;
  /**
   * The monthly price a calendar-aligned yearly price charges its opening period from, and that
   * price's amount when this one was authored. Null on every other price.
   */
  calendarStubBasePriceId?: string | null;
  calendarStubBaseUnitAmountMinor?: number | null;
  /** "AtBoundary" or "AtCheckout". Null on every price that is not calendar-aligned yearly. */
  calendarAnnualChargeTiming?: CalendarAnnualChargeTimingName | null;
  /** The most periods a buyer may pay for upfront. Null when the price is not prepayable. */
  maxPrepaidPeriods?: number | null;
  displayPriceNote?: string | null;
  quantityItemKey: string | null;
  /** Basis points — 770 is 7.7%. Absent when the price carries no tax. */
  taxRateBasisPoints?: number | null;
  /**
   * "Exclusive" or "Inclusive". Present for any taxed price, including those authored before modes
   * existed — the server reports those as exclusive, which is how they are charged.
   */
  taxMode?: string | null;
  /** Basis points off without a code — 800 is 8%. Absent when the price has no automatic discount. */
  automaticDiscountBasisPoints?: number | null;
  /**
   * "BestDiscount" or "Additive" — how that discount meets a volume band. Present whenever there is
   * an automatic discount; the server reports one authored without a combination as BestDiscount,
   * which is how it is calculated.
   */
  quantityDiscountCombination?: string | null;
}

/**
 * Whether a plan may still be sold. `Draft` is deliberately absent: the server returns it in no
 * catalogue view, so a client that handled it would be handling a case it can never see.
 */
export type PlanCatalogueStatusName = "Active" | "Archived";

/**
 * Which plans an administrative listing asks for. Sent only by the management catalogue — every
 * subscriber-facing caller omits it and receives the active catalogue, which is what keeps
 * archived plans out of subscribe and change-plan selectors without those screens filtering
 * anything themselves.
 */
export type PlanCatalogueFilterName = "Active" | "Archived" | "All";

export interface SubscriptionPlan {
  planId: string;
  code: string;
  /** 0 organization, 1 user — see {@link SUBSCRIBER_SCOPE}. Absent on older responses. */
  subscriberScope?: number;
  displayName: string;
  description: string | null;
  familyCode?: string | null;
  familyRank?: number | null;
  /**
   * The plan this one was created to replace, for display only. Set once, at creation — naming
   * one here never moved a subscriber and never changed either plan's editability.
   */
  predecessorPlanId?: string | null;
  /** Resolved alongside {@link predecessorPlanId} so a link can render without another fetch. */
  predecessorDisplayName?: string | null;
  /**
   * The plan that named this one as its predecessor, if any — the reverse link. Only present on
   * a single plan fetched by id; a list of plans does not carry it.
   */
  successorPlanId?: string | null;
  successorDisplayName?: string | null;
  usageInterval?: BillingIntervalName;
  usageIntervalCount?: number;
  /**
   * How a volume band and a promotional code combine. A name on the wire, like every other enum
   * in a plan response, and absent on plans stored before bands existed.
   */
  quantityDiscountCombinationPolicy?: QuantityDiscountCombinationPolicyName;
  featuresJson: string | null;
  organizationId: string | null;
  /** Set only when {@link trialDurationKind} is `"Days"` — including a legacy day-based plan. */
  trialDays: number | null;
  /**
   * How this plan's trial length is measured, normalized by the server from whichever of the
   * legacy or current fields the plan actually has. Null when the plan has no trial.
   */
  trialDurationKind?: TrialDurationKindName | null;
  /** The count {@link trialDurationKind} is measured in. Null for `"EndOfCalendarMonth"`. */
  trialDurationCount?: number | null;
  trialRequiresPaymentMethod: boolean;
  /** Whether an organization gets this plan's trial only once, whoever buys it. */
  oneTrialPerPlan: boolean;
  /**
   * Whether a card is collected before the subscription starts, even when the opening amount is
   * zero. Absent on plans stored before the setting existed, which is the same as false.
   */
  requirePaymentMethodUpfront?: boolean;
  version: number;
  /**
   * Whether the plan is still on sale.
   *
   * `"Archived"` is permanent and means one thing: nothing new can be sold on it. Everyone already
   * subscribed bills from the snapshot taken when they bought, so an archived plan keeps renewing,
   * rating usage and granting entitlements exactly as before.
   *
   * Optional because a response cached before the field existed will not carry it, and because
   * omitting it must read as "on sale" rather than as "unknown" — a card that greyed itself out on
   * a missing field would mute the whole catalogue after a deploy.
   */
  status?: PlanCatalogueStatusName;
  /** When the plan was authored. Absent on responses cached before the field existed. */
  createdAtUtc?: string;
  /**
   * When the plan last changed, archiving included. Drives the catalogue's "recently updated"
   * order; absent on older cached responses, which sort last rather than first.
   */
  lastUpdatedAtUtc?: string;
  /**
   * Whether anything has ever subscribed to this plan. True closes editing: a subscription bills
   * from its own copy of the plan's terms, which an edit cannot reach.
   */
  hasSubscribers: boolean;
  quantityItems: PlanQuantityItem[];
  meters: PlanMeter[];
  entitlements: PlanEntitlement[];
  prices: PlanPrice[];
  /** Optional for the same reason rate tables are: plans stored before this was returned lack it. */
  trialGrants?: PlanTrialGrant[];
}

export interface PlanTrialGrant {
  meterKey: string;
  includedQuantity: number;
}

export interface CreatePlanQuantityItemRequest {
  itemKey: string;
  unitLabel: string;
  minQuantity: number;
  maxQuantity?: number;
  defaultQuantity: number;
  trialMaxQuantity?: number;
  countsMembers: boolean;
  /** Omitted rather than sent empty, so a plan with no bands stays a plan with no bands. */
  quantityDiscountTiers?: CreateQuantityDiscountTierRequest[];
}

export interface CreateQuantityDiscountTierRequest {
  minimumQuantity: number;
  maximumQuantity?: number;
  discountBasisPoints: number;
}

export interface CreatePlanMeterRequest {
  meterKey: string;
  displayName: string;
  unitLabel: string;
  aggregation: number;
  resetPolicy: number;
  quantityScale: number;
  carryForwardCap?: number;
  includedQuantity: number;
  overageAllowed: boolean;
  unlimited: boolean;
  includedPerSeat: boolean;
  thresholdPercents: number[];
  rateTables: {
    currencyCode: string;
    tiers: { upToQuantity?: number; unitAmountMinor: number }[];
  }[];
  /** Always sent, empty for none: an edit rewrites the meter, and absent would read as none too. */
  subLimits: {
    window: number;
    windowCount: number;
    rolling: boolean;
    quantity: number;
    behaviour: number;
  }[];
  /** Omitted for a meter whose credits are not for sale. */
  topUp?: {
    enabled: boolean;
    unitPrices: { currencyCode: string; unitAmountMinor: number }[];
    minQuantity: number;
    maxQuantity: number;
    /** METER_RESET_POLICY, read for a grant. */
    expiryPolicy: number;
    /** CREDIT_EXPIRY_UNIT. A grant ends at this or at the policy's end, whichever is first. */
    expiresAfter?: { count: number; unit: number };
    taxRateBasisPoints?: number;
    taxMode?: "Exclusive" | "Inclusive";
  };
}

export interface CreatePlanEntitlementRequest {
  key: string;
  limitKind: number;
  limit?: number;
  meterKey?: string;
  unitLabel?: string;
}

export interface CreatePlanTrialGrantRequest {
  meterKey: string;
  includedQuantity: number;
}

export interface CreateSubscriptionPlanRequest {
  code: string;
  displayName: string;
  description?: string;
  featuresJson?: string;
  /** Omitted entirely for a tenant-wide plan. */
  organizationId?: string;
  /** Create only: an edit keeps the stored scope, whatever it is sent. */
  subscriberScope: number;
  /**
   * How a trial's length is measured. The console always sends this instead of the legacy
   * {@link trialDays} — mutually exclusive on the wire, and the server rejects a request naming
   * both. Omitted (with {@link trialDurationCount}) means no trial.
   */
  trialDurationKind?: TrialDurationKindName;
  /** The count {@link trialDurationKind} is measured in. Omitted for `"EndOfCalendarMonth"`. */
  trialDurationCount?: number;
  /** Legacy day-count trial. The console never sends this; kept only for the response type's sake. */
  trialDays?: number;
  trialRequiresPaymentMethod: boolean;
  /** Sent on every write: omitted, the server would turn it back on. */
  oneTrialPerPlan: boolean;
  /** Sent on every write, for the same reason the combination policy is. */
  requirePaymentMethodUpfront: boolean;
  /** Sent on every write: omitted, the server would reset it to BestDiscount. */
  quantityDiscountCombinationPolicy: number;
  usageInterval: number;
  usageIntervalCount: number;
  familyCode?: string;
  familyRank?: number;
  /** The plan this one replaces, for display only — see {@link SubscriptionPlan.predecessorPlanId}. */
  predecessorPlanId?: string;
  quantityItems: CreatePlanQuantityItemRequest[];
  meters: CreatePlanMeterRequest[];
  entitlements: CreatePlanEntitlementRequest[];
  trialGrants: CreatePlanTrialGrantRequest[];
}

/**
 * Rewrites what a plan sells. Carries no code and no scope: the server takes both from the stored
 * plan, because neither may move once anything points at it.
 */
export interface UpdateSubscriptionPlanRequest {
  /**
   * Also give subscribers already on the plan any changed credit terms — prices, limits, expiry,
   * tax, or pausing and ending sales — immediately, emailing each one the change reaches.
   */
  applyCreditTermsToExistingSubscribers?: boolean;
  /**
   * Also give subscribers already on the plan every meter's current per-seat setting, from their
   * next usage window (spec 013).
   */
  applyIncludedPerSeatToExistingSubscribers?: boolean;
  displayName: string;
  description?: string;
  featuresJson?: string;
  /** Names the plan's organization for the console. It never changes the plan's scope. */
  organizationId?: string;
  /**
   * How a trial's length is measured. The console always sends this instead of the legacy
   * {@link trialDays} — mutually exclusive on the wire, and the server rejects a request naming
   * both. Omitted (with {@link trialDurationCount}) means no trial.
   */
  trialDurationKind?: TrialDurationKindName;
  /** The count {@link trialDurationKind} is measured in. Omitted for `"EndOfCalendarMonth"`. */
  trialDurationCount?: number;
  /** Legacy day-count trial. The console never sends this; kept only for the response type's sake. */
  trialDays?: number;
  trialRequiresPaymentMethod: boolean;
  /** Sent on every write: omitted, the server would turn it back on. */
  oneTrialPerPlan: boolean;
  /** Sent on every write, for the same reason the combination policy is. */
  requirePaymentMethodUpfront: boolean;
  /** Sent on every write: omitted, the server would reset it to BestDiscount. */
  quantityDiscountCombinationPolicy: number;
  usageInterval: number;
  usageIntervalCount: number;
  familyCode?: string;
  familyRank?: number;
  quantityItems: CreatePlanQuantityItemRequest[];
  meters: CreatePlanMeterRequest[];
  entitlements: CreatePlanEntitlementRequest[];
  trialGrants: CreatePlanTrialGrantRequest[];
}

export interface CreateSubscriptionPriceRequest {
  planId: string;
  /** Omitted for a tenant-wide plan; honoured for the console only. */
  organizationId?: string;
  currencyCode: string;
  /**
   * Omitted for a calendar-aligned yearly price, where the server derives it as twelve times the
   * linked monthly amount. Sending a conflicting figure is refused rather than ignored.
   */
  unitAmountMinor?: number;
  interval: number;
  intervalCount: number;
  /** Omitted means "Anniversary". Only a monthly price billed once a month may be calendar-aligned. */
  billingAlignment?: BillingAlignmentName;
  /**
   * Required for a calendar-aligned yearly price, refused on every other. Naming it also makes
   * `unitAmountMinor` server-derived, so that field is omitted rather than guessed at.
   */
  calendarStubBasePriceId?: string;
  /** Omitted means "AtBoundary". Refused on any price that is not calendar-aligned yearly. */
  calendarAnnualChargeTiming?: CalendarAnnualChargeTimingName;
  /** 1 to 120. Omitted means not prepayable. A calendar stub comes on top of them. */
  maxPrepaidPeriods?: number;
  displayPriceNote?: string;
  quantityItemKey?: string;
  /** Basis points. Omitted for an untaxed price; the mode is required whenever this is positive. */
  taxRateBasisPoints?: number;
  taxMode?: string;
  /** Basis points off without a code. Omitted for no automatic discount. */
  automaticDiscountBasisPoints?: number;
  /** Omitted reads as "BestDiscount" on the server — the answer that gives away less. */
  quantityDiscountCombination?: string;
}

/**
 * Changes what an existing price takes off automatically. Reaches future subscriptions and future
 * moves onto the price only — everyone already on it keeps the terms they were sold.
 */
export interface UpdateSubscriptionPriceDiscountRequest {
  organizationId?: string;
  /** Zero clears the discount. */
  automaticDiscountBasisPoints?: number;
  quantityDiscountCombination?: "BestDiscount" | "Additive";
  /**
   * Also moves subscribers already on the price to the new terms, from their first renewal at least
   * the configured notice period away, each told by email. Omitted, nobody subscribed is repriced.
   */
  applyToExistingSubscribers?: boolean;
}

export interface UpdateSubscriptionPriceAmountRequest {
  organizationId?: string;
  /** Minor units — per unit for a price that multiplies a quantity item. */
  unitAmountMinor: number;
  /**
   * Also move subscribers already on this price to the new amount, from their first renewal at
   * least the notice period away, each told by email. See
   * {@link UpdateSubscriptionPriceDiscountRequest.applyToExistingSubscribers}.
   */
  applyToExistingSubscribers?: boolean;
}

export interface UpdateSubscriptionPriceTaxRequest {
  organizationId?: string;
  taxRateBasisPoints?: number;
  taxMode?: "Exclusive" | "Inclusive";
  /** See {@link UpdateSubscriptionPriceDiscountRequest.applyToExistingSubscribers}. */
  applyToExistingSubscribers?: boolean;
}

/**
 * Rewrites one meter's overage rate tables, whether or not the plan already has subscribers.
 * The deliberate exception to the plan's own terms being immutable once sold, alongside price tax
 * and discount: overage is rated from the meter snapshot copied onto a subscription at signup, so
 * by default this reaches only future subscriptions and future plan changes.
 */
export interface UpdateSubscriptionPlanMeterRatesRequest {
  organizationId?: string;
  /** The meter's rate tables in full — this replaces the set, it does not merge it. */
  rateTables: MeterRateTable[];
  /**
   * Also reprice subscribers already on the plan, immediately — the open billing period is rated
   * at the new rates when it closes — and email each one whose rate changed.
   */
  applyToExistingSubscribers?: boolean;
}

/**
 * What a discount is, beyond the ordinary percentage or fixed reduction: which billing periods it
 * is allowed to touch, and what else happens alongside the reduction.
 *
 * `Standard` is what every discount authored before campaigns existed reads back as — no window,
 * no redemption ledger entry, no entitlement override.
 */
export type CampaignKind = "Standard" | "FirstAnnualPeriod" | "FreeOpeningCalendarPeriod";

/** How a Standard code or campaign reduction interacts with automatic and volume discounts. */
export type CampaignPrecedence = "BestDiscount" | "ReplaceBuiltIn" | "Stack";

/**
 * `CampaignKind` and `CampaignPrecedence` are the one exception to the request-enums-as-numbers
 * rule at the top of this file: both carry `[JsonConverter(typeof(JsonStringEnumConverter))]` on
 * the server, so they serialize as their string names in *every* direction — request bodies
 * included. Sending the underlying integer for either fails model binding the same way sending
 * the string would for `kind` (`DiscountKind`), which carries no such attribute.
 */
/** What a code may be redeemed against. One scope per code. */
export type DiscountScope = "Subscription" | "CreditPurchase";

export interface SubscriptionDiscount {
  discountId: string;
  organizationId: string | null;
  code: string;
  displayName: string;
  kind: "Percent" | "FixedAmount";
  percentBasisPoints: number | null;
  amountMinor: number | null;
  currencyCode: string | null;
  durationPeriods: number | null;
  startsAtUtc: string | null;
  expiresAtUtc: string | null;
  applicablePlanCodes: string[];
  /** Absent on discounts stored before price restrictions existed, which are unrestricted by price. */
  applicablePriceIds?: string[];
  /** Absent on discounts stored before credit purchases existed, which are subscription codes. */
  scope?: DiscountScope;
  /** Credit-purchase codes only. Empty is any purchasable meter. */
  applicableMeterKeys?: string[];
  status: "Active" | "Archived";
  /** Read back on every response so a subsequent edit can be sent as an expected version. */
  version: number;
  campaignKind: CampaignKind;
  campaignPrecedence: CampaignPrecedence;
  /** False only for a legacy Standard discount that still follows the plan's combination policy. */
  campaignPrecedenceConfigured?: boolean;
  /** The local dates a campaign authored them in, present only for a non-Standard campaign. */
  validFromDate: string | null;
  validThroughDate: string | null;
  /** The zone `validFromDate`/`validThroughDate` are read in. */
  timeZoneId: string | null;
  /** The same window, converted to UTC instants — what redemption actually checks against. */
  redeemableFromUtc: string | null;
  redeemableUntilUtc: string | null;
  oneUsePerOrganization: boolean;
  requiresPaymentMethodUpfront: boolean;
  /** Set only for a `FreeOpeningCalendarPeriod` campaign — never honoured for any other kind. */
  entitlementOverrideKey: string | null;
  entitlementOverrideLimit: number | null;
  /** Upcoming, Active, Expired or Archived. */
  effectiveState: "Upcoming" | "Active" | "Expired" | "Archived";
  reservedRedemptions: number;
  redeemedRedemptions: number;
  releasedRedemptions: number;
}

export interface CreateSubscriptionDiscountRequest {
  organizationId?: string;
  code: string;
  displayName: string;
  kind: number;
  percentBasisPoints?: number;
  amountMinor?: number;
  currencyCode?: string;
  durationPeriods?: number;
  startsAtUtc?: string;
  expiresAtUtc?: string;
  applicablePlanCodes: string[];
  /** Narrows the plan list rather than replacing it: both have to match when both are given. */
  applicablePriceIds: string[];
  /** Sent by name, like the campaign enums: the server reads it with a string converter. */
  scope: DiscountScope;
  applicableMeterKeys: string[];
  /** Omit entirely for a Standard discount — the server default is the same as omitting it. */
  campaignKind?: CampaignKind;
  campaignPrecedence?: CampaignPrecedence;
  /** Local calendar dates, e.g. "2026-01-01" — required together whenever campaignKind is set. */
  validFromDate?: string;
  validThroughDate?: string;
  /** Required whenever validFromDate/validThroughDate are set. */
  timeZoneId?: string;
  oneUsePerOrganization?: boolean;
  requiresPaymentMethodUpfront?: boolean;
  /** FreeOpeningCalendarPeriod only — refused by the server for any other campaign kind. */
  entitlementOverrideKey?: string;
  entitlementOverrideLimit?: number;
}

export type UpdateSubscriptionDiscountRequest = Omit<
  CreateSubscriptionDiscountRequest,
  "organizationId" | "code"
> & { expectedVersion: number };
