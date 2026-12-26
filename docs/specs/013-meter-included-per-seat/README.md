# Spec 013: Included meter amount per seat

**Status:** Approved (2026-12-08)
**Date:** 2026-12-08

Requested by: SELISE Signature.

## Problem

A plan can be priced per seat, for example $10 per seat per month with 6 signatures included. The included amount on a meter (`PlanMeter.IncludedQuantity`) is one fixed number. A customer who buys 2 seats pays $20 but still gets 6 signatures, shared by the whole organization.

Signature wants the included amount to grow with the seats bought: 1 seat gives 6, 2 seats give 12, 3 seats give 18. The total is one shared pool for the organization. It does not matter who signs.

What exists today and why it is not enough:

- **Organization plan priced per seat:** the allowance ignores the seat count, so it stays at 6.
- **User plan:** every seat holder has their own counter with 6. 2 seats give 12 in total, but as 6 per person. One person cannot use the other's 6. Signature does not want this.

Who hurts: the plan author, who cannot express the plan; the customer, who pays for more seats and gets no more signatures; Signature, which cannot sell the plan it priced.

## Scope

### In

- A new per-meter setting, **included amount is per seat** (`IncludedPerSeat`). A plan author can switch it on for a meter on an organization plan that sells seats. Off by default, so every existing plan behaves as today.
- With it on, the meter's allowance for a window is `IncludedQuantity × seats`. Seats is the subscription's seat quantity: the quantity item with `CountsMembers = true`.
- **Seats added mid-period:** the full extra amount is available at once. The current window's frozen allowance is raised by `IncludedQuantity × added seats`. The prorated seat charge is unchanged.
- **Seats removed:** decreases already wait until the end of the paid period (`PendingQuantityChange`). The allowance drops only when the next window opens.
- **Carry-forward meters:** the carry-forward cap is also multiplied by seats.
- **Usage alerts:** when a seat increase raises the current window's allowance, alert levels the customer is now below are cleared, so they fire again at the right point.
- **Existing subscribers:** an opt-in switch on plan save, `ApplyIncludedPerSeatToExistingSubscribers`, pushes the setting to every live subscriber's copy of the plan, the same way credit terms and overage rates are pushed. It takes effect when each subscriber's next window opens. The current window is not changed.
- Plan API, plan validator, plan responses, meter terms response, console plan builder, usage views and invoices show the setting. The included amount is shown as a total with its breakdown, for example "12 included (6 × 2 seats)".

### Out

- Allowance per person. That already works with a User plan.
- Multiplying by any quantity other than the seat quantity.
- User plans (refused by the validator).
- Meters that never reset (refused by the validator).
- Unlimited meters (refused: there is no amount to multiply).
- Scaling the trial grant, overage tier boundaries or pace limits. All three stay fixed.
- New emails. Existing seat-change emails stay as they are.

## Domain Model

- `PlanMeter.IncludedPerSeat` (bool, default false). Absent on stored plans and subscription copies, so it deserializes to false and changes nothing.
- Copied onto the subscription's own plan copy with the rest of the meter terms, like every other meter term.
- `MeterAllowance.Base(subscription, meter)`:
  - trialing with a grant for the meter: the grant amount, unchanged (not multiplied);
  - `IncludedPerSeat` on: `IncludedQuantity × seats`;
  - otherwise: `IncludedQuantity`, as today.
- Carry-forward cap used when carrying into a window: `CarryForwardCap × seats` when `IncludedPerSeat` is on.
- Seats for a window that is opening are the seat quantity applied at that moment. A pending decrease is not counted until it is applied.
- On an applied seat increase, for each per-seat meter whose current window already has a counter: `LimitSnapshot += IncludedQuantity × added seats`, and every value in `NotifiedThresholds` that is now above `Balance / new allowance` is removed. A window with no counter yet needs nothing: it opens with the new seat count.
- A subscription timeline entry `IncludedPerSeatApplied` is written when the setting is pushed to an existing subscriber.

