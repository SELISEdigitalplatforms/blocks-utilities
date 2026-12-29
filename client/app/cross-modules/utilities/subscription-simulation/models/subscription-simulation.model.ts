import type {
  BillingIntervalName,
  PlanMeterSubLimit,
} from "../../subscription/models/subscription-plan.model";

export type SubscriptionStatus =
  | "Incomplete"
  | "IncompleteExpired"
  | "Trialing"
  | "Active"
  | "PastDue"
  | "Unpaid"
  | "Canceled";

export interface SubscriptionQuantity {
  itemKey: string;
  /** How many units are held today. */
  quantity: number;
  /** Present on reads, absent on writes: the server owns the label. */
  unitLabel?: string;
  /**
   * The bounds and starting point the plan sells this item in, as the subscription's own plan
   * snapshot states them.
   *
   * Optional because only the reads that carry a plan report them — a write echoes the quantity
   * back and nothing else — and because a subscription snapshotted before the plan carried
   * bounds has none to give. A client that needs them must still cope with their absence.
   */
  minQuantity?: number;
  maxQuantity?: number | null;
  defaultQuantity?: number;
}

/**
 * The volume band a quantity falls in.
 *
 * Read, never chosen. A client that sent a band would be naming a price the plan may not agree
 * to; the quantity is the input and the band is the consequence.
 */
export interface QuantityDiscountTier {
  minimumQuantity: number;
  maximumQuantity: number | null;
  discountBasisPoints: number;
}

/** A reduction already booked for the end of the paid period. */
export interface PendingQuantityChange {
  quantities: SubscriptionQuantity[];
  requestedAtUtc: string;
  effectiveAtUtc: string;
}

/**
 * A move onto another plan already booked for the end of the paid period.
 *
 * Describes the target only. Everything else on the subscription — plan, price, quantities,
 * renewal amount — still describes what is being paid for today, because that is what the
 * subscriber keeps until `effectiveAtUtc`.
 */
export interface PendingPlanChange {
  targetPlanCode: string;
  targetPlanName: string;
  targetPriceId: string;
  interval: BillingIntervalName;
  intervalCount: number;
  quantities: SubscriptionQuantity[];
  requestedAtUtc: string;
  effectiveAtUtc: string;
}

export interface SimulatedSubscription {
  subscriptionId: string;
  status: SubscriptionStatus;
  planCode: string;
  planName: string;
  currencyCode: string;
  unitAmountMinor: number;
  interval: BillingIntervalName;
  intervalCount: number;
  /**
   * How often a `"Periodic"` or `"CarryForward"` meter in `meters` resets. Independent of
   * `interval`/`intervalCount` above -- a plan can bill yearly and meter monthly, so a meter's
   * allowance must be described from this, never from the fee cadence.
   */
  usageInterval: BillingIntervalName;
  usageIntervalCount: number;
  displayPriceNote: string | null;
  quantities: SubscriptionQuantity[];
  currentPeriodStartUtc: string;
  currentPeriodEndUtc: string;
  nextPaymentAtUtc: string | null;
  /** Spec 008: periods paid upfront (1 unless prepaid) and the end of that term, if prepaid. */
  prepaidPeriods?: number;
  prepaidThroughUtc?: string | null;
  trialEndsAtUtc: string | null;
  cancelAtPeriodEnd: boolean;
  canceledAtUtc: string | null;
  /**
   * A decrease waiting for the paid period to end, if one is scheduled. The quantities above are
   * still what the subscriber holds and pays for until then.
   */
  pendingQuantityChange: PendingQuantityChange | null;
  /**
   * A plan change waiting for the paid period to end, if one is scheduled. Never set at the same
   * time as `pendingQuantityChange` — the server holds one pending commercial change at a time.
   */
  pendingPlanChange: PendingPlanChange | null;
  /** The band the quantity in force selects, if the plan defines any. */
  currentTier: QuantityDiscountTier | null;
  /** What the next renewal costs at the quantity, band and discount in force. */
  recurringAmountMinor: number;
  /** Only present while payment is outstanding; null once activated. */
  checkoutUrl: string | null;
  /** Card-only checkout state; setup never represents money moving. */
  pendingCheckout?: {
    purpose: "PaymentMethodSetup";
    state: "Pending" | "Failed" | "Expired";
    errorCode: string | null;
    checkoutUrl: string | null;
  } | null;
  /**
   * Whether a card is already on file, where the server actually checked -- undefined everywhere
   * it did not. `GET current` is the one place this is populated: a Trialing subscription whose
   * trial never demanded a card may have one anyway (added voluntarily) or may still need the
   * "Add payment method" action, and status alone cannot tell those two apart.
   */
  hasPaymentMethod?: boolean | null;
  /**
   * The overage terms this subscription actually bought, one entry per meter its plan snapshot
   * defines. Read from the subscription's own snapshot, never the mutable plan catalogue -- a
   * later catalogue edit cannot change what this reports. Empty for a legacy subscription whose
   * snapshot predates metered usage; never absent.
   */
  meters: MeterTerms[];
  version: number;
  /**
   * The payment provider this subscription's billing account was pinned to at creation --
   * `"STRIPE"` or `"ADYEN-ONLINE"`. Frozen for the subscription's whole life: a later change to
   * the tenant's merchant-profile selection never moves this. Null wherever the server had no
   * billing account loaded to read it from.
   */
  providerName: string | null;
  /**
   * `"OfflineInvoice"` for a subscription billed by invoice: never
   * charged, takes no card, so every card prompt is hidden for it. Absent from an older server.
   */
  collectionMethod?: CollectionMethod;
}

