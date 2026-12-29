import { useT } from "@seliseblocks/genesis-os";
import { CircleDollarSign, Coins, Gauge, Hourglass, Layers, ShieldCheck } from "lucide-react";
import { Badge } from "@/components/ui-kits/badge/badge";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui-kits/card/card";
import type {
  PlanMeterSubLimit,
  SubscriberScopeName,
  TrialDurationKindName,
} from "../models/subscription-plan.model";
import { describeCreditTerms, type CreditTermsSummary } from "../utilities/credit-terms-format";
import { describePace, describePlaces } from "../utilities/member-plan-format";
import { describeEntitlementMeterMismatch } from "../utilities/plan-consistency";
import {
  formatEntitlementLimit,
  formatMeterAllowance,
  formatPrice,
  formatTrialAllowance,
  perSeatText,
} from "../utilities/subscription-format";
import { tSubscription } from "../utilities/subscription-i18n";
import { describeQuantityBand } from "../utilities/quantity-discount-format";
import { describeTrialDuration, describeTrialSentence } from "../utilities/trial-duration-label";

export interface PlanSummaryData {
  displayName: string;
  code: string;
  organizationLabel: string;
  trialDurationKind: TrialDurationKindName | null;
  trialDurationCount: number | null;
  trialRequiresPaymentMethod: boolean;
  /** Absent reads as organization-wise, which is what every plan before this was. */
  subscriberScope?: SubscriberScopeName;
  quantityItems: {
    itemKey: string;
    unitLabel: string;
    defaultQuantity: number;
    maxQuantity: number | null;
    countsMembers?: boolean;
    /** Volume bands, when the item has any. Percentages are what an author authored. */
    quantityDiscountTiers?: {
      minimumQuantity: number;
      maximumQuantity: number | null;
      discountBasisPoints: number;
    }[];
  }[];
  meters: {
    meterKey: string;
    displayName: string;
    unitLabel: string;
    includedQuantity: number;
    resetPolicy?: number | string;
    carryForwardCap?: number | null;
    overageAllowed: boolean;
    unlimited?: boolean;
    includedPerSeat?: boolean;
    /** Drives whether overage is described as billed or given away. */
    rateTables?: { currencyCode: string }[];
    /** Every pace limit, as a stored plan reports them. Empty or absent when there are none. */
    subLimits?: PlanMeterSubLimit[];
  }[];
  entitlements: {
    key: string;
    limitKind: string;
    limit: number | null;
    unitLabel: string | null;
    /** The meter this draws down, so the summary can say when the two disagree. */
    meterKey: string | null;
  }[];
  prices: {
    currencyCode: string;
    unitAmountMinor: number;
    interval: string;
    intervalCount: number;
    quantityItemKey: string | null;
    /** Summarized by formatPrice, so a reviewer sees whether the amount includes tax. */
    taxRateBasisPoints?: number | null;
    taxMode?: string | null;
    /** Likewise: an automatic discount changes what the amount above will actually charge. */
    automaticDiscountBasisPoints?: number | null;
  }[];
  /** A meter's allowance for the length of the trial, replacing the plan's own. */
  trialGrants: { meterKey: string; includedQuantity: number }[];
  /**
   * Credits subscribers can buy on top of the allowance, one entry per meter that has terms.
   * Optional so a caller that predates credits keeps compiling and simply shows none.
   */
  credits?: CreditTermsSummary[];
}

/**
 * The plan in plain language, the way it will actually read to a subscriber. Shared by the
 * builder's Review step and the plan detail page so the two never drift into describing the same
 * plan two different ways.
 */
/*
 * Every list below is keyed by index on purpose. The obvious keys — meterKey, itemKey,
 * entitlement.key — are fields the author is still typing, so they are empty on a freshly added
 * row and collide across rows the moment there are two. Duplicate keys leave React's
 * reconciliation of the list undefined, which stranded a half-filled row in this card while the
 * Review step, mounted later from the same data, rendered correctly. These rows hold no state,
 * never reorder, and are pure projections of the array, so the index is both stable and unique.
 */
