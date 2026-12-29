import { TENANT_WIDE_ORGANIZATION } from "../constants/subscription.constants";
import {
  BILLING_INTERVAL,
  CREDIT_EXPIRY_UNIT,
  ENTITLEMENT_LIMIT_KIND,
  FIXED_CREDIT_EXPIRY,
  METER_AGGREGATION,
  METER_RESET_POLICY,
  METER_SUB_LIMIT_BEHAVIOUR,
  SUBSCRIBER_SCOPE,
  USAGE_WINDOW,
  type CreateSubscriptionPlanRequest,
  type PlanPrice,
  type SubscriptionPlan,
  type UpdateSubscriptionPlanRequest,
} from "../models/subscription-plan.model";
import type { CreateSubscriptionPlanFormValues } from "../schemas/subscription-plan.schema";
import { defaultSubscriptionPlanFormValues } from "../schemas/subscription-plan.schema";
import type { CreateSubscriptionPriceFormValues } from "../schemas/subscription-price.schema";
import { FLAT_FEE } from "../schemas/subscription-price.schema";
import { toMajorUnits, toMinorUnits } from "./subscription-format";
import { fromBasisPoints, toBasisPoints } from "./subscription-tax";

/**
 * What a plan is made of, in the shape both creating and editing send. Everything the two have in
 * common lives here so an edit cannot quietly send a different body than a create.
 */
const toPlanDefinition = (values: CreateSubscriptionPlanFormValues) => ({
  displayName: values.displayName.trim(),
  description: values.description?.trim() || undefined,
  featuresJson: values.featuresJson?.trim() || undefined,
  // Always the current fields, never the legacy trialDays — the server rejects a request naming
  // both, and there is no reason for the console to ever author the legacy one.
  trialDurationKind: values.trialDurationKind,
  trialDurationCount: values.trialDurationCount,
  trialRequiresPaymentMethod: values.trialRequiresPaymentMethod,
  oneTrialPerPlan: values.oneTrialPerPlan,
  requirePaymentMethodUpfront: values.requirePaymentMethodUpfront,
  usageInterval: values.usageInterval,
  usageIntervalCount: values.usageIntervalCount,
  quantityDiscountCombinationPolicy: values.quantityDiscountCombinationPolicy,
  familyCode: values.familyCode?.trim() || undefined,
  familyRank: values.familyRank,
  quantityItems: values.quantityItems.map((item) => ({
    itemKey: item.itemKey.trim(),
    unitLabel: item.unitLabel.trim(),
    minQuantity: item.minQuantity,
    maxQuantity: item.maxQuantity,
    defaultQuantity: item.defaultQuantity,
    trialMaxQuantity: item.trialMaxQuantity,
    // Sent only where it means something — a user-wise plan, or a per-seat meter (spec 013) — so
    // a draft that no longer needs it leaves no stray mark behind on the stored plan.
    countsMembers:
      (values.subscriberScope === "User" || values.meters.some((meter) => meter.includedPerSeat)) &&
      item.countsMembers,
    // Omitted rather than sent empty: an empty array and an absent field mean the same thing to
    // the API, and sending one keeps a plan with no bands looking like a plan whose bands were
    // deleted.
    quantityDiscountTiers: item.quantityDiscountTiers?.length
      ? item.quantityDiscountTiers.map((tier) => ({
          minimumQuantity: tier.minimumQuantity,
          maximumQuantity: tier.maximumQuantity,
          // Percent in the form, basis points on the wire. Rounded because 5.005 is not a
          // discount anyone authored, and truncating it would quietly favour the merchant.
          discountBasisPoints: Math.round(tier.discountPercent * 100),
        }))
      : undefined,
  })),
  meters: values.meters.map((meter) => ({
    meterKey: meter.meterKey.trim(),
    displayName: meter.displayName.trim(),
    unitLabel: meter.unitLabel.trim(),
    aggregation: meter.aggregation,
    resetPolicy: meter.resetPolicy,
    quantityScale: meter.quantityScale,
    carryForwardCap: meter.carryForwardCap,
    includedQuantity: meter.includedQuantity,
    overageAllowed: meter.overageAllowed,
    unlimited: meter.unlimited,
    // The server refuses it on a user-wise plan, where every person already has the full amount.
    includedPerSeat: values.subscriberScope !== "User" && meter.includedPerSeat,
    thresholdPercents: meter.thresholdPercents,
    rateTables: meter.rateTables.map((table) => ({
      currencyCode: table.currencyCode,
      // The one place a tier price changes units. The form holds francs and the API wants
      // centimes, and the exponent belongs to the currency on the table rather than to the
      // amount — which is why this cannot be done on the field.
      tiers: table.tiers.map((tier) => ({
        upToQuantity: tier.upToQuantity,
        unitAmountMinor: toMinorUnits(tier.unitAmount, table.currencyCode),
      })),
    })),
    // The schema has already refused a row with no quantity, so every row here carries one.
    subLimits: meter.subLimits.map((limit) => ({
      window: limit.window,
      windowCount: limit.count,
      rolling: limit.rolling,
      quantity: limit.quantity ?? 0,
      behaviour: limit.behaviour,
    })),
    topUp: toTopUp(values.meterCredits.find((credit) => credit.meterKey === meter.meterKey)),
  })),
  entitlements: values.entitlements.map((entitlement) => ({
    key: entitlement.key.trim(),
    limitKind: entitlement.limitKind,
    limit: entitlement.limit,
    meterKey: entitlement.meterKey?.trim() || undefined,
    unitLabel: entitlement.unitLabel?.trim() || undefined,
  })),
  trialGrants: values.trialGrants.map((grant) => ({
    meterKey: grant.meterKey.trim(),
    includedQuantity: grant.includedQuantity,
  })),
});

