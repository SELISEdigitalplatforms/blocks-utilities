# Spec 010: Unlimited meter

**Status:** Approved (2026-12-01)
**Date:** 2026-12-01

Issue: SELISEdigitalplatforms/blocks-utilities#803 ([signature] Handle Unlimited Meter Usage).

## Problem

An enterprise customer buys a plan whose meter (for example "signature") has no included amount. They may use as much as they want. If there is a price, it is agreed in a contract outside this module. The module only has to count what they use and never stop them.

Today the only way to express this is "0 included, overage allowed, no rate table". That works mechanically but everything downstream reads it as a quota of zero that is permanently exceeded: the entitlement response reports limit 0 and remaining 0, the plan builder words it as "0 included", thresholds would fire on the first unit, and the usage rater logs a configuration gap for the missing rate table. There is no way to say "this meter has no limit" and have the module agree.

Who hurts: the plan author, who cannot express the plan; the integrating application (Signature), which cannot tell "unlimited" from "nothing left"; the enterprise customer, who could be blocked by a limit that does not exist.

## Scope

### In

- A meter can be marked **Unlimited** in place of an "Included per period" amount, by any plan author, through the plan API and the plan builder.
- An unlimited meter is counted per allowance period like any other meter, but usage on it is never refused for allowance, never billed as overage, never raises a threshold, and is reported as unlimited.
- Both organization-scoped and user-wise (per place) plans.
- Trials: a trial grant on an unlimited meter caps it during the trial; unlimited takes over on conversion.
- Pace limits (per hour or per day caps) on an unlimited meter, with Refuse behaviour only (the Throttle behaviour is rejected).
- Entitlement response, usage read model, roster report, overage preview, plan responses, console plan builder, console usage views and the simulation page all reflect the flag.
- Period close keeps writing its NoCharge usage invoice and usage-rated event for periods whose only usage is on unlimited meters.

### Out

- Invoicing or documenting usage of an unpriced unlimited meter. Period close produces nothing for it. See Deferred Decisions.
- A priced "unlimited" meter. Per-unit priced usage with no included amount is the existing zero-included, overage-allowed meter with a rate table and needs nothing from this spec.
- Any change to collection method, dunning or offline billing. An enterprise customer is created through the existing offline route and their base-fee invoices issue Unpaid each period as spec 007 defines.
- Migrating existing subscriptions or plan snapshots. They keep their terms until the plan is changed.
- Period-end usage summary notifications.
- Any change to the Signature application. It is verified on dev against a test plan before an enterprise customer is onboarded.
- A new permission. Plan authoring keeps its existing gate.

## Domain Model

- **PlanMeter** gains one boolean, **Unlimited**, false by default. Absent on every document written before this, so existing plans and snapshots deserialize unchanged. An unlimited meter stores included quantity zero.
- The flag is **copied verbatim into the plan snapshot** each subscription carries. A plan edit that sets or clears it creates a new plan version and reaches new subscriptions only; existing subscribers keep their snapshot until they change plan.
- The flag is **orthogonal to reset policy**. Periodic and CarryForward are allowed (CarryForward has nothing to carry but is not an error); Never (lifetime) is rejected in combination.
- **Invariants on an unlimited meter**, enforced at plan validation, each with its own error code in the existing `subscription_meter_*` naming:
  - included quantity is zero (a non-zero value is rejected, not ignored);
  - overage not allowed; no rate tables;
  - no threshold percentages;
  - no carry-forward cap;
  - no top-up (credit) terms;
  - reset policy is not Never;
  - every pace limit uses Refuse behaviour.
