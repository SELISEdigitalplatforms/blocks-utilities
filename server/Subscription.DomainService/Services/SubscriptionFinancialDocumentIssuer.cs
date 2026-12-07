using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Payment.DomainService.Entities;
using Payment.DomainService.Enums;
using Payment.DomainService.Repositories;
using Payment.DomainService.Services;
using Payment.DomainService.Utilities;
using Subscription.DomainService.Entities;
using Subscription.DomainService.Enums;
using Subscription.DomainService.Repositories;
using Subscription.DomainService.Scheduling;
using Subscription.DomainService.Utilities;

namespace Subscription.DomainService.Services;

/// <summary>
/// Issues financial documents from what the transition recorded and what the money path settled.
/// </summary>
/// <remarks>
/// Two inputs, each authoritative about a different thing. The <em>terms</em> — which plan, which
/// price, which units, which period — come from the <see cref="SubscriptionDocumentSource"/> the
/// transition appended, because those are the only version of them that cannot have moved since. The
/// <em>figures</em> come from the payment, because that is the only version of them the bank agrees
/// with.
/// <para>
/// Reading terms off the live subscription instead is correct exactly while nothing has changed since
/// the charge, which is the assumption a delayed or recovered issue breaks: an invoice for last
/// month's renewal, written after a plan change, would name this month's plan. The subscription is
/// still the fallback for an event that predates obligations being recorded, and that fallback says so
/// in the log.
/// </para>
/// <para>
/// Nothing here moves money, releases a reservation or changes a subscription. It is a bookkeeping
/// step scheduled <em>after</em> the money and state transitions commit, and its worst failure is a
/// missing document, which the sweep fixes.
/// </para>
/// </remarks>
public sealed partial class SubscriptionFinancialDocumentIssuer : ISubscriptionFinancialDocumentIssuer
{
    /// <summary>
    /// The sweep marks, named so two passes cannot share one and drag it around.
    /// </summary>
    /// <remarks>
    /// Public because they are the identities of stored state: an operator asked to explain why a
    /// document is missing, or to replay a stretch of history, needs to be able to name the mark they
    /// are looking at.
    /// </remarks>
    public const string SettledChargeCursor = "document-settled-charges";

    public const string RefundCursor = "document-refunds";

    public const string TrialCursor = "document-trials";

    private static readonly string[] SettledStatuses =
    [
        PaymentStatuses.Captured,
        PaymentStatuses.PartiallyRefunded,
        PaymentStatuses.Refunded
    ];

    private readonly ISubscriptionFinancialDocumentRepository _documents;
    private readonly IFinancialDocumentNumberAllocator _numbers;
    private readonly ISubscriptionBillingProfileRepository _profiles;
    private readonly ISubscriptionMerchantProfileService _merchants;
    private readonly ISubscriptionRepository _subscriptions;
    private readonly IPaymentRepository _payments;
    private readonly ISubscriptionInvoiceHistoryRepository _settledCharges;
    private readonly ISubscriptionDocumentCursorRepository _cursors;
    private readonly ICurrencyMinorUnitResolver _currency;
    private readonly IOptions<SubscriptionOptions> _options;
    private readonly ILogger<SubscriptionFinancialDocumentIssuer> _logger;
    private readonly ISubscriptionWorkScheduler? _scheduler;
    private readonly ISubscriptionUsageInvoiceRepository? _usageInvoices;
    private readonly TimeProvider _time;
    private readonly IBillingAccountRepository? _billingAccounts;
    private readonly IStoredPaymentMethodRepository? _storedMethods;
    private readonly ISubscriptionCatalogueRepository? _catalogue;

    private static readonly Action<ILogger, string, Exception?> LogPaymentCardUnreadable =
        LoggerMessage.Define<string>(
            LogLevel.Warning,
            new EventId(0, nameof(LogPaymentCardUnreadable)),
            "The card behind a settled charge could not be read, so its document is issued " +
            "without a payment method PaymentId={PaymentId}");

    public SubscriptionFinancialDocumentIssuer(
        ISubscriptionFinancialDocumentRepository documents,
        IFinancialDocumentNumberAllocator numbers,
        ISubscriptionBillingProfileRepository profiles,
        ISubscriptionMerchantProfileService merchants,
        ISubscriptionRepository subscriptions,
        IPaymentRepository payments,
        ISubscriptionInvoiceHistoryRepository settledCharges,
        ISubscriptionDocumentCursorRepository cursors,
        ICurrencyMinorUnitResolver currency,
        IOptions<SubscriptionOptions> options,
        ILogger<SubscriptionFinancialDocumentIssuer> logger,
        ISubscriptionWorkScheduler? scheduler = null,
        ISubscriptionUsageInvoiceRepository? usageInvoices = null,
        TimeProvider? time = null,
        IBillingAccountRepository? billingAccounts = null,
        IStoredPaymentMethodRepository? storedMethods = null,
        ISubscriptionCreditPurchaseRepository? creditPurchases = null,
        ISubscriptionCatalogueRepository? catalogue = null)
    {
        _catalogue = catalogue;
        _creditPurchases = creditPurchases;
        _documents = documents;
        _numbers = numbers;
        _profiles = profiles;
        _merchants = merchants;
        _subscriptions = subscriptions;
        _payments = payments;
        _settledCharges = settledCharges;
        _cursors = cursors;
        _currency = currency;
        _options = options;
        _logger = logger;
        _scheduler = scheduler;
        _usageInvoices = usageInvoices;
        _time = time ?? TimeProvider.System;
        _billingAccounts = billingAccounts;
        _storedMethods = storedMethods;
    }

    public async Task<FinancialDocumentIssueResult> IssueForPaymentAsync(
        string tenantId,
        string paymentDetailId,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var payment = await _payments.GetByIdAsync(tenantId, paymentDetailId, cancellationToken);
        if (payment is null || !SettledStatuses.Contains(payment.PaymentStatus))
        {
            // Nothing settled, so nothing to invoice. A failed, abandoned or still-pending attempt
            // is not a document, and issuing one for it would put revenue in the ledger that the
            // bank never saw.
            //
            // Reported rather than returned as a bare null: a caller that named this payment
            // explicitly is looking at a charge it believes settled, and "not yet" is worth retrying
            // where the other no-ops here are not.
            _logger.LogInformation(
                "No document was issued because the payment is not settled " +
                "PaymentId={PaymentId} Status={Status}",
                PaymentLogValue.Id(paymentDetailId),
                payment?.PaymentStatus ?? "absent");

            return FinancialDocumentIssueResult.Nothing(
                FinancialDocumentIssueOutcome.PaymentNotSettled);
        }

        var charge = SubscriptionOrderId.Parse(payment.OrderId);
        if (charge is not { SubscriptionId: { Length: > 0 } subscriptionId } ||
            charge.Kind == SubscriptionChargeKind.Unknown)
        {
            // Some other product's payment in the same tenant, when this is reached by a sweep. When
            // a queue item named the payment, it means our own announcement and this order id
            // disagree, which is worth somebody's attention rather than a silent completion — so the
            // reason travels back and the handler decides.
            _logger.LogInformation(
                "No document was issued because the payment's order id names no subscription " +
                "charge PaymentId={PaymentId}",
                PaymentLogValue.Id(paymentDetailId));

            return FinancialDocumentIssueResult.Nothing(
                FinancialDocumentIssueOutcome.UnknownCharge);
        }

        // From here the charge is known to belong to this subscription; the queue item was keyed on
        // the payment and could not say so.
        using var subscriptionScope = SubscriptionWorkLogValue.SubscriptionScope(_logger, subscriptionId);

        var subscription = await _subscriptions.GetByIdAsync(
            tenantId,
            subscriptionId,
            cancellationToken);

        if (subscription is null)
        {
            _logger.LogWarning(
                "A settled subscription charge names a subscription that no longer exists, so no " +
                "document was issued PaymentId={PaymentId} ChargeKind={ChargeKind}",
                PaymentLogValue.Id(paymentDetailId),
                charge.Kind);

            return FinancialDocumentIssueResult.Nothing(
                FinancialDocumentIssueOutcome.SubscriptionMissing);
        }

        var sourceKey = FinancialDocumentSourceKey.ForPayment(paymentDetailId);
        var source = SourceFor(subscription, sourceKey);
        var terms = TermsFor(subscription, source, charge, paymentDetailId);

        var (amounts, opening) = AmountsFor(payment, subscription, charge, terms);

        if (charge.Kind == SubscriptionChargeKind.CreditPurchase)
        {
            // The subscription's own code describes its periods, not this purchase. Whatever the
            // purchase used, or nothing, is what this invoice names.
            amounts.PromotionCode = source?.PromotionCode;
        }

        if (amounts.TotalMinor <= 0 && payment.SubscriptionSettlement is null)
        {
            // A zero charge that is not a settlement never reached the provider, so there is no
            // money for a document to describe. A settlement of zero is different: the two sides
            // cancelled out and the subscriber is entitled to see why.
            //
            // The obligation goes too. It is not owed, and leaving it would have the sweep
            // rediscovering it forever.
            await ConsumeAsync(subscription, source, cancellationToken);

            _logger.LogInformation(
                "No document was issued because the charge came to nothing payable " +
                "PaymentId={PaymentId} ChargeKind={ChargeKind}",
                PaymentLogValue.Id(paymentDetailId),
                charge.Kind);

            return FinancialDocumentIssueResult.Nothing(
                FinancialDocumentIssueOutcome.ZeroAmount);
        }

        var period = source?.Period ??
            SubscriptionDocumentSourceFactory.PeriodFor(subscription, charge);

        // Only a usage charge has a meter breakdown to recover, and it is recovered before
        // composition so the document is built from it in one piece. Null where there is none, or
        // where it could not be reconciled against what was charged — LinesFor then says the one
        // thing it has always said.
        var usageLines = charge.Kind switch
        {
            SubscriptionChargeKind.Usage =>
                await MeteredLinesAsync(subscription, terms, period, amounts, cancellationToken),
            // Frozen by the purchase, which is the only thing that knows what was bought.
            SubscriptionChargeKind.CreditPurchase when source is { Lines.Count: > 0 } =>
                [.. source.Lines],
            _ => null
        };

        var document = await ComposeAndIssueAsync(
            subscription,
            FinancialDocumentType.Invoice,
            sourceKey,
            payment.PaymentDate == default ? _time.GetUtcNow().UtcDateTime : payment.PaymentDate,
            amounts,
            LinesFor(
                terms,
                charge.Kind,
                amounts,
                subscription,
                period,
                opening,
                usageLines,
                payment.SubscriptionSettlement,
                source?.OccurredAtUtc ?? payment.PaymentDate),
            period,
            terms,
            correlationId,
            paymentDetailId: paymentDetailId,
            settlement: payment.SubscriptionSettlement,
            initiatedBy: source?.InitiatedBy,
            initiatedByUserId: payment.UserId,
            settlementReservationId: null,
            cancellationToken: cancellationToken,
            paymentCard: await PaymentCardAsync(payment, subscription, cancellationToken)
                .ConfigureAwait(false));

        if (document is null)
        {
            // Composition itself declined — a number it could not allocate, a write that lost. The
            // money has moved and the document is owed, so this is reported as unfinished rather
            // than as a decision, and the queue item is retried.
            return FinancialDocumentIssueResult.Nothing(
                FinancialDocumentIssueOutcome.PaymentNotSettled);
        }

        await ConsumeAsync(subscription, source, cancellationToken);

        // Inserted or already present: both are the document that exists for this source, and both
        // are finished business. The unique source index is what makes the second one safe.
        return new FinancialDocumentIssueResult(
            FinancialDocumentIssueOutcome.Issued,
            document);
    }

    /// <summary>
    /// The masked card a settled charge was taken from, or null when it cannot be told.
    /// </summary>
    /// <remarks>
    /// The payment's own record first: a renewal, a usage charge and a plan change each name the
    /// stored card they charged, and that is the card that paid — whatever the account's default is
    /// by now. A first checkout names none, because its card is saved by the same charge rather
    /// than chosen for it; the account's default is that card once the provider has confirmed it.
    /// <para>
    /// Best effort, by design. The money has already moved and the document is owed, so a card that
    /// cannot be identified or read costs the document its payment-method line, never the document.
    /// A first checkout whose token has not been confirmed yet is the ordinary case of that.
    /// </para>
    /// </remarks>
    private Task<FinancialDocumentPaymentCard?> PaymentCardAsync(
        PaymentDetail payment,
        SubscriptionDetail subscription,
        CancellationToken cancellationToken) =>
        PaymentCardAsync(payment, subscription.TenantId, subscription.BillingAccountId, cancellationToken);

