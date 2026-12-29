import { z } from "zod";
import { zod3Messages } from "@/lib/zod3-messages";
import {
  SUBSCRIPTION_DISPLAY_NAME_MAX_LENGTH,
  SUBSCRIPTION_FEATURES_JSON_MAX_LENGTH,
  SUBSCRIPTION_KEY_MAX_LENGTH,
  SUBSCRIPTION_PLAN_CODE_MAX_LENGTH,
  TENANT_WIDE_ORGANIZATION,
} from "../constants/subscription.constants";
import {
  defaultSubscriptionPriceFormValues,
  FLAT_FEE,
  subscriptionPriceFieldsSchema,
} from "./subscription-price.schema";
import {
  isWithinMagnitude,
  isWithinScale,
  METER_QUANTITY_MAX_SCALE,
} from "../utilities/meter-quantity";
import { MAX_PACE_LIMITS, spanHours } from "../utilities/pace-limits";
import { tSubscription } from "../utilities/subscription-i18n";
import { TAX_MODES } from "../utilities/subscription-tax";
import { FIXED_CREDIT_EXPIRY } from "../models/subscription-plan.model";
import {
  isRepresentableInMinorUnits,
  minorUnitExponent,
} from "../utilities/subscription-format";

// The checks without a message of their own carry zod 3's default one, so the builder reads the
// same after the zod 4 upgrade.

/**
 * A whole number, checked with Number.isInteger rather than .int(): zod 4's .int() also rejects
 * unsafe integers and skips the checks after it and the superRefines below; zod 3's did neither.
 */
const wholeNumber = (message: string = zod3Messages.integer) =>
  z.coerce.number<number>().refine(Number.isInteger, message);

/** A whole number from `min` to `max`, both included. */
const wholeNumberBetween = (min: number, max: number) =>
  wholeNumber().min(min, zod3Messages.numberMin(min)).max(max, zod3Messages.numberMax(max));

const METER_MAX_SCALE_KEY = "SUBSCRIPTION_PLAN_SCHEMA.METER_MAX_SCALE";

/** @param requiredMessage The "Enter a …" text, already translated for the field being checked. */
const key = (requiredMessage: string) =>
  z
    .string()
    .trim()
    .min(1, requiredMessage)
    .max(SUBSCRIPTION_KEY_MAX_LENGTH, zod3Messages.stringMax(SUBSCRIPTION_KEY_MAX_LENGTH));

const isJsonObject = (value: string): boolean => {
  try {
    return typeof JSON.parse(value) === "object" && JSON.parse(value) !== null;
  } catch {
    return false;
  }
};

const meterTierSchema = () =>
  z.object({
  upToQuantity: z.coerce.number<number>().positive(zod3Messages.numberPositive).optional(),
  /**
   * What one unit past the allowance costs, in the currency's own units.
   *
   * Minor units before this: the field asked for 5 and meant five centimes, so an author pricing
   * overage at five francs typed 5 and undercharged by a hundredfold. The API still carries
   * `unitAmountMinor`; the conversion happens on submit, where the currency is known.
   *
   * Zero is allowed and means exactly what it says — overage recorded, permitted, billed nothing.
   * Whether it was intended is the rate table's business, not this field's.
   */
  unitAmount: z.coerce.number<number>().min(0, tSubscription("SUBSCRIPTION_PLAN_SCHEMA.TIER_PRICE_NEGATIVE")),
});

const meterRateTableSchema = () =>
  z
  .object({
    currencyCode: z.string().trim().length(3, tSubscription("SUBSCRIPTION_PLAN_SCHEMA.CURRENCY_CODE_LENGTH")).toUpperCase(),
    tiers: z.array(meterTierSchema()).min(1, tSubscription("SUBSCRIPTION_PLAN_SCHEMA.ADD_TIER")),
  })
  .superRefine((table, context) => {
    // Mirrors the server's rule. Bands must ascend and only the last may be open-ended,
    // otherwise a quantity falls into two of them and the bill depends on which is read first.
    const bounded = table.tiers.slice(0, -1);

    if (bounded.some((tier) => tier.upToQuantity === undefined)) {
      context.addIssue({
        code: "custom",
        path: ["tiers"],
        message: tSubscription("SUBSCRIPTION_PLAN_SCHEMA.ONLY_LAST_BAND_UNBOUNDED"),
      });
    }

    const bounds = table.tiers
      .map((tier) => tier.upToQuantity)
      .filter((bound): bound is number => bound !== undefined);

    if (bounds.some((bound, index) => index > 0 && bound <= bounds[index - 1])) {
      context.addIssue({
        code: "custom",
        path: ["tiers"],
        message: tSubscription("SUBSCRIPTION_PLAN_SCHEMA.BANDS_ASCEND"),
      });
    }

    // Checked here rather than on the field, because how many decimals are allowed depends on the
    // currency chosen above it. Without this the amount is rounded on the way to minor units and
    // the author is never told: 0.005 CHF is charged as 0.01, and 100.5 JPY as 101.
    const exponent = minorUnitExponent(table.currencyCode);

    table.tiers.forEach((tier, index) => {
      if (isRepresentableInMinorUnits(tier.unitAmount, table.currencyCode)) {
        return;
      }

      context.addIssue({
        code: "custom",
        path: ["tiers", index, "unitAmount"],
        message:
          exponent === 0
            ? tSubscription("SUBSCRIPTION_PLAN_SCHEMA.NO_DECIMALS", { currency: table.currencyCode })
            : tSubscription("SUBSCRIPTION_PLAN_SCHEMA.MAX_DECIMALS", {
                currency: table.currencyCode,
                count: exponent,
              }),
      });
    });
  });

