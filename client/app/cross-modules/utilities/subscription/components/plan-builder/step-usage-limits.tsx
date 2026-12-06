import { useT } from "@seliseblocks/genesis-os";
import { AlertTriangle } from "lucide-react";
import { useState } from "react";
import { useFieldArray, useFormContext, useWatch } from "react-hook-form";
import { Button } from "@/components/ui-kits/button/button";
import {
  FormControl,
  FormField,
  FormItem,
  FormLabel,
  FormMessage,
} from "@/components/ui-kits/form/form";
import { Input } from "@/components/ui-kits/input/input";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui-kits/select/select";
import { ENTITLEMENT_LIMIT_KIND_OPTIONS } from "../../constants/subscription.constants";
import { ENTITLEMENT_LIMIT_KIND_NAMES } from "../../models/subscription-plan.model";
import type { CreateSubscriptionPlanFormValues } from "../../schemas/subscription-plan.schema";
import { stepFor } from "../../utilities/meter-quantity";
import { describeEntitlementMeterMismatch } from "../../utilities/plan-consistency";
import { CardListItem, CardListShell } from "./card-list-shell";
import { StepHeading } from "./step-heading";

export const StepUsageLimits = () => {
  const { t } = useT("utilities.subscription.plan-builder");
  const { control, setValue } = useFormContext<CreateSubscriptionPlanFormValues>();
  const entitlements = useFieldArray({ control, name: "entitlements" });
  const meters = useWatch({ control, name: "meters" });
  // Watched rather than read off useFieldArray's `fields`: that array is a snapshot taken when
  // the list itself changes, so editing a card's own Kind would never reveal the fields that
  // depend on it.
  const entitlementValues = useWatch({ control, name: "entitlements" });
  const [limitOverrides, setLimitOverrides] = useState<Record<number, boolean>>({});

  return (
    <div className="space-y-6">
      <StepHeading
        eyebrow={t("STEP_USAGE_LIMITS.EYEBROW")}
        title={t("STEP_USAGE_LIMITS.TITLE")}
        description={t("STEP_USAGE_LIMITS.DESCRIPTION")}
      />

      <CardListShell
        addLabel={t("STEP_USAGE_LIMITS.ADD_LIMIT")}
        onAdd={() =>
          entitlements.append({
            key: "",
            limitKind: 0,
          })
        }
      >
        {entitlements.fields.map((field, index) => {
          const limitKind = entitlementValues?.[index]?.limitKind ?? field.limitKind;
          const draft = entitlementValues?.[index];
          const selectedMeter = (meters ?? []).find(
            (meter) => meter.meterKey && meter.meterKey === draft?.meterKey,
          );
          const limitIsOverridden =
            limitOverrides[index] ??
            (selectedMeter !== undefined && draft?.limit !== undefined &&
              draft.limit !== selectedMeter.includedQuantity);
          const mismatch = draft
            ? describeEntitlementMeterMismatch(
                {
                  limitKind: ENTITLEMENT_LIMIT_KIND_NAMES[draft.limitKind ?? 0],
                  limit: draft.limit ?? null,
                  meterKey: draft.meterKey ?? null,
                },
                (meters ?? []).map((meter) => ({
                  meterKey: meter.meterKey ?? "",
                  unitLabel: meter.unitLabel ?? "",
                  includedQuantity: meter.includedQuantity ?? 0,
                  overageAllowed: meter.overageAllowed ?? false,
                  unlimited: meter.unlimited ?? false,
                })),
              )
            : null;

          return (
            <CardListItem key={field.id} onRemove={() => entitlements.remove(index)}>
              <FormField
                control={control}
                name={`entitlements.${index}.key`}
                render={({ field: inputField }) => (
                  <FormItem>
                    <FormLabel className="text-xs">{t("STEP_USAGE_LIMITS.KEY")}</FormLabel>
                    <FormControl>
                      {/* eslint-disable-next-line no-restricted-syntax -- example value shown as a placeholder, not prose */}
                      <Input {...inputField} placeholder="advanced-reports" />
                    </FormControl>
                    <FormMessage />
                  </FormItem>
                )}
              />
              <FormField
                control={control}
                name={`entitlements.${index}.limitKind`}
                render={({ field: inputField }) => (
                  <FormItem>
                    <FormLabel className="text-xs">{t("STEP_USAGE_LIMITS.KIND")}</FormLabel>
                    <Select
                      value={String(inputField.value)}
                      onValueChange={(value) => {
                        const kind = Number(value);
                        inputField.onChange(kind);

                        // Only a counted entitlement carries these. Leaving them behind on a
                        // switch would submit a meter reference the plan may no longer define,
                        // which the server rejects outright.
                        if (kind !== 1) {
                          setValue(`entitlements.${index}.meterKey`, undefined);
                          setValue(`entitlements.${index}.limit`, undefined);
                        }
                      }}
                    >
                      <FormControl>
                        <SelectTrigger>
                          <SelectValue />
                        </SelectTrigger>
                      </FormControl>
                      <SelectContent>
                        {ENTITLEMENT_LIMIT_KIND_OPTIONS.map((option) => (
                          <SelectItem key={option.value} value={String(option.value)}>
                            {option.label}
                          </SelectItem>
                        ))}
                      </SelectContent>
                    </Select>
                    <FormMessage />
                  </FormItem>
                )}
              />

              {limitKind === 1 && (
                <>
                  <FormField
                    control={control}
                    name={`entitlements.${index}.meterKey`}
                    render={({ field: inputField }) => (
                      <FormItem>
                        <FormLabel className="text-xs">{t("STEP_USAGE_LIMITS.DRAWS_DOWN")}</FormLabel>
                        <Select
                          value={inputField.value ?? ""}
                          onValueChange={(meterKey) => {
                            inputField.onChange(meterKey);
                            const meter = (meters ?? []).find((item) => item.meterKey === meterKey);
                            // An unlimited meter has no allowance to inherit; the server refuses a
                            // limit on it (spec 010).
                            setValue(
                              `entitlements.${index}.limit`,
                              meter?.unlimited ? undefined : (meter?.includedQuantity ?? 0),
                              { shouldDirty: true },
                            );
                            setLimitOverrides((current) => ({ ...current, [index]: false }));
                          }}
                        >
                          <FormControl>
                            <SelectTrigger>
                              <SelectValue placeholder={t("STEP_USAGE_LIMITS.CHOOSE_METER")} />
                            </SelectTrigger>
                          </FormControl>
                          <SelectContent>
                            {(meters ?? [])
                              .filter((meter) => meter.meterKey)
                              .map((meter) => (
                                <SelectItem key={meter.meterKey} value={meter.meterKey}>
                                  {meter.displayName || meter.meterKey}
                                </SelectItem>
                              ))}
                          </SelectContent>
                        </Select>
                        <FormMessage />
                      </FormItem>
                    )}
                  />
                  <FormField
                    control={control}
                    name={`entitlements.${index}.limit`}
                    render={({ field: inputField }) => (
                      <FormItem>
                        <div className="flex items-center justify-between gap-2">
                          <FormLabel className="text-xs">
                            {selectedMeter && !limitIsOverridden
                              ? t("STEP_USAGE_LIMITS.LIMIT_INHERITED")
                              : t("STEP_USAGE_LIMITS.LIMIT")}
                          </FormLabel>
                          {selectedMeter && !selectedMeter.unlimited && (
                            <Button
                              type="button"
                              variant="ghost"
                              size="sm"
                              className="h-6 px-2 text-xs"
                              onClick={() => {
                                const override = !limitIsOverridden;
                                setLimitOverrides((current) => ({ ...current, [index]: override }));
                                if (!override) {
                                  setValue(`entitlements.${index}.limit`, selectedMeter.includedQuantity, {
                                    shouldDirty: true,
                                  });
                                }
                              }}
                            >
                              {limitIsOverridden
                                ? t("STEP_USAGE_LIMITS.USE_METER_ALLOWANCE")
                                : t("STEP_USAGE_LIMITS.OVERRIDE")}
                            </Button>
                          )}
                        </div>
                        <FormControl>
                          {/* Stepped to the granularity of the meter this draws down. Without it
                              the browser refuses a fractional allowance the meter itself permits —
                              including the one this form fills in on selecting that meter. */}
                          <Input
                            {...inputField}
                            value={selectedMeter?.unlimited ? "" : inputField.value}
                            placeholder={selectedMeter?.unlimited ? t("STEP_USAGE_LIMITS.UNLIMITED") : undefined}
                            type="number"
                            min={0}
                            step={stepFor(selectedMeter?.quantityScale ?? 0)}
                            disabled={selectedMeter !== undefined && (!limitIsOverridden || selectedMeter.unlimited)}
                          />
                        </FormControl>
                        <FormMessage />
                      </FormItem>
                    )}
                  />
                </>
              )}

              {/* A warning, not a validation error: permitting more than the meter includes is a
                  real configuration — the excess is simply billed as overage — so this says what
                  will happen rather than refusing to submit it. */}
              {mismatch && (
                <p className="flex items-start gap-1.5 text-xs text-warning-700">
                  <AlertTriangle className="mt-0.5 h-3.5 w-3.5 shrink-0" />
                  {mismatch}
                </p>
              )}
            </CardListItem>
          );
        })}
      </CardListShell>
    </div>
  );
};