    private async Task<FinancialDocumentPaymentCard?> PaymentCardAsync(
        PaymentDetail payment,
        string tenantId,
        string? billingAccountId,
        CancellationToken cancellationToken)
    {
        // The card the provider reported on the charge itself is the card that paid, whatever
        // the account holds now. Only a charge that reported none falls back to the saved card.
        if (payment.PaymentInstrument is { } paid && IsLastFour(paid.LastFour))
        {
            return new FinancialDocumentPaymentCard
            {
                Brand = paid.Brand,
                LastFour = paid.LastFour!,
                ExpiryMonth = paid.ExpiryMonth,
                ExpiryYear = paid.ExpiryYear,
                HolderName = paid.HolderName
            };
        }

        if (_storedMethods is null)
        {
            return null;
        }

        try
        {
            var methodId = payment.StoredPaymentMethodPublicId;

            if (string.IsNullOrWhiteSpace(methodId) &&
                _billingAccounts is not null &&
                !string.IsNullOrWhiteSpace(billingAccountId))
            {
                var account = await _billingAccounts.GetAsync(
                    tenantId,
                    billingAccountId,
                    cancellationToken).ConfigureAwait(false);

                methodId = account?.DefaultPaymentMethodId;
            }

            if (string.IsNullOrWhiteSpace(methodId))
            {
                return null;
            }

            var method = await _storedMethods.GetAsync(
                tenantId,
                methodId,
                cancellationToken).ConfigureAwait(false);

            // Four digits or nothing. A value of any other shape is not a card's last four, and
            // printing it beside the mask would put something unverified on a financial record.
            return method is not null && IsLastFour(method.LastFour)
                ? new FinancialDocumentPaymentCard
                {
                    Brand = method.Brand,
                    LastFour = method.LastFour!,
                    ExpiryMonth = method.ExpiryMonth,
                    ExpiryYear = method.ExpiryYear,
                    HolderName = method.HolderName
                }
                : null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogPaymentCardUnreadable(_logger, PaymentLogValue.Id(payment.ItemId), exception);

            return null;
        }
    }

    private static bool IsLastFour(string? value) =>
        value is { Length: 4 } && value.All(char.IsAsciiDigit);

    public async Task<int> IssueForSubscriptionAsync(
        string tenantId,
        string subscriptionId,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var subscription = await _subscriptions.GetByIdAsync(
            tenantId,
            subscriptionId,
            cancellationToken);

        return subscription is null
            ? 0
            : await DrainAsync(subscription, correlationId, cancellationToken);
    }

