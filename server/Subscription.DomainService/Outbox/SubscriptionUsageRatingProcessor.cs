using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Payment.DomainService.Utilities;
using Subscription.DomainService.Entities;
using Subscription.DomainService.Enums;
using Subscription.DomainService.Repositories;
using Subscription.DomainService.Scheduling;
using Subscription.DomainService.Services;
using Subscription.DomainService.Utilities;

namespace Subscription.DomainService.Outbox;

/// <summary>
/// Closes usage periods that have ended and prices their overage into a
/// <see cref="SubscriptionUsageInvoice"/> — the usage clock's own sweep, independent of the fee
/// renewal sweep the way the two schedules themselves are independent.
/// </summary>
/// <summary>
/// Whether <c>EnsureInvoiceAsync</c> left a period actually settled or had to leave it for the
/// next sweep pass.
/// </summary>
/// <remarks>
/// <see cref="Deferred"/> must never be treated as success by a caller: the pending-period
/// snapshot, the closure record and the usage clock all have to stay exactly where they were so
/// the next sweep picks the period up again, the same way it already does for any other
/// not-yet-ready period (a claim still outstanding, a schedule whose time zone briefly failed to
/// resolve). There is no separate retry queue to wire up — the periodic sweep is the retry.
/// </remarks>
public enum InvoiceReadiness
{
    /// <summary>The invoice already existed, or was created just now.</summary>
    Ready,

    /// <summary>
    /// Pricing overflowed a <see cref="long"/> minor-unit amount. No invoice was created, and
    /// nothing about the period was advanced or removed — it is exactly as due as before this
    /// attempt.
    /// </summary>
    Deferred
}

public sealed class SubscriptionUsageRatingProcessor : ISubscriptionUsageRatingProcessor
{
    /// <summary>
    /// Guards the loop that closes every period a long-outaged sweep missed, not just the most
    /// recent one. Bounded the same defensive way <c>BillingPeriodCalculator</c> bounds its own
    /// index correction — a subscription this far behind means something else is wrong.
    /// </summary>
    private const int MaximumPeriodsPerSweep = 24;

    private readonly ISubscriptionRepository _subscriptions;
    private readonly ISubscriptionUsageRepository _usage;
    private readonly ISubscriptionUsageInvoiceRepository _usageInvoices;
    private readonly IBillingAccountRepository _billingAccounts;
    private readonly ISubscriptionBillingGateway _gateway;
    private readonly ISubscriptionOutboxEventFactory _events;
    private readonly IOptionsMonitor<SubscriptionOptions> _options;
    private readonly ILogger<SubscriptionUsageRatingProcessor> _logger;
    private readonly ISubscriptionWorkScheduler? _scheduler;
    private readonly TimeProvider _time;
    private readonly ISubscriptionAuditTrail? _audit;
    private readonly IUsagePeriodClosureRepository? _closures;
    private readonly IMeterAllowanceResolver _allowances;

    public SubscriptionUsageRatingProcessor(
        ISubscriptionRepository subscriptions,
        ISubscriptionUsageRepository usage,
        ISubscriptionUsageInvoiceRepository usageInvoices,
        IBillingAccountRepository billingAccounts,
        ISubscriptionBillingGateway gateway,
        ISubscriptionOutboxEventFactory events,
        IOptionsMonitor<SubscriptionOptions> options,
        ILogger<SubscriptionUsageRatingProcessor> logger,
        TimeProvider? time = null,
        ISubscriptionAuditTrail? audit = null,
        ISubscriptionWorkScheduler? scheduler = null,
        ISubscriptionFinancialDocumentAnnouncer? documents = null,
        IUsagePeriodClosureRepository? closures = null,
        IMeterAllowanceResolver? allowances = null,
        ISubscriptionRenewalService? renewals = null)
    {
        _renewals = renewals;
        _scheduler = scheduler;
        _documents = documents;
        _subscriptions = subscriptions;
        _usage = usage;
        _usageInvoices = usageInvoices;
        _billingAccounts = billingAccounts;
        _gateway = gateway;
        _events = events;
        _options = options;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _audit = audit;
        _closures = closures;
        _allowances = allowances ?? new MeterAllowanceResolver(usage);
    }

    /// <summary>Announces the overage invoice. Optional, like the scheduler beside it.</summary>
    private readonly ISubscriptionFinancialDocumentAnnouncer? _documents;

    /// <summary>Owns the outstanding settlement a failed overage charge is handed to (spec 009 Amendment 1).</summary>
    private readonly ISubscriptionRenewalService? _renewals;

