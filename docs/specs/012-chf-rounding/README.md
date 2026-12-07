# Spec 012: CHF 0.50 rounding of the payable amount and of discounts

**Status:** Decided (2026-12-07), design in progress
**Date:** 2026-12-05

Issue: SELISEdigitalplatforms/blocks-utilities#854, points 6 and 7 of the review against Matti's reference invoice.

## Problem

Two rounding questions came out of comparing our invoice with the reference.

**1. The payable amount is not rounded to CHF 0.05.** Our invoice INV-2026-000205 ends on CHF 3'640.53. The review asks for the final payable amount rounded to the nearest CHF 0.05, with the rounding adjustment shown on its own line.

The invoice total is not computed by the invoice. It is copied from the payment: the issuer takes net, tax and total off the charge that the card provider actually took. Rounding only on the PDF would print CHF 3'640.55 for a card charged CHF 3'640.53. The invoice would then misstate the payment, and the refund, credit note and reconciliation paths would disagree with it.

So the rounding has to happen where the charge amount is decided, and the invoice then shows what was charged.

**2. Discounts are truncated, VAT is rounded.** A percentage discount is computed with integer division, so the fraction of a Rappen is dropped. VAT is rounded half away from zero. The reference shows the effect: 8% of CHF 59.35 is CHF 4.748, printed as -4.74 instead of -4.75. The customer pays up to CHF 0.01 more per discount than a rounded calculation would give.

## Scope

### In

- One rounding rule for the payable amount of every CHF charge: nearest 0.50, halves away from zero.
- A `RoundingAdjustmentMinor` amount carried from the charge to the payment and to the document, printed as "Rounding" between VAT and the total when it is not zero.
- CHF discounts rounded to 0.50, halves away from zero, instead of truncated, in `ApplyDiscount` and `BuiltInDiscountCalculator.DiscountOn`.

### Out

- Currencies other than CHF. They keep exact amounts.
- Re-issuing documents that already exist.

## Where the amount is decided

These are the places that produce a charge or a payable amount today and would each need the rule:

| Path | File |
|---|---|
| Opening charge and stub | `SubscriptionAmountCalculator.FirstPeriodCharge` |
| Renewal | `SubscriptionAmountCalculator.PeriodAmountMinor` |
| Prepaid extra periods | `SubscriptionAmountCalculator.PrepaidExtraCharge` |
| Plan and quantity change settlement | `SubscriptionProrationCalculator` |
| Renewal special cases | `SubscriptionRenewalService` |
| Metered usage | `UsageChargeCalculator`, `SubscriptionUsageRatingProcessor` |
| Standalone credit purchase | `CreditQuoteCalculator` |

The rule belongs after tax and after account credit, on the amount the provider is asked to take. Rounding each component separately would let the sum drift.

## Design

### The rule

One helper, `CurrencyRounding`, used everywhere below:

- **Payable amount.** `Payable(amountMinor, currency)` returns the rounded amount and the adjustment. For CHF it is the nearest multiple of 50 Rappen, exact halves away from zero (x.25 to x.50, x.75 to x+1.00). 3'138.39 becomes 3'138.50 (+0.11), 3'640.53 becomes 3'640.50 (-0.03). Any other currency is returned unchanged with adjustment 0.
- **Discount.** `Discount(exactNumerator, denominator, currency)` rounds a computed discount. For CHF it is the nearest multiple of 50 Rappen, exact halves away from zero (x.25 rounds to x.50, x.75 to x+1.00). For other currencies it keeps today's truncation. A fixed-amount discount is rounded the same way after it is scaled to a part period. A rounded discount never exceeds the amount it reduces.

The adjustment is `rounded - unrounded`, between -24 and +25 Rappen.

### Where it is applied

There is no single place every charge passes through. The two hosted checkouts go straight to the payment module and skip the billing gateway. So the payable amount is rounded where each path decides it, once, after tax and after account credit:

| # | Path | Rounded at | Rounding stored on |
|---|---|---|---|
| 1 | Opening charge (stub, collected annual, prepaid periods) | when `InitialChargeAmountMinor` is frozen in `SubscriptionCreationService`, on the combined amount | the subscription, next to `InitialChargeAmountMinor` |
| 2 | Renewal and dunning retries | where the renewal builds its `SubscriptionChargeRequest`, after credit | the request amount (net, tax and credit stay exact) |
| 3 | Plan change and quantity change | when `chargeMinor` is decided, before the settlement reservation is stored | the reservation, then the charge request |
| 4 | Metered usage | when the `SubscriptionUsageInvoice` is built | the usage invoice |
| 5 | Credit purchase (stored card and hosted checkout) | in `CreditQuoteCalculator`, so `purchase.TotalMinor` is already rounded and the checkout amount check still matches | the credit purchase |
| 6 | Outstanding settlement retry | nothing new: it sums payments that were already rounded, so it stays a multiple of 5 | summed with the other components |
| 7 | Offline invoices (bank transfer) | the same points as 1 to 4, so the document source is built from the rounded amount | the document source |