    /// <summary>
    /// Issues every document a subscription owes, one obligation at a time.
    /// </summary>
    /// <remarks>
    /// One failure does not stop the rest. Each obligation is independent — a trial invoice and a
    /// credit note for a later downgrade have nothing to do with each other — so a source that cannot
    /// be composed counts an attempt against itself and the others still get their documents.
    /// </remarks>
    private async Task<int> DrainAsync(
        SubscriptionDetail subscription,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var maximumAttempts = Math.Max(1, _options.Value.DocumentDeliveryMaxAttempts);
        var issued = 0;

        foreach (var source in subscription.PendingDocumentSources
            .Where(source => source.AttemptCount < maximumAttempts)
            .ToList())
        {
            try
            {
                if (await IssueFromSourceAsync(subscription, source, correlationId, cancellationToken)
                    is not null)
                {
                    issued++;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogError(
                    exception,
                    "A recorded financial event could not be turned into a document " +
                    "SubscriptionId={SubscriptionId} DocumentType={DocumentType}",
                    PaymentLogValue.Id(subscription.ItemId),
                    source.DocumentType);

                await _subscriptions.RecordDocumentSourceFailureAsync(
                    subscription.TenantId,
                    subscription.ItemId,
                    source.SourceKey,
                    "document_compose_failed",
                    cancellationToken);
            }
        }

        return issued;
    }

    /// <summary>
    /// Issues the one document a recorded obligation describes.
    /// </summary>
    /// <remarks>
    /// A charge defers to <see cref="IssueForPaymentAsync"/>, which reads the figures off the payment
    /// — the source froze what the charge was for, never what it came to. An opening period that
    /// activated with nothing due has no payment to defer to — the card-setup record behind it
    /// carries no money at all — so its figures were frozen on the source itself instead, the same
    /// reason a banked-credit source freezes them.
    /// </remarks>
    private async Task<SubscriptionFinancialDocument?> IssueFromSourceAsync(
        SubscriptionDetail subscription,
        SubscriptionDocumentSource source,
        string correlationId,
        CancellationToken cancellationToken)
    {
        if (source.DocumentType == FinancialDocumentType.Invoice)
        {
            // The result carries its reason for the caller that named a payment; here only the
            // document matters, because this path is draining a subscription's own obligations and
            // each one is consumed or abandoned on its own terms.
            if (source.PaymentDetailId is { Length: > 0 } paymentDetailId)
            {
                return (await IssueForPaymentAsync(
                    subscription.TenantId,
                    paymentDetailId,
                    correlationId,
                    cancellationToken)).Document;
            }

            return source.Amounts is not null
                ? await IssueOpeningDiscountInvoiceAsync(
                    subscription, source, correlationId, cancellationToken)
                : await AbandonAsync(subscription, source, cancellationToken);
        }

        if (source.DocumentType == FinancialDocumentType.TrialInvoice)
        {
            return await IssueTrialInvoiceAsync(subscription, source, correlationId, cancellationToken);
        }

        // Nothing produces a banked-credit source any more — no plan change or quantity change
        // banks credit, so SubscriptionDocumentSourceFactory no longer has a method that builds
        // one. This branch is kept to drain the sources written *before* that policy changed.
        //
        // A source is appended in the same write as the transition that caused it and issued later
        // by IssuePendingAsync, so a downgrade settled minutes before this code deployed can still
        // be sitting here unissued. Deleting this branch would strand it permanently: the balance
        // it describes has already moved, and this document is the only record of why. It can be
        // removed once no tenant has an unissued CreditNote source left.
        return await IssueBankedCreditNoteAsync(subscription, source, correlationId, cancellationToken);
    }

    public async Task<int> IssuePendingAsync(
        string tenantId,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var batch = Math.Max(1, _options.Value.DocumentDeliveryBatchSize);

        var issued = await IssueRecordedObligationsAsync(tenantId, batch, correlationId, cancellationToken);

        issued += await IssueMissedChargesAsync(tenantId, batch, correlationId, cancellationToken);

        issued += await IssueMissedRefundsAsync(tenantId, batch, correlationId, cancellationToken);

        issued += await IssueMissedTrialsAsync(tenantId, batch, correlationId, cancellationToken);

        if (issued > 0)
        {
            _logger.LogWarning(
                "A recovery pass issued financial documents that the money path had not " +
                "IssuedCount={IssuedCount} TenantId={TenantId}",
                issued,
                PaymentLogValue.Id(tenantId));
        }

        return issued;
    }

    /// <summary>
    /// The obligations the transitions recorded and nobody has cleared.
    /// </summary>
    /// <remarks>
    /// The first pass, and the only one that can recover a banked downgrade credit: that change takes
    /// no payment, so there is nothing else left behind to re-derive it from.
    /// <para>
    /// No time window at all. The query is a test for a non-empty array, backed by a partial index
    /// that holds only the subscriptions currently owing something, so asking "which ones, ever?"
    /// costs what asking "which ones this hour?" would — and cannot miss one older than a guess.
    /// </para>
    /// </remarks>
    private async Task<int> IssueRecordedObligationsAsync(
        string tenantId,
        int batch,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var owing = await _subscriptions.ListWithPendingDocumentSourcesAsync(
            tenantId,
            Math.Max(1, _options.Value.DocumentDeliveryMaxAttempts),
            batch,
            cancellationToken);

        var issued = 0;

        foreach (var subscription in owing)
        {
            issued += await DrainAsync(subscription, correlationId, cancellationToken);
        }

        return issued;
    }

    /// <summary>
    /// Settled charges with no document, walked forward from a stored mark.
    /// </summary>
    /// <remarks>
    /// The backstop for the obligation record itself being lost — a crash between the money
    /// committing and the append. The payment is the durable thing in that window, so this re-derives
    /// from it.
    /// <para>
    /// The mark only advances past charges this pass actually accounted for, so a batch that fills up
    /// is continued rather than skipped, and a pass that fails leaves the mark where it was.
    /// </para>
    /// </remarks>
    private async Task<int> IssueMissedChargesAsync(
        string tenantId,
        int batch,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var mark = await ReadCursorAsync(tenantId, SettledChargeCursor, cancellationToken);

        var settled = await _settledCharges.ListSettledSinceAsync(
            tenantId,
            mark.ReadUpToUtc,
            mark.AfterId,
            batch,
            cancellationToken);

        var issued = 0;

        foreach (var charge in settled)
        {
            // Asked before issuing rather than counting what came back, because almost every charge
            // in the window already has its document and the interesting number is how many did not.
            // Issuing is idempotent either way; this only keeps the count — and the warning — honest
            // about what recovery actually recovered.
            var existing = await _documents.FindBySourceKeyAsync(
                tenantId,
                FinancialDocumentSourceKey.ForPayment(charge.PaymentDetailId),
                cancellationToken);

            // The document, not the result: the result object is always present now, and testing it
            // for null would count every charge the sweep merely looked at as one it issued.
            if (existing is null &&
                (await IssueForPaymentAsync(
                    tenantId,
                    charge.PaymentDetailId,
                    correlationId,
                    cancellationToken)).Document is not null)
            {
                issued++;
            }

        }

        await AdvanceCursorAsync(
            tenantId,
            SettledChargeCursor,
            settled.Count == 0
                ? null
                : new FinancialDocumentSweepMark(
                    settled[^1].SettledAtUtc,
                    settled[^1].PaymentDetailId),
            cancellationToken);

        return issued;
    }

    /// <summary>
    /// Issues the credit notes for refunds that have confirmed since the mark.
    /// </summary>
    /// <remarks>
    /// The only route a refund reaches this module by. A refund confirms inside the payment module,
    /// which must never depend on subscriptions, so nothing there can announce it — the subscription
    /// side has to come and look. Polling for it is the price of keeping that dependency
    /// one-directional, and a small one: the query is indexed and the mark keeps it short.
    /// </remarks>
    private async Task<int> IssueMissedRefundsAsync(
        string tenantId,
        int batch,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var mark = await ReadCursorAsync(tenantId, RefundCursor, cancellationToken);

        var refunded = await _settledCharges.ListRefundedSinceAsync(
            tenantId,
            mark.ReadUpToUtc,
            mark.AfterId,
            batch,
            cancellationToken);

        var issued = 0;

        foreach (var charge in refunded)
        {
            foreach (var refundId in charge.SucceededRefundIds)
            {
                var existing = await _documents.FindBySourceKeyAsync(
                    tenantId,
                    FinancialDocumentSourceKey.ForRefund(refundId),
                    cancellationToken);

                if (existing is null &&
                    await IssueRefundCreditNoteAsync(
                        tenantId,
                        charge.PaymentDetailId,
                        refundId,
                        correlationId,
                        cancellationToken) is not null)
                {
                    issued++;
                }
            }

        }

        await AdvanceCursorAsync(
            tenantId,
            RefundCursor,
            refunded.Count == 0
                ? null
                : new FinancialDocumentSweepMark(
                    refunded[^1].RefundedAtUtc,
                    refunded[^1].PaymentDetailId),
            cancellationToken);

        return issued;
    }

    /// <summary>
    /// Trials with no trial invoice, walked forward from a stored mark.
    /// </summary>
    /// <remarks>
    /// The backstop for the one obligation that can predate the mechanism that records it, and that
    /// leaves no payment behind either — a trial charges nothing. Without this, a trial started while
    /// the worker was down or before this module recorded obligations never gets its document and
    /// nothing says so.
    /// </remarks>
    private async Task<int> IssueMissedTrialsAsync(
        string tenantId,
        int batch,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var mark = await ReadCursorAsync(tenantId, TrialCursor, cancellationToken);

        var trials = await _subscriptions.ListTrialsStartedSinceAsync(
            tenantId,
            mark.ReadUpToUtc,
            mark.AfterId,
            batch,
            cancellationToken);

        var issued = 0;

        foreach (var subscription in trials)
        {
            if (subscription.Trial is not { } trial)
            {
                continue;
            }

            var existing = await _documents.FindBySourceKeyAsync(
                tenantId,
                FinancialDocumentSourceKey.ForTrial(subscription.ItemId, trial.StartsAtUtc),
                cancellationToken);

            if (existing is null &&
                await IssueTrialInvoiceAsync(subscription, null, correlationId, cancellationToken)
                    is not null)
            {
                issued++;
            }

        }

        await AdvanceCursorAsync(
            tenantId,
            TrialCursor,
            trials.Count == 0
                ? null
                : new FinancialDocumentSweepMark(
                    trials[^1].Trial?.StartsAtUtc ?? mark.ReadUpToUtc,
                    trials[^1].ItemId),
            cancellationToken);

        return issued;
    }

    private async Task<FinancialDocumentSweepMark> ReadCursorAsync(
        string tenantId,
        string cursorName,
        CancellationToken cancellationToken) =>
        await _cursors.GetAsync(tenantId, cursorName, cancellationToken)
            // No mark yet, which happens once per tenant. How much pre-existing history that first
            // pass picks up is a configured decision; every pass after it starts where the last one
            // stopped, so this bounds nothing ongoing.
            ?? new FinancialDocumentSweepMark(
                _time.GetUtcNow().UtcDateTime.AddDays(
                    -Math.Max(1, _options.Value.DocumentFirstPassReachDays)),
                null);

    /// <summary>
    /// Moves a sweep's mark to the last record it accounted for.
    /// </summary>
    /// <remarks>
    /// Always, whenever anything was read. A full page is <em>not</em> a reason to hold the mark back:
    /// the page is ordered and the mark names a position in that order, so resuming after the last
    /// record read reaches the next one whether or not the page was full. Holding it back on a full
    /// page instead — which this did — meant a tenant with more than one page of history re-read the
    /// same page forever and never reached anything after it. A livelock, and a silent one: every pass
    /// looked healthy and issued nothing.
    /// <para>
    /// The record's identity travels with the instant for the same reason. Records sharing an instant
    /// are ordinary, and a mark that is only an instant either re-reads them or steps over them.
    /// </para>
    /// </remarks>
    private async Task AdvanceCursorAsync(
        string tenantId,
        string cursorName,
        FinancialDocumentSweepMark? mark,
        CancellationToken cancellationToken)
    {
        // Nothing read means nothing to move past. Deliberately not "advance to now": a pass that
        // found nothing proves only that nothing is there *yet*, and a record can still arrive with an
        // earlier instant than this pass ran at.
        if (mark is not { } reached)
        {
            return;
        }

        await _cursors.SetAsync(tenantId, cursorName, reached, cancellationToken);
    }

    private async Task<SubscriptionFinancialDocument?> IssueTrialInvoiceAsync(
        SubscriptionDetail subscription,
        SubscriptionDocumentSource? source,
        string correlationId,
        CancellationToken cancellationToken)
    {
        if (subscription.Trial is not { } trial)
        {
            return source is null
                ? null
                : await AbandonAsync(subscription, source, cancellationToken);
        }

        var terms = TermsFor(
            subscription,
            source,
            new SubscriptionChargeReference(
                subscription.ItemId,
                SubscriptionChargeKind.Initial,
                null),
            subscription.ItemId);

        var granted = terms.QuantityItems
            .Select(item => new FinancialDocumentLine
            {
                Description = $"{item.UnitLabel} (granted for the trial)",
                Quantity = item.Quantity,
                UnitAmountMinor = 0,
                AmountMinor = 0,
                ItemKey = item.ItemKey
            })
            .ToList();

        granted.Insert(0, new FinancialDocumentLine
        {
            Description = $"{terms.Subject.PlanName} trial",
            AmountMinor = 0
        });

        var document = await ComposeAndIssueAsync(
            subscription,
            FinancialDocumentType.TrialInvoice,
            FinancialDocumentSourceKey.ForTrial(subscription.ItemId, trial.StartsAtUtc),
            trial.StartsAtUtc,
            // Zero throughout, deliberately explicit rather than an absent block: a trial invoice
            // states that nothing was charged, which is different from not saying what was charged.
            new FinancialDocumentAmounts
            {
                TaxRateBasisPoints = subscription.Price.TaxRateBasisPoints,
                TaxMode = SubscriptionTaxPresentation.Describe(subscription.Price)
            },
            granted,
            source?.Period ?? new FinancialDocumentPeriod
            {
                StartUtc = trial.StartsAtUtc,
                EndUtc = trial.EndsAtUtc,
                TimeZoneId = subscription.FeeSchedule.TimeZoneId
            },
            terms,
            correlationId,
            paymentDetailId: null,
            settlement: null,
            initiatedBy: source?.InitiatedBy,
            initiatedByUserId: null,
            settlementReservationId: null,
            trial: source?.Trial ?? new FinancialDocumentTrial
            {
                StartsAtUtc = trial.StartsAtUtc,
                EndsAtUtc = trial.EndsAtUtc,
                RequiresPaymentMethod = trial.RequiresPaymentMethod,
                FirstBillingAtUtc = subscription.NextFeeBillingAtUtc
            },
            cancellationToken: cancellationToken);

        if (document is not null)
        {
            await ConsumeAsync(subscription, source, cancellationToken);
        }

        return document;
    }

    /// <summary>
    /// The document for an opening period that activated with nothing due — a price discounted to
    /// zero, or one that was already zero.
    /// </summary>
    /// <remarks>
    /// Reads its figures off the source, not off a payment: the card-setup record behind this event
    /// carries no money at all, so <see cref="SubscriptionFinancialDocumentAnnouncer"/> froze the
    /// breakdown on the source itself at the moment of activation, via
    /// <see cref="RecomposeInitialCharge"/>. Otherwise the same shape as any other invoice — a real
    /// gross, a real discount and a real (zero) total, not the zero-throughout statement a trial
    /// invoice makes.
    /// </remarks>
    private async Task<SubscriptionFinancialDocument?> IssueOpeningDiscountInvoiceAsync(
        SubscriptionDetail subscription,
        SubscriptionDocumentSource source,
        string correlationId,
        CancellationToken cancellationToken)
    {
        if (source.Amounts is not { } amounts)
        {
            return await AbandonAsync(subscription, source, cancellationToken);
        }

        // The source's own kind: an opening period that activated with nothing due is Initial, and
        // an invoice-billed subscription's renewal freezes its figures here for the same reason
        // — there is no payment to read them off — so it is described as the renewal it was.
        var kind = source.ChargeKind;

        var terms = TermsFor(
            subscription,
            source,
            new SubscriptionChargeReference(subscription.ItemId, kind, source.PeriodKey),
            subscription.ItemId);

        // Recomposed again only to recover how the frozen figures split between the stub and the
        // year, and trusted only while it still produces the figures that were frozen. The document
        // states the source's amounts either way; this decides how many lines explain them.
        var opening =
            kind == SubscriptionChargeKind.Initial &&
            RecomposeOpening(subscription) is { Amounts: { } figures } recomposed &&
            (recomposed.Year is not null || subscription.PrepaidPeriods > 1) &&
            figures.TotalMinor == amounts.TotalMinor &&
            figures.GrossSubtotalMinor == amounts.GrossSubtotalMinor
                ? recomposed
                : default;

        var document = await ComposeAndIssueAsync(
            subscription,
            FinancialDocumentType.Invoice,
            source.SourceKey,
            source.OccurredAtUtc,
            amounts,
            LinesFor(
                terms,
                kind,
                amounts,
                subscription,
                source.Period,
                opening,
                // An invoice-billed overage is broken down per meter exactly as a charged one:
                // the usage invoice it was rated into is read the same way, payment or not.
                kind == SubscriptionChargeKind.Usage
                    ? await MeteredLinesAsync(subscription, terms, source.Period, amounts, cancellationToken)
                    : null,
                source.Settlement,
                source.OccurredAtUtc),
            source.Period,
            terms,
            correlationId,
            // Null except for an overage paid through an outstanding settlement, which is then paid.
            paymentDetailId: source.SettledByPaymentDetailId,
            // Null for an opening period or a renewal; an invoice-billed plan or quantity change
            // carries its two-sided breakdown so the invoice explains the proration the way a
            // card settlement's does.
            settlement: source.Settlement,
            initiatedBy: source.InitiatedBy,
            initiatedByUserId: source.InitiatedBy?.UserId,
            settlementReservationId: null,
            cancellationToken: cancellationToken);

        if (document is not null)
        {
            await ConsumeAsync(subscription, source, cancellationToken);
        }

        return document;
    }

    public async Task<SubscriptionFinancialDocument?> IssueRefundCreditNoteAsync(
        string tenantId,
        string paymentDetailId,
        string refundId,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var payment = await _payments.GetByIdAsync(tenantId, paymentDetailId, cancellationToken);

        var refund = payment?.Refunds
            .FirstOrDefault(item => string.Equals(
                item.RefundId,
                refundId,
                StringComparison.Ordinal));

        if (payment is null ||
            refund is null ||
            !string.Equals(
                refund.Status,
                PaymentRefundStatuses.Succeeded,
                StringComparison.Ordinal))
        {
            // Only a confirmed refund credits anything. One that is submitted, failed or reversed
            // has returned no money, and a credit note for it would be a promise the bank did not
            // keep.
            return null;
        }

        // The invoice being adjusted, found by the payment it was issued for. Its absence is not a
        // reason to skip the credit note — a refund of a pre-migration charge still has to be
        // documented — but a credit note that can link to its invoice always does.
        var original = await _documents.FindBySourceKeyAsync(
            tenantId,
            FinancialDocumentSourceKey.ForPayment(paymentDetailId),
            cancellationToken);

        var charge = SubscriptionOrderId.Parse(payment.OrderId);
        if (charge.SubscriptionId is not { Length: > 0 } subscriptionId)
        {
            return null;
        }

        using var subscriptionScope = SubscriptionWorkLogValue.SubscriptionScope(_logger, subscriptionId);

        var subscription = await _subscriptions.GetByIdAsync(
            tenantId,
            subscriptionId,
            cancellationToken);

        if (subscription is null)
        {
            return null;
        }

        if (!_currency.TryConvert(refund.Amount, refund.CurrencyCode, out var refundedMinor) ||
            refundedMinor <= 0)
        {
            return null;
        }

        var amounts = original is not null
            ? ReverseProportionally(original.Amounts, refundedMinor)
            : new FinancialDocumentAmounts
            {
                GrossSubtotalMinor = refundedMinor,
                NetSubtotalMinor = refundedMinor,
                TotalMinor = refundedMinor
            };

        // The invoice's own terms where there is one, because a refund reverses what that invoice
        // charged for — which may be a plan the subscriber left months ago.
        var terms = original is not null
            ? new DocumentTerms(original.Subject, original.Lines
                .Where(line => line.ItemKey is { Length: > 0 })
                .Select(line => new SubscriptionQuantityItem
                {
                    ItemKey = line.ItemKey!,
                    UnitLabel = line.Description,
                    // Only lines carrying an item key reach here, and those are seat lines, whose
                    // quantities are whole by construction. A metered line counts in its meter's
                    // own scale and never claims to be a quantity item.
                    Quantity = (long)(line.Quantity ?? 0),
                    UnitAmountMinor = line.UnitAmountMinor ?? 0
                })
                .ToList())
            : TermsFor(subscription, null, charge, paymentDetailId);

        var document = await ComposeAndIssueAsync(
            subscription,
            FinancialDocumentType.CreditNote,
            FinancialDocumentSourceKey.ForRefund(refundId),
            refund.CompletedAtUtc ?? refund.UpdatedAtUtc,
            amounts,
            [
                new FinancialDocumentLine
                {
                    Description = original is not null
                        ? $"Refund of {original.DocumentNumber}"
                        : $"Refund of {terms.Subject.PlanName}",
                    AmountMinor = amounts.TotalMinor
                }
            ],
            original?.Period ?? SubscriptionDocumentSourceFactory.PeriodFor(subscription, charge),
            terms,
            correlationId,
            paymentDetailId: paymentDetailId,
            settlement: null,
            initiatedBy: null,
            initiatedByUserId: null,
            settlementReservationId: null,
            originalDocument: original,
            refundId: refundId,
            cancellationToken: cancellationToken);

        if (document is not null && original is not null)
        {
            // A summary of the credit notes, kept on the invoice so a list can render a badge
            // without joining. Derived from the payment's own refunded total rather than from this
            // one refund, so several partial refunds converge on "refunded" rather than each one
            // reporting "partially".
            await _documents.TrySetRefundStatusAsync(
                tenantId,
                original.ItemId,
                payment.RefundedAmount >= payment.PreciseAmount
                    ? FinancialDocumentStatus.Refunded
                    : FinancialDocumentStatus.PartiallyRefunded,
                cancellationToken);
        }

        return document;
    }

    /// <summary>
    /// Issues the credit note for a change whose unused time was banked as subscription credit.
    /// </summary>
    /// <remarks>
    /// Banked credit is money the subscriber has and has not spent, so it needs a document for the
    /// same reason a refund does. Credit later <em>consumed</em> by an invoice does not: that appears
    /// as a deduction on the invoice it paid for, and issuing a second document for it would count the
    /// same value twice.
    /// <para>
    /// Every figure comes off the source, composed when the change was applied. Recomputing them here
    /// would price the credit against the plan the subscriber moved <em>to</em>, whose rate and tax
    /// mode are not the ones the credited period was charged at.
    /// </para>
    /// </remarks>
    private async Task<SubscriptionFinancialDocument?> IssueBankedCreditNoteAsync(
        SubscriptionDetail subscription,
        SubscriptionDocumentSource source,
        string correlationId,
        CancellationToken cancellationToken)
    {
        if (source.CreditedMinor <= 0)
        {
            return await AbandonAsync(subscription, source, cancellationToken);
        }

        var amounts = source.Amounts ?? new FinancialDocumentAmounts
        {
            GrossSubtotalMinor = source.CreditedMinor,
            NetSubtotalMinor = source.CreditedMinor,
            TotalMinor = source.CreditedMinor
        };

        // The invoice that charged for the period being adjusted. Linked so the subscriber can see
        // which charge the credit comes off, which is the whole reason a credit note references an
        // invoice rather than standing alone.
        var original = await _documents.FindInvoiceForPeriodAsync(
            subscription.TenantId,
            subscription.ItemId,
            source.Period.StartUtc,
            cancellationToken);

        var document = await ComposeAndIssueAsync(
            subscription,
            FinancialDocumentType.CreditNote,
            source.SourceKey,
            source.OccurredAtUtc,
            amounts,
            source.Lines.Count > 0
                ? [.. source.Lines]
                : [
                    new FinancialDocumentLine
                    {
                        Description =
                            $"Unused time credited from {source.Subject.PlanName}",
                        AmountMinor = source.CreditedMinor
                    }
                ],
            source.Period,
            new DocumentTerms(source.Subject, source.QuantityItems),
            correlationId,
            paymentDetailId: null,
            settlement: source.Settlement,
            initiatedBy: source.InitiatedBy,
            initiatedByUserId: source.InitiatedBy?.UserId,
            settlementReservationId: source.SettlementReservationId,
            originalDocument: original,
            cancellationToken: cancellationToken);

        if (document is not null)
        {
            await ConsumeAsync(subscription, source, cancellationToken);
        }

        return document;
    }

    /// <summary>
    /// The one place a document is actually built, numbered, inserted and queued for delivery.
    /// </summary>
    /// <remarks>
    /// Allocate, then insert. A number taken by a call that then loses the duplicate race is
    /// abandoned rather than reused, which is why the sequence may have gaps — the correct trade,
    /// because a gap is a question an auditor can answer and a reused number is not.
    /// </remarks>
    private async Task<SubscriptionFinancialDocument?> ComposeAndIssueAsync(
        SubscriptionDetail subscription,
        FinancialDocumentType documentType,
        string sourceKey,
        DateTime issuedAtUtc,
        FinancialDocumentAmounts amounts,
        List<FinancialDocumentLine> lines,
        FinancialDocumentPeriod period,
        DocumentTerms terms,
        string correlationId,
        string? paymentDetailId,
        SubscriptionSettlementBreakdown? settlement,
        FinancialDocumentPerson? initiatedBy,
        string? initiatedByUserId,
        string? settlementReservationId,
        CancellationToken cancellationToken,
        FinancialDocumentTrial? trial = null,
        SubscriptionFinancialDocument? originalDocument = null,
        string? refundId = null,
        FinancialDocumentPaymentCard? paymentCard = null)
    {
        // Every issuing path passes through here, including the sweeps that walk many subscriptions.
        using var subscriptionScope = SubscriptionWorkLogValue.SubscriptionScope(_logger, subscription.ItemId);

        // Asked first, so a document that already exists costs one indexed read rather than a
        // number allocation it would have to throw away. The unique index is still what guarantees
        // the outcome; this only keeps the sequence tidy in the common replay.
        var existing = await _documents.FindBySourceKeyAsync(
            subscription.TenantId,
            sourceKey,
            cancellationToken);

        if (existing is not null)
        {
            return existing;
        }

        var profile = await _profiles.GetAsync(
            subscription.TenantId,
            subscription.OrganizationId,
            cancellationToken);

        var merchant = await _merchants.ResolveAsync(subscription.TenantId, cancellationToken);

        await EnsureCustomerNumberAsync(
            profile,
            merchant,
            await PlanFamilyAsync(subscription, cancellationToken),
            cancellationToken);

        var issuedAt = issuedAtUtc == default
            ? _time.GetUtcNow().UtcDateTime
            : issuedAtUtc.ToUniversalTime();

        var number = await _numbers.AllocateAsync(
            subscription.TenantId,
            documentType,
            issuedAt.Year,
            cancellationToken);

        var document = new SubscriptionFinancialDocument
        {
            DocumentNumber = number,
            DocumentType = documentType,
            IssuedAtUtc = issuedAt,
            TenantId = subscription.TenantId,
            OrganizationId = subscription.OrganizationId,
            SubscriptionId = subscription.ItemId,
            PaymentDetailId = paymentDetailId,
            PaymentStatus = documentType == FinancialDocumentType.CreditNote
                || paymentDetailId is { Length: > 0 }
                || amounts.TotalMinor <= 0
                    ? FinancialDocumentPaymentStatus.Paid
                    : FinancialDocumentPaymentStatus.Unpaid,
            RefundId = refundId,
            SettlementReservationId = settlementReservationId,
            OriginalDocumentId = originalDocument?.ItemId,
            OriginalDocumentNumber = originalDocument?.DocumentNumber,
            SourceKey = sourceKey,
            CurrencyCode = subscription.CurrencyCode,
            Merchant = merchant,
            Subscriber = SubscriberSnapshot(subscription, profile),
            BillingContact = ContactSnapshot(profile),
            InitiatedBy = InitiatorSnapshot(
                initiatedBy,
                subscription.PurchasedBy,
                profile,
                initiatedByUserId,
                documentType,
                refundId),
            Subject = terms.Subject,
            Trial = trial,
            Period = WithLocalDates(period),
            Amounts = amounts,
            Settlement = settlement,
            Lines = lines,
            PaymentCard = paymentCard,
            // Read live rather than from the source: a subscription's collection method is fixed
            // for its life, so the live value and the one at the event are always the same.
            CollectionMethod = subscription.CollectionMethod,
            CorrelationId = correlationId
        };

        var outcome = await _documents.InsertAsync(document, cancellationToken);

        if (!outcome.Inserted)
        {
            // Somebody else issued it between the read above and this insert. Theirs stands, and
            // theirs is the one already queued for delivery — queueing again would risk a second
            // email for the same document.
            return outcome.Document;
        }

        _logger.LogInformation(
            "Financial document issued DocumentNumber={DocumentNumber} " +
            "DocumentType={DocumentType} TenantId={TenantId} " +
            "SubscriptionId={SubscriptionId} TotalMinor={TotalMinor}",
            PaymentLogValue.Label(number),
            documentType,
            PaymentLogValue.Id(subscription.TenantId),
            PaymentLogValue.Id(subscription.ItemId),
            amounts.TotalMinor);

        await ScheduleDeliveryAsync(outcome.Document, cancellationToken);

        return outcome.Document;
    }

    /// <summary>Clears an obligation whose document now exists.</summary>
    private async Task ConsumeAsync(
        SubscriptionDetail subscription,
        SubscriptionDocumentSource? source,
        CancellationToken cancellationToken)
    {
        if (source is null)
        {
            return;
        }

        await _subscriptions.TryConsumeDocumentSourceAsync(
            subscription.TenantId,
            subscription.ItemId,
            source.SourceKey,
            cancellationToken);
    }

    /// <summary>
    /// Drops an obligation that describes no document, and says so loudly.
    /// </summary>
    /// <remarks>
    /// Only for a source that is internally impossible — a credit note crediting nothing, an invoice
    /// naming no payment. Left in place it would be swept forever; treated as a document it would be a
    /// financial record of an event that did not happen. Logged as an error because it means something
    /// composed a malformed obligation, which is a defect rather than a condition.
    /// </remarks>
    private async Task<SubscriptionFinancialDocument?> AbandonAsync(
        SubscriptionDetail subscription,
        SubscriptionDocumentSource source,
        CancellationToken cancellationToken)
    {
        _logger.LogError(
            "A recorded financial event describes no document and has been discarded " +
            "SubscriptionId={SubscriptionId} DocumentType={DocumentType} SourceKey={SourceKey}",
            PaymentLogValue.Id(subscription.ItemId),
            source.DocumentType,
            PaymentLogValue.Label(source.SourceKey));

        await ConsumeAsync(subscription, source, cancellationToken);

        return null;
    }

    /// <summary>
    /// Announces the PDF and the email, and never lets that failure reach the caller.
    /// </summary>
    /// <remarks>
    /// By the time this runs the money has moved and the document is issued and numbered. A
    /// scheduling write in another database that fails costs a later delivery, which the sweep finds;
    /// throwing here would make a settled invoice look like unfinished work and invite a retry that
    /// can only re-read what already exists.
    /// </remarks>
    private async Task ScheduleDeliveryAsync(
        SubscriptionFinancialDocument document,
        CancellationToken cancellationToken)
    {
        if (_scheduler is null)
        {
            return;
        }

        try
        {
            await _scheduler.TryScheduleAsync(
                SubscriptionWorkType.FinancialDocumentDelivery,
                document.TenantId,
                SubscriptionFinancialDocumentDeliveryService.DeliveryWorkKeyFor(
                    document.ItemId,
                    document.Delivery.ResendCount),
                _time.GetUtcNow().UtcDateTime,
                document.CorrelationId,
                document.ItemId,
                document.OrganizationId,
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogError(
                exception,
                "A financial document was issued but its delivery could not be scheduled; the " +
                "sweep will pick it up DocumentNumber={DocumentNumber}",
                PaymentLogValue.Label(document.DocumentNumber));
        }
    }

    /// <summary>The obligation matching a source key, where the transition left one.</summary>
    private static SubscriptionDocumentSource? SourceFor(
        SubscriptionDetail subscription,
        string sourceKey) =>
        subscription.PendingDocumentSources.FirstOrDefault(source => string.Equals(
            source.SourceKey,
            sourceKey,
            StringComparison.Ordinal));

    /// <summary>
    /// The terms a document describes: the frozen ones where they exist, today's where they do not.
    /// </summary>
    /// <remarks>
    /// The fallback is for events that predate obligations being recorded, and it is logged, because
    /// it is the case where a document can name the wrong plan. Silence there would make the one
    /// situation worth knowing about the one situation nothing reports.
    /// </remarks>
    private DocumentTerms TermsFor(
        SubscriptionDetail subscription,
        SubscriptionDocumentSource? source,
        SubscriptionChargeReference charge,
        string subjectHash)
    {
        if (source is not null)
        {
            return new DocumentTerms(source.Subject, source.QuantityItems);
        }

        _logger.LogInformation(
            "A financial document is being composed from the subscription as it stands, because the " +
            "event that caused it recorded no terms SubscriptionId={SubscriptionId} " +
            "ChargeKind={ChargeKind} SourceHash={SourceHash}",
            PaymentLogValue.Id(subscription.ItemId),
            charge.Kind,
            PaymentLogValue.Hash(subjectHash));

        return new DocumentTerms(
            SubscriptionDocumentSourceFactory.SubjectOf(subscription),
            subscription.QuantityItems);
    }

    /// <summary>
    /// What the charge was made of, from the strongest source available.
    /// </summary>
    /// <remarks>
    /// Four sources, in order of how directly they know. A settlement — a plan change or a paid
    /// quantity increase — records a two-sided breakdown instead of a flat one, because its amount is
    /// a difference between two prorated periods rather than a single priced charge; that is read
    /// first, and read ahead of the flat fields below because every settlement payment stores a flat
    /// net of zero beside its breakdown. A renewal or overage records its own flat breakdown on the
    /// payment as it charges, so that is read verbatim. The initial charge goes out through hosted
    /// checkout, which composes no invoice and records no breakdown — but every input is snapshotted
    /// on the subscription and the amount was frozen there, so the same calculator that priced it can
    /// be asked again and its answer checked against the frozen figure. Anything older than all three
    /// is reported as a single gross line, which is all that can honestly be said about it.
    /// </remarks>
    private (FinancialDocumentAmounts Amounts, OpeningCharge Opening) AmountsFor(
        PaymentDetail payment,
        SubscriptionDetail subscription,
        SubscriptionChargeReference charge,
        DocumentTerms terms)
    {
        if (payment.SubscriptionSettlement is { } settlement)
        {
            return (SettlementAmounts(payment, settlement), default);
        }

        if (payment.SubscriptionNetAmountMinor is { } net)
        {
            var (automatic, quantity) = BuiltInDiscountAttribution.Split(
                payment.SubscriptionBuiltInDiscountMinor ?? 0,
                payment.SubscriptionAutomaticDiscountBasisPoints,
                payment.SubscriptionQuantityDiscountBasisPoints,
                payment.SubscriptionDiscountCombination);

            var tax = payment.SubscriptionTaxAmountMinor ?? 0;
            var credit = payment.SubscriptionCreditAmountMinor ?? 0;
            var exact = net + tax - credit;
            var rounding = _currency.TryConvert(payment.PreciseAmount, payment.CurrencyCode, out var paid)
                ? CurrencyRounding.AdjustmentBetween(paid, exact, payment.CurrencyCode)
                : 0;

            return (new FinancialDocumentAmounts
            {
                GrossSubtotalMinor = payment.SubscriptionGrossAmountMinor ?? net,
                AutomaticDiscountMinor = automatic,
                QuantityDiscountMinor = quantity,
                PromotionalDiscountMinor = payment.SubscriptionPromotionalDiscountMinor ?? 0,
                NetSubtotalMinor = net,
                TaxRateBasisPoints = payment.SubscriptionTaxRateBasisPoints,
                TaxMode = payment.SubscriptionTaxMode,
                TaxAmountMinor = tax,
                CreditAppliedMinor = credit,
                RoundingAdjustmentMinor = rounding,
                TotalMinor = exact + rounding,
                AutomaticDiscountBasisPoints = payment.SubscriptionAutomaticDiscountBasisPoints,
                QuantityDiscountBasisPoints = payment.SubscriptionQuantityDiscountBasisPoints,
                DiscountCombination = payment.SubscriptionDiscountCombination,
                PromotionCode = subscription.Discount?.Code
            }, default);
        }

        // Recomputed only while the subscription still holds the terms the charge was priced on. Once
        // a plan change has moved them, asking the calculator again is asking a different question,
        // and its answer would be a breakdown of a charge nobody made.
        if (charge.Kind == SubscriptionChargeKind.Initial &&
            DescribesCurrentTerms(terms, subscription) &&
            RecomposeOpening(subscription) is { Amounts: not null } initial)
        {
            // A checkout paid before spec 012 took the exact amount: the invoice states what was paid.
            if (_currency.TryConvert(payment.PreciseAmount, payment.CurrencyCode, out var paid) &&
                paid != initial.Amounts.TotalMinor)
            {
                var exact = initial.Amounts.TotalMinor - initial.Amounts.RoundingAdjustmentMinor;
                initial.Amounts.RoundingAdjustmentMinor =
                    CurrencyRounding.AdjustmentBetween(paid, exact, payment.CurrencyCode);
                initial.Amounts.TotalMinor = exact + initial.Amounts.RoundingAdjustmentMinor;
            }

            return (initial.Amounts, initial);
        }

        return (SingleGrossLine(payment), default);
    }

    /// <summary>Whether the frozen terms and the live subscription still say the same thing.</summary>
    private static bool DescribesCurrentTerms(DocumentTerms terms, SubscriptionDetail subscription) =>
        string.Equals(terms.Subject.PriceId, subscription.Price.PriceId, StringComparison.Ordinal) &&
        terms.QuantityItems.Count == subscription.QuantityItems.Count &&
        terms.QuantityItems.All(item => subscription.QuantityItems.Any(current =>
            string.Equals(current.ItemKey, item.ItemKey, StringComparison.Ordinal) &&
            current.Quantity == item.Quantity));

    /// <summary>
    /// The initial charge's breakdown, recomputed from the terms it was sold on.
    /// </summary>
    /// <returns>
    /// Null when the recomputation does not reconcile to the frozen amount, which is the only
    /// honest answer: a breakdown that does not add up to what the customer paid is worse than no
    /// breakdown, because it looks authoritative.
    /// </returns>
    /// <remarks>
    /// Safe to recompute only because every input is snapshotted. The price, the quantities, the
    /// discount terms and the calendar fraction are all on the subscription and none of them can be
    /// moved by editing the catalogue, so the calculator is being asked the same question it was
    /// asked at checkout rather than a fresh one.
    /// <para>
    /// Internal rather than private: <see cref="SubscriptionFinancialDocumentAnnouncer"/> reuses it
    /// to freeze the same breakdown on a source for an opening period that activated with nothing
    /// due — a card-setup activation carries no payment to read a breakdown off later, so this is
    /// called at the moment of activation instead of at issue, while <c>subscription</c> is still
    /// exactly the terms the customer was quoted.
    /// </para>
    /// <para>
    /// Composed the way the opening charge was composed, which for a calendar-aligned yearly price
    /// is two things and not one: the opening stub, priced without the subscriber's code because an
    /// ordinary code belongs to the year, plus the year itself when it was collected with the
    /// checkout. Recomposing the stub alone, with the code, describes a charge nobody made — it
    /// cannot reconcile, and the invoice silently loses its tax and discount lines to
    /// <see cref="SingleGrossLine"/>.
    /// </para>
    /// </remarks>
    internal static FinancialDocumentAmounts? RecomposeInitialCharge(
        SubscriptionDetail subscription) =>
        RecomposeOpening(subscription).Amounts;

    /// <summary>
    /// The breakdown of a charge that was priced but never collected — an invoice-billed renewal.
    /// </summary>
    /// <remarks>
    /// The same split a card renewal hands the gateway and the gateway stores on the payment, read
    /// here straight from the <see cref="PeriodCharge"/> because no payment will exist. Kept beside
    /// <see cref="AmountsFor"/> so the two describe a charge the same way.
    /// </remarks>
    internal static FinancialDocumentAmounts AmountsOfUncollectedCharge(
        SubscriptionDetail subscription,
        PeriodCharge charge)
    {
        ArgumentNullException.ThrowIfNull(subscription);

        var automaticRate = SubscriptionDiscountPresentation.RateOf(subscription.Price);
        var quantityRate = QuantityDiscountCalculator.ResolveFrom(
            subscription.Plan,
            subscription.Price,
            subscription.QuantityItems).Tier?.DiscountBasisPoints;
        var combination = SubscriptionDiscountPresentation.Describe(subscription.Price);

        var (automatic, quantity) = BuiltInDiscountAttribution.Split(
            charge.BuiltInDiscountMinor,
            automaticRate,
            quantityRate,
            combination);

        return new FinancialDocumentAmounts
        {
            GrossSubtotalMinor = charge.GrossAmountMinor,
            AutomaticDiscountMinor = automatic,
            QuantityDiscountMinor = quantity,
            PromotionalDiscountMinor = charge.PromotionalDiscountMinor,
            NetSubtotalMinor = charge.NetAmountMinor,
            TaxRateBasisPoints = subscription.Price.TaxRateBasisPoints,
            TaxMode = SubscriptionTaxPresentation.Describe(subscription.Price),
            TaxAmountMinor = charge.TaxAmountMinor,
            CreditAppliedMinor = charge.CreditConsumedMinor,
            RoundingAdjustmentMinor = CurrencyRounding.AdjustmentBetween(
                charge.AmountMinor,
                charge.NetAmountMinor + charge.TaxAmountMinor - charge.CreditConsumedMinor,
                subscription.CurrencyCode),
            TotalMinor = charge.AmountMinor,
            AutomaticDiscountBasisPoints = automaticRate,
            QuantityDiscountBasisPoints = quantityRate,
            DiscountCombination = combination,
            PromotionCode = charge.DiscountApplied ? subscription.Discount?.Code : null
        };
    }

    /// <summary>
    /// The same recomposition, keeping the halves it was composed from.
    /// </summary>
    /// <remarks>
    /// The split is what lets the document show the year as its own line. It cannot be worked out
    /// from the finished figures — a gross that happens to exceed the year's gross says nothing
    /// about whether the year is inside it — so it travels with them from the one place that
    /// knows: the composition that reconciled against the frozen amount.
    /// </remarks>
    private static OpeningCharge RecomposeOpening(SubscriptionDetail subscription)
    {
        if (subscription.InitialChargeAmountMinor is not { } frozen)
        {
            return default;
        }

        var fraction = subscription.ProrationDays is { } covered &&
            subscription.ProrationTotalDays is { } total and > 0
            ? new BillingDayFraction(covered, total)
            : default;

        // The year a calendar-aligned yearly signup bought alongside its stub, and null for every
        // other subscription. Only a year collected with the opening charge is part of what was
        // frozen — one billed at its own boundary is a charge that has not happened yet.
        var annual = subscription.PendingAnnualPeriod;
        var prepaid = annual is { CollectedWithCheckout: true } ? annual : null;
        var prepaidMinor = prepaid?.AmountMinor ?? 0;

        // Whether the code was spent on the stub: it was when no year stands behind it, and when a
        // FirstAnnualPeriod campaign explicitly bought both. The other reading is tried after it
        // rather than instead of it, because a trial that converted priced its stub without the
        // code under every campaign — and because reconciling against the frozen amount is what
        // settles which reading was the real one, not this guess.
        var stubHoldsCode = annual is null ||
            SubscriptionDiscountPeriodAccounting.StubTakesCode(subscription.Discount);

        long? prepaidStubGrossMinor = null;
        var recomposed = subscription.PrepaidPeriods > 1
            ? PrepaidReconciled()
            : Reconciled(stubHoldsCode) ?? (annual is null ? null : Reconciled(!stubHoldsCode));

        if (recomposed is not { } charge)
        {
            return default;
        }

        var quantityBasisPoints = QuantityDiscountCalculator.ResolveFrom(
            subscription.Plan,
            subscription.Price,
            subscription.QuantityItems).Tier?.DiscountBasisPoints;

        // The two components add. Both were priced from the same snapshotted price — a stub basis
        // copies its rates verbatim, see CalendarBillingAlignment.TryStubBasis — so one rate, one
        // mode and one combination describe the pair.
        // Spec 012: rounded the way checkout rounded what it took, see
        // SubscriptionAmountCalculator.InitialChargeAmountMinor.
        var (payable, rounding) = CurrencyRounding.Payable(
            charge.AmountMinor + prepaidMinor, subscription.CurrencyCode);

        var (automatic, quantity) = BuiltInDiscountAttribution.Split(
            charge.BuiltInDiscountMinor + (prepaid?.BuiltInDiscountMinor ?? 0),
            SubscriptionDiscountPresentation.RateOf(subscription.Price),
            quantityBasisPoints,
            SubscriptionDiscountPresentation.Describe(subscription.Price));

        return new OpeningCharge(new FinancialDocumentAmounts
        {
            GrossSubtotalMinor = charge.GrossAmountMinor + (prepaid?.GrossAmountMinor ?? 0),
            AutomaticDiscountMinor = automatic,
            QuantityDiscountMinor = quantity,
            PromotionalDiscountMinor =
                charge.PromotionalDiscountMinor + (prepaid?.PromotionalDiscountMinor ?? 0),
            NetSubtotalMinor = charge.NetAmountMinor + (prepaid?.NetAmountMinor ?? 0),
            TaxRateBasisPoints = subscription.Price.TaxRateBasisPoints,
            TaxMode = SubscriptionTaxPresentation.Describe(subscription.Price),
            TaxAmountMinor = charge.TaxAmountMinor + (prepaid?.TaxAmountMinor ?? 0),
            CreditAppliedMinor = 0,
            RoundingAdjustmentMinor = rounding,
            TotalMinor = payable,
            AutomaticDiscountBasisPoints =
                SubscriptionDiscountPresentation.RateOf(subscription.Price),
            QuantityDiscountBasisPoints = quantityBasisPoints,
            DiscountCombination = SubscriptionDiscountPresentation.Describe(subscription.Price),
            PromotionCode = charge.DiscountApplied || prepaid is { DiscountApplied: true }
                ? subscription.Discount?.Code
                : null
        }, prepaid, prepaidStubGrossMinor ?? charge.GrossAmountMinor);

        // The stub as it would have been priced under one reading of the code, or null when the
        // pair it belongs to does not add up to what was actually charged.
        PeriodCharge? Reconciled(bool includePromotionalDiscount)
        {
            var candidate = SubscriptionAmountCalculator.FirstPeriodCharge(
                subscription,
                fraction,
                subscription.CreatedAtUtc,
                includePromotionalDiscount);

            return candidate.AmountMinor + prepaidMinor == frozen ? candidate : null;
        }

        // Spec 008: the ordinary opening charge plus the prepaid periods after it, priced the way
        // signup priced them. Returned as one charge; the stub's own gross is kept for its line.
        PeriodCharge? PrepaidReconciled()
        {
            var stub = SubscriptionAmountCalculator.FirstPeriodCharge(
                subscription,
                fraction,
                subscription.CreatedAtUtc,
                stubHoldsCode);
            var extra = SubscriptionAmountCalculator.PrepaidExtraCharge(
                subscription,
                fraction.IsPartial,
                annual,
                annual?.DiscountApplied ?? stub.DiscountApplied,
                subscription.CreatedAtUtc);

            if (stub.AmountMinor + prepaidMinor + extra.Charge.AmountMinor != frozen)
            {
                return null;
            }

            prepaidStubGrossMinor = stub.GrossAmountMinor;
            return SubscriptionAmountCalculator.Combine(stub, extra.Charge);
        }
    }

    /// <summary>
    /// A settlement's two-sided breakdown, restated as the value/tax/credit split a document renders.
    /// </summary>
    /// <remarks>
    /// A settlement's amount is target-prorated-value less outgoing-prorated-value less credit, not a
    /// price with a discount, so there is no flat gross or discount to read — see
    /// <see cref="SubscriptionSettlementBreakdown"/>. <see cref="FinancialDocumentAmounts.TotalMinor"/>
    /// is taken from what the provider actually took rather than from the breakdown's own arithmetic,
    /// so it always agrees with the bank; the breakdown only decides how that total splits between
    /// value and tax. Each side is taxed at its own rate and can straddle a tax-mode change, so the
    /// split subtracts each side's own tax rather than recomputing one rate for the difference, which
    /// would restate the charge.
    /// </remarks>
    private FinancialDocumentAmounts SettlementAmounts(
        PaymentDetail payment,
        SubscriptionSettlementBreakdown settlement)
    {
        if (!_currency.TryConvert(payment.PreciseAmount, payment.CurrencyCode, out var total))
        {
            total = Math.Max(0, settlement.NetSettlementMinor);
        }

        return SettlementAmountsOf(
            total,
            settlement,
            payment.SubscriptionTaxRateBasisPoints,
            payment.SubscriptionTaxMode,
            payment.CurrencyCode);
    }

    /// <summary>
    /// The breakdown of a plan or quantity change that was priced but never collected — an
    /// invoice-billed subscription's.
    /// </summary>
    /// <remarks>
    /// The arithmetic <see cref="SettlementAmounts"/> applies to a settled charge, with the total the
    /// settlement came to standing in for what a provider took — nothing was taken, and the figure the
    /// customer is invoiced for is exactly the one the card path would have charged.
    /// </remarks>
    internal static FinancialDocumentAmounts AmountsOfUncollectedSettlement(
        SubscriptionDetail subscription,
        SubscriptionSettlementBreakdown settlement,
        long chargeMinor)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        ArgumentNullException.ThrowIfNull(settlement);

        return SettlementAmountsOf(
            chargeMinor,
            settlement,
            subscription.Price.TaxRateBasisPoints,
            SubscriptionTaxPresentation.Describe(subscription.Price),
            subscription.CurrencyCode);
    }

    private static FinancialDocumentAmounts SettlementAmountsOf(
        long total,
        SubscriptionSettlementBreakdown settlement,
        int? taxRateBasisPoints,
        string? taxMode,
        string? currencyCode)
    {
        var credit = settlement.CreditConsumedMinor;

        var (outgoingNet, outgoingTax) = ProratedNetAndTax(settlement.Outgoing);
        var (targetNet, targetTax) = ProratedNetAndTax(settlement.Target);

        var netDelta = targetNet - outgoingNet;
        var taxDelta = targetTax - outgoingTax;

        // An opening-stub upgrade settles two periods at once - see
        // SubscriptionSettlementBreakdown.Annual. Credit and total are spent once against the
        // combined figure, so only the nested side deltas are added in here.
        if (settlement.Annual is { } annual)
        {
            var (annualOutgoingNet, annualOutgoingTax) = ProratedNetAndTax(annual.Outgoing);
            var (annualTargetNet, annualTargetTax) = ProratedNetAndTax(annual.Target);

            netDelta += annualTargetNet - annualOutgoingNet;
            taxDelta += annualTargetTax - annualOutgoingTax;
        }

        // Summed before clamping, not clamped per period and then summed. CalculateOpeningStubUpgrade
        // combines the two periods' raw deltas before it ever clamps - combinedRawDelta = stubDelta +
        // annualDelta - so that is the sum this has to match for netWeight + taxWeight to land on
        // exactly total + credit, which is what lets Split return the split unchanged rather than
        // reallocating. Clamping each period first would drop a negative component and overstate the
        // weights, quietly trading that exactness for an approximation.
        var netWeight = Math.Max(0, netDelta);
        var taxWeight = Math.Max(0, taxDelta);

        // Spec 012: the weights add up to the exact charge plus credit, so a paid total rounded to
        // CHF 0.50 differs from them by the rounding alone. It is taken off before the split so it is
        // shown on its own row rather than folded into net and VAT.
        var rounding = CurrencyRounding.AdjustmentBetween(
            total, netWeight + taxWeight - credit, currencyCode);
        total -= rounding;

        long net;
        long tax;
        if (netWeight + taxWeight > 0)
        {
            var split = ProportionalAllocation.Split(total + credit, [netWeight, taxWeight]);
            net = split[0];
            tax = split[1];
        }
        else
        {
            // Nothing to apportion by - the honest answer is the same one SingleGrossLine gives for
            // a charge with no breakdown at all: report it as untaxed net rather than inventing a split.
            net = total + credit;
            tax = 0;
        }

        return new FinancialDocumentAmounts
        {
            GrossSubtotalMinor = net,
            NetSubtotalMinor = net,
            TaxRateBasisPoints = taxRateBasisPoints,
            TaxMode = taxMode,
            TaxAmountMinor = tax,
            CreditAppliedMinor = credit,
            RoundingAdjustmentMinor = rounding,
            TotalMinor = total + rounding
        };
    }

    /// <summary>
    /// One settlement side's prorated value, split into the part that is value and the part that is
    /// tax, in the same proportion as the side's own full period.
    /// </summary>
    /// <remarks>
    /// <see cref="SubscriptionSettlementSide.ProratedValueMinor"/> is tax-inclusive — "the whole
    /// period, tax included", counted for the part this settlement covers — so the tax share is the
    /// same proportion of it as the side's own tax is of its own period total.
    /// </remarks>
    private static (long Net, long Tax) ProratedNetAndTax(SubscriptionSettlementSide side)
    {
        var split = ProportionalAllocation.Split(
            side.ProratedValueMinor,
            [side.PeriodTotalMinor - side.TaxAmountMinor, side.TaxAmountMinor]);

        return (split[0], split[1]);
    }

    /// <summary>
    /// What can be said about a charge raised before any breakdown was recorded: the total, twice.
    /// </summary>
    private FinancialDocumentAmounts SingleGrossLine(PaymentDetail payment)
    {
        if (!_currency.TryConvert(payment.PreciseAmount, payment.CurrencyCode, out var minor))
        {
            minor = 0;
        }

        return new FinancialDocumentAmounts
        {
            GrossSubtotalMinor = minor,
            NetSubtotalMinor = minor,
            TotalMinor = minor
        };
    }

    /// <summary>
    /// A partial reversal's figures, taken out of the original document rather than recalculated.
    /// </summary>
    /// <remarks>
    /// Every component is reversed in proportion to the part of the total being returned, and each
    /// group is split by largest remainder so the credit note's own subtotal, tax and total reconcile
    /// exactly against the invoice. Recalculating tax on the refunded amount instead would produce a
    /// figure a penny out of the one that was charged, which is precisely the discrepancy a credit
    /// note exists to avoid.
    /// <para>
    /// A full reversal short-circuits rather than allocating, so returning everything reverses exactly
    /// what was charged with no rounding involved at all.
    /// </para>
    /// <para>
    /// Shared with <see cref="FinancialDocumentCreditComposition"/>, because unused time credited on a
    /// downgrade is the same arithmetic as a partial refund and two implementations would be two
    /// roundings.
    /// </para>
    /// </remarks>
    internal static FinancialDocumentAmounts ReverseProportionally(
        FinancialDocumentAmounts original,
        long refundedMinor)
    {
        ArgumentNullException.ThrowIfNull(original);

        if (refundedMinor >= original.TotalMinor)
        {
            return new FinancialDocumentAmounts
            {
                GrossSubtotalMinor = original.GrossSubtotalMinor,
                AutomaticDiscountMinor = original.AutomaticDiscountMinor,
                QuantityDiscountMinor = original.QuantityDiscountMinor,
                PromotionalDiscountMinor = original.PromotionalDiscountMinor,
                NetSubtotalMinor = original.NetSubtotalMinor,
                TaxRateBasisPoints = original.TaxRateBasisPoints,
                TaxMode = original.TaxMode,
                TaxAmountMinor = original.TaxAmountMinor,
                CreditAppliedMinor = original.CreditAppliedMinor,
                RoundingAdjustmentMinor = original.RoundingAdjustmentMinor,
                TotalMinor = original.TotalMinor,
                AutomaticDiscountBasisPoints = original.AutomaticDiscountBasisPoints,
                QuantityDiscountBasisPoints = original.QuantityDiscountBasisPoints,
                DiscountCombination = original.DiscountCombination,
                PromotionCode = original.PromotionCode
            };
        }

        // The total splits into net and tax first, because those two have to add back to the
        // refunded figure exactly — that is what the subscriber's own tax return needs.
        var split = ProportionalAllocation.Split(
            refundedMinor,
            [original.NetSubtotalMinor, original.TaxAmountMinor]);

        var net = split[0];
        var tax = split[1];

        // The discounts are then scaled to that net and split between their three sources, and the
        // gross is derived as net plus what came off it. Derived rather than allocated on its own,
        // because "gross less discounts equals net" has to hold on the credit note exactly as it held
        // on the invoice — and four independently rounded figures will not oblige.
        var discountTotal =
            original.AutomaticDiscountMinor +
            original.QuantityDiscountMinor +
            original.PromotionalDiscountMinor;

        var scaledDiscount = original.NetSubtotalMinor > 0
            ? (long)((Int128)discountTotal * net / original.NetSubtotalMinor)
            : 0;

        var components = ProportionalAllocation.Split(
            scaledDiscount,
            [
                original.AutomaticDiscountMinor,
                original.QuantityDiscountMinor,
                original.PromotionalDiscountMinor
            ]);

        var gross = net + components[0] + components[1] + components[2];

        return new FinancialDocumentAmounts
        {
            GrossSubtotalMinor = gross,
            AutomaticDiscountMinor = components[0],
            QuantityDiscountMinor = components[1],
            PromotionalDiscountMinor = components[2],
            NetSubtotalMinor = net,
            TaxRateBasisPoints = original.TaxRateBasisPoints,
            TaxMode = original.TaxMode,
            TaxAmountMinor = tax,
            CreditAppliedMinor = 0,
            TotalMinor = refundedMinor,
            AutomaticDiscountBasisPoints = original.AutomaticDiscountBasisPoints,
            QuantityDiscountBasisPoints = original.QuantityDiscountBasisPoints,
            DiscountCombination = original.DiscountCombination,
            PromotionCode = original.PromotionCode
        };
    }

    /// <summary>
    /// A usage charge's lines: one per rate band the period's overage actually fell into.
    /// </summary>
    /// <remarks>
    /// The rating processor prices every meter through <see cref="SubscriptionUsageRater"/> and
    /// then keeps only each meter's total, so the bands that produced it — "the first 500
    /// screenings at CHF 1.50" — are gone by the time a document is issued. They are recomputed
    /// here from the plan the subscription still holds rather than persisted a second time, which
    /// is also what lets an invoice issued before this existed describe itself on a re-render.
    /// <para>
    /// Recomputation is trusted only while it still produces the figures that were charged. A plan
    /// re-rated between rating and issuance would otherwise print prices the subscriber's card
    /// never saw, so every disagreement returns null and the charge states its total alone —
    /// incomplete, but never contradicting the money.
    /// </para>
    /// <para>
    /// Amounts are gross, before discount, the convention <see cref="PeriodLines"/> already
    /// follows: a discount appears once as its own figure rather than smeared across lines that
    /// would then stop adding up.
    /// </para>
    /// </remarks>
    private async Task<List<FinancialDocumentLine>?> MeteredLinesAsync(
        SubscriptionDetail subscription,
        DocumentTerms terms,
        FinancialDocumentPeriod period,
        FinancialDocumentAmounts amounts,
        CancellationToken cancellationToken)
    {
        if (_usageInvoices is null || period.PeriodKey is not { Length: > 0 } periodKey)
        {
            return null;
        }

        var invoice = await _usageInvoices.GetAsync(
            subscription.TenantId,
            subscription.ItemId,
            periodKey,
            cancellationToken);

        if (invoice is null || invoice.Lines.Count == 0)
        {
            return null;
        }

        // The meters have to account for the whole gross subtotal before any one of them is broken
        // down, because a breakdown of part of a charge reads as a breakdown of all of it.
        if (invoice.Lines.Sum(line => line.AmountMinor) != amounts.GrossSubtotalMinor)
        {
            return null;
        }

        var meters = subscription.Plan.Meters.ToDictionary(
            meter => meter.MeterKey,
            StringComparer.Ordinal);

        var lines = new List<FinancialDocumentLine>();

        foreach (var line in invoice.Lines)
        {
            if (!meters.TryGetValue(line.MeterKey, out var meter))
            {
                return null;
            }

            UsageTierAllocationResult rated;

            try
            {
                rated = SubscriptionUsageRater.OverageAllocations(
                    meter,
                    line.OverageQuantity,
                    invoice.CurrencyCode);
            }
            catch (OverflowException)
            {
                // The same very-large-but-valid rate that makes the rating processor defer a whole
                // period. There it costs a retry; here it costs only the breakdown.
                return null;
            }

            if (rated.Allocations.Count == 0 || rated.TotalAmountMinor != line.AmountMinor)
            {
                return null;
            }

            // A band's exact amount is fractional in general and only the meter's total was ever
            // rounded, so that rounded total is what gets apportioned. Re-rounding each band
            // independently would leave the lines summing to a figure nobody was charged.
            var weights = rated.Allocations
                .Select(allocation => MeterQuantity.ToMinorUnits(allocation.AmountMinor))
                .ToList();

            if (weights.Sum() <= 0)
            {
                // Every band rounds away to nothing while the meter as a whole did not. There is no
                // apportionment left that is not an invention.
                return null;
            }

            var banded = ProportionalAllocation.Split(line.AmountMinor, weights);
            var namesBands = rated.Allocations.Count > 1;

            for (var index = 0; index < rated.Allocations.Count; index++)
            {
                var allocation = rated.Allocations[index];

                // Named only where there is more than one, because "units 1-500" beside a plan
                // that has exactly one rate answers a question nobody asked.
                var band = namesBands
                    ? $" (overage units {MeterQuantity.Describe(allocation.FromOverageQuantity)}" +
                        $"–{MeterQuantity.Describe(allocation.ToOverageQuantity)})"
                    : string.Empty;

                lines.Add(new FinancialDocumentLine
                {
                    // Says what the charge is: usage past what the plan included, not the usage
                    // itself. "Metered usage" alone read as a bill for every unit used.
                    Description =
                        $"Overage on {terms.Subject.PlanName} — {MeterLabel(meter)}{band}: " +
                        BeyondAllowance(line),
                    Quantity = allocation.Units,
                    UnitAmountMinor = allocation.UnitAmountMinor,
                    AmountMinor = banded[index]
                });
            }
        }

        return lines.Count > 0 ? lines : null;
    }

    /// <summary>
    /// What an overage line was measured against, in the subscriber's terms: "usage beyond the
    /// 550.55 included (1150 used)".
    /// </summary>
    /// <remarks>
    /// Figures only when rating recorded them. A line rated before they were kept still says it is
    /// overage, without numbers it would have to reconstruct from today's plan.
    /// </remarks>
    private static string BeyondAllowance(UsageInvoiceLine line) =>
        line switch
        {
            { IncludedQuantity: { } included, UsedQuantity: { } used, PlaceCount: { } places } =>
                $"usage beyond each place's own allowance ({places} {(places == 1 ? "place" : "places")}: " +
                $"{MeterQuantity.Describe(included)} included, {MeterQuantity.Describe(used)} used between them)",
            { IncludedQuantity: { } included, UsedQuantity: { } used, IncludedPerSeat: { } perSeat, Seats: { } seats } =>
                $"usage beyond the {MeterQuantity.Describe(included)} included " +
                $"({MeterQuantity.Describe(perSeat)} × {seats} {(seats == 1 ? "seat" : "seats")}; " +
                $"{MeterQuantity.Describe(used)} used)",
            { IncludedQuantity: { } included, UsedQuantity: { } used } =>
                $"usage beyond the {MeterQuantity.Describe(included)} included " +
                $"({MeterQuantity.Describe(used)} used)",
            _ => "usage beyond the included allowance"
        };

    /// <summary>What a meter is called on an invoice: its display name, or its key where it has none.</summary>
    private static string MeterLabel(PlanMeter meter) =>
        meter.DisplayName is { Length: > 0 } name ? name : meter.MeterKey;

    /// <summary>
    /// The lines a charge breaks into: one per purchased quantity item, or one for the whole plan.
    /// </summary>
    /// <remarks>
    /// Descriptive, not authoritative. The totals in <see cref="FinancialDocumentAmounts"/> are what
    /// reconcile against the bank; these say what the subscriber bought. A settlement gets a single
    /// line and defers to its two-sided breakdown, because "3 seats" is not what a mid-period plan
    /// change charged for.
    /// </remarks>
    /// <param name="opening">
    /// The opening charge's halves, when it bought a year alongside its stub. Default for every
    /// other charge, and for an opening charge whose breakdown could not be recomposed — which is
    /// the case that must keep saying one thing, because nothing is known about how it divides.
    /// </param>
    /// <param name="usageLines">
    /// A usage charge's per-meter, per-rate-band breakdown, where <see cref="MeteredLinesAsync"/>
    /// could recover one that reconciles against what was charged. Null otherwise, and a usage
    /// charge then states its total alone, exactly as it did before the breakdown existed.
    /// </param>
    private static List<FinancialDocumentLine> LinesFor(
        DocumentTerms terms,
        SubscriptionChargeKind chargeKind,
        FinancialDocumentAmounts amounts,
        SubscriptionDetail? subscription = null,
        FinancialDocumentPeriod? period = null,
        OpeningCharge opening = default,
        List<FinancialDocumentLine>? usageLines = null,
        SubscriptionSettlementBreakdown? settlement = null,
        DateTime changedAtUtc = default)
    {
        if (chargeKind is SubscriptionChargeKind.PlanChange or
            SubscriptionChargeKind.QuantityChange &&
            settlement is not null && period is not null)
        {
            return ChangeLines(terms, chargeKind, amounts, settlement, period, changedAtUtc);
        }

        // A change recorded before its settlement was: the one thing the payment alone can say.
        if (chargeKind is SubscriptionChargeKind.PlanChange or
            SubscriptionChargeKind.QuantityChange)
        {
            return
            [
                new FinancialDocumentLine
                {
                    Description = chargeKind == SubscriptionChargeKind.PlanChange
                        ? $"Plan change to {terms.Subject.PlanName}"
                        : $"Quantity change on {terms.Subject.PlanName}",
                    AmountMinor = amounts.NetSubtotalMinor
                }
            ];
        }

        if (chargeKind == SubscriptionChargeKind.CreditPurchase)
        {
            // The frozen line, or — for a purchase whose obligation could not be recorded — the
            // one thing that can honestly be said about it from the payment alone.
            return usageLines is { Count: > 0 }
                ? usageLines
                :
                [
                    new FinancialDocumentLine
                    {
                        Description = $"Credits on {terms.Subject.PlanName}",
                        AmountMinor = amounts.GrossSubtotalMinor
                    }
                ];
        }

        if (chargeKind == SubscriptionChargeKind.Usage)
        {
            if (usageLines is { Count: > 0 })
            {
                return usageLines;
            }

            return
            [
                new FinancialDocumentLine
                {
                    Description =
                        $"Overage on {terms.Subject.PlanName}: usage beyond the included allowance",
                    AmountMinor = amounts.NetSubtotalMinor
                }
            ];
        }

        // Spec 008: a prepaid opening charge is the calendar stub, when there is one, and then the
        // N whole periods as one line priced for the term, each over its own dates.
        if (chargeKind == SubscriptionChargeKind.Initial &&
            subscription is { PrepaidPeriods: > 1 } prepaid &&
            period is not null)
        {
            var zone = period.TimeZoneId;
            var periods = prepaid.PrepaidPeriods;
            var termStartUtc = period.StartUtc;
            var stubGrossMinor = 0L;
            List<FinancialDocumentLine> lines = [];

            if (prepaid.InitialChargeProrated && opening.Amounts is not null)
            {
                // A yearly stub was priced from its monthly basis; a monthly stub from the price.
                // shortcut: a monthly stub ends at the current period's end, which holds while the
                // invoice is issued before the first renewal (it is, seconds after activation).
                var stubEndUtc = opening.Year?.StartUtc ?? prepaid.CurrentPeriodEndUtc;
                var stubPrice = prepaid.Price;
                var stubQuantityItems = terms.QuantityItems.ToList();
                var yearlyStub = opening.Year is not null && CalendarBillingAlignment.TryStubBasis(
                    prepaid.Price,
                    terms.QuantityItems,
                    out stubPrice,
                    out stubQuantityItems);

                stubGrossMinor = opening.StubGrossMinor;
                lines.AddRange(PeriodLines(
                    terms,
                    yearlyStub ? stubQuantityItems : terms.QuantityItems,
                    yearlyStub ? stubPrice.UnitAmountMinor : terms.Subject.UnitAmountMinor,
                    stubGrossMinor,
                    ServiceRange(period.StartUtc, stubEndUtc, zone)));
                termStartUtc = stubEndUtc;
            }

            lines.AddRange(PeriodLines(
                terms,
                terms.QuantityItems,
                terms.Subject.UnitAmountMinor * periods,
                amounts.GrossSubtotalMinor - stubGrossMinor,
                $"{periods} × {prepaid.Price.IntervalCount} {prepaid.Price.Interval}, " +
                    ServiceRange(termStartUtc, period.EndUtc, zone),
                WithLocalDates(new FinancialDocumentPeriod
                {
                    StartUtc = termStartUtc,
                    EndUtc = period.EndUtc,
                    TimeZoneId = zone
                }),
                periods));

            return lines;
        }

        // A calendar-aligned yearly signup paid for two periods at once: the days before the first
        // of the month, and the year that starts on it. One line for both would price a year's
        // worth of service against a fortnight's dates — the invoice the customer receives says
        // CHF 10,488.00 for sixteen days — so each period is stated as its own line, over its own
        // dates.
        if (opening is { Year: { } year } &&
            subscription is not null &&
            period is not null)
        {
            var zone = period.TimeZoneId;

            // The stub was priced from the monthly basis the yearly price names, so that is the
            // unit price its line has to show. A price that no longer resolves one falls back to
            // the plan's own, which is what the rest of this method would have shown anyway.
            var stubUnitAmountMinor = CalendarBillingAlignment.TryStubBasis(
                subscription.Price,
                terms.QuantityItems,
                out var stubPrice,
                out var stubQuantityItems)
                ? stubPrice.UnitAmountMinor
                : terms.Subject.UnitAmountMinor;

            return
            [
                .. PeriodLines(
                    terms,
                    stubQuantityItems ?? terms.QuantityItems,
                    stubUnitAmountMinor,
                    opening.StubGrossMinor,
                    ServiceRange(period.StartUtc, period.EndUtc, zone)),
                .. PeriodLines(
                    terms,
                    terms.QuantityItems,
                    terms.Subject.UnitAmountMinor,
                    year.GrossAmountMinor,
                    ServiceRange(year.StartUtc, year.EndUtc, zone),
                    WithLocalDates(new FinancialDocumentPeriod
                    {
                        StartUtc = year.StartUtc,
                        EndUtc = year.EndUtc,
                        TimeZoneId = zone
                    }))
            ];
        }

        return PeriodLines(
            terms,
            terms.QuantityItems,
            terms.Subject.UnitAmountMinor,
            amounts.GrossSubtotalMinor,
            periodLabel: null);
    }

    /// <summary>
    /// One period's lines: per priced unit where the price charges by units, one flat line where it
    /// does not.
    /// </summary>
    /// <param name="periodLabel">
    /// The dates this period covers, named on every line, for a charge that covers more than one.
    /// Null where the document's own period already says it.
    /// </param>
    /// <param name="linePeriod">
    /// The period for the lines' Period column, where it is not the document's own. Null otherwise.
    /// </param>
    /// <summary>
    /// A plan or quantity change as two lines: the new terms for the rest of the period, and the
    /// unused rest of the old terms as a deduction.
    /// </summary>
    /// <remarks>
    /// Both are dated from the change to the end of the period, because that is all the change
    /// bills; the subscription's whole period on the line read as a charge for days already paid.
    /// The old terms' value is the settlement's own net figure, and the new terms' is whatever makes
    /// the two add up to the document's net amount, so the lines agree with the totals to the cent.
    /// </remarks>
    private static List<FinancialDocumentLine> ChangeLines(
        DocumentTerms terms,
        SubscriptionChargeKind chargeKind,
        FinancialDocumentAmounts amounts,
        SubscriptionSettlementBreakdown settlement,
        FinancialDocumentPeriod period,
        DateTime changedAtUtc)
    {
        // shortcut: an opening-stub upgrade's year (settlement.Annual) is folded into these two lines
        // and dated to the stub's end; give it lines of its own if such invoices need the year's dates.
        var outgoingNet = ProratedNetAndTax(settlement.Outgoing).Net +
            (settlement.Annual is { } annual ? ProratedNetAndTax(annual.Outgoing).Net : 0);

        var remaining = WithLocalDates(new FinancialDocumentPeriod
        {
            StartUtc = changedAtUtc > period.StartUtc && changedAtUtc < period.EndUtc
                ? changedAtUtc
                : period.StartUtc,
            EndUtc = period.EndUtc,
            TimeZoneId = period.TimeZoneId,
            PeriodKey = period.PeriodKey
        });

        // One priced unit (seats, users) is what a quantity is counted in; a flat plan is one of
        // itself. Several priced units have no single quantity, so none is printed.
        var priced = terms.QuantityItems.Where(item => item.UnitAmountMinor != 0).ToList();
        var item = priced.Count == 1 ? priced[0] : null;
        var flat = priced.Count == 0;

        // The old count is not stored: it is the old period's price over the unit price, which holds
        // only for a quantity change, where the unit price did not change.
        long? outgoingQuantity = flat
            ? 1
            : chargeKind == SubscriptionChargeKind.QuantityChange &&
              item is { UnitAmountMinor: > 0 } unit &&
              settlement.Outgoing.GrossAmountMinor % unit.UnitAmountMinor == 0
                ? settlement.Outgoing.GrossAmountMinor / unit.UnitAmountMinor
                : null;

        var label = item is not null ? $"{terms.Subject.PlanName} — {item.UnitLabel}" : terms.Subject.PlanName;

        // Says what the deduction is in the customer's words: time they already paid for, up to the
        // last day it covers. "Unused time on the previous quantity" was read as a mystery charge.
        var until = remaining.EndUtc == default
            ? string.Empty
            : string.Create(
                CultureInfo.InvariantCulture,
                $" until {LastDayOf(remaining):dd.MM.yyyy}");

        return
        [
            new FinancialDocumentLine
            {
                Description = label,
                Quantity = flat ? 1 : item?.Quantity,
                UnitAmountMinor = flat ? settlement.Target.GrossAmountMinor : item?.UnitAmountMinor,
                AmountMinor = amounts.NetSubtotalMinor + outgoingNet,
                Period = remaining
            },
            new FinancialDocumentLine
            {
                Description = chargeKind == SubscriptionChargeKind.PlanChange
                    ? $"Already paid on the previous plan{until}"
                    : $"Already paid{until}",
                Quantity = outgoingQuantity,
                UnitAmountMinor = flat
                    ? settlement.Outgoing.GrossAmountMinor
                    : outgoingQuantity is not null ? item?.UnitAmountMinor : null,
                AmountMinor = -outgoingNet,
                Period = remaining
            }
        ];
    }

    /// <summary>The last local day a period covers: its end is the first day it no longer does.</summary>
    private static DateOnly LastDayOf(FinancialDocumentPeriod period)
    {
        var start = LocalDay(period.StartUtc, period.TimeZoneId);
        var end = LocalDay(period.EndUtc, period.TimeZoneId);

        return end > start ? end.AddDays(-1) : start;
    }

    private static List<FinancialDocumentLine> PeriodLines(
        DocumentTerms terms,
        IReadOnlyList<SubscriptionQuantityItem> quantityItems,
        long unitAmountMinor,
        long grossMinor,
        string? periodLabel,
        FinancialDocumentPeriod? linePeriod = null,
        int periods = 1)
    {
        var suffix = periodLabel is { Length: > 0 } label ? $" ({label})" : string.Empty;

        // Quantity items can describe capacity without pricing it. A flat-fee plan commonly carries
        // a seat/user item for entitlement enforcement while the selected price has no
        // QuantityItemKey; SubscriptionQuantityBuilder correctly snapshots that item's unit amount
        // as zero. Treating its presence as proof of per-unit billing produced an invoice line at
        // CHF 0.00 beside a non-zero subtotal. Only items that actually carry money belong in the
        // financial line table. If none do, this is a flat-price plan regardless of its capacity
        // metadata and the plan price is the unit price.
        var pricedItems = quantityItems
            .Where(item => item.UnitAmountMinor != 0)
            .ToList();

        if (pricedItems.Count == 0)
        {
            return
            [
                new FinancialDocumentLine
                {
                    Description = $"{terms.Subject.PlanName}{suffix}",
                    Quantity = 1,
                    UnitAmountMinor = unitAmountMinor,
                    AmountMinor = grossMinor,
                    Period = linePeriod
                }
            ];
        }

        // Per item, and the amounts are the undiscounted product of quantity and unit price —
        // discounts appear once, as their own figures, rather than being smeared across lines where
        // they would round differently and stop adding up.
        return pricedItems
            .Select(item => new FinancialDocumentLine
            {
                Description = $"{terms.Subject.PlanName} — {item.UnitLabel}{suffix}",
                Quantity = item.Quantity,
                UnitAmountMinor = item.UnitAmountMinor * periods,
                AmountMinor = item.UnitAmountMinor * item.Quantity * periods,
                ItemKey = item.ItemKey,
                Period = linePeriod
            })
            .ToList();
    }

    /// <summary>
    /// Who the document is addressed to, falling back to the organization id.
    /// </summary>
    /// <remarks>
    /// A missing profile does not stop a document being issued. The money has moved by this point,
    /// and a subscriber with no legal name recorded still needs a record of what they paid — so the
    /// document names them by the only identifier there is. The profile requirement is enforced
    /// before the charge, where refusing costs nothing.
    /// </remarks>
    private static FinancialDocumentParty SubscriberSnapshot(
        SubscriptionDetail subscription,
        SubscriptionBillingProfile? profile) =>
        new()
        {
            OrganizationId = subscription.OrganizationId,
            OrganizationName = subscription.OrganizationName,
            LegalName = profile?.LegalName is { Length: > 0 } legalName
                ? legalName
                : subscription.OrganizationId,
            DisplayName = profile?.DisplayName,
            Address = profile?.Address,
            TaxRegistrationId = profile?.TaxRegistrationId,
            CustomerNumber = profile?.CustomerNumber
        };

    /// <summary>
    /// Gives the organization its customer number on its first document. Later documents find the
    /// number already on the profile and leave it alone, whatever plan they are for.
    /// </summary>
    private async Task EnsureCustomerNumberAsync(
        SubscriptionBillingProfile? profile,
        FinancialDocumentMerchant merchant,
        string? planFamily,
        CancellationToken cancellationToken)
    {
        if (profile is null || profile.CustomerNumber is { Length: > 0 })
        {
            return;
        }

        var candidate = await _numbers.AllocateCustomerNumberAsync(
            profile.TenantId,
            Fallback(merchant.DisplayName, merchant.LegalName),
            planFamily,
            cancellationToken);

        profile.CustomerNumber = await _profiles.ClaimCustomerNumberAsync(
            profile.TenantId,
            profile.OrganizationId,
            candidate,
            cancellationToken) ?? candidate;
    }

    /// <summary>
    /// The family of the subscription's plan, read from the live plan rather than the snapshot.
    /// </summary>
    /// <remarks>
    /// The family only, never the plan code: "tier-5" is a plan, "tier" is the family, and a plan
    /// with no family set gets the generic segment rather than a plan dressed as one. Read live
    /// because subscriptions taken before the family was snapshotted have none, and a family set on
    /// the plan today should reach the first customer number issued tomorrow without a plan change.
    /// The snapshot is the fallback for a plan that has since been deleted.
    /// </remarks>
    private async Task<string?> PlanFamilyAsync(
        SubscriptionDetail subscription,
        CancellationToken cancellationToken)
    {
        if (_catalogue is not null && subscription.Plan.PlanId is { Length: > 0 } planId)
        {
            var plan = await _catalogue.GetPlanAsync(subscription.TenantId, planId, cancellationToken);

            if (plan is not null)
            {
                return plan.FamilyCode;
            }
        }

        return subscription.Plan.FamilyCode;
    }

    private static string? Fallback(string? preferred, string? otherwise) =>
        preferred is { Length: > 0 } ? preferred : otherwise;

    private static FinancialDocumentPerson ContactSnapshot(SubscriptionBillingProfile? profile) =>
        new()
        {
            Name = profile?.BillingContactName ?? string.Empty,
            Email = profile?.BillingContactEmail
        };

    /// <summary>
    /// Who asked for the thing being billed.
    /// </summary>
    /// <remarks>
    /// The identity the transition captured, first: the person may have left the company, been
    /// renamed, or never have had a billing contact recorded, and none of that should change what a
    /// document already says about who acted.
    /// <para>
    /// Failing that, the contact recorded against the acting user id — which is that user's own name
    /// and address, not the organization's billing contact. Those two are different people whenever an
    /// employee changes a plan, and printing the second is a document naming somebody who did nothing.
    /// </para>
    /// <para>
    /// Before that contact, the buyer as the subscription captured them at signup — but only when the
    /// buyer is the one who acted. Most actors reach here as a bare id, because the settlement that
    /// issues the document runs in the worker with no session to read a name from, while signup ran in
    /// the buyer's own request and kept the name their identity provider gave.
    /// </para>
    /// <para>
    /// With no user at all, the system is named for what it actually did. <c>System renewal</c> is
    /// reserved for the clock renewing a subscription; a refund credit note says <c>System refund</c>,
    /// because a refund is not a renewal and a document should not say it was.
    /// </para>
    /// </remarks>
    private static FinancialDocumentPerson InitiatorSnapshot(
        FinancialDocumentPerson? captured,
        FinancialDocumentPerson? purchasedBy,
        SubscriptionBillingProfile? profile,
        string? userId,
        FinancialDocumentType documentType,
        string? refundId)
    {
        if (NameOf(captured?.Name, captured?.UserId) is not null)
        {
            return captured!;
        }

        var actingUserId = captured?.UserId is { Length: > 0 } capturedId ? capturedId : userId;

        if (string.IsNullOrWhiteSpace(actingUserId))
        {
            return new FinancialDocumentPerson { Name = SystemLabelFor(documentType, refundId) };
        }

        if (string.Equals(purchasedBy?.UserId, actingUserId, StringComparison.Ordinal)
            && NameOf(purchasedBy!.Name, actingUserId) is { } buyerName)
        {
            return new FinancialDocumentPerson
            {
                UserId = actingUserId,
                Name = buyerName,
                Email = purchasedBy.Email
            };
        }

        var contact = profile?.Contacts
            .FirstOrDefault(item => string.Equals(
                item.UserId,
                actingUserId,
                StringComparison.Ordinal));

        return new FinancialDocumentPerson
        {
            UserId = actingUserId,
            Name = NameOf(contact?.Name, actingUserId)
                ?? NameOf(contact?.Email, actingUserId)
                ?? NameOf(captured?.Email, actingUserId)
                ?? actingUserId,
            Email = contact?.Email is { Length: > 0 } email ? email : captured?.Email
        };
    }

    /// <summary>
    /// A name worth printing, or null. A name equal to the user id is not one: capture used to store the
    /// id as the name when the token carried none, and those contacts are still in the profile, so the
    /// fallbacks have to see past them rather than print an identifier a reader cannot recognise.
    /// </summary>
    private static string? NameOf(string? value, string? userId) =>
        value is { Length: > 0 } && !string.Equals(value, userId, StringComparison.Ordinal) ? value : null;

    private static string SystemLabelFor(FinancialDocumentType documentType, string? refundId)
    {
        if (refundId is { Length: > 0 })
        {
            return "System refund";
        }

        return documentType == FinancialDocumentType.Invoice ? "System renewal" : "System";
    }

    /// <summary>
    /// Formats the period's boundaries in the subscriber's own zone, at issue time.
    /// </summary>
    /// <remarks>
    /// Formatted now rather than at render time so a stored document needs no timezone database to
    /// display — and so a change to the platform's zone data cannot move the dates printed on an
    /// invoice that has already been sent.
    /// </remarks>
    private static FinancialDocumentPeriod WithLocalDates(FinancialDocumentPeriod period)
    {
        period.LocalStart = LocalDate(period.StartUtc, period.TimeZoneId);
        period.LocalEnd = LocalDate(period.EndUtc, period.TimeZoneId);

        return period;
    }

    private static string LocalDate(DateTime instantUtc, string timeZoneId) =>
        instantUtc == default
            ? string.Empty
            : LocalDay(instantUtc, timeZoneId).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateOnly LocalDay(DateTime instantUtc, string timeZoneId) =>
        DateOnly.FromDateTime(BillingLocalTime.TryFindTimeZone(timeZoneId, out var timeZone)
            ? BillingLocalTime.ToLocal(instantUtc, timeZone)
            : instantUtc);

    /// <summary>
    /// A period as a line description states it: its first and last local day of service.
    /// </summary>
    /// <remarks>
    /// The stored end is the boundary the next period starts at, so its own date is the first day no
    /// longer covered. Printed as-is, a stub ending on the 31st reads "to 2026-11-01" beside a Period
    /// column that says 31.10.2026 — the same rule as the template's LastServiceDay, applied here
    /// because a description is frozen into the document when it is issued.
    /// </remarks>
    private static string ServiceRange(DateTime startUtc, DateTime endUtc, string timeZoneId)
    {
        var start = LocalDay(startUtc, timeZoneId);
        var end = LocalDay(endUtc, timeZoneId);
        var last = end > start ? end.AddDays(-1) : start;

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{start:yyyy-MM-dd} to {last:yyyy-MM-dd}");
    }

    /// <summary>
    /// A recomposed opening charge: its figures, and the halves they were composed from.
    /// </summary>
    /// <param name="Amounts">Null when the charge could not be recomposed at all.</param>
    /// <param name="Year">
    /// The year collected with the charge, where one was. Null for an ordinary opening charge,
    /// which is one period and needs no splitting.
    /// </param>
    /// <param name="StubGrossMinor">
    /// The opening period's own undiscounted amount — what is left of the gross subtotal once the
    /// year's share of it is taken out.
    /// </param>
    private readonly record struct OpeningCharge(
        FinancialDocumentAmounts? Amounts = null,
        PendingAnnualPeriod? Year = null,
        long StubGrossMinor = 0);

    /// <summary>
    /// What a document says the money was for, as of the event rather than as of now.
    /// </summary>
    /// <param name="Subject">The plan and price the event was priced against.</param>
    /// <param name="QuantityItems">The units held at the time, which is what the lines describe.</param>
    private readonly record struct DocumentTerms(
        FinancialDocumentSubject Subject,
        IReadOnlyList<SubscriptionQuantityItem> QuantityItems);
}
