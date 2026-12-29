import { describe, expect, it } from "vitest";
import { TENANT_WIDE_ORGANIZATION } from "../constants/subscription.constants";
import type { SubscriptionPlan } from "../models/subscription-plan.model";
import { createSubscriptionPlanSchema } from "../schemas/subscription-plan.schema";
import { planToFormValues, toCreatePlanRequest, toUpdatePlanRequest } from "./plan-form-mapping";

const storedPlan = (overrides: Partial<SubscriptionPlan> = {}): SubscriptionPlan => ({
  planId: "plan-1",
  code: "starter",
  displayName: "Starter",
  description: "For small teams",
  featuresJson: null,
  organizationId: "org-1",
  trialDays: 1,
  trialDurationKind: "Days",
  trialDurationCount: 1,
  trialRequiresPaymentMethod: true,
  version: 1,
  hasSubscribers: false,
  quantityItems: [
    {
      itemKey: "seat",
      unitLabel: "seat",
      minQuantity: 1,
      maxQuantity: 50,
      defaultQuantity: 1,
    },
  ],
  meters: [
    {
      meterKey: "ses-signatures",
      displayName: "Simple Signatures",
      unitLabel: "signature",
      aggregation: "Sum",
      resetPolicy: "Periodic",
      includedQuantity: 150,
      overageAllowed: true,
      thresholdPercents: [80, 100],
      rateTables: [
        {
          currencyCode: "EUR",
          tiers: [
            { upToQuantity: 1000, unitAmountMinor: 5 },
            { upToQuantity: null, unitAmountMinor: 3 },
          ],
        },
      ],
    },
  ],
  entitlements: [
    {
      key: "ses-signatures",
      limitKind: "Count",
      limit: 150,
      meterKey: "ses-signatures",
      unitLabel: "signature",
    },
  ],
  prices: [
    {
      priceId: "price-1",
      currencyCode: "EUR",
      unitAmountMinor: 300,
      interval: "Month",
      intervalCount: 1,
      quantityItemKey: null,
    },
  ],
  trialGrants: [{ meterKey: "ses-signatures", includedQuantity: 5 }],
  ...overrides,
});