## API Contract

No new endpoints. Changes to existing shapes:

| Shape | Change |
|---|---|
| `PlanMeterRequest` | New `bool IncludedPerSeat` (default false). |
| `UpdatePlanRequest` | New `bool ApplyIncludedPerSeatToExistingSubscribers` (default false). Same behaviour as `ApplyCreditTermsToExistingSubscribers`. |
| Plan responses (`PlanResponse` meters) | New `bool IncludedPerSeat`. `IncludedQuantity` stays the per-seat amount. |
| `MeterTermsResponse` | New `bool IncludedPerSeat`, and `decimal? IncludedTotal` = `IncludedQuantity × seats` for this subscription (null when the flag is off). |
| Entitlement response | No new fields. The limit is the total (for example 12), so callers that read the limit need no change. |
| Usage read model / overage preview | Allowance is the total. |

Validation errors (plan create and update), each with its own error code:

- `IncludedPerSeat` on a User-scope plan.
- `IncludedPerSeat` on a plan with no `CountsMembers` quantity item.
- `IncludedPerSeat` on a meter with `ResetPolicy = Never`.
- `IncludedPerSeat` together with `Unlimited`.

## Authorization

Unchanged. Whoever may create or edit plans today may set the flag and the push switch. Customers do not set it.

## Edge Cases & Failure Modes

- **Seat increase waiting for payment:** the allowance is raised only when the increase is actually applied, at the same point the seat count changes, never at request time.
- **Seat increase in the same window twice:** each applied increase raises the snapshot by its own added seats. The result is the same as the window opening with the final seat count.
- **Seat increase raced with usage recording, or retried:** see Amendment 1. The raise is a compare-and-set on the seat count the window was frozen with, so running it twice changes nothing. It never overwrites `Balance`.
- **Raise lost after the seats were applied** (crash between the two writes): the next usage recording or entitlement read for that window sees the frozen seat count is below the subscription's and makes the same raise.
- **Seat decrease scheduled, then renewal:** the new window opens with the reduced seat count. Nothing in the old window changes.
- **Plan change to another plan:** the new plan's own setting applies from the change, which re-anchors the window as today.
- **Carry-forward after a seat increase:** what carries out of a window is computed from that window's raised snapshot, capped by `CarryForwardCap × seats` of the window it carries into.
- **Push to existing subscribers fails for some:** retried per subscriber by the propagation work type, like credit terms. Partial success leaves the others unchanged, never half-written.
- **Seat quantity 0:** allowance is 0. The plan's own minimum quantity normally prevents this.
- **Offline or invoice-billed subscriptions:** same rules. Nothing depends on how the seat is paid.

## Non-Functional Requirements

- One multiplication per allowance read. No extra database reads: the seat quantity is already on the subscription.
- A seat increase adds one counter update per per-seat meter in the open window.
- The push to existing subscribers uses the existing propagation work queue. No new throughput assumptions.

## Integrations

- **Signature:** keeps reading the total limit from the entitlement response. The signing gate needs no change. It may read `IncludedPerSeat` and `IncludedTotal` from the meter terms to show "6 signatures per seat" on pricing or billing screens.
- **Outbox / webhooks:** no new events. The existing quantity-changed event already fires on a seat change.
- **Emails:** none new.

## Acceptance Criteria