export type CollectionMethod = "AutomaticCharge" | "OfflineInvoice";

export const isOfflineSubscription = (
  subscription: Pick<SimulatedSubscription, "collectionMethod"> | null | undefined,
): boolean => subscription?.collectionMethod === "OfflineInvoice";

/** One meter's terms as the subscriber actually bought them. */
export interface MeterTerms {
  meterKey: string;
  displayName: string;
  unitLabel: string;
  /** Per period, or for the subscription's lifetime when `resetPolicy` is `"Never"`. */
  includedQuantity: number;
  /** How many decimal places this meter's quantities may carry. Zero (or absent) means whole units. */
  quantityScale?: number;
  /**
   * What the trial includes instead of `includedQuantity`, while the subscription is `"Trialing"`
   * and its trial grants this meter. Null (or absent) otherwise.
   */
  trialIncludedQuantity?: number | null;
  resetPolicy: "Periodic" | "Never" | "CarryForward";
  /** The most that may roll into one window under `"CarryForward"`. Null otherwise. */
  carryForwardCap: number | null;
  /** Whether usage past the included quantity is permitted and billed at all. */
  overageAllowed: boolean;
  /** No allowance at all: counted, never refused, never billed (spec 010). */
  unlimited?: boolean;
  /** `includedQuantity` is for each seat bought (spec 013). Absent on older servers. */
  includedPerSeat?: boolean;
  /** `includedQuantity` times this subscription's seats on a per-seat meter; null otherwise. */
  includedTotal?: number | null;
  /**
   * What overage costs in this subscription's own currency, or null. Null covers two cases a
   * client must tell apart from `overageAllowed` alone: overage is blocked outright, or overage
   * is allowed but this plan defines no priceable rate table for the subscription's currency.
   * Either way, nothing here is a chargeable price -- use the overage preview call for an exact
   * quote.
   */
  overagePricing: OveragePricing | null;
  /**
   * What one bought credit costs in this subscription's currency. Absent or null when this meter's
   * credits cannot be bought by this subscriber, which is when the buy action is hidden.
   */
  creditPurchase?: CreditPurchaseTerms | null;
}

/** A meter's graduated overage rates, already converted to the subscription's currency. */
export interface OveragePricing {
  currencyCode: string;
  tiers: OverageTier[];
}

/**
 * One graduated tier band, priced in major units as an invariant decimal string -- e.g.
 * `"1.00"` CHF, `"100"` JPY, `"0.100"` KWD. Presentation only; not the minor-unit representation
 * billing actually rates from, and not a number to do arithmetic on.
 */
export interface OverageTier {
  /** Upper bound of the band, counted in overage units. Null is the final, unbounded tier. */
  upToQuantity: number | null;
  unitAmount: string;
}

/**
 * A requested quantity, and the version it was quoted against.
 *
 * The version is required: without it a stale tab can overwrite a seat count somebody else moved
 * a minute ago. A request naming one item leaves the others alone.
 */
export interface ChangeQuantityRequest {
  version: number;
  quantities: { itemKey: string; quantity: number }[];
  /**
   * Which organization the subscription belongs to. Carried for the same reason subscribing
   * carries it: this portal calls the API as the console acting on a chosen organization's behalf,
   * and without it every quantity call resolves against the caller's own organization and answers
   * "subscription not found". Ignored for an ordinary integrator's token, whose scope is its own.
   */
  organizationId?: string;
}

/**
 * What a quantity change costs and when it takes effect — the same shape whether it was previewed
 * or applied, so a confirmation screen and its outcome are rendered from one set of fields.
 */