    public async Task<UsagePeriodClosureOutcome> CloseDuePeriodsAsync(
        string tenantId,
        CancellationToken cancellationToken)
    {
        var options = _options.CurrentValue;
        var now = _time.GetUtcNow().UtcDateTime;

        var due = await _subscriptions.ListDueForUsageRatingAsync(
            tenantId,
            now,
            Math.Max(1, options.UsageRatingBatchSize),
            cancellationToken);

        var closed = 0;

        // The subscriptions whose clock actually advanced, collected as it happens. This is the
        // authoritative record of who rolled: asking the due query again afterwards would answer with
        // a different batch, a different instant, and clocks that have already moved.
        var rolled = new List<string>();

        foreach (var subscription in due)
        {
            using var logScope = _logger.BeginScope(new Dictionary<string, object?>
            {
                ["TenantId"] = PaymentLogValue.Id(tenantId),
                ["SubscriptionId"] = PaymentLogValue.Id(subscription.ItemId)
            });

            await AuditAsync(subscription, "RatingStarted", "InProgress", cancellationToken);
            var subscriptionPeriodsClosed = await CloseSubscriptionAsync(
                subscription, now, cancellationToken);
            closed += subscriptionPeriodsClosed;

            if (subscriptionPeriodsClosed > 0)
            {
                rolled.Add(subscription.ItemId);
            }

            await AuditAsync(subscription, "PeriodsClosed",
                subscriptionPeriodsClosed > 0 ? "Succeeded" : "NoOp", cancellationToken);
        }

        // A subscription that was due but closed nothing is deliberately absent: its window did not
        // move, so nothing about its current projection changed either. That covers the one deferred
        // by an outstanding usage claim, which rating skips and will pick up on a later pass.
        return new UsagePeriodClosureOutcome(closed, rolled);
    }

    public Task<int> CloseSubscriptionPeriodsAsync(
        SubscriptionDetail subscription,
        DateTime asOfUtc,
        CancellationToken cancellationToken) =>
        CloseSubscriptionAsync(subscription, asOfUtc, cancellationToken);

    public Task ChargeInvoiceAsync(
        SubscriptionUsageInvoice invoice,
        CancellationToken cancellationToken) =>
        ChargeInvoiceAsync(invoice, _options.CurrentValue, _time.GetUtcNow().UtcDateTime, cancellationToken);

    private Task AuditAsync(
        SubscriptionDetail subscription,
        string stage,
        string outcome,
        CancellationToken cancellationToken) =>
        _audit is null ? Task.CompletedTask : _audit.RecordAsync(new SubscriptionAuditEvent
        {
            TenantId = subscription.TenantId,
            OrganizationId = subscription.OrganizationId,
            SubscriptionId = subscription.ItemId,
            OperationId = $"usage-rating:{subscription.ItemId}:{subscription.CurrentUsagePeriodEndUtc:O}",
            CorrelationId = subscription.CorrelationId,
            Operation = "UsageRating",
            Stage = stage,
            Outcome = outcome,
            Source = "Worker",
            CurrencyCode = subscription.CurrencyCode
        }, cancellationToken);