- **AC-1** Given an organization plan with a seat item and a monthly meter with 6 included and `IncludedPerSeat` on, when a customer subscribes with 2 seats, then the entitlement limit for the meter is 12.
- **AC-2** Given the same plan with `IncludedPerSeat` off, when a customer subscribes with 2 seats, then the limit is 6 (unchanged behaviour).
- **AC-3** Given a subscription with 1 seat that has used 5 of 6, when 1 seat is added and the increase is applied, then the limit is 12 at once and 7 remain.
- **AC-4** Given AC-3 where the 80% alert was already sent at 5 of 6, when usage later reaches 10 of 12, then the 80% alert is sent again.
- **AC-5** Given a subscription with 3 seats and a decrease to 1 seat scheduled, when the current window is still open, then the limit stays 18; when renewal opens the next window, then the limit is 6.
- **AC-6** Given a seat increase that is waiting for payment, when the payment has not succeeded, then the limit is unchanged.
- **AC-7** Given a carry-forward meter with 6 included, cap 10, per seat on and 2 seats, when the window closes with 0 used, then the next window carries 12 capped at 20, so it opens with 24.
- **AC-8** Given a trialing subscription with 5 seats and a trial grant of 3 on the meter, when the entitlement is read, then the limit is 3; after conversion it is 30.
- **AC-9** Given a meter with overage tiers and pace limits, when per seat is on, then tier boundaries and pace limits are the same as with it off.
- **AC-10** Given plan requests that set `IncludedPerSeat` on a User plan, on a plan without a seat item, on a never-reset meter, or together with `Unlimited`, when the plan is saved, then each is refused with its own validation error.
- **AC-11** Given a plan with live subscribers, when per seat is switched on and saved without the push switch, then existing subscribers keep the fixed amount and new subscribers get the per-seat amount.
- **AC-12** Given AC-11 saved with `ApplyIncludedPerSeatToExistingSubscribers`, then each live subscriber's current window is unchanged, the next window opens with `IncludedQuantity × seats`, and their timeline has an `IncludedPerSeatApplied` entry.
- **AC-13** Given a per-seat meter with 2 seats, when an invoice or usage view shows the included amount, then it reads "12 included (6 × 2 seats)".
- **AC-14** Given a per-seat subscription, when the meter terms are read, then `IncludedPerSeat` is true and `IncludedTotal` equals `IncludedQuantity × seats`; plan responses carry `IncludedPerSeat`.
- **AC-15** Given a stored plan and subscription written before this spec, when they are read, then `IncludedPerSeat` is false and every allowance is the same as before.

## Amendment 1 (2026-12-08, planning): how the raise is made safe

**Problem.** The approved text raised a running window with `$inc` on `LimitSnapshot`. A paid increase is applied by `PromoteAsync`, which the recovery sweep can also run, and a raise retried after a timeout would add the seats twice. An increment also cannot tell a window that opened before the meter was per seat, which must not be raised (decision 5), from one that should be.

**Design.**
- `SubscriptionUsageCounter.SeatsSnapshot` (`long?`): the seat count the window's allowance was frozen with. It is written together with `LimitSnapshot` when the window opens, and only on a per-seat meter. It is null on every other counter and on every counter written before this.
- Raise for a seat increase to `newSeats`: only where `SeatsSnapshot` is not null and below `newSeats`. One conditional update, filtered on `SeatsSnapshot == old` and an open window: `LimitSnapshot += IncludedQuantity × (newSeats − old)`, `SeatsSnapshot = newSeats`, and `NotifiedThresholds` set to the ones still crossed at the new allowance (the trial-conversion rule). A retry finds `SeatsSnapshot == newSeats` and does nothing.
- A window opened before the flag reached the subscription has `SeatsSnapshot` null, so it is never raised. That is decision 5 enforced by the data, not by a date check.
- Called right after the seat change is applied (`ApplyFreeIncreaseAsync`, `PromoteAsync`). It is also checked when usage is recorded or an entitlement is read, so a raise lost to a crash is repaired the next time the window is used.

## Amendment 2 (2026-12-08, step 4): pushing to existing subscribers

**Problem.** Two gaps showed up while building the push (decision 9):
1. Each subscription keeps its own copy of the plan's quantity items, made at signup. When a plan's seat item is ticked now (decision 15), existing subscribers' copies stay unticked, so their seat count is unknown and nothing would be multiplied.
2. A running window that has recorded nothing has no counter yet. It would open at the new per-seat total as soon as the flag reached the subscriber, which breaks decision 5 and AC-12.