export interface QuantityChangeQuote {
  subscriptionId: string;
  /** The version after the change. Unchanged on a preview. */
  version: number;
  preview: boolean;
  /** <code>Immediate</code> for an increase, <code>NextPeriod</code> for a decrease. */
  timing: "Immediate" | "NextPeriod";
  effectiveAtUtc: string;
  quantities: SubscriptionQuantity[];
  currentTier: QuantityDiscountTier | null;
  targetTier: QuantityDiscountTier | null;
  /** Owed now for the rest of the period. Zero for a decrease, which is never refunded. */
  proratedChargeMinor: number;
  nextRenewalAmountMinor: number;
  /**
   * What one unit costs at the target quantity, before tax, as stated by the server. Null when the
   * price is a flat fee and there is no such thing as a unit price.
   *
   * Never recomputed here. The band alone does not determine it — a promotion on the subscription,
   * the plan's combination policy and the server's rounding all move it — so a percentage applied
   * to the list price in the browser can disagree with the charge being confirmed.
   */
  effectiveUnitAmountMinor: number | null;
  /** The tax inside `nextRenewalAmountMinor`, which is the tax-inclusive total. */
  taxAmountMinor: number;
  /** Whether a promotional discount is part of these figures. */
  promotionApplied: boolean;
  currencyCode: string;
  chargePaymentDetailId: string | null;
  pendingQuantityChange: PendingQuantityChange | null;
}

/**
 * What confirming would refuse, seen alongside the price rather than instead of it.
 *
 * The same error codes a failed subscribe returns, so a screen already handling those learns no
 * second vocabulary for the preview.
 */
export interface SubscriptionPreviewBlocker {
  code: string;
  message: string;
  /** Set only for `subscription_billing_profile_incomplete`. */
  fields?: Record<string, string[]> | null;
}

export interface SubscriptionPreviewAnnualPeriod {
  startUtc: string;
  endUtc: string;
  /**
   * The year's own undiscounted amount — its share of the quote's `subtotalMinor`. The opening
   * stub's share is the remainder, and is priced from the linked monthly amount rather than the
   * annual one, which is why the two are worth naming separately rather than summing silently.
   */
  grossAmountMinor: number;
  amountMinor: number;
  netAmountMinor: number;
  taxAmountMinor: number;
  /** Whether the year's amount is already included in `totalDueNowMinor`. */
  collectedWithCheckout: boolean;
}

/**
 * A price's configured tax, applied to one specific amount. Present whenever the price carries
 * tax at all — including when `amountMinor` is zero, such as a card-free trial's due-now figure
 * — and absent only when the price is not taxed. `rateBasisPoints` is the canonical integer form;
 * formatting it as a percentage (810 → "8.1%") is display logic done in the browser, not a second
 * financial calculation.
 */
export interface SubscriptionPreviewTax {
  rateBasisPoints: number;
  /** "Inclusive" or "Exclusive". */
  mode: "Inclusive" | "Exclusive";
  amountMinor: number;
}

/**
 * What a full renewal period costs once proration and any trial no longer apply — the same
 * subtotal/discount/net/tax/total shape the due-now figures on {@link SubscriptionPurchasePreview}
 * itself use, so one component can render both breakdowns.
 */
export interface SubscriptionPreviewRenewal {
  subtotalMinor: number;
  builtInDiscountMinor: number;
  promotionalDiscountMinor: number;
  discountMinor: number;
  netSubtotalMinor: number;
  /** Null when the price carries no tax at all. */
  tax: SubscriptionPreviewTax | null;
  /** Equal to {@link SubscriptionPurchasePreview.nextRenewalAmountMinor}. */
  /** Spec 012: rounding to CHF 0.50. */
  roundingAdjustmentMinor?: number;
  totalMinor: number;
  /**
   * When this full recurring amount is first charged. It can be later than `nextRenewalAtUtc`
   * when the actual next charge is a conversion stub or a prepaid annual boundary.
   */
  renewalAtUtc: string | null;
}

/**
 * The charge actually due next, and the period it covers — which can be a shorter, prorated stub
 * than {@link SubscriptionPreviewRenewal}'s full period, for a calendar-aligned trial converting
 * mid-month. For a subscription with no trial pending conversion, this describes the exact same
 * full period `nextRenewal` does; check `prorated` to tell the two cases apart, since the amount
 * alone cannot.
 */