- **PlanEntitlement** of kind Count may name an unlimited meter. It must then carry no limit value. Its allowance is "none" for the subscription's lifetime on that plan.
- **Allowance** for an unlimited meter is "none" in the one shared allowance resolver that recording, the entitlement read, the usage read model, the overage preview and period close already share. A trial grant on the meter replaces "none" with the grant for the trial, as grants do on lifetime meters.
- **Usage counters and ledger** are unchanged. An unlimited meter opens a counter per allowance window and records every use. The counter's frozen limit snapshot is absent.
- **SubscriptionUsageCurrent** (the usage read model, one row per meter per period) gains the same boolean. Rows for an unlimited meter carry Used and report Included, Remaining and Overage as zero. (Build note, 2026-12-01: these three fields are non-nullable on the row, the usage response and the roster row, so "omitted" became "zero beside `unlimited: true`"; the entitlement response, whose Limit and Remaining are nullable, does omit them.)
- **SubscriptionUsageInvoice** is unchanged. A period whose only usage is on unlimited meters is stored in the existing NoCharge state with no lines.
- **Lifecycle**: a plan change away from a plan with an unlimited meter re-anchors the usage schedule as today; the new plan starts a fresh counter and nothing carries. A plan change onto such a plan likewise starts fresh.

## API Contract

No new endpoints. Changes to existing contracts:

| Verb | Route | Change |
|---|---|---|
| POST/PUT | plan definition (create, update, new version) | Meter request gains `unlimited` (boolean, default false). Validation errors above are returned as the existing 400 validation response. |
| GET | plan, plan version, plan catalogue | Meter response carries `unlimited`. Meter terms response carries `unlimited` and omits overage pricing for it. |
| GET | subscription (detail, mine) | Snapshot meter terms carry `unlimited`. |
| GET | entitlements | A Count entitlement whose meter is unlimited is returned with `limitKind: "Unlimited"`, `allowed: true`, `reason: "Allowed"`, `used` filled for the period, `limit` and `remaining` omitted, `overageAllowed: false`. |
| POST | usage (record) | A use on an unlimited meter is allowed; the response carries `unlimited: true` with Included, Remaining and Overage at zero. Pace limits still refuse with their existing error. Idempotency and release behave as today. |
| GET | usage current, usage mine | Rows for an unlimited meter carry `unlimited: true`, `used`, `remaining: 0`, `overage: 0`. |
| GET | usage overage preview | Unlimited meters are omitted from the preview. The response shape is unchanged. |
| GET | subscription roster report | Meter rows carry `unlimited`; `usedPercentOfQuota` stays null for them. |
| GET | published entitlement and usage read models | Carry the same marker as the responses above. |

## Authorization

- No new permission. Marking a meter Unlimited needs the existing plan-manage permission.
- Recording and reading usage on an unlimited meter use the existing subscription-usage permissions.
- Creating an enterprise subscription without a card uses the existing offline route and its `manage-offline` permission (spec 007).
- Tenant and organization boundaries are unchanged.

## Edge Cases & Failure Modes

- **Contradictory request** (`unlimited: true` with any of: non-zero included quantity, overage allowed, rate tables, thresholds, carry-forward cap, top-up terms, reset policy Never, a pace limit with overage behaviour) is rejected with a validation error naming the rule. Nothing is stored.
- **Count entitlement with a limit value** naming an unlimited meter is rejected.
- **Trial grant** on an unlimited meter caps the trial; a trial with no grant on that meter is unlimited during the trial too (the author chooses by adding or omitting the grant).
- **Pace limit reached** on an unlimited meter refuses the use with the existing pace-limit error, exactly as on any meter. A release returns the pace window to where it was.
- **Plan edit** setting or clearing the flag reaches new subscriptions only. Existing subscribers are unaffected until they change plan.
- **Plan change** mid-period, in either direction, starts a fresh counter at the change instant. Usage recorded under the unlimited plan never counts against a later cap.
- **Period close** with only unlimited usage writes a NoCharge usage invoice with no lines and the usage-rated event. The due sweep ignores it as it ignores NoCharge today. Closure stays idempotent.
- **Period close** with an unlimited meter and an ordinary metered meter rates the ordinary meter as today; the unlimited one produces no line.
- **Overflow** cannot occur in rating for an unlimited meter because it is skipped before pricing.
- **Concurrency** on recording is unchanged: counters and the ledger behave as for any meter.
- **Old documents**: a plan, snapshot or usage row without the field reads as not unlimited and behaves exactly as before the deploy.
- **Quantity magnitude**: the existing per-meter magnitude and scale limits apply unchanged.