/**
 * One meter's credit terms on the wire, or nothing for a meter whose credits were never set up.
 *
 * Credits authored for a meter since removed from the plan have no meter to land on and are
 * dropped here, which is what the author asked for by removing the meter.
 */
const toTopUp = (credit: CreateSubscriptionPlanFormValues["meterCredits"][number] | undefined) =>
  credit
    ? {
        enabled: credit.enabled,
        // A row with no currency yet can only be a paused draft's; there is no price to keep.
        unitPrices: credit.prices
          .filter((price) => price.currencyCode.length === 3)
          .map((price) => ({
            currencyCode: price.currencyCode,
            unitAmountMinor: toMinorUnits(price.unitAmount, price.currencyCode),
          })),
        minQuantity: credit.minQuantity,
        maxQuantity: credit.maxQuantity ?? 0,
        // "After a fixed time" is the form's own choice: on the wire it is a never-expiring grant
        // capped by a lifetime, which is what the server's earlier-end-wins rule makes of it.
        expiryPolicy:
          credit.expiryPolicy === FIXED_CREDIT_EXPIRY ? METER_RESET_POLICY.Never : credit.expiryPolicy,
        expiresAfter:
          credit.expiryPolicy === FIXED_CREDIT_EXPIRY && credit.expiresAfterCount
            ? { count: credit.expiresAfterCount, unit: credit.expiresAfterUnit }
            : undefined,
        // A mode only beside a rate, exactly as a price's tax is sent.
        taxRateBasisPoints: credit.taxPercent ? toBasisPoints(credit.taxPercent) : undefined,
        taxMode: credit.taxPercent ? credit.taxMode : undefined,
      }
    : undefined;

export const toCreatePlanRequest = (
  values: CreateSubscriptionPlanFormValues,
): CreateSubscriptionPlanRequest => ({
  code: values.code.trim(),
  organizationId:
    values.organizationId === TENANT_WIDE_ORGANIZATION ? undefined : values.organizationId,
  subscriberScope: SUBSCRIBER_SCOPE[values.subscriberScope],
  ...toPlanDefinition(values),
});

/**
 * @param organizationId
 * The plan's own organization, which the server needs to find it — it never moves the scope.
 */
export const toUpdatePlanRequest = (
  values: CreateSubscriptionPlanFormValues,
  organizationId: string | null,
): UpdateSubscriptionPlanRequest => ({
  organizationId: organizationId ?? undefined,
  ...toPlanDefinition(values),
  applyCreditTermsToExistingSubscribers: values.applyCreditTermsToExistingSubscribers === true,
  applyIncludedPerSeatToExistingSubscribers:
    values.applyIncludedPerSeatToExistingSubscribers === true,
});

/** Response enums arrive as names; the form and the request body both want the number. */
const aggregationValue = (name: string): number =>
  METER_AGGREGATION[name as keyof typeof METER_AGGREGATION] ?? METER_AGGREGATION.Sum;

const resetPolicyValue = (name?: string): number =>
  METER_RESET_POLICY[name as keyof typeof METER_RESET_POLICY] ?? METER_RESET_POLICY.Periodic;

const expiryUnitValue = (name?: string): number =>
  CREDIT_EXPIRY_UNIT[name as keyof typeof CREDIT_EXPIRY_UNIT] ?? CREDIT_EXPIRY_UNIT.Day;

const combinationPolicyValue = (name?: string): number =>
  name === "Stack" ? 2 : name === "QuantityOnly" ? 1 : 0;

const limitKindValue = (name: string): number =>
  ENTITLEMENT_LIMIT_KIND[name as keyof typeof ENTITLEMENT_LIMIT_KIND] ??
  ENTITLEMENT_LIMIT_KIND.Boolean;