export interface SubscriptionPreviewNextCharge {
  /** When this charge actually happens — the trial's own end, for a converting trial. */
  chargeAtUtc: string;
  periodStartUtc: string;
  periodEndUtc: string;
  /**
   * Whether this charge covers a fraction of a full period rather than all of one — true for a
   * calendar-aligned trial ending mid-month, false everywhere else (including a trial that
   * happens to end exactly on a calendar boundary, which has no stub to prorate).
   */
  prorated: boolean;
  /** Calendar dates this charge covers. Null unless `prorated` is true. */
  coveredDays: number | null;
  /** Dates in the month `coveredDays` is a fraction of. Null unless `prorated` is true. */
  totalDays: number | null;
  subtotalMinor: number;
  builtInDiscountMinor: number;
  promotionalDiscountMinor: number;
  discountMinor: number;
  netSubtotalMinor: number;
  /** Null when the price carries no tax at all. */
  tax: SubscriptionPreviewTax | null;
  /** Spec 012: rounding to CHF 0.50. */
  roundingAdjustmentMinor?: number;
  totalMinor: number;
}

/**
 * Why this quote is temporary, present only when the discount code applied is a platform
 * campaign rather than an ordinary promotional code. Every other field on the preview already
 * carries the right numbers for a campaign — this is only the "why" behind them.
 */
export interface SubscriptionPreviewCampaign {
  kind: "FreeOpeningCalendarPeriod" | "FirstAnnualPeriod";
  /** A short, ready-to-display sentence explaining the offer and when it ends. */
  description: string;
  /** The instant standard pricing resumes. */
  discountEndsAtUtc: string;
  /** Set only for a free-opening-period campaign that caps an entitlement while it runs. */
  temporaryEntitlementKey: string | null;
  temporaryEntitlementLimit: number | null;
}

/**
 * What subscribing would cost right now, and what would stand in the way — without subscribing.
 *
 * `totalDueNowMinor` is the exact figure a confirming subscribe call then charges: both read the
 * same frozen amount on the server, so this cannot quote one number and charge another.
 */
export interface SubscriptionPurchasePreview {
  currencyCode: string;
  subtotalMinor: number;
  /** Every reduction combined. */
  discountMinor: number;
  builtInDiscountMinor: number;
  promotionalDiscountMinor: number;
  taxMinor: number;
  /** What is left to tax: subtotal less every discount, before tax. */
  netSubtotalMinor: number;
  /** The price's configured tax on what is due now. Null when the price carries no tax. */
  tax: SubscriptionPreviewTax | null;
  /** What confirming this preview would actually charge. Zero for a card-free trial. */
  totalDueNowMinor: number;
  /** Spec 012: what rounding the amount due to CHF 0.50 added or took off. Absent from older servers. */
  roundingAdjustmentMinor?: number;
  prorated: boolean;
  coveredDays: number | null;
  totalDays: number | null;
  periodStartUtc: string;
  periodEndUtc: string;
  nextRenewalAtUtc: string | null;
  /**
   * What a full, un-prorated recurring period costs, once the trial (if any) no longer applies.
   * Never the shorter, prorated stub a calendar-aligned trial converts into mid-month, even
   * though that stub is what the subscriber is actually charged next — see `nextCharge` for that.
   */
  nextRenewalAmountMinor: number;
  /**
   * The full breakdown behind `nextRenewalAmountMinor` — built from the same full-period figures
   * on the server, so the two can never disagree. Describes the same full period as
   * `nextRenewalAmountMinor` — see `nextCharge` for what is actually charged next when the two
   * differ.
   */
  nextRenewal: SubscriptionPreviewRenewal;
  /**
   * The charge actually due next — the same full period `nextRenewal` describes, unless the
   * subscription is a calendar-aligned trial converting mid-month, in which case this is the
   * shorter, prorated stub the conversion actually buys.
   */
  nextCharge: SubscriptionPreviewNextCharge;
  /** Set only for a subscription that opens on a trial. */
  trialEndsAtUtc: string | null;
  /** The plan has a trial this subscriber already had, so this signup starts paid. */
  trialAlreadyUsed?: boolean;
  /** Whether confirming will ask for a card even though nothing is due now. */
  requiresCardSetup: boolean;
  pendingAnnualPeriod: SubscriptionPreviewAnnualPeriod | null;
  /**
   * Spec 008: the whole periods a prepaid signup pays for now, after any stub. Its gross is part of
   * `subtotalMinor`; the rest is the stub from `periodStartUtc` to `periodEndUtc`. Absent when one
   * period is bought, and on servers that predate prepaying.
   */
  prepaid?: {
    periods: number;
    startUtc: string;
    endUtc: string;
    grossAmountMinor: number;
  } | null;
  /** Null unless the discount code applied is a platform campaign. */
  campaign: SubscriptionPreviewCampaign | null;
  /** Empty when nothing stands in the way of confirming. */
  blockers: SubscriptionPreviewBlocker[];
  /** The instant these figures were derived from. */
  quotedAtUtc: string;
  /**
   * The earliest instant this quote's proration could no longer hold. Null when nothing here is
   * prorated, because then no boundary changes the answer.
   */
  quoteValidUntilUtc: string | null;
}

