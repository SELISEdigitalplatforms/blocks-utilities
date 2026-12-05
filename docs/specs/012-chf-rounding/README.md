# Spec 012: CHF 0.05 rounding and discount rounding

**Status:** Draft, awaiting decisions (2026-12-05)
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

- One rounding rule for the payable amount of every CHF charge: nearest 0.05, halves away from zero.
- A `RoundingAdjustmentMinor` amount carried from the charge to the payment and to the document, printed as "Rounding" between VAT and the total when it is not zero.
- Percentage discounts rounded half away from zero instead of truncated, in `ApplyDiscount` and `BuiltInDiscountCalculator.DiscountOn`.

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

## Edge Cases & Failure Modes

- **Account credit.** A credit balance that is not a multiple of 0.05 leaves a payable amount that is not one either. Rounding after credit handles it.
- **Combined charges.** A stub plus its year is two charges combined. Round once on the combined amount, not on each half.
- **Refunds and credit notes.** A refund of a rounded charge refunds the rounded amount. A partial refund computed from line values needs its own rounding or it will not match.
- **Zero.** A charge that rounds to 0.00 is not sent to the provider.

## Decisions needed

1. **Card payments rounded at all?** Swiss 5-Rappen rounding is a cash convention. Card schemes settle to the Rappen. Rounding card charges is allowed, but it means charging a customer up to CHF 0.02 more or less than the computed total. Confirm this is wanted for card payments, or only for offline invoices paid by bank transfer.
2. **Discount rounding change.** Changing truncation to rounding shifts some charges by CHF 0.01 from the first renewal after release. Confirm.
3. **Existing subscriptions.** Apply from their next charge, with no catch-up for past charges. Confirm.

## Acceptance Criteria

- A CHF charge of 3'640.53 is taken as 3'640.55 and its invoice shows "Rounding CHF 0.02" above the total.
- A CHF charge of 3'640.52 is taken as 3'640.50 and shows "Rounding CHF -0.02".
- 8% of CHF 59.35 is printed and charged as -4.75.
- The invoice total equals the payment amount on every path in the table above.
- A EUR charge is unchanged.