describe("planToFormValues", () => {
  it("turns response enum names back into the numbers the form and request use", () => {
    const values = planToFormValues(storedPlan());

    expect(values.meters[0].aggregation).toBe(0);
    expect(values.meters[0].resetPolicy).toBe(0);
    expect(values.entitlements[0].limitKind).toBe(1);
  });

  it("round-trips the unlimited flag and reads an older plan without it as not unlimited (spec 010)", () => {
    const plan = storedPlan();
    plan.meters[0] = { ...plan.meters[0], unlimited: true, includedQuantity: 0, overageAllowed: false, rateTables: [], thresholdPercents: [] };

    const values = planToFormValues(plan);
    expect(values.meters[0].unlimited).toBe(true);
    expect(toUpdatePlanRequest(values).meters[0].unlimited).toBe(true);

    const legacy = storedPlan();
    delete legacy.meters[0].unlimited;
    expect(planToFormValues(legacy).meters[0].unlimited).toBe(false);
  });

  it("maps a never-reset response to the numeric request enum", () => {
    const plan = storedPlan();
    plan.meters[0] = {
      ...plan.meters[0],
      resetPolicy: "Never",
      overageAllowed: false,
      rateTables: [],
    };

    expect(planToFormValues(plan).meters[0].resetPolicy).toBe(1);
  });

  it("reads the normalized duration fields, not the legacy trialDays", () => {
    const values = planToFormValues(storedPlan());

    expect(values.trialDurationKind).toBe("Days");
    expect(values.trialDurationCount).toBe(1);
  });

  it("reopens an anniversary-months plan with its kind and count intact", () => {
    const values = planToFormValues(
      storedPlan({ trialDurationKind: "AnniversaryMonths", trialDurationCount: 2, trialDays: null }),
    );

    expect(values.trialDurationKind).toBe("AnniversaryMonths");
    expect(values.trialDurationCount).toBe(2);
  });

  it("reopens an end-of-calendar-month plan with no count", () => {
    const values = planToFormValues(
      storedPlan({ trialDurationKind: "EndOfCalendarMonth", trialDurationCount: null, trialDays: null }),
    );

    expect(values.trialDurationKind).toBe("EndOfCalendarMonth");
    expect(values.trialDurationCount).toBeUndefined();
  });

  it("reopens a plan with no trial as no trial", () => {
    const values = planToFormValues(
      storedPlan({ trialDurationKind: null, trialDurationCount: null, trialDays: null }),
    );

    expect(values.trialDurationKind).toBeUndefined();
    expect(values.trialDurationCount).toBeUndefined();
  });

  it("keeps trial grants, which an edit would otherwise drop", () => {
    expect(planToFormValues(storedPlan()).trialGrants).toEqual([
      { meterKey: "ses-signatures", includedQuantity: 5 },
    ]);
  });

  it("starts with no price rows, because saving does not touch existing prices", () => {
    expect(planToFormValues(storedPlan()).prices).toEqual([]);
  });

  it("reads a tenant-wide plan back as the sentinel the picker uses", () => {
    expect(planToFormValues(storedPlan({ organizationId: null })).organizationId).toBe(
      TENANT_WIDE_ORGANIZATION,
    );
  });

  it("carries an unbounded final tier across as undefined, not null", () => {
    const table = planToFormValues(storedPlan()).meters[0].rateTables[0];

    expect(table.tiers[1].upToQuantity).toBeUndefined();
  });

  it("produces a draft the create schema still accepts, apart from the price it now lacks", () => {
    const values = planToFormValues(storedPlan());
    const result = createSubscriptionPlanSchema().safeParse({
      ...values,
      prices: [
        {
          currencyCode: "EUR",
          amount: 3,
          interval: 2,
          intervalCount: 1,
          quantityItemKey: "seat",
        },
      ],
    });

    expect(result.success).toBe(true);
  });
});

describe("toUpdatePlanRequest", () => {
  it("pushes credit changes to existing subscribers only when the box is ticked", () => {
    const values = planToFormValues(storedPlan());

    expect(toUpdatePlanRequest(values, "org-1").applyCreditTermsToExistingSubscribers).toBe(false);
    expect(
      toUpdatePlanRequest({ ...values, applyCreditTermsToExistingSubscribers: true }, "org-1")
        .applyCreditTermsToExistingSubscribers,
    ).toBe(true);
  });

  it("names the plan's own organization so the server can find it", () => {
    const request = toUpdatePlanRequest(planToFormValues(storedPlan()), "org-1");

    expect(request.organizationId).toBe("org-1");
  });

  it("omits the organization for a tenant-wide plan", () => {
    const request = toUpdatePlanRequest(planToFormValues(storedPlan()), null);

    expect(request.organizationId).toBeUndefined();
  });

  it("sends the current duration fields, never the legacy trialDays", () => {
    const request = toUpdatePlanRequest(planToFormValues(storedPlan()), "org-1");

    expect(request.trialDurationKind).toBe("Days");
    expect(request.trialDurationCount).toBe(1);
    expect(request.trialDays).toBeUndefined();
  });

  it("sends no code, which the server takes from the stored plan", () => {
    const request = toUpdatePlanRequest(planToFormValues(storedPlan()), "org-1");

    expect(request).not.toHaveProperty("code");
  });

  it("round-trips a plan's terms unchanged when nothing was edited", () => {
    const request = toUpdatePlanRequest(planToFormValues(storedPlan()), "org-1");

    expect(request.displayName).toBe("Starter");
    expect(request.meters[0]).toMatchObject({
      meterKey: "ses-signatures",
      aggregation: 0,
      resetPolicy: 0,
      includedQuantity: 150,
      thresholdPercents: [80, 100],
    });
    expect(request.trialGrants).toEqual([{ meterKey: "ses-signatures", includedQuantity: 5 }]);
  });
});