Plan and quantity change reservations and outstanding settlements stored before the release keep the value they were stored with and are charged as they are, so a replayed charge under an existing idempotency key never arrives with a changed amount, which the payment module would reject. A pending annual period is different: its amount is rounded when the boundary charges it, because each renewal attempt has its own idempotency key and decision 3 asks for every charge after the release to be rounded.

### Carried to the document

The charge paths send the rounded amount to the provider and keep the exact net, tax and credit as they are. Nothing new is stored on the payment: the issuer works the rounding out.

- `CurrencyRounding.AdjustmentBetween(paid, exact, currency)` is `paid - exact` when rounding the exact amount gives what was paid, otherwise 0. A payment from before the release, or one that differs for another reason, is never shown as rounding.
- **`FinancialDocumentAmounts.RoundingAdjustmentMinor`**, also on the document response. On the flat path the issuer sets `total = net + tax - credit + rounding`.
- **Settlement documents.** `SettlementAmountsOf` takes the rounding off the paid amount before splitting the rest into net and tax, so the rounding is never folded into VAT.
- **Stripe invoice gateway** (step 3). It adds a "Rounding" line item when the request amount differs from `net + tax - credit` by a rounding. Its breakdown check allows that difference.
- **Opening invoice** (step 4). `RecomposeOpening` and `TotalDueNowMinor` accept a frozen charge that equals the rounded recomputation, so they keep the tax lines.
- **Credit notes.** A full reversal copies the rounding. A partial refund is split into net and tax only, as today, and shows no rounding: the refunded amount is whatever was refunded.
- **PDF.** A "Rounding" row sits below VAT and account credit and above the Invoice total, only when the adjustment is not zero.
- **Quotes.** The signup preview's `TotalDueNowMinor` and every "next renewal" amount (signup, plan change, seat change) are the rounded figures the charge will take. The signup preview carries `RoundingAdjustmentMinor` beside its amount due and on its next-renewal breakdown, so net plus VAT plus rounding equals the total shown. The web client does not show a rounding line in the signup dialog yet.

### Not changed

- Legacy prices with no tax mode keep their truncated VAT. Changing it would reprice existing renewals.
- Line values stay exact. Only the payable total and the discounts are rounded.

## Plan

One PR per step, each to `dev`:

1. `CurrencyRounding` and CHF discount rounding to 0.50 in `ApplyDiscount` and `BuiltInDiscountCalculator.DiscountOn`. The currency is passed in from the callers.
2. Rounding worked out on the document (flat and settlement paths), the full credit-note reversal and the PDF row. No charge changes yet, so every existing payment shows no rounding.
3. Card charge paths 2 to 5, including the Stripe invoice line item.
4. The opening charge (path 1), `RecomposeOpening`, and the offline document sources (path 7).

## Edge Cases & Failure Modes

- **Account credit.** A credit balance that is not a multiple of 0.50 leaves a payable amount that is not one either. Rounding after credit handles it.
- **Combined charges.** A stub plus its year is two charges combined. Round once on the combined amount, not on each half.
- **Refunds and credit notes.** A refund of a rounded charge refunds the rounded amount. A partial refund computed from line values needs its own rounding or it will not match.
- **Zero.** A charge that rounds to 0.00 is not sent to the provider. A charge under 0.25 rounds to 0.00 and is treated as nothing due.
- **Negative or zero settlements.** A downgrade that produces credit is not a charge and is not rounded.

## Decisions

Decided 2026-12-07 by the product owner, after invoice INV-2026-000209 (card payment, CHF 3'138.39) was flagged as missing the rounding.

1. **Card payments are rounded too.** Every CHF payable amount is rounded, whatever the payment method.
4. **The payable amount is rounded to CHF 0.50**, not 0.05, halves away from zero (decided 2026-12-07, replacing the 0.05 of the original review). INV-2026-000209 (CHF 3'138.39) would be CHF 3'138.50, with Rounding CHF 0.11.
2. **Discounts are rounded to CHF 0.50**, halves away from zero, instead of truncated to the Rappen. 8% of CHF 59.35 (4.748) is -4.50; 8% of CHF 2'903.23 (232.26) is -232.50; a discount of exactly 4.25 is -4.50. Confirmed 2026-12-07 ("i meant 0.50"). The payable total is rounded to 0.50 as well (decision 4).
3. **Existing subscriptions** are rounded from their next charge. Documents already issued are not corrected.

## Acceptance Criteria

- A CHF card charge of 3'138.39 is taken as 3'138.50 and its invoice shows "Rounding CHF 0.11" between VAT and the total.
- A CHF charge of 3'640.53 is taken as 3'640.50 and shows "Rounding CHF -0.03".
- A CHF charge of 100.25 is taken as 100.50.
- 8% of CHF 59.35 is printed and charged as -4.50. A CHF discount computing to 232.26 is -232.50; one computing to 4.25 is -4.50.
- The invoice total equals the payment amount on every path in the table above.
- A EUR charge is unchanged.