/** A cleared number input reports "", which coerces to 0 — a value nobody typed. */
const blankAsUndefined = <T extends z.ZodType>(schema: T) =>
  z.preprocess((value) => (value === "" || value === null ? undefined : value), schema);

/**
 * One pace: so much per window. Hour 0, Day 1, Week 2; Refuse 0, Report only 1.
 *
 * The quantity is optional here only so a row being typed into is a draft rather than a crash;
 * a row saved without one is refused at plan level.
 */
const subLimitSchema = () =>
  z.object({
  window: wholeNumberBetween(0, 2),
  count: wholeNumber().positive(tSubscription("SUBSCRIPTION_PLAN_SCHEMA.LIMIT_SPANS_WINDOW")).default(1),
  rolling: z.boolean().default(false),
  quantity: blankAsUndefined(
    z.coerce
      .number<number>()
      .positive(tSubscription("SUBSCRIPTION_PLAN_SCHEMA.LIMIT_ZERO"))
      .optional(),
  ),
  behaviour: wholeNumberBetween(0, 1).default(0),
});

const meterSchema = () =>
  z.object({
  meterKey: key(tSubscription("SUBSCRIPTION_PLAN_SCHEMA.ENTER_METER_KEY")),
  displayName: z
    .string()
    .trim()
    .min(1, tSubscription("SUBSCRIPTION_PLAN_SCHEMA.DISPLAY_NAME_REQUIRED"))
    .max(200, zod3Messages.stringMax(200)),
  unitLabel: key(tSubscription("SUBSCRIPTION_PLAN_SCHEMA.ENTER_UNIT_LABEL")),
  aggregation: wholeNumberBetween(0, 2),
  resetPolicy: wholeNumberBetween(0, 2).default(0),
  /**
   * Decimal places this meter accepts. Zero is whole units only, and is the default so that a
   * meter nobody opts in stays exactly as strict as it was before fractions existed.
   */
  quantityScale: wholeNumberBetween(0, METER_QUANTITY_MAX_SCALE).default(0),
  includedQuantity: z.coerce.number<number>().min(0, zod3Messages.numberMin(0)),
  carryForwardCap: z.coerce.number<number>().positive(zod3Messages.numberPositive).optional(),
  overageAllowed: z.boolean(),
  unlimited: z.boolean().default(false),
  /** The included amount is for each seat bought (spec 013). Ignored on a user-wise plan. */
  includedPerSeat: z.boolean().default(false),
  thresholdPercents: z.array(
    z
      .number()
      .refine(Number.isInteger, zod3Messages.integer)
      .min(1, zod3Messages.numberMin(1))
      .max(100, zod3Messages.numberMax(100)),
  ),
  rateTables: z.array(meterRateTableSchema()),
  /**
   * Every cap on how fast the allowance may be spent. Empty on every meter nobody opted in, which
   * keeps it capped by its period alone. The rules that span rows are checked at plan level,
   * beside the meter's scale.
   *
   * A refine, not .max(): zod 4's .max() stops at an oversized list without checking its rows or
   * running the plan's superRefine, so the builder would hide every other error; zod 3's did
   * neither.
   */
  subLimits: z
    .array(subLimitSchema())
    .refine(
      (limits) => limits.length <= MAX_PACE_LIMITS,
      tSubscription("SUBSCRIPTION_PLAN_SCHEMA.METER_MAX_LIMITS", { max: MAX_PACE_LIMITS }),
    )
    .default([]),
});

/**
 * Credits for one meter, as the builder edits them.
 *
 * A top-level list keyed by meter rather than a field on each meter, because the plan builder
 * sends a failed save to the step that owns the field, and meters belong to the pricing step while
 * credits have a step of their own. Merged into each meter's `topUp` on submit.
 *
 * Prices in the currency's own units, like the overage tiers, and converted on submit.
 */
// Checked in the credit's refinement, and only while the credits are on sale: paused terms keep a
// half-written row as it is, as the server does.
const meterCreditPriceSchema = z.object({
  currencyCode: z.string().trim().toUpperCase(),
  unitAmount: z.coerce.number<number>(),
});