describe("credit expiry", () => {
  const withCredits = (topUp: NonNullable<SubscriptionPlan["meters"][number]["topUp"]>) =>
    storedPlan({
      meters: storedPlan().meters.map((meter) => ({ ...meter, topUp })),
    });

  const terms = {
    enabled: true,
    unitPrices: [{ currencyCode: "EUR", unitAmountMinor: 10 }],
    minQuantity: 1,
    maxQuantity: 500,
    taxRateBasisPoints: null,
    taxMode: null,
  };

  it("reopens a fixed lifetime as the form's own fourth choice", () => {
    const values = planToFormValues(
      withCredits({ ...terms, expiryPolicy: "Never", expiresAfter: { count: 30, unit: "Day" } }),
    );

    expect(values.meterCredits[0]).toMatchObject({
      expiryPolicy: 3,
      expiresAfterCount: 30,
      expiresAfterUnit: 1,
    });
  });

  it("sends the fourth choice as a never-expiring grant capped by the lifetime", () => {
    const values = planToFormValues(
      withCredits({ ...terms, expiryPolicy: "Never", expiresAfter: { count: 6, unit: "Month" } }),
    );

    const request = toUpdatePlanRequest(values, "org-1");

    expect(request.meters[0].topUp).toMatchObject({
      expiryPolicy: 1,
      expiresAfter: { count: 6, unit: 3 },
    });
  });

  it("sends no lifetime for the three policies that need none", () => {
    const values = planToFormValues(withCredits({ ...terms, expiryPolicy: "CarryForward" }));

    const request = toUpdatePlanRequest(values, "org-1");

    expect(request.meters[0].topUp).toMatchObject({ expiryPolicy: 2 });
    expect(request.meters[0].topUp?.expiresAfter).toBeUndefined();
  });

  it("refuses the fourth choice without a length", () => {
    const values = planToFormValues(
      withCredits({ ...terms, expiryPolicy: "Never", expiresAfter: { count: 30, unit: "Day" } }),
    );
    values.meterCredits[0].expiresAfterCount = undefined;

    const result = createSubscriptionPlanSchema().safeParse(values);

    expect(result.success).toBe(false);
    expect(JSON.stringify(result.error?.issues)).toContain("expiresAfterCount");
  });
});

describe("trial maximum quantity", () => {
  const withTrialMaximum = (trialMaxQuantity?: number | null) =>
    storedPlan({
      quantityItems: [{ ...storedPlan().quantityItems[0], trialMaxQuantity }],
    });

  it("survives an edit round trip", () => {
    // An edit rewrites the whole plan: dropped here, every trial on it closes to added seats.
    const request = toUpdatePlanRequest(planToFormValues(withTrialMaximum(5)), "org-1");

    expect(request.quantityItems[0].trialMaxQuantity).toBe(5);
  });

  it("reopens a plan stored before the field existed as blank", () => {
    expect(planToFormValues(withTrialMaximum(undefined)).quantityItems[0].trialMaxQuantity)
      .toBeUndefined();
  });
});