/**
 * The verdict on one discount code, and the quote it produced.
 *
 * `Applied` is the only status whose quote carries the code; for every other status the quote is
 * the standard, undiscounted price, so the two can be read side by side. Statuses the server
 * distinguishes: `Applied`, `NotFound`, `NotStarted`, `Expired`, `NotApplicable`,
 * `AlreadyRedeemed`, `Unavailable`.
 */
export interface DiscountCodePreview {
  status: string;
  /** The same error code a confirming subscribe call would fail with. Null when applied. */
  reasonCode: string | null;
  message: string | null;
  quote: SubscriptionPurchasePreview;
}

export interface SubscribeToPlanRequest {
  /** The plan's stable code, not its planId — sending the id reads as "plan not found". */
  planCode: string;
  priceId: string;
  quantities: SubscriptionQuantity[];
  timeZoneId: string;
  discountCode?: string;
  /** Spec 008: periods paid upfront. Omitted means 1; capped by the price's maxPrepaidPeriods. */
  prepaidPeriods?: number;
  billingEmail?: string;
  billingName?: string;
  /**
   * Honoured only because this portal calls the API as the platform console acting on the
   * chosen organization's behalf. Omitted entirely for the tenant-wide scope, the same way plan
   * authoring omits it — an ordinary integrator's token already carries its own organization and
   * this field is silently ignored for it.
   */
  organizationId?: string;
}

export interface CancelSubscriptionRequest {
  subscriptionId: string;
  /** Default false — keeps granting until the paid period ends. True stops right away. */
  immediately: boolean;
  reason?: string;
  /** Honoured only for this portal acting as the platform console; see SubscribeToPlanRequest. */
  organizationId?: string;
}

/**
 * The server looks the target plan up by `planCode`, then requires `priceId` to belong to that
 * plan (mismatch is `subscription_price_not_found`) — despite what the integration guide says,
 * naming only the price is not enough; the plan the price sits on must be named too.
 */
export interface ChangeSubscriptionPlanRequest {
  planCode: string;
  priceId: string;
  quantities: SubscriptionQuantity[];
  /** Honoured only for this portal acting as the platform console; see SubscribeToPlanRequest. */
  organizationId?: string;
}

/** One side of a plan-change settlement — what a period costs, and how much of it this counts. */
export interface PlanChangeSettlementSide {
  grossAmountMinor: number;
  builtInDiscountMinor: number;
  promotionalDiscountMinor: number;
  taxAmountMinor: number;
  /** The whole period, tax included — undiminished by proration. */
  periodTotalMinor: number;
  /** The part of the period this settlement actually counts. */
  proratedValueMinor: number;
}

export interface PlanChangeSettlement {
  outgoing: PlanChangeSettlementSide;
  target: PlanChangeSettlementSide;
  creditConsumedMinor: number;
  netSettlementMinor: number;
  /**
   * The prepaid annual period's own settlement, alongside this one, when a change taken during a
   * calendar-aligned yearly subscription's opening stub settled the stub and the paid year
   * together. Undefined for every ordinary settlement, which is exactly one period.
   *
   * Only the *top-level* `creditConsumedMinor`/`netSettlementMinor` are the figures actually
   * charged — credit is spent once against the combination, never against either side alone — so
   * this nested settlement's own two fields describe the annual side's own contribution, for
   * display rather than for anything to add up into a second charge.
   */
  annual?: PlanChangeSettlement;
}

/**
 * What moving to another plan or price would cost or credit right now, without applying anything.
 *
 * Unlike {@link SubscriptionPurchasePreview}, nothing here is frozen ahead of time — a plan
 * change is priced fresh, immediately before it is applied, every time it runs. So this quote
 * holds only up to the clock: re-fetch it immediately before confirming rather than holding it.
 */
export interface SubscriptionPlanChangePreview {
  currencyCode: string;
  targetPlanCode: string;
  targetPlanName: string;
  targetPriceId: string;
  interval: string;
  intervalCount: number;
  quantities: SubscriptionQuantity[];
  /** What confirming this preview would charge now. Zero for a scheduled change. */
  chargeMinor: number;
  /**
   * Always zero. Deprecated — no change banks credit any more. Credit actually *spent* is
   * `settlement.creditConsumedMinor`, which is a different figure and always was.
   */
  creditBankedMinor: number;
  /**
   * When confirming would take effect. `Immediate` hands the plan over now and charges
   * `chargeMinor`; `NextRenewal` books it for `effectiveAtUtc` and charges nothing today.
   */
  timing: "Immediate" | "NextRenewal";
  /** Now, for an immediate change; the end of the paid period for a scheduled one. */
  effectiveAtUtc: string;
  settlement: PlanChangeSettlement;
  newPeriodStartUtc: string;
  newPeriodEndUtc: string;
  nextRenewalAmountMinor: number;
  blockers: SubscriptionPreviewBlocker[];
  quotedAtUtc: string;
}