const meterCreditSchema = () =>
  z
  .object({
    meterKey: key(tSubscription("SUBSCRIPTION_PLAN_SCHEMA.ENTER_METER")),
    enabled: z.boolean(),
    prices: z.array(meterCreditPriceSchema),
    minQuantity: wholeNumber(tSubscription("SUBSCRIPTION_PLAN_SCHEMA.CREDITS_WHOLE_NUMBERS"))
      .min(1, zod3Messages.numberMin(1))
      .default(1),
    maxQuantity: blankAsUndefined(
      wholeNumber(tSubscription("SUBSCRIPTION_PLAN_SCHEMA.CREDITS_WHOLE_NUMBERS"))
        .positive(zod3Messages.numberPositive)
        .optional(),
    ),
    /**
     * METER_RESET_POLICY, read for a grant: 0 ends with the window, 2 carries forward, 1 never
     * ends — or FIXED_CREDIT_EXPIRY (3), a form-only choice that sends Never plus a lifetime.
     */
    expiryPolicy: wholeNumberBetween(0, FIXED_CREDIT_EXPIRY).default(0),
    /** How long bought credits last, with FIXED_CREDIT_EXPIRY. Whole units, at least one. */
    expiresAfterCount: blankAsUndefined(
      wholeNumber().positive(zod3Messages.numberPositive).optional(),
    ),
    /** CREDIT_EXPIRY_UNIT. Days unless the author picks otherwise. */
    expiresAfterUnit: wholeNumberBetween(0, 4).default(1),
    taxPercent: blankAsUndefined(
      z.coerce
        .number<number>()
        .min(0, tSubscription("SUBSCRIPTION_PLAN_SCHEMA.TAX_NEGATIVE"))
        .max(100, tSubscription("SUBSCRIPTION_PLAN_SCHEMA.TAX_EXCEEDS"))
        .optional(),
    ),
    taxMode: z.enum(TAX_MODES).default("Exclusive"),
  })
  .superRefine((credit, context) => {
    // Paused credits are saved as they are: an author switching sales off must not be stopped by
    // a half-written price. The server applies the same rule.
    if (!credit.enabled) {
      return;
    }

    if (credit.prices.length === 0) {
      context.addIssue({
        code: "custom",
        path: ["prices"],
        message: tSubscription("SUBSCRIPTION_PLAN_SCHEMA.CREDIT_ADD_PRICE"),
      });
    }

    const currencies = credit.prices.map((price) => price.currencyCode);

    currencies.forEach((currency, index) => {
      if (currencies.indexOf(currency) !== index) {
        context.addIssue({
          code: "custom",
          path: ["prices", index, "currencyCode"],
          message: tSubscription("SUBSCRIPTION_PLAN_SCHEMA.CREDIT_ONE_PER_CURRENCY"),
        });
      }
    });

    credit.prices.forEach((price, index) => {
      if (price.currencyCode.length !== 3) {
        context.addIssue({
          code: "custom",
          path: ["prices", index, "currencyCode"],
          message: tSubscription("SUBSCRIPTION_PLAN_SCHEMA.CURRENCY_CODE_LENGTH"),
        });
      }

      if (!(price.unitAmount > 0)) {
        context.addIssue({
          code: "custom",
          path: ["prices", index, "unitAmount"],
          message: tSubscription("SUBSCRIPTION_PLAN_SCHEMA.CREDIT_MUST_COST"),
        });
      } else if (!isRepresentableInMinorUnits(price.unitAmount, price.currencyCode)) {
        context.addIssue({
          code: "custom",
          path: ["prices", index, "unitAmount"],
          message: tSubscription("SUBSCRIPTION_PLAN_SCHEMA.CREDIT_MAX_DECIMALS", {
            currency: price.currencyCode,
            count: minorUnitExponent(price.currencyCode),
          }),
        });
      }
    });

    if (credit.expiryPolicy === FIXED_CREDIT_EXPIRY && !credit.expiresAfterCount) {
      context.addIssue({
        code: "custom",
        path: ["expiresAfterCount"],
        message: tSubscription("SUBSCRIPTION_PLAN_SCHEMA.CREDIT_EXPIRY_COUNT"),
      });
    }

    // Required: it is what bounds one charge to a stored card.
    if (credit.maxQuantity === undefined || credit.maxQuantity < credit.minQuantity) {
      context.addIssue({
        code: "custom",
        path: ["maxQuantity"],
        message: tSubscription("SUBSCRIPTION_PLAN_SCHEMA.CREDIT_MAX_PURCHASE"),
      });
    }
  });

/**
 * One volume band, as the builder edits it.
 *
 * A percentage rather than the basis points the API carries: nobody authoring a price list thinks
 * in ten-thousandths, and 5 typed where 500 was meant is a 0.05% discount that looks plausible in
 * a table and is wrong by two orders of magnitude.
 */
const quantityDiscountTierSchema = () =>
  z.object({
  minimumQuantity: wholeNumber().positive(zod3Messages.numberPositive),
  maximumQuantity: wholeNumber().positive(zod3Messages.numberPositive).optional(),
  discountPercent: z.coerce
    .number<number>()
    .min(0, tSubscription("SUBSCRIPTION_PLAN_SCHEMA.DISCOUNT_NEGATIVE"))
    .max(100, tSubscription("SUBSCRIPTION_PLAN_SCHEMA.DISCOUNT_EXCEEDS")),
});

const quantityItemSchema = () =>
  z
  .object({
    itemKey: key(tSubscription("SUBSCRIPTION_PLAN_SCHEMA.ENTER_ITEM_KEY")),
    unitLabel: key(tSubscription("SUBSCRIPTION_PLAN_SCHEMA.ENTER_UNIT_LABEL")),
    minQuantity: wholeNumber().min(0, zod3Messages.numberMin(0)),
    maxQuantity: wholeNumber().positive(zod3Messages.numberPositive).optional(),
    defaultQuantity: wholeNumber().min(0, zod3Messages.numberMin(0)),
    /** The most a trialing subscription may hold. Blank: the trial covers the signup quantity. */
    trialMaxQuantity: blankAsUndefined(
      wholeNumber().positive(zod3Messages.numberPositive).optional(),
    ),
    quantityDiscountTiers: z.array(quantityDiscountTierSchema()).default([]),
    /** Which quantity is the seat count: a user-wise plan's people, or a per-seat meter's multiplier. */
    countsMembers: z.boolean().default(false),
  })
  .superRefine((item, context) => {
    if (item.maxQuantity !== undefined && item.maxQuantity < item.minQuantity) {
      context.addIssue({
        code: "custom",
        path: ["maxQuantity"],
        message: tSubscription("SUBSCRIPTION_PLAN_SCHEMA.MAXIMUM_BELOW_MINIMUM"),
      });
    }

    // The server's rule, said at the field rather than as one error for the whole plan.
    if (
      item.trialMaxQuantity !== undefined &&
      (item.trialMaxQuantity < item.minQuantity ||
        (item.maxQuantity !== undefined && item.trialMaxQuantity > item.maxQuantity))
    ) {
      context.addIssue({
        code: "custom",
        path: ["trialMaxQuantity"],
        message: tSubscription("SUBSCRIPTION_PLAN_SCHEMA.TRIAL_MAX_BETWEEN"),
      });
    }

    checkQuantityDiscountTiers(item, context);
  });