    private async Task<int> CloseSubscriptionAsync(
        SubscriptionDetail subscription,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var periodsClosed = 0;

        // A plan change detaches its outgoing window atomically with the schedule swap. Rate
        // those snapshots first: their counters are still addressed by the old period key and
        // their price/allowance must come from the old plan, not the newly installed one.
        foreach (var pending in subscription.PendingUsagePeriods.ToList())
        {
            // A usage write already admitted against this period — before it was marked Closing,
            // or in the narrow gap while that write was landing — may still be mid-flight. Rating
            // now would price a balance that write is still about to change. Leave the snapshot
            // in PendingUsagePeriods and let the next sweep pass find it again; there is no
            // bespoke retry to schedule, since this loop already runs on its own periodic cadence.
            //
            // Gated only when a closure record actually exists for this period; "no record" means
            // no usage was ever written to it, so it is always ready. A cancellation-originated
            // window always has one by the time it is queued here, since reserving it is what the
            // write that queued it required to succeed; a record still CloseReserved (in the brief
            // gap between the subscription transition committing and this loop's own pass, or one
            // from an attempt that never actually committed) must not be rated — only "Closing,
            // and no writer still holding it open" is actually ready.
            if (_closures is not null)
            {
                var closure = await _closures.GetAsync(
                    subscription.TenantId, subscription.ItemId, pending.PeriodKey, cancellationToken);

                // Every usage write lazily creates its period's record as Open, and nothing but
                // cancellation ever moves it on — so a window a plan change detached is still Open
                // here, and skipping it until Closing left it unrated forever. It is already
                // detached, so this loop closes it itself: no new writer gets in, and the writer
                // check below waits out one admitted before the swap.
                if (closure is not null)
                {
                    closure = await CloseDetachedWindowAsync(
                        subscription, pending, closure, cancellationToken);
                }

                if (closure is not null)
                {
                    // A second, independent signal alongside ActiveWriterCount: a claim stuck
                    // mid-release (ReleasePending — its counter decrement applied or about to,
                    // but the claim itself not yet marked Released) must block rating exactly as
                    // an Active claim does, since a resumed release could still be about to touch
                    // the balance depending on where it crashed.
                    var hasOutstandingClaims = await _closures.HasOutstandingClaimsAsync(
                        subscription.TenantId, subscription.ItemId, pending.PeriodKey, cancellationToken);

                    if ((closure.ActiveWriterCount <= 0) == hasOutstandingClaims)
                    {
                        // The two signals disagree — count says one thing, the claims table
                        // another. Not fatal on its own (a decrement mid-flight in the idempotent
                        // release protocol can transiently look this way), but worth knowing about
                        // if it persists across sweep passes.
                        _logger.LogWarning(
                            "Usage closure signals disagree ActiveWriterCount={ActiveWriterCount} " +
                            "HasOutstandingClaims={HasOutstandingClaims} " +
                            "SubscriptionId={SubscriptionId} PeriodKey={PeriodKey}",
                            closure.ActiveWriterCount,
                            hasOutstandingClaims,
                            PaymentLogValue.Id(subscription.ItemId),
                            PaymentLogValue.Label(pending.PeriodKey));
                    }

                    if (closure.State != UsagePeriodClosureState.Closing ||
                        closure.ActiveWriterCount > 0 ||
                        hasOutstandingClaims)
                    {
                        continue;
                    }
                }
            }

            var ratingSubscription = new SubscriptionDetail
            {
                ItemId = subscription.ItemId,
                TenantId = subscription.TenantId,
                OrganizationId = subscription.OrganizationId,
                BillingAccountId = subscription.BillingAccountId,
                Plan = pending.Plan,
                Price = pending.Price,
                CurrencyCode = pending.CurrencyCode,
                CorrelationId = pending.CorrelationId,
                // Best-effort context for IMeterAllowanceResolver, used only as a fallback: the
                // window's own counter (its frozen LimitSnapshot) resolves correctly regardless
                // of these, and pending.MeterAllowances — captured before the cancellation or
                // plan-change transition that cut this window short — takes priority over a live
                // resolve for the crash window where no counter was ever written. These
                // current-not-original Status/Trial/UsageSchedule values are only reached for a
                // legacy PendingUsagePeriod queued before that snapshot existed, or if a meter
                // is somehow missing from the snapshot.
                Status = subscription.Status,
                Trial = subscription.Trial,
                UsageSchedule = subscription.UsageSchedule
            };
            var pendingPeriod = new BillingPeriod(
                0, pending.PeriodStartUtc, pending.PeriodEndUtc, pending.PeriodKey);

            var readiness = await EnsureInvoiceAsync(
                ratingSubscription, pendingPeriod, cancellationToken, pending.MeterAllowances);

            if (readiness == InvoiceReadiness.Deferred)
            {
                // Pricing overflowed and EnsureInvoiceAsync already logged it. Leave the
                // PendingUsagePeriods snapshot and the closure's Closing state exactly as they
                // are — removing either here would make this period vanish with no invoice ever
                // created. The next sweep pass finds this subscription due again and retries it.
                continue;
            }

            // The invoice exists now, so the charge is due now. Announced rather than left for the
            // next sweep: waiting only delays revenue and the subscriber's own record of what they
            // used. Best effort inside the scheduler — the invoice is already written.
            if (_scheduler is not null)
            {
                await _scheduler.ScheduleUsageInvoiceChargeAsync(
                    ratingSubscription,
                    pending.PeriodKey,
                    pending.CorrelationId,
                    cancellationToken);
            }

            await _subscriptions.TryRemovePendingUsagePeriodAsync(
                subscription.TenantId,
                subscription.ItemId,
                pending.PeriodKey,
                cancellationToken);

            if (_closures is not null)
            {
                // The invoice existing is what actually matters financially —
                // EnsureInvoiceAsync's own idempotency already protects a period whose closure
                // record never made it to Closed. Logged rather than silently dropped, since
                // there is no reconciliation sweep yet that would otherwise ever notice a
                // closure stuck short of Closed.
                if (!await _closures.TryMarkClosedAsync(
                        subscription.TenantId, subscription.ItemId, pending.PeriodKey, cancellationToken))
                {
                    _logger.LogWarning(
                        "A rated usage period's closure record could not be marked Closed " +
                        "SubscriptionId={SubscriptionId} PeriodKey={PeriodKey}",
                        PaymentLogValue.Id(subscription.ItemId),
                        PaymentLogValue.Label(pending.PeriodKey));
                }
            }

            periodsClosed++;
        }

        // The subscription's own live clock only advances while it is still live. A Canceled
        // subscription can only be here because it still holds a PendingUsagePeriods snapshot —
        // handled above — and its own current window was captured into that snapshot at the
        // moment cancellation took effect; advancing it further would rate the same window twice
        // and open a period nothing will ever close.
        if (subscription.Status is not (
            SubscriptionStatus.Trialing or SubscriptionStatus.Active or SubscriptionStatus.PastDue))
        {
            return periodsClosed;
        }

        for (var iteration = 0; iteration < MaximumPeriodsPerSweep; iteration++)
        {
            if (subscription.CurrentUsagePeriodEndUtc > now)
            {
                break;
            }

            var periodKey = PeriodKey.Create(
                subscription.UsageSchedule.Interval,
                subscription.CurrentUsagePeriodStartUtc);
            var currentPeriod = new BillingPeriod(
                0,
                subscription.CurrentUsagePeriodStartUtc,
                subscription.CurrentUsagePeriodEndUtc,
                periodKey);

            var readiness = await EnsureInvoiceAsync(subscription, currentPeriod, cancellationToken);

            if (readiness == InvoiceReadiness.Deferred)
            {
                // Pricing overflowed and EnsureInvoiceAsync already logged it. Do not advance the
                // usage clock — leave the period open so it is reprocessed rather than silently
                // rolled forward past unbilled usage. The next sweep pass (this subscription is
                // still due, since CurrentUsagePeriodEndUtc did not move) retries it.
                break;
            }

            if (!BillingPeriodCalculator.TryGetPeriod(
                    subscription.UsageSchedule,
                    subscription.CurrentUsagePeriodEndUtc,
                    out var nextPeriod))
            {
                _logger.LogError(
                    "A usage period could not be advanced; the schedule's time zone may no " +
                    "longer be valid");

                break;
            }

            var applied = await _subscriptions.TryTransitionAsync(
                subscription.TenantId,
                subscription.ItemId,
                new SubscriptionTransition(subscription.Status, subscription.Status)
                {
                    CurrentUsagePeriodStartUtc = nextPeriod.StartUtc,
                    CurrentUsagePeriodEndUtc = nextPeriod.EndUtc,
                    NextUsageBillingAtUtc = nextPeriod.EndUtc
                },
                cancellationToken);

            if (!applied)
            {
                // Another worker is already advancing this subscription's usage clock.
                break;
            }

            subscription.CurrentUsagePeriodStartUtc = nextPeriod.StartUtc;
            subscription.CurrentUsagePeriodEndUtc = nextPeriod.EndUtc;
            subscription.NextUsageBillingAtUtc = nextPeriod.EndUtc;
            periodsClosed++;
        }

        return periodsClosed;
    }