/**
 * A single entitlement's live decision. Reading one is a check, not enforcement — two callers
 * both a unit under the limit can both read `allowed: true`, and only the usage call below tells
 * them apart. `used`/`remaining` are present only for a `Count` entitlement.
 */
export interface EntitlementDecision {
  key: string;
  allowed: boolean;
  reason: "Allowed" | "NoSubscription" | "SubscriptionNotActive" | "NotInPlan" | "LimitReached";
  limitKind: "Boolean" | "Count" | "Unlimited";
  limit: number | null;
  used?: number | null;
  remaining?: number | null;
  /** Use past `limit` is permitted and billed as overage, so `remaining` is not a stopping point. */
  overageAllowed?: boolean;
  unitLabel: string | null;
}

export interface EntitlementsSnapshot {
  hasSubscription: boolean;
  status?: SubscriptionStatus;
  planCode?: string;
  currentPeriodEndUtc?: string | null;
  trialEndsAtUtc?: string | null;
  quantities: SubscriptionQuantity[];
  entitlements: EntitlementDecision[];
  featuresJson: string | null;
}

export interface RecordUsageRequest {
  meterKey: string;
  quantity: number;
  /** Mandatory — at-least-once delivery makes a retried call a certainty, and it must not double-count. */
  idempotencyKey: string;
  /** Refuses and rolls back once the allowance is exhausted, but only for a meter with no overage. */
  enforce: boolean;
  /** Honoured only for this portal acting as the platform console; see SubscribeToPlanRequest. */
  organizationId?: string;
}

/**
 * One step of the immutable lifecycle trail kept for investigating a subscription.
 *
 * Deliberately thin: the server never returns an actor id or a payment id here, so this can be
 * shown to whoever is looking at the simulation without exposing who did it or linking straight
 * to a payment record. `operation`, `stage`, `outcome`, `source` and `failureKind` are free-form
 * strings owned by the server (worker-raised events use different values than API-raised ones),
 * not a closed set the client can validate against.
 */
export interface SubscriptionAuditEvent {
  eventId: string;
  operationId: string;
  correlationId: string;
  operation: string;
  stage: string;
  outcome: string;
  source: string;
  amountMinor: number | null;
  currencyCode: string | null;
  fromStatus: string | null;
  toStatus: string | null;
  errorCode: string | null;
  failureKind: string | null;
  attempt: number | null;
  occurredAtUtc: string;
}

export interface RecordUsageResult {
  /**
   * Set on a per-person row of `GET /api/subscription-usage/current` — one person's own share of
   * the organization's pool. Empty or absent on the organization's own row.
   */
  userId?: string;
  allowed: boolean;
  meterKey: string;
  unitLabel: string;
  periodKey: string;
  periodStartUtc: string;
  periodEndUtc: string;
  included: number;
  /** What each seat adds, when `included` is exactly this times `seats` (spec 013). Null otherwise. */
  includedPerSeat?: number | null;
  seats?: number | null;
  /** No allowance: Included, Remaining and Overage read 0 and Used is the only figure (spec 010). */
  unlimited?: boolean;
  used: number;
  remaining: number;
  overage: number;
  /** What the organization's standalone credits (spec 005) paid for in this window. */
  organizationCreditsConsumed?: number;
  /** What they could still spend, or null when no credit offer exists for the meter. */
  organizationCreditsRemaining?: number | null;
  replayed: boolean;
  /**
   * The use went past the meter's pace cap on a plan that reports rather than refuses. Set only
   * on a recording's answer — a read never carries it. Absent from servers that predate paces.
   */
  subLimitExceeded?: boolean;
  /** Every pace limit this recording went past, refusing or reporting. Empty on a read. */
  exceededSubLimits?: PlanMeterSubLimit[];
}

/**
 * A hypothetical slice of additional metered usage to price. Writes nothing and charges nothing —
 * see {@link UsageOveragePreviewResult}.
 */
/**
 * One meter's state as `GET /api/subscription-usage/current` reports it — the same body a record
 * call returns, so the two are read the same way. `allowed` and `replayed` describe a recording
 * and mean nothing on a read.
 */
export type MeterUsage = RecordUsageResult;