/**
 * The band rules, checked here rather than left to the server.
 *
 * The server refuses a gap, an overlap or a second open end with one error code for the whole
 * plan, which tells an author that something is wrong and nothing about where. These are the same
 * rules said per row, at the row that breaks them.
 */
const checkQuantityDiscountTiers = (
  item: {
    minQuantity: number;
    maxQuantity?: number;
    quantityDiscountTiers: { minimumQuantity: number; maximumQuantity?: number }[];
  },
  context: z.RefinementCtx,
) => {
  const tiers = item.quantityDiscountTiers;

  if (tiers.length === 0) {
    return;
  }

  const at = (index: number, field: string, message: string) =>
    context.addIssue({
      code: "custom",
      path: ["quantityDiscountTiers", index, field],
      message,
    });

  // One band is a single discount on everything, which the unit price already expresses.
  if (tiers.length < 2) {
    at(0, "maximumQuantity", tSubscription("SUBSCRIPTION_PLAN_SCHEMA.TIER_ADD_SECOND"));
  }

  if (tiers[0].minimumQuantity !== item.minQuantity) {
    at(0, "minimumQuantity", tSubscription("SUBSCRIPTION_PLAN_SCHEMA.TIER_FIRST_START", { start: item.minQuantity }));
  }

  tiers.forEach((tier, index) => {
    const isLast = index === tiers.length - 1;

    if (tier.maximumQuantity !== undefined && tier.maximumQuantity < tier.minimumQuantity) {
      at(index, "maximumQuantity", tSubscription("SUBSCRIPTION_PLAN_SCHEMA.TIER_ENDS_BELOW"));

      return;
    }

    if (!isLast && tier.maximumQuantity === undefined) {
      at(index, "maximumQuantity", tSubscription("SUBSCRIPTION_PLAN_SCHEMA.TIER_ONLY_FINAL_OPEN"));

      return;
    }

    // Contiguity in both directions at once: the next band starting anywhere but one past this
    // one is either a gap nothing prices or an overlap two bands claim.
    const next = tiers[index + 1];

    if (next && tier.maximumQuantity !== undefined) {
      const expected = tier.maximumQuantity + 1;

      if (next.minimumQuantity !== expected) {
        at(index + 1, "minimumQuantity", tSubscription("SUBSCRIPTION_PLAN_SCHEMA.TIER_NEXT_BEGIN", { start: expected }));
      }
    }

    if (!isLast) {
      return;
    }

    if (item.maxQuantity === undefined && tier.maximumQuantity !== undefined) {
      at(
        index,
        "maximumQuantity",
        tSubscription("SUBSCRIPTION_PLAN_SCHEMA.TIER_FINAL_OPEN"),
      );

      return;
    }

    if (item.maxQuantity !== undefined && tier.maximumQuantity !== item.maxQuantity) {
      at(index, "maximumQuantity", tSubscription("SUBSCRIPTION_PLAN_SCHEMA.TIER_FINAL_COVER", { max: item.maxQuantity }));
    }
  });
};

const entitlementSchema = () =>
  z
  .object({
    key: key(tSubscription("SUBSCRIPTION_PLAN_SCHEMA.ENTER_KEY")),
    limitKind: wholeNumberBetween(0, 2),
    // Not integer-only: a counted entitlement's limit is the allowance of the meter it draws
    // down, so it has to be able to hold whatever that meter can. Granularity is checked at plan
    // level, against that meter's own scale.
    limit: z.coerce.number<number>().min(0, zod3Messages.numberMin(0)).optional(),
    meterKey: z
      .string()
      .trim()
      .max(SUBSCRIPTION_KEY_MAX_LENGTH, zod3Messages.stringMax(SUBSCRIPTION_KEY_MAX_LENGTH))
      .optional(),
    unitLabel: z
      .string()
      .trim()
      .max(SUBSCRIPTION_KEY_MAX_LENGTH, zod3Messages.stringMax(SUBSCRIPTION_KEY_MAX_LENGTH))
      .optional(),
  })
  .refine(
    (entitlement) => entitlement.limitKind !== 1 || Boolean(entitlement.meterKey),
    {
      message: tSubscription("SUBSCRIPTION_PLAN_SCHEMA.ENTITLEMENT_NEEDS_METER"),
      path: ["meterKey"],
    },
  );

const trialGrantSchema = () =>
  z.object({
  meterKey: key(tSubscription("SUBSCRIPTION_PLAN_SCHEMA.ENTER_METER")),
  // Granularity is checked against the meter this grant replaces, at plan level, because that is
  // the only place the meter's own scale is in scope.
  includedQuantity: z.coerce.number<number>().min(0, zod3Messages.numberMin(0)),
});

/** What identifies a price to the server, so two rows that would collide can be caught here. */
const priceTerms = (price: z.infer<ReturnType<typeof subscriptionPriceFieldsSchema>>) =>
  `${price.currencyCode}|${price.interval}|${price.intervalCount}|${price.quantityItemKey}`;