describe("quantity discount bands", () => {
  const stored = (
    tiers?: { minimumQuantity: number; maximumQuantity: number | null; discountBasisPoints: number }[],
  ) =>
    storedPlan({
      quantityItems: [
        {
          itemKey: "user",
          unitLabel: "user",
          minQuantity: 1,
          maxQuantity: null,
          defaultQuantity: 1,
          ...(tiers ? { quantityDiscountTiers: tiers } : {}),
        },
      ],
    });

  it("reopens basis points as the percentages an author typed", () => {
    const values = planToFormValues(
      stored([
        { minimumQuantity: 1, maximumQuantity: 4, discountBasisPoints: 0 },
        { minimumQuantity: 5, maximumQuantity: 9, discountBasisPoints: 500 },
        { minimumQuantity: 10, maximumQuantity: null, discountBasisPoints: 2000 },
      ]),
    );

    expect(values.quantityItems[0].quantityDiscountTiers).toEqual([
      { minimumQuantity: 1, maximumQuantity: 4, discountPercent: 0 },
      { minimumQuantity: 5, maximumQuantity: 9, discountPercent: 5 },
      { minimumQuantity: 10, maximumQuantity: undefined, discountPercent: 20 },
    ]);
  });

  it("reopens a plan stored before bands existed with the control off", () => {
    expect(planToFormValues(stored()).quantityItems[0].quantityDiscountTiers).toEqual([]);
  });

  it("sends percentages back as basis points", () => {
    const request = toUpdatePlanRequest(
      planToFormValues(
        stored([
          { minimumQuantity: 1, maximumQuantity: 4, discountBasisPoints: 0 },
          { minimumQuantity: 5, maximumQuantity: 9, discountBasisPoints: 500 },
          { minimumQuantity: 10, maximumQuantity: null, discountBasisPoints: 1250 },
        ]),
      ),
      "org-1",
    );

    // The round trip is the half that makes editing work: stored, reopened, submitted again, the
    // numbers have to be the ones that were authored. Without it the server keeps the bands and
    // the builder reopens as though they were never there.
    expect(request.quantityItems[0].quantityDiscountTiers).toEqual([
      { minimumQuantity: 1, maximumQuantity: 4, discountBasisPoints: 0 },
      { minimumQuantity: 5, maximumQuantity: 9, discountBasisPoints: 500 },
      { minimumQuantity: 10, maximumQuantity: undefined, discountBasisPoints: 1250 },
    ]);
  });

  it("carries an edited percentage through as basis points", () => {
    const values = planToFormValues(
      stored([
        { minimumQuantity: 1, maximumQuantity: 4, discountBasisPoints: 0 },
        { minimumQuantity: 5, maximumQuantity: null, discountBasisPoints: 500 },
      ]),
    );

    values.quantityItems[0].quantityDiscountTiers[1].discountPercent = 6;

    const request = toUpdatePlanRequest(values, "org-1");

    expect(request.quantityItems[0].quantityDiscountTiers?.[1].discountBasisPoints).toBe(600);
  });

  it("omits the field entirely when no bands are authored", () => {
    const request = toUpdatePlanRequest(planToFormValues(stored()), "org-1");

    // Not an empty array: absent and empty mean the same thing to the API, and sending one makes
    // a plan that never had bands look like one whose bands were removed.
    expect(request.quantityItems[0].quantityDiscountTiers).toBeUndefined();
  });
});

describe("quantity discount combination policy", () => {
  it("reopens Stack as Stack and submits it unchanged", () => {
    // The bug this guards: the field was absent from the client entirely, so every edit submitted
    // nothing and the server reset the plan to BestDiscount. A plan authored to compound quietly
    // stopped compounding the first time anyone opened it in the builder.
    const values = planToFormValues(
      storedPlan({ quantityDiscountCombinationPolicy: "Stack" }),
    );

    expect(values.quantityDiscountCombinationPolicy).toBe(2);
    expect(toUpdatePlanRequest(values, "org-1").quantityDiscountCombinationPolicy).toBe(2);
  });

  it("reopens QuantityOnly as QuantityOnly", () => {
    const values = planToFormValues(
      storedPlan({ quantityDiscountCombinationPolicy: "QuantityOnly" }),
    );

    expect(values.quantityDiscountCombinationPolicy).toBe(1);
    expect(toUpdatePlanRequest(values, "org-1").quantityDiscountCombinationPolicy).toBe(1);
  });

  it("treats a plan stored before the policy existed as the safe default", () => {
    const values = planToFormValues(storedPlan());

    expect(values.quantityDiscountCombinationPolicy).toBe(0);
  });

  it("always sends a policy, so the server never defaults one", () => {
    const request = toUpdatePlanRequest(planToFormValues(storedPlan()), "org-1");

    expect(request.quantityDiscountCombinationPolicy).toBeDefined();
  });
});