export interface PreviewUsageOverageRequest {
  meterKey: string;
  /** Cannot be zero or negative — a preview of no additional usage answers nothing. */
  additionalQuantity: number;
  /** Honoured only for this portal acting as the platform console; see SubscribeToPlanRequest. */
  organizationId?: string;
}

/** One charge, split the way an invoice line would be. All amounts are minor units. */
export interface UsageChargeAmounts {
  grossMinor: number;
  automaticDiscountMinor: number;
  netMinor: number;
  taxMinor: number;
  totalMinor: number;
}

/** One graduated tier band's slice of the additional usage. */
export interface UsageOverageTierAllocation {
  /**
   * The first overage unit this band covers, counted from the first overage unit of the whole
   * period — not from wherever the additional usage itself begins.
   */
  fromOverageQuantity: number;
  toOverageQuantity: number;
  units: number;
  unitAmountMinor: number;
  amountMinor: number;
}

export interface UsageOveragePreviewDiscount {
  automaticBasisPoints: number;
  /** Always false — a promotional discount code never reduces metered overage. */
  promotionalCodeApplied: boolean;
}

export interface UsageOveragePreviewTax {
  rateBasisPoints: number | null;
  mode: string;
}

/**
 * What a hypothetical slice of additional metered usage would cost, rated with the subscription's
 * own snapshotted terms and the same order of operations period-end usage rating uses — but
 * nothing here is recorded and nothing here is charged. Server-computed throughout; nothing here
 * should be recalculated in the browser.
 */
export interface UsageOveragePreviewResult {
  meterKey: string;
  unitLabel: string;
  currencyCode: string;
  periodKey: string;
  periodStartUtc: string;
  periodEndUtc: string;
  /** When this preview was computed. Usage recorded afterward can change the eventual invoice. */
  calculatedAtUtc: string;
  includedQuantity: number;
  currentUsage: number;
  currentOverage: number;
  additionalQuantity: number;
  projectedUsage: number;
  projectedOverage: number;
  currentCharge: UsageChargeAmounts;
  /** The difference between the projected and current charges — never rated on its own. */
  additionalCharge: UsageChargeAmounts;
  projectedPeriodCharge: UsageChargeAmounts;
  additionalTierBreakdown: UsageOverageTierAllocation[];
  discount: UsageOveragePreviewDiscount;
  tax: UsageOveragePreviewTax;
  writesUsage: boolean;
  chargesPayment: boolean;
  finalChargeDependsOnActualPeriodEndUsage: boolean;
}

/** One place on a user-wise subscription, and who holds it. */
export interface SubscriptionMember {
  subscriptionId: string;
  userId: string;
  /** 1-based. Null only on a release, which says who left rather than from where. */
  seatNumber: number | null;
  assignedAtUtc: string;
  releasedAtUtc: string | null;
}

/** A place the signed-in person holds, from `GET /api/subscriptions/mine`. */
export interface HeldPlace {
  subscriptionId: string;
  planCode: string;
  planName: string;
  status: string;
  seatNumber: number;
  currentPeriodEndUtc: string;
  cancelAtPeriodEnd: boolean;
}

export interface SubscriptionMembers {
  subscriptionId: string;
  /** How many places the subscription has — bought, or the ceiling on a flat price. */
  purchased: number;
  held: number;
  /** How many can be filled today — the smaller of bought and a scheduled decrease, less held. */
  available: number;
  /** How many places a scheduled decrease leaves, or null/absent when none is scheduled. */
  scheduledPlaces?: number | null;
  /** When the scheduled decrease takes effect. */
  scheduledAtUtc?: string | null;
  seats: SubscriptionMember[];
  /** Each place's usage in its current windows, one entry per place and meter. */
  usage?: PlaceUsage[];
}

/** One pace as the last recording left it. */
export interface PlaceSubLimit {
  window: string;
  windowCount: number;
  rolling: boolean;
  behaviour: string;
  quantity: number;
  used: number;
  remaining: number;
  exceeded: boolean;
  windowStartUtc: string;
  /** When a fixed window resets; null for a rolling one. */
  windowEndUtc: string | null;
}

/** One place's usage of one meter, from the usage projection. */
export interface PlaceUsage {
  seatNumber: number;
  /** Who holds the place now; empty when nobody does. */
  userId: string;
  meterKey: string;
  unitLabel: string;
  quantityScale: number;
  included: number;
  unlimited?: boolean;
  /** The place's, so it includes whatever an earlier holder spent in this window. */
  used: number;
  remaining: number;
  overage: number;
  periodEndUtc: string;
  updatedAtUtc: string;
  subLimits: PlaceSubLimit[];
}

export interface AssignMemberRequest {
  userIds: string[];
}