/**
 * @param requirePrice
 * Whether the plan must carry at least one price. True when creating — a plan with no price
 * cannot be checked out, so finishing the builder without one produces something unusable. False
 * when editing, where prices already exist and are added separately.
 */
export const buildSubscriptionPlanSchema = ({ requirePrice }: { requirePrice: boolean }) =>
  z
    .object({
      code: z
        .string()
        .trim()
        .min(1, tSubscription("SUBSCRIPTION_PLAN_SCHEMA.PLAN_CODE_REQUIRED"))
        .max(
          SUBSCRIPTION_PLAN_CODE_MAX_LENGTH,
          zod3Messages.stringMax(SUBSCRIPTION_PLAN_CODE_MAX_LENGTH),
        )
        .regex(/^[a-z0-9_-]+$/, tSubscription("SUBSCRIPTION_PLAN_SCHEMA.PLAN_CODE_PATTERN")),
      displayName: z
        .string()
        .trim()
        .min(1, tSubscription("SUBSCRIPTION_PLAN_SCHEMA.DISPLAY_NAME_REQUIRED"))
        .max(
          SUBSCRIPTION_DISPLAY_NAME_MAX_LENGTH,
          zod3Messages.stringMax(SUBSCRIPTION_DISPLAY_NAME_MAX_LENGTH),
        ),
      description: z
        .string()
        .trim()
        .max(2000, zod3Messages.stringMax(2000))
        .optional()
        .or(z.literal("")),
      featuresJson: z
        .string()
        .trim()
        .max(
          SUBSCRIPTION_FEATURES_JSON_MAX_LENGTH,
          zod3Messages.stringMax(SUBSCRIPTION_FEATURES_JSON_MAX_LENGTH),
        )
        .optional()
        .or(z.literal("")),
      organizationId: z.string().min(1, tSubscription("SUBSCRIPTION_PLAN_SCHEMA.ORGANIZATION_REQUIRED")),
      // Who holds the subscription. Organization is what every plan before this meant.
      subscriberScope: z.enum(["Organization", "User"]).default("Organization"),
      // The console always authors through these two rather than the legacy trialDays — see the
      // cross-field checks below for what each duration kind requires.
      trialDurationKind: z.enum(["Days", "EndOfCalendarMonth", "AnniversaryMonths"]).optional(),
      trialDurationCount: z.preprocess(
        (value) => (value === "" ? undefined : value),
        wholeNumber().optional(),
      ),
      trialRequiresPaymentMethod: z.boolean(),
      oneTrialPerPlan: z.boolean(),
      requirePaymentMethodUpfront: z.boolean(),
      // Always in the form, whether or not any item has bands: a plan edited while the field
      // was absent came back from the server reset to BestDiscount, which changes what every
      // subscriber on it is charged.
      quantityDiscountCombinationPolicy: wholeNumberBetween(0, 2).default(0),
      usageInterval: wholeNumberBetween(0, 3),
      usageIntervalCount: wholeNumberBetween(1, 100),
      familyCode: z
        .string()
        .trim()
        .max(SUBSCRIPTION_KEY_MAX_LENGTH, zod3Messages.stringMax(SUBSCRIPTION_KEY_MAX_LENGTH))
        .optional()
        .or(z.literal("")),
      familyRank: z.preprocess(
        (value) => (value === "" ? undefined : value),
        wholeNumber().min(0, zod3Messages.numberMin(0)).optional(),
      ),
      quantityItems: z.array(quantityItemSchema()),
      meters: z.array(meterSchema()),
      entitlements: z.array(entitlementSchema()),
      trialGrants: z.array(trialGrantSchema()),
      meterCredits: z.array(meterCreditSchema()).default([]),
      /** Editing only: push changed credit terms to subscribers already on the plan. */
      applyCreditTermsToExistingSubscribers: z.boolean().default(false),
      /** Editing only: push the per-seat settings to subscribers already on the plan. */
      applyIncludedPerSeatToExistingSubscribers: z.boolean().default(false),
      prices: z.array(subscriptionPriceFieldsSchema()),
    })
    .superRefine((plan, context) => {
      if (plan.featuresJson && !isJsonObject(plan.featuresJson)) {
        context.addIssue({
          code: "custom",
          path: ["featuresJson"],
          message: tSubscription("SUBSCRIPTION_PLAN_SCHEMA.FEATURES_JSON"),
        });
      }

      // Mirrors the server's PlanDefinitionRequestValidator rules for trial duration exactly —
      // the two must agree, or an edit that passes here could still be rejected on save.
      if (plan.trialDurationKind === "Days" && plan.trialDurationCount === undefined) {
        context.addIssue({
          code: "custom",
          path: ["trialDurationCount"],
          message: tSubscription("SUBSCRIPTION_PLAN_SCHEMA.TRIAL_DAYS_REQUIRED"),
        });
      } else if (
        plan.trialDurationKind === "Days" &&
        (plan.trialDurationCount! < 1 || plan.trialDurationCount! > 365)
      ) {
        context.addIssue({
          code: "custom",
          path: ["trialDurationCount"],
          message: tSubscription("SUBSCRIPTION_PLAN_SCHEMA.TRIAL_DAYS_RANGE"),
        });
      }

      if (plan.trialDurationKind === "AnniversaryMonths" && plan.trialDurationCount === undefined) {
        context.addIssue({
          code: "custom",
          path: ["trialDurationCount"],
          message: tSubscription("SUBSCRIPTION_PLAN_SCHEMA.TRIAL_MONTHS_REQUIRED"),
        });
      } else if (
        plan.trialDurationKind === "AnniversaryMonths" &&
        (plan.trialDurationCount! < 1 || plan.trialDurationCount! > 12)
      ) {
        context.addIssue({
          code: "custom",
          path: ["trialDurationCount"],
          message: tSubscription("SUBSCRIPTION_PLAN_SCHEMA.TRIAL_MONTHS_RANGE"),
        });
      }

      if (plan.trialDurationKind === "EndOfCalendarMonth" && plan.trialDurationCount !== undefined) {
        context.addIssue({
          code: "custom",
          path: ["trialDurationCount"],
          message: tSubscription("SUBSCRIPTION_PLAN_SCHEMA.TRIAL_END_OF_MONTH_NO_COUNT"),
        });
      }

      if (Boolean(plan.familyCode) !== (plan.familyRank !== undefined)) {
        context.addIssue({
          code: "custom",
          path: [plan.familyCode ? "familyRank" : "familyCode"],
          message: tSubscription("SUBSCRIPTION_PLAN_SCHEMA.FAMILY_TOGETHER"),
        });
      }

      const meterKeys = new Set(plan.meters.map((meter) => meter.meterKey));

      // Credits name a meter the plan defines, once each: a second entry for one meter would leave
      // which terms apply to whichever the server read first.
      plan.meterCredits.forEach((credit, index) => {
        if (!meterKeys.has(credit.meterKey)) {
          context.addIssue({
            code: "custom",
            path: ["meterCredits", index, "meterKey"],
            message: tSubscription("SUBSCRIPTION_PLAN_SCHEMA.CREDIT_CHOOSE_METER"),
          });
        } else if (
          plan.meterCredits.findIndex((other) => other.meterKey === credit.meterKey) !== index
        ) {
          context.addIssue({
            code: "custom",
            path: ["meterCredits", index, "meterKey"],
            message: tSubscription("SUBSCRIPTION_PLAN_SCHEMA.CREDIT_METER_DUPLICATE"),
          });
        }
      });

      plan.meters.forEach((meter, index) => {
        // A cap is what stops a dormant subscription banking allowance forever, so it is
        // required rather than optional — and meaningless on a policy that does not roll.
        if (meter.resetPolicy === 2 && !meter.carryForwardCap) {
          context.addIssue({
            code: "custom",
            path: ["meters", index, "carryForwardCap"],
            message: tSubscription("SUBSCRIPTION_PLAN_SCHEMA.CARRY_FORWARD_REQUIRED"),
          });
        }

        if (meter.resetPolicy !== 2 && meter.carryForwardCap !== undefined) {
          context.addIssue({
            code: "custom",
            path: ["meters", index, "carryForwardCap"],
            message: tSubscription("SUBSCRIPTION_PLAN_SCHEMA.CARRY_FORWARD_ONLY"),
          });
        }

        // Every quantity the meter carries has to be one the meter can hold. Reported against the
        // field that is wrong rather than against the scale, so the author is taken to the number
        // they have to change.
        const holds = (value: number): boolean =>
          isWithinScale(value, meter.quantityScale) && isWithinMagnitude(value);

        const tooFine = meter.quantityScale === 0
          ? tSubscription("SUBSCRIPTION_PLAN_SCHEMA.WHOLE_NUMBERS_ONLY_SET_PLACES")
          : tSubscription(METER_MAX_SCALE_KEY, { count: meter.quantityScale });

        if (!holds(meter.includedQuantity)) {
          context.addIssue({
            code: "custom",
            path: ["meters", index, "includedQuantity"],
            message: tooFine,
          });
        }

        if (meter.carryForwardCap !== undefined && !holds(meter.carryForwardCap)) {
          context.addIssue({
            code: "custom",
            path: ["meters", index, "carryForwardCap"],
            message: tooFine,
          });
        }

        meter.rateTables.forEach((table, tableIndex) => {
          table.tiers.forEach((tier, tierIndex) => {
            if (tier.upToQuantity !== undefined && !holds(tier.upToQuantity)) {
              context.addIssue({
                code: "custom",
                path: ["meters", index, "rateTables", tableIndex, "tiers", tierIndex, "upToQuantity"],
                message: tooFine,
              });
            }
          });
        });

        checkPaceLimits(meter.subLimits, holds, tooFine, (path, message) =>
          context.addIssue({
            code: "custom",
            path: ["meters", index, "subLimits", ...path],
            message,
          }),
        );

        // Spec 010. The builder clears these when Unlimited is ticked; this catches a draft that
        // was edited around it, with the server's own refusal as the backstop.
        if (
          meter.unlimited &&
          (meter.includedQuantity > 0 ||
            meter.overageAllowed ||
            meter.rateTables.length > 0 ||
            meter.thresholdPercents.length > 0 ||
            meter.carryForwardCap !== undefined ||
            meter.resetPolicy === 1)
        ) {
          context.addIssue({
            code: "custom",
            path: ["meters", index, "unlimited"],
            message: tSubscription("SUBSCRIPTION_PLAN_SCHEMA.UNLIMITED_CONFLICT"),
          });
        }

        // Spec 013. The builder clears the setting when either is chosen; same backstop as above.
        if (meter.includedPerSeat && (meter.unlimited || meter.resetPolicy === 1)) {
          context.addIssue({
            code: "custom",
            path: ["meters", index, "includedPerSeat"],
            message: tSubscription("SUBSCRIPTION_PLAN_SCHEMA.PER_SEAT_CONFLICT"),
          });
        }

        if (meter.resetPolicy === 1 && (meter.overageAllowed || meter.rateTables.length > 0)) {
          context.addIssue({
            code: "custom",
            path: ["meters", index, "resetPolicy"],
            message:
              tSubscription("SUBSCRIPTION_PLAN_SCHEMA.LIFETIME_NO_OVERAGE"),
          });
        }
      });

      // Spec 013. Even a single quantity has to be marked, exactly as the server requires. A
      // user-wise plan never sends the setting, so there is nothing to check there.
      if (
        plan.subscriberScope !== "User" &&
        plan.meters.some((meter) => meter.includedPerSeat) &&
        plan.quantityItems.filter((item) => item.countsMembers).length !== 1
      ) {
        context.addIssue({
          code: "custom",
          path: ["quantityItems"],
          message: tSubscription("SUBSCRIPTION_PLAN_SCHEMA.MARK_SEAT_ITEM"),
        });
      }

      plan.entitlements.forEach((entitlement, index) => {
        if (entitlement.meterKey && !meterKeys.has(entitlement.meterKey)) {
          context.addIssue({
            code: "custom",
            path: ["entitlements", index, "meterKey"],
            message: tSubscription("SUBSCRIPTION_PLAN_SCHEMA.METER_NOT_DEFINED"),
          });
        }

        // Spec 010. Whether a counted entitlement needs a limit depends on its meter: required on
        // a metered allowance, forbidden on an unlimited one.
        const drawsOnUnlimited =
          entitlement.limitKind === 1 &&
          plan.meters.some((candidate) => candidate.meterKey === entitlement.meterKey && candidate.unlimited);

        if (entitlement.limitKind === 1 && (entitlement.limit === undefined) !== drawsOnUnlimited) {
          context.addIssue({
            code: "custom",
            path: ["entitlements", index, "limit"],
            message: tSubscription(
              drawsOnUnlimited
                ? "SUBSCRIPTION_PLAN_SCHEMA.ENTITLEMENT_UNLIMITED_NO_LIMIT"
                : "SUBSCRIPTION_PLAN_SCHEMA.ENTITLEMENT_NEEDS_LIMIT",
            ),
          });
        }

        if (entitlement.limit === undefined) {
          return;
        }

        // Held to the scale of the meter it draws down, because that is the balance it is compared
        // against. An entitlement naming no meter is a plain cap, so it is held only to the
        // platform maximum.
        const meter = plan.meters.find((candidate) => candidate.meterKey === entitlement.meterKey);
        const scale = meter?.quantityScale ?? METER_QUANTITY_MAX_SCALE;

        if (!isWithinScale(entitlement.limit, scale) || !isWithinMagnitude(entitlement.limit)) {
          context.addIssue({
            code: "custom",
            path: ["entitlements", index, "limit"],
            message:
              scale === 0
                ? tSubscription("SUBSCRIPTION_PLAN_SCHEMA.WHOLE_NUMBERS_ONLY")
                : tSubscription(METER_MAX_SCALE_KEY, { count: scale }),
          });
        }
      });

      plan.trialGrants.forEach((grant, index) => {
        if (!meterKeys.has(grant.meterKey)) {
          context.addIssue({
            code: "custom",
            path: ["trialGrants", index, "meterKey"],
            message: tSubscription("SUBSCRIPTION_PLAN_SCHEMA.METER_NOT_DEFINED"),
          });
        } else {
          // A grant replaces its meter's allowance, so it has to be a quantity that meter can hold.
          const meter = plan.meters.find((candidate) => candidate.meterKey === grant.meterKey);

          if (
            meter &&
            (!isWithinScale(grant.includedQuantity, meter.quantityScale) ||
              !isWithinMagnitude(grant.includedQuantity))
          ) {
            context.addIssue({
              code: "custom",
              path: ["trialGrants", index, "includedQuantity"],
              message:
                meter.quantityScale === 0
                  ? tSubscription("SUBSCRIPTION_PLAN_SCHEMA.WHOLE_NUMBERS_ONLY")
                  : tSubscription(METER_MAX_SCALE_KEY, { count: meter.quantityScale }),
            });
          }
        }
      });

      if (plan.subscriberScope === "User") {
        checkMemberQuantity(plan, context);
      }

      if (requirePrice && plan.prices.length === 0) {
        context.addIssue({
          code: "custom",
          path: ["prices"],
          message: tSubscription("SUBSCRIPTION_PLAN_SCHEMA.ADD_PRICE"),
        });
      }

      const itemKeys = new Set(plan.quantityItems.map((item) => item.itemKey));
      const seenTerms = new Set<string>();

      plan.prices.forEach((price, index) => {
        if (price.quantityItemKey !== FLAT_FEE && !itemKeys.has(price.quantityItemKey)) {
          context.addIssue({
            code: "custom",
            path: ["prices", index, "quantityItemKey"],
            message: tSubscription("SUBSCRIPTION_PLAN_SCHEMA.ITEM_NOT_DEFINED"),
          });
        }

        // The server rejects a second price with the same terms, and it is rejected after the plan
        // itself has been created — so catching it here is the difference between fixing a field
        // and being left with a half-priced plan.
        const terms = priceTerms(price);

        if (seenTerms.has(terms)) {
          context.addIssue({
            code: "custom",
            path: ["prices", index, "currencyCode"],
            message: tSubscription("SUBSCRIPTION_PLAN_SCHEMA.PRICE_DUPLICATE_TERMS"),
          });
        }

        seenTerms.add(terms);
      });
    });