## Non-Functional Requirements

- No new storage, index or background job. One boolean on three existing documents (plan meter, snapshot meter, usage read model row).
- Recording latency is unchanged; the allowance resolver short-circuits for an unlimited meter.
- Existing quantity magnitude limits are accepted as sufficient for enterprise volumes.
- Backward compatibility: every existing test for zero-included meters passes unchanged.

## Integrations

- **Signature application**: reads the entitlement response. It already handles `limitKind: "Unlimited"` for non-metered entitlements. Verify on dev with a test plan that it does not block when `remaining` is absent, before onboarding an enterprise customer.
- **Notifications**: no threshold events are raised for an unlimited meter, so the `subscription_usage_threshold` mail never fires for it. No new notification.
- **Published read models** (entitlements, usage): carry the marker. Consumers that infer "unlimited" from Included equals zero can switch to the marker; nothing forces them to.
- **Offline billing** (spec 007): unchanged. Base-fee invoices issue Unpaid per period; Klax records payments as today.
- **Reporting**: roster meter rows carry the marker.

## Acceptance Criteria

Plan authoring

- **AC-1** Given a plan request with a meter marked unlimited and included quantity zero, no overage, no rate tables, no thresholds, no carry cap, no top-up, reset policy Periodic, when the plan is created, then it is accepted and the stored meter and every plan response carry `unlimited: true`.
- **AC-2** Given a meter marked unlimited with a non-zero included quantity, when the plan is created, then it is rejected with the included-quantity rule's error code.
- **AC-3** Given a meter marked unlimited with overage allowed, or with a rate table, or with threshold percentages, or with a carry-forward cap, or with top-up terms, or with reset policy Never, or with a pace limit whose behaviour is not Refuse, when the plan is created, then each case is rejected with its own error code.
- **AC-4** Given a meter marked unlimited with a daily pace limit of Refuse behaviour, when the plan is created, then it is accepted.
- **AC-5** Given a Count entitlement with a limit value naming an unlimited meter, when the plan is created, then it is rejected. Given the same entitlement with no limit value, then it is accepted.
- **AC-6** Given a published plan, when a new version marks a meter unlimited, then subscriptions created after the version carry the flag in their snapshot and subscriptions created before it do not.

Usage recording and reading

- **AC-7** Given a subscription on a plan with an unlimited meter, when usage far exceeding any plausible allowance is recorded on it, then every call is allowed and the response carries `unlimited: true` with zero included, remaining and overage.
- **AC-8** Given the same subscription with a daily pace limit on the meter, when the day's cap is reached, then the next use is refused with the pace-limit error and a release restores the window.
- **AC-9** Given usage recorded on an unlimited meter, when entitlements are read, then the Count entitlement for that meter reports `limitKind: "Unlimited"`, `allowed: true`, `used` equal to the recorded total, and no `limit` or `remaining`.
- **AC-10** Given usage recorded on an unlimited meter, when usage current is read, then the row carries `unlimited: true`, the used total, no remaining and zero overage.
- **AC-11** Given a user-wise plan with an unlimited meter, when two places each record usage, then each place's row and entitlement report unlimited with its own used total.
- **AC-12** Given a trialing subscription with a trial grant on an unlimited meter, when usage reaches the grant, then the next use is refused for allowance; when the trial converts, then usage is unlimited.
- **AC-13** Given an unlimited meter, when usage crosses any percentage of zero, then no threshold event and no threshold mail are produced.

Period close and money