/**
 * A stored plan as a builder draft.
 *
 * Prices start empty rather than loaded: the update endpoint does not touch prices, so the ones
 * the plan already has are left where they are and anything listed here is a new price to create.
 * Showing them as editable rows would promise an edit that cannot happen.
 *
 * Duplicating is the exception, and passes `includePrices`. There the prices are not the plan's
 * own — they are a starting point for a new plan's, tax configuration included, which is the whole
 * reason somebody duplicates rather than starts empty.
 */
export const planToFormValues = (
  plan: SubscriptionPlan,
  { includePrices = false }: { includePrices?: boolean } = {},
): CreateSubscriptionPlanFormValues => ({
  ...defaultSubscriptionPlanFormValues,
  code: plan.code,
  displayName: plan.displayName,
  description: plan.description ?? "",
  featuresJson: plan.featuresJson ?? "",
  organizationId: plan.organizationId ?? TENANT_WIDE_ORGANIZATION,
  subscriberScope: plan.subscriberScope === SUBSCRIBER_SCOPE.User ? "User" : "Organization",
  // Read from the server's normalized fields, not the legacy trialDays — a plan authored before
  // duration kinds existed still comes back with these populated (as "Days"), so this reopens
  // identically regardless of which format the plan was originally saved in.
  trialDurationKind: plan.trialDurationKind ?? undefined,
  trialDurationCount: plan.trialDurationCount ?? undefined,
  trialRequiresPaymentMethod: plan.trialRequiresPaymentMethod,
  // Absent from a server that predates the setting, which keeps one trial per plan.
  oneTrialPerPlan: plan.oneTrialPerPlan ?? true,
  // Defaulted here rather than in the schema, because a plan the server stored before this
  // existed answers with nothing at all — and reading that as "leave it as it was" would turn a
  // duplicate of an old plan into one that suddenly demands a card.
  requirePaymentMethodUpfront: plan.requirePaymentMethodUpfront ?? false,
  usageInterval: plan.usageInterval
    ? (BILLING_INTERVAL[plan.usageInterval] ?? BILLING_INTERVAL.Month)
    : BILLING_INTERVAL.Month,
  usageIntervalCount: plan.usageIntervalCount ?? 1,
  // Read back rather than defaulted. Without this an edit of a Stack plan submitted BestDiscount
  // and silently changed its pricing — the same shape of bug as dropping the bands themselves.
  quantityDiscountCombinationPolicy: combinationPolicyValue(
    plan.quantityDiscountCombinationPolicy,
  ),
  familyCode: plan.familyCode ?? "",
  familyRank: plan.familyRank ?? undefined,
  quantityItems: plan.quantityItems.map((item) => ({
    itemKey: item.itemKey,
    unitLabel: item.unitLabel,
    minQuantity: item.minQuantity,
    maxQuantity: item.maxQuantity ?? undefined,
    defaultQuantity: item.defaultQuantity,
    // Read back for the same reason as the mark below: an edit that dropped it would quietly close
    // every trial on the plan to added units.
    trialMaxQuantity: item.trialMaxQuantity ?? undefined,
    // Read back, not defaulted: an edit rewrites the whole plan, and a dropped mark is a plan
    // nobody can be assigned to.
    countsMembers: item.countsMembers ?? false,
    // Plans stored before bands existed have no field at all, and reopen with the control off
    // rather than with a row nobody authored.
    quantityDiscountTiers: (item.quantityDiscountTiers ?? []).map((tier) => ({
      minimumQuantity: tier.minimumQuantity,
      maximumQuantity: tier.maximumQuantity ?? undefined,
      discountPercent: tier.discountBasisPoints / 100,
    })),
  })),
  meters: plan.meters.map((meter) => ({
    meterKey: meter.meterKey,
    displayName: meter.displayName,
    unitLabel: meter.unitLabel,
    aggregation: aggregationValue(meter.aggregation),
    resetPolicy: resetPolicyValue(meter.resetPolicy),
    // A plan authored before fractions existed carries no scale, and reopens as whole units —
    // which is what it has always been.
    quantityScale: meter.quantityScale ?? 0,
    carryForwardCap: meter.carryForwardCap ?? undefined,
    includedQuantity: meter.includedQuantity,
    overageAllowed: meter.overageAllowed,
    unlimited: meter.unlimited ?? false,
    // Read back, not defaulted: a dropped setting would cut new subscribers to one seat's amount.
    includedPerSeat: meter.includedPerSeat ?? false,
    thresholdPercents: meter.thresholdPercents ?? [],
    rateTables: (meter.rateTables ?? []).map((table) => ({
      currencyCode: table.currencyCode,
      tiers: table.tiers.map((tier) => ({
        upToQuantity: tier.upToQuantity ?? undefined,
        // Back to the currency's own units, so a stored price reopens as the amount it was
        // authored as rather than as the integer it is stored as.
        unitAmount: toMajorUnits(tier.unitAmountMinor, table.currencyCode),
      })),
    })),
    // Read back in full, not defaulted: an edit rewrites the meter, and a limit the form did not
    // reopen would be deleted by the next edit of anything else on the plan.
    subLimits: (meter.subLimits ?? []).map((limit) => ({
      window: USAGE_WINDOW[limit.window] ?? USAGE_WINDOW.Hour,
      count: limit.windowCount ?? 1,
      rolling: limit.rolling ?? false,
      quantity: limit.quantity,
      behaviour: METER_SUB_LIMIT_BEHAVIOUR[limit.behaviour] ?? 0,
    })),
  })),
  entitlements: plan.entitlements.map((entitlement) => ({
    key: entitlement.key,
    limitKind: limitKindValue(entitlement.limitKind),
    limit: entitlement.limit ?? undefined,
    meterKey: entitlement.meterKey ?? undefined,
    unitLabel: entitlement.unitLabel ?? undefined,
  })),
  trialGrants: (plan.trialGrants ?? []).map((grant) => ({
    meterKey: grant.meterKey,
    includedQuantity: grant.includedQuantity,
  })),
  // Read back in full, paused ones included: an edit rewrites every meter, and terms the form did
  // not reopen would be deleted by the next edit of anything else on the plan.
  meterCredits: plan.meters
    .filter((meter) => meter.topUp)
    .map((meter) => ({
      meterKey: meter.meterKey,
      enabled: meter.topUp!.enabled,
      prices: meter.topUp!.unitPrices.map((price) => ({
        currencyCode: price.currencyCode,
        unitAmount: toMajorUnits(price.unitAmountMinor, price.currencyCode),
      })),
      minQuantity: meter.topUp!.minQuantity,
      maxQuantity: meter.topUp!.maxQuantity || undefined,
      expiryPolicy: meter.topUp!.expiresAfter
        ? FIXED_CREDIT_EXPIRY
        : resetPolicyValue(meter.topUp!.expiryPolicy),
      expiresAfterCount: meter.topUp!.expiresAfter?.count,
      expiresAfterUnit: expiryUnitValue(meter.topUp!.expiresAfter?.unit),
      taxPercent: meter.topUp!.taxRateBasisPoints
        ? fromBasisPoints(meter.topUp!.taxRateBasisPoints)
        : undefined,
      taxMode: meter.topUp!.taxMode ?? "Exclusive",
    })),
  prices: includePrices ? plan.prices.map(planPriceToFormValues) : [],
});