/**
 * The two ways a user-wise plan can be authored so that nobody can ever be given a place on it.
 * The first mirrors the server's own refusal; the second the server discovers only when somebody
 * is being assigned, weeks later, by an administrator who cannot fix the plan.
 */
const checkMemberQuantity = (
  plan: {
    quantityItems: { itemKey: string; maxQuantity?: number; countsMembers: boolean }[];
    prices: { quantityItemKey: string }[];
  },
  context: z.RefinementCtx,
) => {
  const items = plan.quantityItems;

  if (items.length > 1 && items.filter((item) => item.countsMembers).length !== 1) {
    context.addIssue({
      code: "custom",
      path: ["quantityItems"],
      message: tSubscription("SUBSCRIPTION_PLAN_SCHEMA.MARK_COUNTING_ITEM"),
    });

    return;
  }

  // One item needs no mark; none at all is one person's plan and has nothing to derive.
  const countingIndex = items.length === 1 ? 0 : items.findIndex((item) => item.countsMembers);
  const counting = items[countingIndex];

  if (!counting || counting.maxQuantity !== undefined) {
    return;
  }

  // Priced per person, the quantity bought is the number of places. Priced flat, only the
  // maximum can be — and without one there is no number at all.
  if (plan.prices.some((price) => price.quantityItemKey !== counting.itemKey)) {
    context.addIssue({
      code: "custom",
      path: ["quantityItems", countingIndex, "maxQuantity"],
      message: tSubscription("SUBSCRIPTION_PLAN_SCHEMA.FLAT_NEEDS_MAXIMUM"),
    });
  }
};