export interface SubscriptionMemberRefusal {
  userId: string;
  /** e.g. `subscription_member_limit_reached` — the same code a single assignment would fail with. */
  reasonCode: string;
  reason: string;
}

/**
 * What became of each name in one assignment call. A 200 whether or not anybody was refused: a
 * ten-name batch that seats two and refuses eight succeeded, and says so per person.
 */
export interface SubscriptionMemberAssignment {
  subscriptionId: string;
  assigned: SubscriptionMember[];
  refused: SubscriptionMemberRefusal[];
}

/** A meter's credits as this subscriber can buy them. See spec 002. */
export interface CreditPurchaseTerms {
  currencyCode: string;
  unitAmountMinor: number;
  /** The same figure formatted for the currency. */
  unitAmount: string;
  minQuantity: number;
  maxQuantity: number;
  expiryPolicy: "Periodic" | "CarryForward" | "Never";
  /** A fixed lifetime from purchase, or null when the policy alone decides. */
  expiresAfter?: { count: number; unit: "Hour" | "Day" | "Week" | "Month" | "Year" } | null;
  taxRateBasisPoints: number | null;
  taxMode: "Exclusive" | "Inclusive" | null;
}

/** `POST /api/subscriptions/{id}/credits/preview` and `POST /api/subscriptions/{id}/credits`. */
export interface CreditPurchaseRequest {
  organizationId?: string;
  meterKey: string;
  quantity: number;
  /** Null buys for the shared pool. */
  seatNumber?: number | null;
  discountCode?: string;
  /** Required to buy. A retry with the same key never charges twice. */
  idempotencyKey?: string;
}

export interface CreditQuote {
  meterKey: string;
  seatNumber: number | null;
  quantity: number;
  currencyCode: string;
  unitAmountMinor: number;
  grossMinor: number;
  discountMinor: number;
  netMinor: number;
  taxMinor: number;
  totalMinor: number;
  taxRateBasisPoints: number | null;
  taxMode: string | null;
  discountCode: string | null;
  expiryPolicy: "Periodic" | "CarryForward" | "Never";
  /** Set for credits that expire with the current usage window. */
  expiresAtUtc: string | null;
  /** "Checkout" when there is no saved card and the buyer pays at the provider's page (spec 003). */
  paymentPath?: "StoredCard" | "Checkout";
  /** The offer pack this quote is for, when one was named (spec 005). */
  packCode?: string | null;
}

export interface CreditGrant {
  grantId: string;
  meterKey: string;
  seatNumber: number | null;
  source: "Purchased" | "AdminGranted" | "Moved";
  quantity: number;
  remaining: number;
  expiryPolicy: "Periodic" | "CarryForward" | "Never";
  expiresAtUtc: string | null;
  status: "Active" | "Exhausted" | "Expired" | "Forfeited";
  grantedAtUtc: string;
  grantedByUserId: string;
  reason: string | null;
  purchaseId: string | null;
  sourceGrantId: string | null;
}

export interface CreditPurchase {
  purchaseId: string;
  status: "Pending" | "AwaitingPayment" | "Charged" | "Finalized" | "Failed" | "NeedsAttention";
  quote: CreditQuote;
  paymentId: string | null;
  /** Where to pay, while the purchase is AwaitingPayment. */
  checkoutUrl?: string | null;
  grant: CreditGrant | null;
  failureCode: string | null;
  failureReason: string | null;
  createdAtUtc: string;
  replayed: boolean;
}

export interface GrantCreditsRequest {
  organizationId?: string;
  meterKey: string;
  quantity: number;
  seatNumber?: number | null;
  reason: string;
}

/** `POST /api/organization-credits/preview` and `POST /api/organization-credits`. See spec 005. */
export interface OrganizationCreditPurchaseRequest {
  organizationId?: string;
  meterKey: string;
  /** Ignored when `packCode` is given: a pack's quantity is the pack's. */
  quantity: number;
  /** One of the offer's packs to buy instead of a free quantity. */
  packCode?: string;
  /** Which of the offer's prices to pay: an organization with no subscription has no currency of its own. */
  currencyCode: string;
  discountCode?: string;
  idempotencyKey?: string;
}

export interface OrganizationGrantCreditsRequest {
  organizationId?: string;
  meterKey: string;
  quantity: number;
  reason: string;
}

export interface MoveCreditsRequest {
  organizationId?: string;
  meterKey: string;
  quantity: number;
  /** Null takes from the shared pool. */
  fromSeatNumber?: number | null;
  /** Null gives to the shared pool. */
  toSeatNumber?: number | null;
}

export interface CreditMove {
  from: CreditGrant[];
  to: CreditGrant[];
}