- **AC-14** Given a subscription with one unlimited meter and one ordinary metered meter with overage, when the period closes, then the usage invoice has one line for the ordinary meter and none for the unlimited one.
- **AC-15** Given a subscription whose only usage is on unlimited meters, when the period closes, then a NoCharge usage invoice with no lines and a usage-rated event exist, and the due sweep does not pick it up.
- **AC-16** Given an unlimited meter, when the overage preview is requested, then the meter is absent from the preview and the request does not fail for a missing rate table.
- **AC-17** Given an offline enterprise subscription with an unlimited meter, when it renews, then the base-fee invoice issues Unpaid as today and no usage document is produced.

Plan change

- **AC-18** Given usage above N recorded this period on an unlimited meter, when the subscription changes to a plan where the same meter is capped at N, then the capped plan starts a fresh counter and the next use is allowed.

Console

- **AC-19** Given the plan builder, when "Unlimited" is ticked beside "Included per period", then the amount field is cleared and disabled, and the overage checkbox, overage pricing, carry cap and threshold fields are hidden for that meter; the Allowance period selector stays visible.
- **AC-20** Given a plan with an unlimited meter, when the plan summary, consistency warnings, member plan text and simulation page render it, then they read "Unlimited" and never "0 included".
- **AC-21** Given "Included for subscription lifetime" is chosen for a meter, when the form renders, then "Unlimited" is not offered for that meter, and vice versa.

Compatibility

- **AC-22** Given the existing test suite, when the change is applied, then every test for zero-included meters passes unchanged.

## Deferred Decisions

| Decision | Fallback chosen now | Revisit trigger |
|---|---|---|
| Invoicing or documenting usage of an unpriced unlimited meter per period | Period close produces nothing for it; the NoCharge usage invoice is the only record | When the contract price is to be recorded in the module, or a customer asks for a usage statement |
| Period-end usage summary notification | None | Same as above |
| Signature app handling of an absent `remaining` | Verify on dev before onboarding | Any refusal observed in the app on a test plan |

## Open Questions

None.

## Testing Decisions

- Build note, 2026-12-01: the repository has no HTTP-level test seam (no WebApplicationFactory); its "integration" tests exercise repositories against MongoDB. The end-to-end seam chosen during review therefore does not exist, and the tests landed at the service seams below, which are the highest the codebase offers. A seam at the API is worth adding separately.
- Validator unit tests in the existing plan-definition validator test class, one per rejected combination and one passing case with a pace limit. Covers AC-1 to AC-5.
- Service-level tests: usage recording (AC-7), entitlement read (AC-9), period close with and without an ordinary meter beside the unlimited one (AC-14, AC-15). Trial grant (AC-12), threshold silence (AC-13), plan change (AC-18), seat scope (AC-11) and snapshot versioning (AC-6) are covered by the existing paths these tests share and were not given dedicated cases.
- Client: plan-form mapping round-trip for the flag; consistency helper wording; form visibility (AC-19 to AC-21).
- Prior art: SubscriptionUsageCurrentIntegrationTests, FractionalUsageQuantityIntegrationTests, PlanDefinitionRequestValidatorTests, EntitlementServiceTests, UsageRecordingServiceTests, SubscriptionUsageRatingProcessorTests.

## Decisions log (/spec rounds, 2026-12-01)

- Modeling: explicit boolean on the meter (option 1), not zero-plus-overage dressed up by the UI.
- Round 1: plan edits reach new subscriptions only; trial grants cap the meter; both subscriber scopes; no new permission.
- Round 2: entitlement reports LimitKind Unlimited with Used; separate boolean named `unlimited`; non-zero included quantity rejected; usage read model carries the marker.
- Round 3: Count entitlement may name an unlimited meter with no limit value (earlier draft rule withdrawn); plan change starts a fresh counter; period close still writes NoCharge and the rated event; pace limits allowed, Refuse only.
- Round 4: no notifications; roster rows carry the marker; backend first, app verified on dev; existing magnitude limits suffice.
- Round 5: top-up terms rejected at validation; overage preview omits the meter; form uses a checkbox beside the amount field.