describe("automatic price discounts", () => {
  it("reopens a duplicated price with its discount and combination intact", () => {
    // Duplicating exists so somebody can start from a plan they already sell. A duplicate that
    // dropped the 8% yearly discount would quietly author a different product.
    const values = planToFormValues(
      storedPlan({
        prices: [
          {
            priceId: "price-yearly",
            currencyCode: "CHF",
            unitAmountMinor: 100_000,
            interval: "Year",
            intervalCount: 1,
            quantityItemKey: null,
            automaticDiscountBasisPoints: 800,
            quantityDiscountCombination: "Additive",
          },
        ],
      }),
      { includePrices: true },
    );

    expect(values.prices[0].automaticDiscountPercent).toBe(8);
    expect(values.prices[0].quantityDiscountCombination).toBe("Additive");
  });

  it("reads a discounted price with no combination as the safe one", () => {
    // How the server calculates it, so a duplicate cannot start giving the volume band away too.
    const values = planToFormValues(
      storedPlan({
        prices: [
          {
            priceId: "price-yearly",
            currencyCode: "CHF",
            unitAmountMinor: 100_000,
            interval: "Year",
            intervalCount: 1,
            quantityItemKey: null,
            automaticDiscountBasisPoints: 800,
          },
        ],
      }),
      { includePrices: true },
    );

    expect(values.prices[0].quantityDiscountCombination).toBe("BestDiscount");
  });

  it("leaves an undiscounted price without one", () => {
    const values = planToFormValues(
      storedPlan({
        prices: [
          {
            priceId: "price-monthly",
            currencyCode: "CHF",
            unitAmountMinor: 10_000,
            interval: "Month",
            intervalCount: 1,
            quantityItemKey: null,
          },
        ],
      }),
      { includePrices: true },
    );

    expect(values.prices[0].automaticDiscountPercent).toBeUndefined();
  });
});

describe("requiring a card before activation", () => {
  it("survives the trip through the form and back onto an edit", () => {
    const values = planToFormValues(storedPlan({ requirePaymentMethodUpfront: true }));

    expect(values.requirePaymentMethodUpfront).toBe(true);
    expect(toUpdatePlanRequest(values).requirePaymentMethodUpfront).toBe(true);
  });

  /**
   * A plan stored before the setting existed answers with nothing at all. Reading that as "leave
   * it as it was" would turn an edit — or a duplicate — into a plan that suddenly demands a card.
   */
  it("reads an older plan that never had the field as off", () => {
    const values = planToFormValues(storedPlan());

    expect(values.requirePaymentMethodUpfront).toBe(false);
    expect(toUpdatePlanRequest(values).requirePaymentMethodUpfront).toBe(false);
  });
});

describe("one trial per plan", () => {
  it("survives the trip through the form and back onto an edit when switched off", () => {
    const values = planToFormValues(storedPlan({ oneTrialPerPlan: false }));

    expect(values.oneTrialPerPlan).toBe(false);
    expect(toUpdatePlanRequest(values).oneTrialPerPlan).toBe(false);
  });

  /**
   * Read as off, saving an edit of an older plan would quietly let every organization that already
   * had its trial take it again.
   */
  it("reads a plan from a server that never sent the field as on", () => {
    const values = planToFormValues(storedPlan());

    expect(values.oneTrialPerPlan).toBe(true);
    expect(toUpdatePlanRequest(values).oneTrialPerPlan).toBe(true);
  });
});

describe("a meter's decimal places", () => {
  /**
   * A plan stored before fractional quantities existed carries no scale at all, and has to reopen
   * as the whole-unit meter it has always been rather than as undefined — which the number input
   * would render as an empty field and the request would then omit.
   */
  it("reopens a plan stored without a scale as whole units", () => {
    const values = planToFormValues(storedPlan());

    expect(values.meters[0].quantityScale).toBe(0);
  });

  it("round trips a declared scale and the fractional allowance it permits", () => {
    const plan = storedPlan();
    plan.meters[0] = { ...plan.meters[0], quantityScale: 3, includedQuantity: 512.5 };

    const request = toUpdatePlanRequest(planToFormValues(plan), "org-1");

    expect(request.meters[0].quantityScale).toBe(3);
    expect(request.meters[0].includedQuantity).toBe(512.5);
  });

  /**
   * The cap was not reaching the server at all, in either direction — see the catalogue service's
   * own remarks. Pinned here because this mapping is the only client-side path it travels.
   */
  it("round trips a carry-forward cap", () => {
    const plan = storedPlan();
    plan.meters[0] = { ...plan.meters[0], resetPolicy: "CarryForward", carryForwardCap: 50 };

    const request = toUpdatePlanRequest(planToFormValues(plan), "org-1");

    expect(request.meters[0].carryForwardCap).toBe(50);
  });
});