/**
 * The pace rules, mirroring the server's so the form catches them first. Each row on its own
 * terms, then the two that only make sense across rows. Reported against the row an author has to
 * change: the later of two equal lengths, the longer of two that contradict.
 */
const checkPaceLimits = (
  limits: z.infer<ReturnType<typeof subLimitSchema>>[],
  holds: (value: number) => boolean,
  tooFine: string,
  report: (path: (string | number)[], message: string) => void,
) => {
  limits.forEach((limit, index) => {
    if (limit.quantity === undefined) {
      report([index, "quantity"], tSubscription("SUBSCRIPTION_PLAN_SCHEMA.LIMIT_ENTER_QUANTITY"));
    } else if (!holds(limit.quantity)) {
      report([index, "quantity"], tooFine);
    }

    // A fixed window only tiles a day evenly when its length divides one. Five does not: a fixed
    // five-hour window would leave one short block a day with nowhere consistent to start it.
    // Rolling has no such requirement — it has no start on the clock to tile from.
    if (!limit.rolling && limit.window === 0 && ![1, 2, 3, 4, 6, 8, 12, 24].includes(limit.count)) {
      report(
        [index, "count"],
        tSubscription("SUBSCRIPTION_PLAN_SCHEMA.LIMIT_HOURLY_DIVIDES_DAY"),
      );
    }
  });

  limits.forEach((limit, index) => {
    const earlier = limits.slice(0, index);

    // Two limits of the same length always have one making the other pointless.
    if (earlier.some((other) => spanHours(other) === spanHours(limit))) {
      report([index, "count"], tSubscription("SUBSCRIPTION_PLAN_SCHEMA.LIMIT_SAME_LENGTH"));

      return;
    }

    // A longer limit allowing no more than a shorter one leaves the shorter one unable to bite:
    // 1,000 an hour beside 500 a day is 500 a day.
    const contradicts = limits.some(
      (other) =>
        spanHours(other) < spanHours(limit) &&
        limit.quantity !== undefined &&
        other.quantity !== undefined &&
        limit.quantity <= other.quantity,
    );

    if (contradicts) {
      report(
        [index, "quantity"],
        tSubscription("SUBSCRIPTION_PLAN_SCHEMA.LIMIT_LONGER_ALLOW_MORE"),
      );
    }
  });
};