/**
 * One stored price as a draft row.
 *
 * The mode is read as exclusive when the price carries a rate without one, matching how the server
 * charges it: a duplicate that flipped a legacy price to inclusive would quietly cut its price by
 * the tax.
 */
const planPriceToFormValues = (price: PlanPrice): CreateSubscriptionPriceFormValues => ({
  currencyCode: price.currencyCode,
  amount: toMajorUnits(price.unitAmountMinor, price.currencyCode),
  interval: BILLING_INTERVAL[price.interval] ?? BILLING_INTERVAL.Month,
  intervalCount: price.intervalCount,
  // Absent means anniversary, which is both the server's default and what every price authored
  // before alignment existed was sold on. Reading it as anything else would silently re-anchor a
  // duplicated price onto a calendar its original never used.
  billingAlignment: price.billingAlignment ?? "Anniversary",
  calendarStubBasePriceId: price.calendarStubBasePriceId ?? undefined,
  // Absent means the conservative reading, the same one the server and the form both default to:
  // collect the year when the year starts.
  calendarAnnualChargeTiming: price.calendarAnnualChargeTiming ?? "AtBoundary",
  maxPrepaidPeriods: price.maxPrepaidPeriods ?? undefined,
  displayPriceNote: price.displayPriceNote ?? "",
  quantityItemKey: price.quantityItemKey ?? FLAT_FEE,
  taxPercent: price.taxRateBasisPoints
    ? fromBasisPoints(price.taxRateBasisPoints)
    : undefined,
  taxMode: price.taxMode === "Inclusive" ? "Inclusive" : "Exclusive",
  automaticDiscountPercent: price.automaticDiscountBasisPoints
    ? fromBasisPoints(price.automaticDiscountBasisPoints)
    : undefined,
  // Read as the better-of-the-two when a discounted price carries no combination, matching how the
  // server calculates it. A duplicate that flipped it to additive would give away the volume band
  // as well, on a price nobody meant to change.
  quantityDiscountCombination:
    price.quantityDiscountCombination === "Additive" ? "Additive" : "BestDiscount",
});