    /// <summary>
    /// Moves a detached window's Open closure record to Closing through the same reserve/commit
    /// protocol cancellation uses, and returns the record as it now stands. A record some other
    /// operation holds comes back untouched — still CloseReserved, it is skipped this pass.
    /// </summary>
    private async Task<UsagePeriodClosure?> CloseDetachedWindowAsync(
        SubscriptionDetail subscription,
        PendingUsagePeriod pending,
        UsagePeriodClosure closure,
        CancellationToken cancellationToken)
    {
        // Deterministic, so a pass after a crash between reserve and commit resumes its own
        // reservation — cancellation's stale-reservation recovery leaves one of these alone.
        var closeOperationId = $"pending-window-close:{subscription.ItemId}:{pending.PeriodKey}";
        var ours = closure.State == UsagePeriodClosureState.Open ||
            (closure.State == UsagePeriodClosureState.CloseReserved &&
                closure.CloseOperationId == closeOperationId);

        if (!ours)
        {
            return closure;
        }

        if (await _closures!.TryReserveClosingAsync(
                subscription.TenantId,
                subscription.ItemId,
                pending.PeriodKey,
                pending.PeriodEndUtc,
                closeOperationId,
                cancellationToken) == ClosureReservationOutcome.Reserved)
        {
            await _closures.TryCommitClosingAsync(
                subscription.TenantId,
                subscription.ItemId,
                pending.PeriodKey,
                closeOperationId,
                cancellationToken);
        }

        return await _closures.GetAsync(
            subscription.TenantId, subscription.ItemId, pending.PeriodKey, cancellationToken);
    }

    /// <summary>
    /// Prices the closed period's overage and records it, unless a crash already left one behind
    /// — <c>TryCreateAsync</c>'s uniqueness index is what makes this safe to call twice.
    /// </summary>
    /// <returns>
    /// <see cref="InvoiceReadiness.Ready"/> once an invoice exists for this period (already did,
    /// or created just now); <see cref="InvoiceReadiness.Deferred"/> if pricing overflowed and no
    /// invoice was created. Callers must treat <see cref="InvoiceReadiness.Deferred"/> as "not
    /// done" — see the type's own remarks.
    /// </returns>
    /// <summary>
    /// A user-wise meter's usage, allowance and overage for a period, summed place by place.
    /// </summary>
    /// <remarks>
    /// Each place has its own allowance, so the overage is what each one went past it — three
    /// places spending 60 of 100 each owe nothing, where the total against one allowance billed 80.
    /// <para>
    /// From the ledger, as the organization's meters are, where every entry names its place. An
    /// entry written before places were recorded names none, and the ledger cannot say whose it
    /// was, so a period holding any is read from the place counters instead.
    /// </para>
    /// </remarks>
    private async Task<(decimal Used, decimal Allowance, decimal Overage, int Places)> MeasurePlacesAsync(
        SubscriptionDetail subscription,
        PlanMeter meter,
        BillingPeriod period,
        IReadOnlyList<SubscriptionUsageCounter> counters,
        IReadOnlyDictionary<string, decimal>? frozenAllowances,
        CancellationToken cancellationToken)
    {
        var placeCounters = counters
            .Where(counter => string.Equals(counter.MeterKey, meter.MeterKey, StringComparison.Ordinal) &&
                              SeatOf(counter) is not null)
            .ToDictionary(counter => SeatOf(counter)!.Value);

        var ledger = await _usage.SummariseLedgerBySeatAsync(
            subscription.TenantId, subscription.ItemId, meter.MeterKey, period.Key, cancellationToken);
        var fromLedger = !ledger.Any(entry => entry.Seat is null && entry.RecordCount > 0);
        var ledgerBySeat = ledger
            .Where(entry => entry.Seat is not null)
            .ToDictionary(entry => entry.Seat!.Value);

        decimal used = 0, allowance = 0, overage = 0;
        var places = 0;

        foreach (var seat in placeCounters.Keys.Union(ledgerBySeat.Keys))
        {
            places++;
            var counter = placeCounters.GetValueOrDefault(seat);
            var balance = fromLedger && ledgerBySeat.TryGetValue(seat, out var entry) && entry.RecordCount > 0
                ? entry.Balance
                : counter?.Balance ?? 0;

            // ponytail: a cut-short window's frozen allowance is the plan's per-place figure, so a
            // carry-forward place's own leftovers are not frozen with it. Freeze per place if a
            // user-wise meter ever carries forward.
            // The frozen figure is the plan's alone; this place's own credits are added back, or
            // usage they paid for would be billed again as overage.
            var placeAllowance = frozenAllowances is not null &&
                                 frozenAllowances.TryGetValue(meter.MeterKey, out var frozen)
                ? frozen + (counter?.PurchasedConsumed ?? 0)
                : await _allowances.EffectiveAsync(
                    subscription, meter, period, counter, cancellationToken, seat);

            used += balance;
            allowance += placeAllowance;
            overage += Math.Max(0, balance - placeAllowance);
        }

        return (used, allowance, overage, places);
    }