describe("a plan sold to each person", () => {
  /**
   * An edit rewrites the whole plan from what the form holds, so anything the form fails to read
   * back is deleted by the next unrelated edit — a dropped mark leaves a plan nobody can be
   * assigned to, and a dropped pace leaves a meter uncapped.
   */
  it("reopens with its scope, its counting mark and every pace limit intact", () => {
    const plan = storedPlan({ subscriberScope: 1 });
    plan.quantityItems[0] = { ...plan.quantityItems[0], countsMembers: true };
    plan.meters[0] = {
      ...plan.meters[0],
      subLimits: [
        { window: "Hour", windowCount: 5, rolling: true, quantity: 1_000, behaviour: "Throttle" },
        { window: "Week", windowCount: 1, rolling: false, quantity: 20_000, behaviour: "Refuse" },
      ],
    };

    const values = planToFormValues(plan);
    const request = toUpdatePlanRequest(values, "org-1");

    expect(values.subscriberScope).toBe("User");
    expect(request.quantityItems[0].countsMembers).toBe(true);
    expect(request.meters[0].subLimits).toEqual([
      { window: 0, windowCount: 5, rolling: true, quantity: 1_000, behaviour: 1 },
      { window: 2, windowCount: 1, rolling: false, quantity: 20_000, behaviour: 0 },
    ]);
  });

  it("reopens a plan stored before any of this as organization-wise and uncapped", () => {
    const request = toUpdatePlanRequest(planToFormValues(storedPlan()), "org-1");

    expect(planToFormValues(storedPlan()).subscriberScope).toBe("Organization");
    expect(request.quantityItems[0].countsMembers).toBe(false);
    expect(request.meters[0].subLimits).toEqual([]);
  });

  it("sends the scope on create as the number the server binds", () => {
    const values = { ...planToFormValues(storedPlan()), subscriberScope: "User" as const };

    expect(toCreatePlanRequest(values).subscriberScope).toBe(1);
  });

  it("drops a counting mark left behind on a plan switched back to the organization", () => {
    const values = planToFormValues(storedPlan());
    values.quantityItems[0].countsMembers = true;

    expect(toUpdatePlanRequest(values, "org-1").quantityItems[0].countsMembers).toBe(false);
  });
});

describe("a meter included per seat (spec 013)", () => {
  const perSeatPlan = (overrides: Partial<SubscriptionPlan> = {}) => {
    const plan = storedPlan(overrides);
    plan.quantityItems[0] = { ...plan.quantityItems[0], countsMembers: true };
    plan.meters[0] = { ...plan.meters[0], includedPerSeat: true };
    return plan;
  };

  it("survives an unrelated edit, with the seat mark it depends on", () => {
    const request = toUpdatePlanRequest(planToFormValues(perSeatPlan()), "org-1");

    expect(request.meters[0].includedPerSeat).toBe(true);
    expect(request.quantityItems[0].countsMembers).toBe(true);
  });

  it("is never sent on a plan sold to each person", () => {
    const request = toUpdatePlanRequest(
      planToFormValues(perSeatPlan({ subscriberScope: 1 })),
      "org-1",
    );

    expect(request.meters[0].includedPerSeat).toBe(false);
  });

  it("reaches existing subscribers only when asked", () => {
    const values = planToFormValues(perSeatPlan());

    expect(toUpdatePlanRequest(values, "org-1").applyIncludedPerSeatToExistingSubscribers).toBe(false);
    expect(
      toUpdatePlanRequest({ ...values, applyIncludedPerSeatToExistingSubscribers: true }, "org-1")
        .applyIncludedPerSeatToExistingSubscribers,
    ).toBe(true);
  });
});