**Decisions** (approved 2026-12-08):
- The push also marks the plan's seat item as `CountsMembers` on the subscriber's quantity items and on their plan copy, when the flag is on and the mark is missing.
- Before the flag changes on a subscriber, their running window is opened at the allowance it has under the old setting, with `SeatsSnapshot` empty. This is an insert-only write (`OpenWindowAsync`) that records no usage, so the ledger repair sweep still agrees. A window already open is left alone.

## Plan

One PR per step, each to `dev`, each with tests at the service seams. Every step leaves `dev` working: the flag does nothing until step 2, and nothing sets it except the API from step 1.

1. **Model, validation and API shapes.** `PlanMeter.IncludedPerSeat`; `PlanMeterRequest`; the catalogue copy and subscription snapshot carry it (`PlanCatalogueService`, `SubscriptionSnapshotBuilder`); the four validator rules in `PlanDefinitionRequestValidator`; `PlanResponse` and `MeterTermsResponse.IncludedPerSeat`. Covers AC-10, AC-15, and the plan-response part of AC-14.
2. **Allowance.** `MeterAllowance.Base` multiplies by the seat quantity (the `CountsMembers` item) outside a trial; the carry-forward cap multiplies too; the counter is opened with `SeatsSnapshot`; `MeterTermsResponse.IncludedTotal`. Covers AC-1, AC-2, AC-7, AC-8, AC-9 and the rest of AC-14.
3. **Seat increase raises the running window** (Amendment 1). The usage repository's conditional raise; one helper called from `ApplyFreeIncreaseAsync` and `PromoteAsync`; the repair check on recording and entitlement read; a usage projection refresh after a raise. Covers AC-3, AC-4, AC-5, AC-6.
4. **Push to existing subscribers.** `UpdatePlanRequest.ApplyIncludedPerSeatToExistingSubscribers`; a `PlanIncludedPerSeatPropagation` work type and handler, modelled on `PlanCreditTermsPropagationWorkHandler`; the timeline entry `IncludedPerSeatApplied`. Covers AC-11 and AC-12.
5. **Display, server side.** Invoice usage lines and the usage read model show "12 included (6 × 2 seats)". Covers AC-13 for invoices.
6. **Console client.** Plan builder: the per-seat switch on a meter (hidden or disabled where the validator would refuse it) and "Also apply to existing subscribers" on save; usage views show the breakdown. Covers AC-13 for screens.

## Deferred Decisions

None.

## Open Questions

None.

## Decisions log (/spec rounds, 2026-12-08)

Round 0:
- One shared total for the organization, not an amount per person.
- "Seat" means the quantity the customer buys on the plan, not the number of people assigned.
- Any meter of any plan, when the plan author switches it on.

Round 1:
1. Seat added mid-period: the full extra amount at once.
2. Multiplier: always the seat quantity (`CountsMembers` item). A plan without one cannot switch the setting on.
3. Carry-forward cap is multiplied by seats too.
4. Trial grant stays fixed.

Round 2:
5. Existing subscribers: from their next period.
6. User plans: refused by the validator.
7. Never-reset meters: refused by the validator.
8. Overage tier boundaries stay fixed.

Round 3:
9. Reaching existing subscribers: opt-in switch on save, like credit terms and overage rates.
10. No new emails; a timeline entry when pushed.
11. Invoices and usage views show the total with its breakdown.
12. Expose `IncludedPerSeat` (and the total) to callers such as Signature.

Round 4:
13. Usage alerts re-arm when a seat increase raises the allowance.
14. Pace limits stay fixed.

Round 5 (during step 1):
15. The seat item must be ticked (`CountsMembers`), even on a plan that sells only one quantity. Existing per-seat plans (Signature's) must tick it on their seat quantity before switching per seat on. The rest of the seat code treats a single unmarked quantity as the seat count; per seat deliberately does not.
