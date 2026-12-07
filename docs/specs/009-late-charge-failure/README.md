# Subscription charges that fail after they were applied

Issues: #681 (Adyen upgrade authorized but never captured), #806 (capture via API), #807 (cancel authorized payment via API).

## Intent

A subscription charge (renewal, plan upgrade, added seats, usage overage) is applied the moment the provider accepts the charge request. With Adyen on **manual capture** the money is only held at that point; it is collected when the client captures through `POST /payments/{id}/captures`, and the hold lapses after a few days if nobody does. Today nothing on the subscription side notices: the subscriber keeps what the charge was for and the merchant is never paid.

Geo wants both capture modes for subscription charges, chosen per client through the provider's existing `ManualCapture` setting. So the subscription module must cope with a charge whose money arrives later, or never.

## Decisions (Geo, 2026-11-25)

1. **Capture mode.** Per client, through the provider configuration. Nothing new; subscription charges already follow it.
2. **The client captures** held subscription charges through the API. It finds them with `GET /payments?paymentStatuses=AUTHORIZED` or the `PaymentAuthorized` lifecycle event.
3. **A charge that fails after it was applied** (hold expired, cancelled, or declined late) keeps the change and retries:
   - Renewal: past due, retry, access kept while retrying.
   - Plan upgrade: keep the new plan, retry the upgrade amount.
   - Added seats: keep the seats, retry the seat amount.
   - Usage overage: ~~retry the invoice (existing `UsageRatingMaxAttempts` cadence; never affects the subscription's status).~~ **Superseded by Amendment 1:** past due and dunning, like the renewal.
4. **After the retries** (`DunningMaxAttempts`, default 4, `DunningRetryIntervalHours` apart): the subscription goes **Unpaid** and access stops, exactly as a renewal that never pays does today. A card added later reopens it through the existing Unpaid recovery.
5. **Cancelling a hold through the API (#807)** that belongs to a subscription charge is treated as the charge failing: same retry path.
6. **Invoice.** When the money is finally not collected: the invoice is marked unpaid and a credit note is issued against it.
7. **Notifications.** Customer and admin, when a charge fails after being applied and again when the subscription goes Unpaid.

## Non-goals

- Reverting an applied upgrade or removing seats. Decided against: entitlements, usage snapshots and the issued invoice all moved when the change applied.
- Waiting for capture before applying a change. Geo wants the change live immediately.
- Teaching the payment module about subscriptions. The dependency stays one-way.

## Design

### 1. Noticing that a charge failed

No consumer of the payment lifecycle topic exists inside utilities (`PaymentLifecycleEventConsumer` is a no-op), and the module already watches payments by scheduling its own work and reading the payment record (`ActivationRecovery`, `SettlementReservationRecovery`). Same pattern:

- New work type `ChargeSettlementWatch`, scheduled once per applied charge from the four places a charge is applied: `SubscriptionPlanChangeService.ApplyAsync`, `SubscriptionQuantityChangeService.PromoteAsync`, `SubscriptionRenewalService.ApplySuccessAsync`, `SubscriptionUsageRatingProcessor` after `TryMarkChargedAsync`. Key: `settlement-watch:{paymentDetailId}`.
- The handler reads the payment:
  - `Captured`, `PartiallyCaptured`, `Refunded`, `PartiallyRefunded` → done.
  - `Expired`, `Cancelled`, `Refused`, `MakePaymentFailed` → §2.
  - anything else (`Processing`, `Authorized`) → reschedule with growing delay (1h, 4h, 24h, then daily) up to `ChargeSettlementWatchMaxDays` (default 14; Adyen holds lapse before that). Past the limit: log and stop, the watch is best effort.
- Idempotent: the handler is a pure read until the payment is terminal, and §2's write is guarded.

Stripe charges are recorded `Captured` on creation (`StripeInvoiceBillingGateway.RecordSettlementAsync`), so the watch ends on its first run there.

### 2. Reacting

One new piece of state on `SubscriptionDetail`:

```
OutstandingSettlement { SettlementId, Kind (Renewal|PlanChange|QuantityIncrease), AmountMinor,
                        CurrencyCode, Breakdown, FailedPaymentDetailId, FailedAtUtc, AttemptCount }
```

Written by the watch handler when a renewal, plan-change or seat charge fails, in the same versioned write that moves the subscription to `PastDue` (`SubscriptionRenewalService.ApplyFailureAsync` already does the PastDue transition and attempt bookkeeping for renewals; it is extended to take the outstanding settlement rather than only a period). Rules:

- A subscription holds at most one outstanding settlement. A second failure while one is open is added to its amount, not queued. Amounts are what the failed payment was for (`PaymentDetail.PreciseAmount` and its `SubscriptionInvoiceBreakdown`), so no re-pricing.
- The existing dunning retry (`RenewalWorkHandler` → `RenewAsync`) charges the outstanding settlement when one is present instead of the period fee, keyed `settlement:{SettlementId}:{attempt}` through the same `ISubscriptionBillingGateway`. Success clears it, restores `Active`, and schedules a new watch for the new payment. Each failure is a dunning attempt; the last moves the subscription to `Unpaid` via the existing `MoveToUnpaidAsync`.
- If the period fee also comes due while a settlement is outstanding, the retry charges the settlement first and, only once that settles, the ordinary renewal runs in the same pass and charges the period. Two charges, two payment records, two invoices: simpler than merging and each has its own watch.
- The outstanding amount survives Unpaid. A card added later recovers through the existing `RecoverAsync` → `RenewAsync`, which collects it before the overdue period.
- Usage overage: ~~the watch handler calls the existing `FailAttemptAsync` on the usage invoice (clears `PaymentDetailId`, schedules `UsageInvoiceCharge`), nothing else. After `UsageRatingMaxAttempts` the invoice is abandoned as today.~~ **Superseded by Amendment 1:** handled like the other kinds.
- ~~Trialing, cancelled or already-Unpaid subscriptions: record the failure event, no transition (mirrors `ApplyFailureAsync`'s Unpaid branch).~~ **Changed by Amendment 1:** an already-Unpaid subscription takes the amount into its settlement and stays `Unpaid`. Trialing and cancelled subscriptions are unchanged: the failure is logged, no transition.

### 3. Cancel via API (#807)

`POST /payments/{id}/cancel` (payment module) reverses the hold through the existing refund gateway's `/reversals` path and the `CANCEL_OR_REFUND` webhook moves the payment to `Cancelled`. The watch in §1 then sees `Cancelled` and runs §2. No subscription-specific code in the endpoint.

### 4. Invoice

When §2 moves the subscription to `Unpaid` (or abandons a usage invoice):

- `FinancialDocumentStatus` gets `Unpaid`; the invoice issued for the failed charge (found by `PaymentDetailId`) is moved there.
- A credit note is issued against it through a new `SubscriptionFinancialDocumentIssuer.IssueUncollectedCreditNoteAsync`, modelled on `IssueRefundCreditNoteAsync` but keyed on the invoice rather than a refund. Same number sequence, same delivery.

### 5. Notifications

`SubscriptionNotificationEmailService.SendAsync` is event-driven. Two new subscription events, `SubscriptionChargeFailed` (with kind and amount) and the existing `SubscriptionUnpaid`, get templates:

- Customer: the billing contact, as every other subscription email.
- Admin: the tenant's notification address (where `PaymentMethodExpiryEmailService` already sends admin mail; reuse its recipient resolution).

Also sent on the first failure, not only on Unpaid, so a client whose capture job stopped sees it within a day.

## Configuration

| Option | Default |
|---|---|
| `ChargeSettlementWatchMaxDays` | 14 |
| `DunningMaxAttempts` / `DunningRetryIntervalHours` | existing, reused |
| `UsageRatingMaxAttempts` / `UsageRatingRetryHours` | existing, reused |

## Delivery

1. Payment side: `EXPIRE` / `CANCELLATION` webhooks (PR #835).
2. Watch + outstanding settlement + retry (§1, §2). Largest piece; ships with the renewal and plan-change paths first, seats and usage in the same PR if small.
3. Invoice status + credit note (§4).
4. Notifications (§5).
5. Cancel endpoint (§3).
6. #806: no code. Document the capture endpoint, permission `blocks-utilities::payment::manage-capture`, and the list query.

## Open questions

- ~~List filter for subscription charges.~~ Resolved: subscription charges and one-off stored-card charges both carry `paymentFlow = RECURRING_CHARGE`; hosted checkout is `HOSTED_CHECKOUT`. Geo captures both kinds, so `GET /payments?paymentStatuses=AUTHORIZED` is the whole query. A subscription charge is recognisable by its `orderId` if they ever need to.
- Admin recipient: confirm with Geo which address the admin notification goes to.

## Amendment 1: a failed overage charge makes the subscription past due

Decided by Fahad, 2026-12-06. Replaces decision 3's usage bullet and §2's usage bullet.

### Problem

`SubscriptionUsageRatingProcessor.FailAttemptAsync` tries an overage invoice `UsageRatingMaxAttempts` times (default 3, 24 hours apart), then marks it `Abandoned`. The subscription's status never changes. A customer whose card keeps declining therefore keeps full access and can keep going over the allowance, period after period, without paying for any of it.

### Decisions

1. **The first failure hands the overage to dunning.** A declined overage charge, or one that fails after it was applied (§1's watch, see "Late failure" below), opens the subscription's outstanding settlement, or adds to the one already open, exactly as a failed upgrade or seat charge does. The subscription goes `PastDue`, the existing dunning retries it (`DunningMaxAttempts`, `DunningRetryIntervalHours`), and the last failed attempt moves it to `Unpaid`. The overage-only retries are removed.
2. **No card on file** when the overage charge is due: the subscription goes straight to `Unpaid`, the same as a renewal with no card (no `PastDue`, no retries). A card added later recovers it through the existing Unpaid recovery, which collects the outstanding amount first.
3. **From now on only.** Overage invoices that are already `Abandoned` stay as they are. There is no backfill.
4. **Offline (invoice-billed) subscriptions are not affected.** Their overage is still recorded as an unpaid invoice (`RecordedOffline`) and never charged (spec 006).

### What changes for the customer

Overage is charged when each **usage** period closes, which can differ from the fee period. For example, a yearly plan can have a monthly allowance. So a subscription can now go `PastDue`, and later `Unpaid`, in the middle of its fee period purely because of an unpaid overage. Before this amendment, its status could only change at a renewal.

Example, monthly usage period ending 31 January, default options: on 1 February the overage is priced and charged. On a decline the subscription goes `PastDue` that day and access continues. It is retried every 24 hours and goes `Unpaid` (access stops) after the fourth failed attempt, unless the card is fixed first.

### Design

**Opening the settlement from a usage invoice.** `SubscriptionRenewalService.RecordLateChargeFailureAsync` builds the settlement from a failed `PaymentDetail`. A declined overage charge may have no usable payment record, and a no-card failure never has one. So a second entry point builds the settlement from the `SubscriptionUsageInvoice` itself, which already holds everything the settlement needs: `TotalAmountMinor`, `NetAmountMinor`, `TaxAmountMinor`, gross, discount, tax rate and mode, currency, and the usage order id. Both entry points then share the same `ApplyFailureAsync` call, so the rules in §2 still apply: one settlement per subscription, a second failure adds to it, and it survives `Unpaid`.

**Which usage invoices the settlement carries.** `OutstandingSettlement` gets a list of the usage invoice ids folded into it (`UsageInvoiceIds`). It is needed for two things:

- Idempotency. The same usage invoice is never added twice, even if the charge work runs again after a crash.
- Settling the invoice. When the settlement retry succeeds, each listed usage invoice is marked `Charged` with the settlement's payment id, and the usage charge document is announced for it (`AnnounceChargeAsync`, `SubscriptionChargeKind.Usage`). Nothing else ever charged that invoice, so without this no invoice would be issued for the overage.

**Late failure through the watch.** An overage payment that fails after it was applied takes exactly the path a failed plan change takes: `RecordLateChargeFailureAsync` opens the settlement from the failed payment. Its usage invoice stays `Charged`, because its document was already issued when it was charged, and is not added to `UsageInvoiceIds`; §4 credits that document if the money is never collected.

**A new usage invoice state.** `SubscriptionUsageInvoiceState.Outstanding = 5`: the amount now sits in the subscription's outstanding settlement. It is written in the same step that opens or extends the settlement. It is terminal for the usage invoice processor: the invoice is never charged again on its own. It moves to `Charged` only through the settlement as described above. Reports that list retrying invoices (`ListRetryingUsageInvoicesAsync`) do not include it, because the retrying now happens on the subscription.

**Where it is called.**

- `SubscriptionUsageRatingProcessor.ChargeInvoiceAsync`: both the no-payment-method branch and the declined branch call the new handover instead of `FailAttemptAsync`.
- `SubscriptionChargeSettlementWatcher`: the usage branch is removed, so a failed overage payment goes to `RecordLateChargeFailureAsync` like every other kind.
- `FailAttemptAsync` and `TryReopenChargedAsync` are removed. `UsageRatingFailed` stays: it is still emitted when an invoice is abandoned because the subscription is no longer live.

**Other statuses.**

- `Unpaid`: the amount is added to the settlement and the status stays `Unpaid`, so the Unpaid recovery collects it.
- `Trialing`: no settlement. A paid settlement moves the subscription to `Active`, which would end the trial early, so the invoice stays `Pending` and is charged again every `DunningRetryIntervalHours` until the trial has converted; from then on the rules above apply.
- Cancelled, incomplete, or gone: nothing to collect against; the usage invoice is marked `Abandoned` and `UsageRatingFailed` is emitted.

**Late failures on an Unpaid subscription, every kind (Fahad, 2026-12-06).** §2 used to ignore a late failure when the subscription was already `Unpaid`, the same as a cancelled one. But an Unpaid subscription can still recover, and recovery is when the money can be collected. The watch keeps checking a payment for up to 14 days, so a seat or upgrade hold can expire after dunning has already run out. Under the old rule the customer recovers by paying only the overdue period and keeps what the expired charge paid for. Now the late failure is handled like the overage rule above, for renewal, plan-change, seat and usage charges alike: the amount is added to the settlement (or opens one), the status stays `Unpaid`, and `RecoverAsync` collects it before the overdue period. Same compare-and-set and revision guard as every other settlement write. Trialing and cancelled subscriptions are unchanged.

**A handover that does not stick.** Every settlement write is compare-and-set on status. If it loses a race, the invoice stays `Pending` and is charged again after `DunningRetryIntervalHours`, on a fresh idempotency key.

**A worker that dies mid-handover.** The settlement is written before the invoice is marked `Outstanding`. If the worker dies in between, the next charge attempt finds the invoice id already in the settlement, marks it `Outstanding`, and does not charge it.

**Concurrent writes to the settlement (#882).** The settlement can be written at the same time by the dunning retry and by a new failure adding to it. Writes were compare-and-set on status only, so a retry that succeeded could clear an amount added while its charge was in flight. Rules:

- `OutstandingSettlement.Revision` goes up by one on every write. Every write that sets or clears the settlement is conditional on the `SettlementId` and `Revision` it read (or on there being no settlement, when it opens one). A settlement stored before this change reads as revision 0.
- **Adding** (an overage or a late failure) that loses the race: the overage invoice is charged again later, exactly as a lost status race. A late failure re-reads the subscription and adds again, up to three times.
- **A declined retry** that loses the race is not written again. The new failure that won already moved the revision, and the retry's idempotency key includes the revision (`settlement:{SettlementId}:r{Revision}:{AttemptCount}`), so the next retry is a new key even though this attempt count was not saved.
- **A paid retry** that loses the race does not clear. It re-reads the settlement and subtracts exactly what it charged (every amount field, and the usage invoice ids it carried), keeping the subscription's status and dunning count, so the next dunning attempt collects only what was added. The overage invoices it paid are settled and documented as usual.

**Notifications (§5).** The overage failure raises the same `SubscriptionChargeFailed` event, with kind `Usage` and the amount, so customer and admin are told on the first failure.

### Configuration

| Option | Change |
|---|---|
| `UsageRatingMaxAttempts`, `UsageRatingRetryHours` | No longer read. Removed from `SubscriptionOptions` and settings in the same change. |
| `DunningMaxAttempts`, `DunningRetryIntervalHours` | Now also cover overage. |

### Docs to update with the code

- `docs/subscription/lifecycle/README.md` §Stage 4: "a declined overage charge never changes the subscription's status" becomes the new rule. Test 4.1's expected result becomes "subscription `PastDue`; `Unpaid` after the dunning attempts".

### Tests

- Decline at the first overage charge: settlement opened with the invoice amount, invoice `Outstanding`, subscription `PastDue`, renewal work scheduled.
- No card: subscription `Unpaid`, settlement holds the amount, no retry scheduled.
- Settlement retry succeeds: subscription `Active`, invoice `Charged` with the settlement payment id, one usage document announced.
- All dunning attempts fail: `Unpaid`, entitlements stop.
- Overage fails while a plan-change settlement is already open: one settlement, both amounts, both invoice ids.
- The same overage charge work runs twice: the amount is added once.
- Late failure through the watch: same result as a failed plan change; the invoice stays `Charged`.
- Late failure on an `Unpaid` subscription: the amount is added to the settlement, the status stays `Unpaid`. Recovery then collects it.
- Late failure on a cancelled or trialing subscription: nothing written.
- Trial: invoice stays pending and is retried; no settlement.
- Lost race: invoice rescheduled, not marked outstanding.
- Worker died after writing the settlement: no second charge.
- Offline subscription: still `RecordedOffline`, status unchanged.

### Open questions

- ~~**One settlement with mixed kinds.**~~ Resolved (Fahad, 2026-12-06): a usage document for the overage part only is fine; no combined document. Original question: if an overage and a plan-change amount are in the same settlement, the successful retry is one payment. The overage gets its usage document as above, but nothing issues a new document for the plan-change part, because its invoice was already issued when the change applied (and is credited under §4 only if it is never collected).

## Amendment 2: recovery order and one charge at a time

Decided by Fahad, 2026-12-06. Found while checking Amendment 1. Both problems existed before it, but Amendment 1 makes them happen more often.

### 1. A paid settlement must not restore access while the period is still unpaid

**Problem.** A retry, or a recovery after a card is added, charges the settlement first. When that is paid, the subscription moves straight to `Active` with a dunning count of 0. If the period fee is also due, the same run then charges it. If that charge declines, the subscription goes `Active` → `PastDue`, which grants access. So an `Unpaid` customer who paid only the settlement gets access back for a whole new dunning cycle. Resetting the count causes a second problem. The period's charge key is `RenewalKeyFor(subscription, period, attempt)`, so a reset count can reuse the key of an earlier declined attempt for the same period. The gateway then replays that decline instead of trying the card.

**Rule.** When the settlement is paid **and the period fee is also due** (`CurrentPeriodEndUtc` is past), the settlement is cleared but the **status and dunning count stay as they are**. The period charge that follows in the same run decides the outcome:

- Paid → `Active`, count 0, as an ordinary renewal.
- Declined → the existing failure path from the current status: `Unpaid` stays `Unpaid`; `PastDue` takes its next dunning attempt and goes `Unpaid` when attempts run out.

When the period fee is not due yet (for example, an overage settlement opened mid-period), a paid settlement still moves the subscription to `Active` with count 0, as today.

**A paid retry that lost the race (#882)** follows the same rule, and the run carries on instead of stopping (Fahad, 2026-12-06):

- When subtracting what was paid leaves nothing, the settlement is cleared. If the period fee is also due, the status and dunning count stay as they are. Otherwise the subscription goes `Active` with count 0, as above.
- After any deduction (cleared, or something left), the same run re-reads the subscription and continues while it still holds its charge lease. What is left of the settlement is charged on a new key, because the revision moved. Then the period is charged if it's due. That's at most three settlement rounds per run, and the run only continues from `Active`, `PastDue` or `Unpaid`.
- So an `Unpaid` recovery that lost the race doesn't depend on a sweep (none looks at `Unpaid`), and it doesn't stop with money still owed while the card that just worked is on file.

### 2. One charge at a time per subscription

**Problem.** The sweep, the renewal work item and recovery (a card added) can all run `RenewAsync` on the same subscription at once. If they read the same state they build the same idempotency key, and the gateway charges once. But if the settlement changed between their reads (a new failure moved its revision), the keys differ and **both charges go through**. The #882 guards keep the stored data correct, but the customer has still paid twice.

**Rule: a charge lease on the subscription.**

- Before charging, `RenewAsync` claims the subscription: one conditional write sets `ChargeLeaseId` (new per run) and `ChargeLeaseUntilUtc` (now + 5 minutes). The write applies only when there is no live lease (none, or the old one expired) **and** the subscription is still stored as the caller read it: same status, dunning count, period end, and settlement id and revision. If another run changed any of them, the caller's decision to charge may be stale, so the lease is refused like a held one and the caller retries from a fresh read. `RenewAsync` has no due-check of its own (callers decide, and the simulation harness renews early on purpose), so it can't re-check a fresh copy itself. And transitions don't move `Version`, so these fields are compared directly.
- The lease is released in a `finally` block, conditional on its own `ChargeLeaseId`, so a run never releases another run's lease.
- A crashed run's lease expires on its own after 5 minutes. That is well above the gateway's request timeout, so a live charge can't outlast its lease.
- `RecoverAsync` goes through `RenewAsync`, so it takes the lease too.

**When the lease is held by another run**, nothing is charged:

| Caller | Then |
|---|---|
| Renewal sweep | Skips the subscription. It is still due, so the next pass picks it up. |
| Renewal work item | Returns `Retry`, so the scheduler runs it again later. |
| Recovery after a card is added | The card-setup link is left pending (not settled), so the activation sweep runs recovery again. Without this, nothing would ever retry: no sweep looks at an `Unpaid` subscription on its own. |
| Simulation harness | Ignores it. |

`RenewAsync` and `RecoverAsync` return whether they ran (`false` only when the lease was held by another run).

**Safety net not added.** Automatically refunding a duplicate charge after the fact was considered and left out. With the lease in place it should never be needed, and the existing "paid but can't deduct" error log stays as the alarm.

### Tests

- Unpaid recovery: settlement paid, period due and declined → stays `Unpaid`, count not reset, settlement cleared.
- Unpaid recovery: settlement paid, period due and paid → `Active`.
- PastDue retry: settlement paid, period due and declined → `PastDue` with the next attempt number, or `Unpaid` when attempts run out.
- Settlement paid, period not due → `Active`, count 0 (unchanged).
- Paid retry loses the race, nothing left, period due → status and count kept, and the period is charged in the same run.
- Paid retry loses the race, something left → the remainder is charged in the same run on a new key, then the period.
- Paid retry loses the race and the re-read shows the subscription cancelled → nothing more is charged.
- Lease held → no charge; the sweep skips, the work item retries, recovery leaves the link pending.
- Lease taken → the run uses the subscription as returned by the lease write.
- Lease released after a charge, and after an exception.
- Repository: a second claim fails while a lease is live, succeeds once it has expired; release by another lease id does nothing.