export const createSubscriptionPlanSchema = () =>
  buildSubscriptionPlanSchema({ requirePrice: true });

export type CreateSubscriptionPlanFormValues = z.infer<
  ReturnType<typeof createSubscriptionPlanSchema>
>;

export const defaultSubscriptionPlanFormValues: CreateSubscriptionPlanFormValues = {
  code: "",
  displayName: "",
  description: "",
  featuresJson: "",
  organizationId: TENANT_WIDE_ORGANIZATION,
  subscriberScope: "Organization",
  trialDurationKind: undefined,
  trialDurationCount: undefined,
  trialRequiresPaymentMethod: true,
  oneTrialPerPlan: true,
  // False, which is what every plan authored before this existed meant: nothing due today, so
  // nothing to collect.
  requirePaymentMethodUpfront: false,
  quantityDiscountCombinationPolicy: 0,
  usageInterval: 2,
  usageIntervalCount: 1,
  familyCode: "",
  familyRank: undefined,
  quantityItems: [],
  meters: [],
  entitlements: [],
  trialGrants: [],
  meterCredits: [],
  applyCreditTermsToExistingSubscribers: false,
  applyIncludedPerSeatToExistingSubscribers: false,
  // One empty row, not none: a plan needs a price, and an admin who never notices the section is
  // the one who ends up with a plan nobody can subscribe to.
  prices: [defaultSubscriptionPriceFormValues],
};