/**
 * What happens to a meter's allowance at the period boundary.
 *
 * A named function rather than a third inline ternary: there are three answers now, and the
 * carry-forward one has to state its ceiling to mean anything to whoever is reading the plan.
 */
const describeMeterReset = (meter: {
  resetPolicy?: number | string;
  carryForwardCap?: number | null;
  unitLabel?: string;
  includedPerSeat?: boolean;
}): string => {
  if (meter.resetPolicy === 1 || meter.resetPolicy === "Never") {
    return tSubscription("PLAN_SUMMARY_CARD.RESET_NEVER");
  }

  if (meter.resetPolicy === 2 || meter.resetPolicy === "CarryForward") {
    return meter.carryForwardCap
      ? perSeatText(
          tSubscription("PLAN_SUMMARY_CARD.RESET_ROLLOVER_CAPPED", {
            cap: meter.carryForwardCap,
            unit: meter.unitLabel ?? tSubscription("PLAN_SUMMARY_CARD.UNITS_FALLBACK"),
          }),
          meter,
        )
      : tSubscription("PLAN_SUMMARY_CARD.RESET_ROLLOVER");
  }

  return tSubscription("PLAN_SUMMARY_CARD.RESET_PERIODIC");
};

export const PlanSummaryCard = ({ plan }: { plan: PlanSummaryData }) => {
  const { t } = useT("utilities.subscription");
  const hasPricing = plan.quantityItems.length > 0 || plan.prices.length > 0;
  const hasUsage = plan.meters.length > 0;
  const hasEntitlements = plan.entitlements.length > 0;
  const trialLabel = describeTrialDuration(plan);
  const trialSentence = describeTrialSentence(plan);
  const placesSentence = plan.subscriberScope === "User" ? describePlaces(plan) : null;

  return (
    <Card className="rounded-xl">
      <CardHeader className="gap-2">
        <div className="flex flex-wrap items-center gap-2">
          <CardTitle>{plan.displayName || t("PLAN_SUMMARY_CARD.UNTITLED")}</CardTitle>
          {trialLabel ? <Badge variant="info">{trialLabel}</Badge> : null}
          {plan.subscriberScope === "User" ? <Badge variant="secondary">{t("PLAN_SUMMARY_CARD.PER_PERSON")}</Badge> : null}
        </div>
        <p className="text-xs text-muted-foreground">
          {plan.code || t("PLAN_SUMMARY_CARD.NO_CODE")} · {plan.organizationLabel}
        </p>
      </CardHeader>

      <CardContent className="space-y-4">
        {plan.prices.length > 0 && (
          <div className="flex flex-wrap gap-2">
            {plan.prices.map((price, index) => (
              <Badge key={index} variant="secondary" className="font-normal">
                {formatPrice(price)}
              </Badge>
            ))}
          </div>
        )}

        {/* The whole per-person shape in one line — where an author catches a wrong toggle. */}
        {placesSentence ? <p className="text-sm font-medium">{placesSentence}</p> : null}

        {trialSentence ? (
          <p className="text-sm text-muted-foreground">{trialSentence}</p>
        ) : null}

        {/* Only worth showing where there is something to measure: a trial on a plan with no
            meters changes nothing but when the first charge falls. */}
        {trialLabel && hasUsage ? (
          <div className="flex items-start gap-2 text-sm">
            <Hourglass className="mt-0.5 h-4 w-4 shrink-0 text-blocks-primary-600" />
            <div className="space-y-0.5">
              <p className="font-medium">{t("PLAN_SUMMARY_CARD.DURING_TRIAL")}</p>
              {plan.meters.map((meter, index) => (
                <p key={index}>
                  {meter.displayName}:{" "}
                  {meter.resetPolicy === 1 || meter.resetPolicy === "Never"
                    ? t("PLAN_SUMMARY_CARD.LIFETIME_ALLOWANCE", {
                        allowance: formatMeterAllowance(meter),
                      })
                    : formatTrialAllowance(
                        meter,
                        plan.trialGrants.find((grant) => grant.meterKey === meter.meterKey),
                      )}
                </p>
              ))}
            </div>
          </div>
        ) : null}

        {plan.quantityItems.length > 0 && (
          <div className="flex items-start gap-2 text-sm">
            <Layers className="mt-0.5 h-4 w-4 shrink-0 text-blocks-primary-600" />
            <div className="space-y-0.5">
              {plan.quantityItems.map((item, index) => (
                <div key={index} className="space-y-0.5">
                  <p>
                    {t("PLAN_SUMMARY_CARD.INCLUDED_BY_DEFAULT", {
                      count: item.defaultQuantity,
                      quantity: item.defaultQuantity.toLocaleString(),
                      unit: item.unitLabel,
                    })}
                    {/* The ceiling is part of what the plan sells — a buyer choosing between
                        tiers needs to see it, and it is the one quantity rule that refuses a
                        subscription outright rather than just costing more. */}
                    {item.maxQuantity === null
                      ? ""
                      : `, ${t("PLAN_SUMMARY_CARD.UP_TO", { max: item.maxQuantity.toLocaleString() })}`}
                  </p>
                  {/* Shown here because a band list is a pricing term, and one authored by hand
                      through the API used to be invisible on every screen that describes the
                      plan. */}
                  {item.quantityDiscountTiers?.length ? (
                    <ul className="text-muted-foreground">
                      {item.quantityDiscountTiers.map((tier, tierIndex) => (
                        <li key={tierIndex}>{describeQuantityBand(tier, item.unitLabel)}</li>
                      ))}
                    </ul>
                  ) : null}
                </div>
              ))}
            </div>
          </div>
        )}

        {hasUsage && (
          <div className="flex items-start gap-2 text-sm">
            <Gauge className="mt-0.5 h-4 w-4 shrink-0 text-blocks-primary-600" />
            <div className="space-y-0.5">
              {plan.meters.map((meter, index) => (
                <p key={index}>
                  <span className="font-medium">{meter.displayName}:</span>{" "}
                  {formatMeterAllowance(meter)} ·{" "}
                  {describeMeterReset(meter)}
                  {describePace(meter) ? ` · ${describePace(meter)}` : ""}
                </p>
              ))}
            </div>
          </div>
        )}

        {plan.credits?.length ? (
          <div className="flex items-start gap-2 text-sm">
            <Coins className="mt-0.5 h-4 w-4 shrink-0 text-blocks-primary-600" />
            <div className="space-y-0.5">
              <p className="font-medium">{t("PLAN_SUMMARY_CARD.EXTRA_CREDITS")}</p>
              {plan.credits.map((credit, index) => (
                <p key={index}>
                  <span className="font-medium">
                    {plan.meters.find((meter) => meter.meterKey === credit.meterKey)?.displayName ||
                      credit.meterKey ||
                      t("PLAN_SUMMARY_CARD.METER_NOT_CHOSEN")}
                    :
                  </span>{" "}
                  {describeCreditTerms(credit)}
                </p>
              ))}
            </div>
          </div>
        ) : null}

        {hasEntitlements && (
          <div className="flex items-start gap-2 text-sm">
            <ShieldCheck className="mt-0.5 h-4 w-4 shrink-0 text-blocks-primary-600" />
            <div className="space-y-0.5">
              {plan.entitlements.map((entitlement, index) => {
                const mismatch = describeEntitlementMeterMismatch(entitlement, plan.meters);

                return (
                  <div key={index}>
                    <p>
                      <span className="font-medium">{entitlement.key}:</span>{" "}
                      {formatEntitlementLimit(entitlement)}
                    </p>
                    {mismatch && <p className="text-xs text-warning-700">{mismatch}</p>}
                  </div>
                );
              })}
            </div>
          </div>
        )}

        {!hasPricing && !hasUsage && !hasEntitlements && (
          <div className="flex items-center gap-2 text-sm text-muted-foreground">
            <CircleDollarSign className="h-4 w-4 shrink-0" />
            {t("PLAN_SUMMARY_CARD.NOTHING_CONFIGURED")}
          </div>
        )}
      </CardContent>
    </Card>
  );
};