    /// <summary>
    /// The place a counter belongs to, from the field or — for one written before the field was
    /// stored — from the <c>:s{n}</c> suffix its id has always carried.
    /// </summary>
    internal static int? SeatOf(SubscriptionUsageCounter counter)
    {
        if (counter.SeatNumber is { } seat)
        {
            return seat;
        }

        var marker = counter.ItemId.LastIndexOf(":s", StringComparison.Ordinal);

        return marker >= 0 &&
               int.TryParse(counter.ItemId.AsSpan(marker + 2), System.Globalization.NumberStyles.None,
                   System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private async Task<InvoiceReadiness> EnsureInvoiceAsync(
        SubscriptionDetail subscription,
        BillingPeriod period,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, decimal>? frozenAllowances = null)
    {
        var periodKey = period.Key;
        var existing = await _usageInvoices.GetAsync(
            subscription.TenantId,
            subscription.ItemId,
            periodKey,
            cancellationToken);

        if (existing is not null)
        {
            return InvoiceReadiness.Ready;
        }

        var lines = new List<UsageInvoiceLine>();
        var allCounters = await _usage.ListCountersAsync(
            subscription.TenantId,
            subscription.ItemId,
            periodKey,
            cancellationToken);

        // The organization's own counters, one per meter. A user-wise subscription has one per
        // place and meter instead — keyed by meter alone they collide, and the whole period
        // failed to rate — so those are measured place by place in MeasurePlacesAsync.
        var counters = allCounters
            .Where(counter => SeatOf(counter) is null)
            .ToDictionary(counter => counter.MeterKey, StringComparer.Ordinal);
        var seated = subscription.Plan.SubscriberScope == SubscriberScope.User;

        // The ledger is append-first and uniquely keyed; the counter is its fast enforcement
        // projection. A writer can crash after the ledger append but before moving that projection.
        // Final financial rating must therefore sum the durable ledger, not trust a counter which
        // recovery may still be repairing.
        //
        // Every resetting meter is rated here, not just Periodic — CarryForward still resets,
        // rates and reports per window (see MeterResetPolicy.CarryForward's own remarks); only
        // Never sits outside this per-period sweep entirely, since it holds one lifetime balance
        // this processor never closes.
        foreach (var meter in subscription.Plan.Meters.Where(
                     planMeter => planMeter.ResetPolicy != MeterResetPolicy.Never))
        {
            decimal balance;
            decimal allowance;
            decimal overageQuantity;
            int? places = null;
            long? seats = null;

            if (seated)
            {
                (balance, allowance, overageQuantity, places) = await MeasurePlacesAsync(
                    subscription, meter, period, allCounters, frozenAllowances, cancellationToken);
            }
            else
            {
                var counter = counters.GetValueOrDefault(meter.MeterKey);
                seats = MeterAllowance.WindowSeats(subscription, meter, counter);
                var ledger = await _usage.SummariseLedgerAsync(
                    subscription.TenantId,
                    subscription.ItemId,
                    meter.MeterKey,
                    periodKey,
                    cancellationToken);
                balance = ledger.RecordCount > 0
                    ? ledger.Balance
                    : counter?.Balance ?? 0;

                // The window's own frozen allowance — a trial grant or a carried-forward allowance
                // included — never the plan's bare IncludedQuantity. The same resolver the overage
                // preview uses, so the two can never disagree about what "overage" means for this
                // window. See UsageChargePreviewParityTests for the coverage this guarantees.
                //
                // For a cut-short (PendingUsagePeriod) window, frozenAllowances — captured before the
                // cancellation/plan-change transition that cut the window short — takes priority over
                // resolving live: the live resolver, given only the counter and a synthetic
                // subscription carrying the *current* (post-transition) status/trial/schedule, cannot
                // reconstruct the original terms for a window whose counter never made it to disk
                // before the crash. A legacy PendingUsagePeriod queued before this snapshot existed
                // carries no frozenAllowances entry, so it falls back to the live resolver exactly as
                // before — same behavior, not a regression for documents already in flight.
                // Credits drawn up to the close are added back to the frozen plan figure, as above.
                allowance = frozenAllowances is not null &&
                                 frozenAllowances.TryGetValue(meter.MeterKey, out var frozenAllowance)
                    ? frozenAllowance + (counter?.PurchasedConsumed ?? 0)
                    : await _allowances.EffectiveAsync(
                        subscription, meter, period, counter, cancellationToken);
                overageQuantity = Math.Max(0, balance - allowance);
            }

            UsageTierAllocationResult allocations;

            try
            {
                allocations = SubscriptionUsageRater.OverageAllocations(
                    meter, overageQuantity, subscription.CurrencyCode);
            }
            catch (OverflowException ex)
            {
                // A technically valid but very large balance or unit rate can make a tier total
                // wrap a plain long — see SubscriptionUsageRater.WalkTierRange's own remarks.
                // There is no HTTP response here to refuse with, the way the preview does, so the
                // whole period is deferred instead: no invoice is created this pass, the same as
                // BillingPeriodCalculator.TryGetPeriod failing above leaves a period for the next
                // sweep rather than persisting a wrapped amount now.
                _logger.LogError(
                    ex,
                    "Usage rating overflowed pricing a meter's overage and deferred the whole " +
                    "period SubscriptionId={SubscriptionId} PeriodKey={PeriodKey} " +
                    "MeterKey={MeterKey}",
                    PaymentLogValue.Id(subscription.ItemId),
                    PaymentLogValue.Label(periodKey),
                    PaymentLogValue.Label(meter.MeterKey));

                return InvoiceReadiness.Deferred;
            }

            if (allocations.TotalAmountMinor <= 0)
            {
                continue;
            }

            lines.Add(new UsageInvoiceLine
            {
                MeterKey = meter.MeterKey,
                OverageQuantity = overageQuantity,
                IncludedQuantity = allowance,
                UsedQuantity = balance,
                PlaceCount = places,
                IncludedPerSeat = MeterAllowance.Breakdown(meter, seats, allowance).PerSeat,
                Seats = MeterAllowance.Breakdown(meter, seats, allowance).Seats,
                AmountMinor = allocations.TotalAmountMinor
            });
        }

        long overage;
        UsageCharge charge;

        try
        {
            // Enumerable.Sum(long) is itself checked and would throw OverflowException here on
            // its own, but the aggregate is summed explicitly so the same overflow handling
            // covers it and the calculator call together.
            overage = lines.Sum(line => line.AmountMinor);

            // Discount and tax, through the calculator shared with the metered overage preview —
            // see UsageChargeCalculator's own remarks for why the two must never drift apart. A
            // gross that fits a long can still overflow once exclusive tax is added on top inside
            // SubscriptionAmountCalculator.TaxBreakdownFor, which is checked for exactly that —
            // the OverflowException it throws is caught here the same as the sum above.
            charge = UsageChargeCalculator.Charge(overage, subscription.Price);
        }
        catch (OverflowException ex)
        {
            _logger.LogError(
                ex,
                "Usage rating overflowed summing or taxing a period's overage and deferred the " +
                "whole period SubscriptionId={SubscriptionId} PeriodKey={PeriodKey}",
                PaymentLogValue.Id(subscription.ItemId),
                PaymentLogValue.Label(periodKey));

            return InvoiceReadiness.Deferred;
        }

        // Spec 012: the amount to pay is rounded to CHF 0.50; net and tax stay exact.
        var total = CurrencyRounding.Payable(charge.TotalMinor, subscription.CurrencyCode).AmountMinor;
        var now = _time.GetUtcNow().UtcDateTime;

        var owed = total > 0;

        await _usageInvoices.TryCreateAsync(
            new SubscriptionUsageInvoice
            {
                TenantId = subscription.TenantId,
                OrganizationId = subscription.OrganizationId,
                SubscriptionId = subscription.ItemId,
                PeriodKey = periodKey,
                CurrencyCode = subscription.CurrencyCode,
                TotalAmountMinor = total,
                NetAmountMinor = charge.NetMinor,
                TaxAmountMinor = charge.TaxMinor,
                TaxRateBasisPoints = subscription.Price.TaxRateBasisPoints,
                TaxMode = subscription.Price.TaxMode,
                AutomaticDiscountBasisPoints =
                    SubscriptionDiscountPresentation.RateOf(subscription.Price),
                DiscountAmountMinor = charge.AutomaticDiscountMinor,
                Lines = lines,
                State = owed
                    ? SubscriptionUsageInvoiceState.Pending
                    : SubscriptionUsageInvoiceState.NoCharge,
                NextAttemptAtUtc = owed ? now : null,
                CorrelationId = subscription.CorrelationId
            },
            cancellationToken);

        return InvoiceReadiness.Ready;
    }

    public async Task<int> ChargeDueInvoicesAsync(
        string tenantId,
        CancellationToken cancellationToken)
    {
        var options = _options.CurrentValue;
        var now = _time.GetUtcNow().UtcDateTime;

        var due = await _usageInvoices.ListDueAsync(
            tenantId,
            now,
            Math.Max(1, options.UsageRatingBatchSize),
            cancellationToken);

        foreach (var invoice in due)
        {
            using var logScope = _logger.BeginScope(new Dictionary<string, object?>
            {
                ["TenantId"] = PaymentLogValue.Id(tenantId),
                ["SubscriptionId"] = PaymentLogValue.Id(invoice.SubscriptionId)
            });

            await ChargeInvoiceAsync(invoice, options, now, cancellationToken);
        }

        return due.Count;
    }

    private async Task ChargeInvoiceAsync(
        SubscriptionUsageInvoice invoice,
        SubscriptionOptions options,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var subscription = await _subscriptions.GetByIdAsync(
            invoice.TenantId,
            invoice.SubscriptionId,
            cancellationToken);

        if (subscription is null)
        {
            // The subscription is gone; there is nothing left this invoice could be applied to.
            await _usageInvoices.TryMarkAbandonedAsync(invoice.TenantId, invoice.ItemId, cancellationToken);

            return;
        }

        if (subscription.IsOffline)
        {
            // Spec 006: never charged, never retried, never abandoned for lacking a card.
            await RecordOfflineAsync(subscription, invoice, now, cancellationToken);

            return;
        }

        if (subscription.OutstandingSettlement?.UsageInvoiceIds.Contains(invoice.ItemId) == true)
        {
            // Already handed over by a worker that died before marking the invoice. Charging it
            // here would collect the same overage twice.
            await _usageInvoices.TryMarkOutstandingAsync(
                invoice.TenantId, invoice.ItemId, invoice.LastError, cancellationToken);

            return;
        }

        var account = await _billingAccounts.GetAsync(
            invoice.TenantId,
            subscription.BillingAccountId,
            cancellationToken);

        var attemptNumber = invoice.AttemptCount + 1;

        if (string.IsNullOrWhiteSpace(account?.DefaultPaymentMethodId))
        {
            await HandOverAsync(
                subscription, invoice, attemptNumber, options, now, "no_payment_method",
                hasPaymentMethod: false, cancellationToken);

            return;
        }

        var outcome = await _gateway.ChargeAsync(
            new SubscriptionChargeRequest
            {
                TenantId = invoice.TenantId,
                // The merchant's scope, not the subscriber's — see BillingAccount.
                OrganizationId =
                    account.ProviderOrganizationId ?? invoice.OrganizationId,
                SubscriberOrganizationId = invoice.OrganizationId,
                ProviderName = account.ProviderName,
                StoredPaymentMethodId = account.DefaultPaymentMethodId,
                ProviderCustomerId = account.ProviderCustomerId,
                AmountMinor = invoice.TotalAmountMinor,
                // From the invoice, which recorded them when it was raised — not from the
                // subscription as it stands now, which may have been repriced since.
                NetAmountMinor = invoice.NetAmountMinor,
                TaxAmountMinor = invoice.TaxAmountMinor,
                TaxRateBasisPoints = invoice.TaxRateBasisPoints,
                TaxMode = invoice.TaxMode,
                // From the invoice, which recorded what it was raised under. No band and no
                // promotion reach a usage invoice, so the built-in reduction is the whole of it.
                GrossAmountMinor = invoice.Lines.Sum(line => line.AmountMinor),
                BuiltInDiscountMinor = invoice.DiscountAmountMinor,
                AutomaticDiscountBasisPoints = invoice.AutomaticDiscountBasisPoints,
                // No combination, deliberately. Nothing was combined: a volume band prices units of
                // a quantity item and a meter has none, so naming one here would report a decision
                // this invoice never made — and possibly the wrong one, since the price's own
                // combination played no part in it.
                CurrencyCode = invoice.CurrencyCode,
                OrderId = SubscriptionConstants.UsageInvoiceOrderIdFor(
                    invoice.SubscriptionId,
                    invoice.PeriodKey),
                Description = "Metered usage overage"
            },
            SubscriptionConstants.UsageInvoiceKeyFor(invoice.SubscriptionId, invoice.PeriodKey, attemptNumber),
            invoice.CorrelationId,
            cancellationToken);

        if (!outcome.IsSuccess)
        {
            _logger.LogWarning(
                "Usage invoice charge declined AttemptNumber={AttemptNumber} Reason={Reason}",
                attemptNumber,
                PaymentLogValue.Label(outcome.ErrorCode ?? "unknown"));

            await HandOverAsync(
                subscription, invoice, attemptNumber, options, now,
                outcome.ErrorCode ?? "unknown", hasPaymentMethod: true, cancellationToken);

            return;
        }

        if (!await _usageInvoices.TryMarkChargedAsync(
                invoice.TenantId, invoice.ItemId, outcome.Value!, cancellationToken))
        {
            // Another worker already settled this invoice. Its outcome stands.
            return;
        }

        if (_scheduler is not null)
        {
            await _scheduler.ScheduleChargeSettlementWatchAsync(
                subscription, outcome.Value!, 1, invoice.CorrelationId, cancellationToken);
        }

        await _subscriptions.TryAppendEventAsync(
            subscription.TenantId,
            subscription.ItemId,
            _events.CreateUsageRatingOutcome(
                subscription, SubscriptionConstants.UsageRated, invoice.PeriodKey, invoice.CorrelationId),
            cancellationToken);

        if (_documents is not null && outcome.Value is { Length: > 0 } invoiced)
        {
            // Announced after the invoice is marked charged, so the document can only describe an
            // overage this module has finished settling.
            await _documents.AnnounceChargeAsync(
                subscription,
                invoiced,
                SubscriptionChargeKind.Usage,
                invoice.PeriodKey,
                invoice.CorrelationId,
                cancellationToken);
        }

        _logger.LogInformation(
            "Usage invoice charged AttemptNumber={AttemptNumber} PeriodKey={PeriodKey}",
            attemptNumber,
            PaymentLogValue.Label(invoice.PeriodKey));
    }

    /// <summary>
    /// Settles an offline subscription's overage as a record invoice instead of a charge. See spec 006.
    /// </summary>
    /// <remarks>
    /// The obligation first, then the state. Recording it is idempotent on its source key, so a
    /// worker that dies between the two leaves the invoice pending and the next sweep records the
    /// same obligation again harmlessly before settling it — the reverse order could settle an
    /// invoice nobody ever documents.
    /// </remarks>
    private async Task RecordOfflineAsync(
        SubscriptionDetail subscription,
        SubscriptionUsageInvoice invoice,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var source = SubscriptionDocumentSourceFactory.ForOfflineCharge(
            subscription,
            SubscriptionChargeKind.Usage,
            invoice.PeriodKey,
            SubscriptionDocumentSourceFactory.AmountsOf(invoice),
            initiatedBy: null,
            now,
            invoice.CorrelationId);

        await _subscriptions.TryAppendDocumentSourceAsync(
            subscription.TenantId,
            subscription.ItemId,
            source,
            cancellationToken);

        if (!await _usageInvoices.TryMarkRecordedOfflineAsync(
                invoice.TenantId, invoice.ItemId, cancellationToken))
        {
            // Another worker already settled it. Its outcome stands.
            return;
        }

        await _subscriptions.TryAppendEventAsync(
            subscription.TenantId,
            subscription.ItemId,
            _events.CreateUsageRatingOutcome(
                subscription, SubscriptionConstants.UsageRated, invoice.PeriodKey, invoice.CorrelationId),
            cancellationToken);

        if (_documents is not null)
        {
            await _documents.RequestPendingAsync(subscription, invoice.CorrelationId, cancellationToken);
        }

        _logger.LogInformation(
            "Usage invoice recorded for an offline subscription PeriodKey={PeriodKey}",
            PaymentLogValue.Label(invoice.PeriodKey));
    }

    /// <summary>
    /// Spec 009 Amendment 1: a failed overage charge becomes the subscription's debt, collected by
    /// its dunning cycle, so a customer who does not pay loses access instead of going over for free.
    /// </summary>
    private async Task HandOverAsync(
        SubscriptionDetail subscription,
        SubscriptionUsageInvoice invoice,
        int attemptNumber,
        SubscriptionOptions options,
        DateTime now,
        string reason,
        bool hasPaymentMethod,
        CancellationToken cancellationToken)
    {
        if (_renewals is null)
        {
            // Only a hand-built processor lacks it; DI always supplies one. Loud, because the
            // overage would otherwise be retried forever and never reach dunning.
            _logger.LogError("A failed overage charge could not be handed to dunning: no renewal service");
        }

        var outcome = _renewals is null
            ? UsageChargeFailureOutcome.Retry
            : await _renewals.RecordUsageChargeFailureAsync(
                subscription, invoice, hasPaymentMethod, cancellationToken);

        if (outcome == UsageChargeFailureOutcome.HandedOver)
        {
            await _usageInvoices.TryMarkOutstandingAsync(
                invoice.TenantId, invoice.ItemId, reason, cancellationToken);

            _logger.LogInformation(
                "Usage invoice handed to the subscription's dunning PeriodKey={PeriodKey} Reason={Reason}",
                PaymentLogValue.Label(invoice.PeriodKey),
                PaymentLogValue.Label(reason));

            return;
        }

        if (outcome == UsageChargeFailureOutcome.Retry)
        {
            // Keyed afresh by the advanced attempt count, so the next charge is a real new attempt.
            await _usageInvoices.RescheduleAsync(
                invoice.TenantId,
                invoice.ItemId,
                attemptNumber,
                now.AddHours(Math.Max(1, options.DunningRetryIntervalHours)),
                reason,
                cancellationToken);

            return;
        }

        if (!await _usageInvoices.TryMarkAbandonedAsync(
                invoice.TenantId, invoice.ItemId, cancellationToken))
        {
            return;
        }

        await _subscriptions.TryAppendEventAsync(
            subscription.TenantId,
            subscription.ItemId,
            _events.CreateUsageRatingOutcome(
                subscription, SubscriptionConstants.UsageRatingFailed, invoice.PeriodKey, invoice.CorrelationId),
            cancellationToken);

        _logger.LogWarning(
            "Usage invoice abandoned because the subscription is no longer live PeriodKey={PeriodKey} " +
            "Status={Status}",
            PaymentLogValue.Label(invoice.PeriodKey),
            PaymentLogValue.Label(subscription.Status.ToString()));
    }
}
