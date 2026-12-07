using FluentValidation;
using Microsoft.Extensions.Options;
using Payment.DomainService.Enums;
using Payment.DomainService.Utilities;
using Subscription.DomainService.Entities;
using Subscription.DomainService.Enums;
using Subscription.DomainService.Repositories;
using Subscription.DomainService.Requests;
using Subscription.DomainService.Scheduling;
using Subscription.DomainService.Responses;
using Subscription.DomainService.Utilities;
using Subscription.DomainService.Validators;

namespace Subscription.DomainService.Services;

public sealed class SubscriptionFinancialDocumentHistoryService :
    ISubscriptionFinancialDocumentHistoryService
{
    private const int MaximumPageSize = 100;

    private readonly ISubscriptionContextResolver _context;
    private readonly ISubscriptionFinancialDocumentRepository _documents;
    private readonly IFinancialDocumentFileStore _files;
    private readonly IOptions<PaymentOptions> _paymentOptions;
    private readonly IValidator<RecordFinancialDocumentPaymentRequest> _paymentValidator;
    private readonly ISubscriptionFinancialDocumentDeliveryService? _delivery;
    private readonly ISubscriptionWorkScheduler? _scheduler;
    private readonly TimeProvider _time;
    private readonly ISubscriptionAuditTrail? _audit;

    public SubscriptionFinancialDocumentHistoryService(
        ISubscriptionContextResolver context,
        ISubscriptionFinancialDocumentRepository documents,
        IFinancialDocumentFileStore files,
        IOptions<PaymentOptions> paymentOptions,
        IValidator<RecordFinancialDocumentPaymentRequest> paymentValidator,
        ISubscriptionWorkScheduler? scheduler = null,
        TimeProvider? time = null,
        ISubscriptionFinancialDocumentDeliveryService? delivery = null,
        ISubscriptionAuditTrail? audit = null)
    {
        _audit = audit;
        _context = context;
        _documents = documents;
        _files = files;
        _paymentOptions = paymentOptions;
        _paymentValidator = paymentValidator;
        _delivery = delivery;
        _scheduler = scheduler;
        _time = time ?? TimeProvider.System;
    }

    public async Task<SubscriptionOperationResult<SubscriptionFinancialDocumentResendResponse>>
        ResendAsync(
            string documentId,
            string correlationId,
            CancellationToken cancellationToken)
    {
        var resolution = await _context.ResolveAsync(correlationId, null, cancellationToken);

        if (resolution.Context is not { } context)
        {
            return resolution.ToFailure<SubscriptionFinancialDocumentResendResponse>(correlationId);
        }

        // The console alone. Whoever calls this is accepting that the subscriber may receive the same
        // invoice twice — the automatic path refuses to take that risk on anybody's behalf, and letting
        // a subscriber take it for themselves would put the decision with the person who bears none of
        // the consequences of a duplicate arriving at somebody else's finance mailbox.
        if (!PaymentOrganizationScope.RequestMayNameOrganization(
                context.OrganizationId,
                _paymentOptions.Value))
        {
            return SubscriptionOperationResult<SubscriptionFinancialDocumentResendResponse>.Failure(
                PaymentFailureKind.Validation,
                "subscription_document_resend_forbidden",
                "Only the platform console may resend a financial document.",
                correlationId);
        }

        var document = await _documents.GetAsync(context.TenantId, documentId, cancellationToken);

        if (document is null)
        {
            return SubscriptionOperationResult<SubscriptionFinancialDocumentResendResponse>.Failure(
                PaymentFailureKind.NotFound,
                "subscription_document_not_found",
                "No such financial document.",
                correlationId);
        }

        if (document.BillingContact.Email is not { Length: > 0 })
        {
            // Nothing to resend to. Refused rather than queued, because queueing would spend an
            // attempt discovering what is already known and report it as a delivery failure.
            return SubscriptionOperationResult<SubscriptionFinancialDocumentResendResponse>.Failure(
                PaymentFailureKind.Validation,
                "subscription_document_no_recipient",
                "This document names no billing contact to send to.",
                correlationId);
        }

        // Reopened first, and the generation it returns is what the queue item is keyed on. The queue
        // admits one item per occurrence and enforces that over finished items too, so scheduling under
        // the first delivery's key would be refused as a duplicate of work that already ran — which is
        // exactly what this used to do, and it reported success for a resend that was never queued.
        if (await _documents.TryReopenDeliveryAsync(
                context.TenantId,
                documentId,
                cancellationToken) is not { } reopening)
        {
            return SubscriptionOperationResult<SubscriptionFinancialDocumentResendResponse>.Failure(
                PaymentFailureKind.Conflict,
                "subscription_document_resend_conflict",
                "The document's delivery could not be reopened. Read it again and retry.",
                correlationId);
        }

        // A send that was already outstanding needs nothing further. Queueing a second item would
        // key it on a second generation, and both items share the one document-level mail claim — so
        // the first would send and the second would find the claim taken and send nothing. Reported
        // as joined rather than queued, because a double click has succeeded and has not caused a
        // second email.
        var status = reopening.JoinedPending
            ? FinancialDocumentResendStatus.JoinedPending
            : await ScheduleResendAsync(
                context.TenantId,
                document,
                reopening.Generation,
                correlationId,
                cancellationToken);

        // On the subscriber's own timeline, under their organization rather than the console's, so
        // the organization sees that its invoice was sent again and by whom.
        if (_audit is not null)
        {
            await _audit.RecordAsync(
                new SubscriptionAuditEvent
                {
                    TenantId = context.TenantId,
                    OrganizationId = document.OrganizationId,
                    SubscriptionId = string.IsNullOrWhiteSpace(document.SubscriptionId)
                        ? null
                        : document.SubscriptionId,
                    AggregateType = "FinancialDocument",
                    AggregateId = document.ItemId,
                    AggregateCode = document.DocumentNumber,
                    OperationId = correlationId,
                    CorrelationId = correlationId,
                    Operation = "InvoiceResend",
                    Stage = "Completed",
                    Outcome = status.ToString(),
                    Source = "Api",
                    ActorId = context.ActorId,
                    UserId = context.UserId,
                    Detail = $"Document {document.DocumentNumber} queued for resend",
                    OccurredAtUtc = _time.GetUtcNow().UtcDateTime
                },
                cancellationToken);
        }

        return SubscriptionOperationResult<SubscriptionFinancialDocumentResendResponse>.Success(
            new SubscriptionFinancialDocumentResendResponse
            {
                DocumentId = document.ItemId,
                DocumentNumber = document.DocumentNumber,
                Recipient = document.BillingContact.Email,
                MessageId = SubscriptionFinancialDocumentDeliveryService.MailMessageIdFor(document),
                ResendGeneration = reopening.Generation,
                Status = status
            },
            correlationId);
    }

    public async Task<SubscriptionOperationResult<SubscriptionFinancialDocumentResponse>>
        RecordPaymentAsync(
            string documentId,
            RecordFinancialDocumentPaymentRequest request,
            string correlationId,
            CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var invalid = await SubscriptionValidation.CheckAsync<
            RecordFinancialDocumentPaymentRequest,
            SubscriptionFinancialDocumentResponse>(
            _paymentValidator,
            request,
            "subscription_request_invalid",
            "The payment is invalid.",
            correlationId,
            cancellationToken);

        if (invalid is not null)
        {
            return invalid;
        }

        var resolution = await _context.ResolveAsync(
            correlationId,
            request.OrganizationId,
            cancellationToken);

        if (resolution.Context is not { } context)
        {
            return resolution.ToFailure<SubscriptionFinancialDocumentResponse>(correlationId);
        }

        var document = await _documents.GetAsync(context.TenantId, documentId, cancellationToken);

        // One answer for absent and for another organization's, as for the PDF.
        if (document is null ||
            !string.Equals(document.OrganizationId, context.OrganizationId, StringComparison.Ordinal))
        {
            return SubscriptionOperationResult<SubscriptionFinancialDocumentResponse>.Failure(
                PaymentFailureKind.NotFound,
                "financial_document_not_found",
                "No such financial document.",
                correlationId);
        }

        if (document.DocumentType == FinancialDocumentType.CreditNote)
        {
            return SubscriptionOperationResult<SubscriptionFinancialDocumentResponse>.Failure(
                PaymentFailureKind.Conflict,
                "financial_document_not_collectable",
                "A credit note is not collected, so no payment can be recorded against it.",
                correlationId);
        }

        if (document.PaymentStatus == FinancialDocumentPaymentStatus.Unpaid)
        {
            var recorded = await _documents.TryRecordPaymentAsync(
                context.TenantId,
                documentId,
                request.PaidAtUtc is { } paidAt
                    ? RecordFinancialDocumentPaymentRequestValidator.AsUtc(paidAt)
                    : _time.GetUtcNow().UtcDateTime,
                request.Reference?.Trim(),
                context.UserId,
                cancellationToken);

            // Re-read whatever the update returned: on a lost race the stored values are the other
            // writer's, and the pre-read snapshot would still say Unpaid.
            document = await _documents.GetAsync(context.TenantId, documentId, cancellationToken)
                ?? document;

            // The stored PDF still says Unpaid. Replace it, quietly: no mail, and a renderer outage
            // costs only a stale PDF -- the API and console already show Paid.
            if (recorded && _delivery is not null)
            {
                await _delivery.RerenderStoredPdfAsync(context.TenantId, documentId, cancellationToken);
            }
        }

        // Already paid, or paid by a concurrent call: the first recording stands.
        return SubscriptionOperationResult<SubscriptionFinancialDocumentResponse>.Success(
            Map(document, request.OrganizationId),
            correlationId);
    }

    /// <summary>
    /// Queues the reopened send, and says whether it got there.
    /// </summary>
    /// <remarks>
    /// Queued rather than sent inline. The request returns as soon as the intent is durable, and the
    /// send happens on the same work type every other delivery uses — so a resend cannot behave
    /// differently from a first attempt, which is the point of reopening rather than special-casing.
    /// <para>
    /// A failed queue write is not a failed resend. Reopening is committed to the document, and the
    /// delivery sweep finds outstanding documents by their delivery state without needing a key, so the
    /// send is waiting for that sweep instead. Said plainly rather than reported as success, because
    /// the two are different amounts of soon.
    /// </para>
    /// </remarks>
    private async Task<FinancialDocumentResendStatus> ScheduleResendAsync(
        string tenantId,
        SubscriptionFinancialDocument document,
        int generation,
        string correlationId,
        CancellationToken cancellationToken)
    {
        if (_scheduler is null)
        {
            return FinancialDocumentResendStatus.AwaitingSweep;
        }

        var queued = await _scheduler.TryScheduleAsync(
            SubscriptionWorkType.FinancialDocumentDelivery,
            tenantId,
            SubscriptionFinancialDocumentDeliveryService.DeliveryWorkKeyFor(
                document.ItemId,
                generation),
            _time.GetUtcNow().UtcDateTime,
            correlationId,
            document.ItemId,
            document.OrganizationId,
            cancellationToken);

        return queued
            ? FinancialDocumentResendStatus.Queued
            : FinancialDocumentResendStatus.AwaitingSweep;
    }

    public async Task<SubscriptionOperationResult<SubscriptionFinancialDocumentHistoryResponse>>
        ListAsync(
            GetFinancialDocumentsRequest request,
            string correlationId,
            CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.PageSize is < 1 or > MaximumPageSize)
        {
            return Invalid(
                correlationId,
                nameof(request.PageSize),
                $"PageSize must be between 1 and {MaximumPageSize}.");
        }

        if (request.IssuedFromUtc is { } from &&
            request.IssuedToUtc is { } to &&
            from > to)
        {
            return Invalid(
                correlationId,
                nameof(request.IssuedFromUtc),
                "IssuedFromUtc must not be later than IssuedToUtc.");
        }

        var resolution = await _context.ResolveAsync(
            correlationId,
            request.OrganizationId,
            cancellationToken);

        if (resolution.Context is not { } context)
        {
            return resolution.ToFailure<SubscriptionFinancialDocumentHistoryResponse>(
                correlationId);
        }

        FinancialDocumentCursor? after = null;
        if (request.After is not null &&
            !FinancialDocumentCursorCodec.TryDecode(
                request.After,
                context.OrganizationId,
                out after))
        {
            return Invalid(correlationId, nameof(request.After), "After is not a valid cursor.");
        }

        var page = await _documents.ListAsync(
            context.TenantId,
            context.OrganizationId,
            request.SubscriptionId,
            request.DocumentType,
            request.Status,
            request.PaymentStatus,
            request.IssuedFromUtc?.ToUniversalTime(),
            request.IssuedToUtc?.ToUniversalTime(),
            request.PageSize,
            after,
            cancellationToken,
            request.StandaloneCreditsOnly);

        var last = page.Items.LastOrDefault();

        return SubscriptionOperationResult<SubscriptionFinancialDocumentHistoryResponse>.Success(
            new SubscriptionFinancialDocumentHistoryResponse
            {
                Items = [.. page.Items.Select(
                    document => Map(document, request.OrganizationId))],
                PageInfo = new SubscriptionFinancialDocumentPageInfoResponse
                {
                    PageSize = request.PageSize,
                    HasNextPage = page.HasMore,
                    NextCursor = page.HasMore && last is not null
                        ? FinancialDocumentCursorCodec.Encode(
                            context.OrganizationId,
                            new FinancialDocumentCursor(last.IssuedAtUtc, last.ItemId))
                        : null
                }
            },
            correlationId);
    }

    public async Task<SubscriptionOperationResult<SubscriptionInvoiceDocument>> GetPdfAsync(
        string documentId,
        string? requestedOrganizationId,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var resolution = await _context.ResolveAsync(
            correlationId,
            requestedOrganizationId,
            cancellationToken);

        if (resolution.Context is not { } context)
        {
            return resolution.ToFailure<SubscriptionInvoiceDocument>(correlationId);
        }

        // Tried as a document id first and as a payment id second, so the route the old
        // payment-derived history handed out keeps working against the new ledger. A client holding
        // a bookmarked payment id gets the application's own invoice rather than a 404, and only a
        // payment with no document at all falls through to the provider's copy.
        var document =
            await _documents.GetAsync(context.TenantId, documentId, cancellationToken)
            ?? await _documents.FindBySourceKeyAsync(
                context.TenantId,
                FinancialDocumentSourceKey.ForPayment(documentId),
                cancellationToken);

        // One answer for absent and for another organization's. Distinguishing them would let a
        // caller enumerate the tenant's documents by the shape of the refusal.
        if (document is null ||
            !string.Equals(
                document.OrganizationId,
                context.OrganizationId,
                StringComparison.Ordinal))
        {
            return NotFound(correlationId);
        }

        if (document.Delivery.StorageId is not { Length: > 0 } storageId)
        {
            // Issued but not yet rendered. A distinct code from "not found", because the answer to
            // this one is to try again shortly rather than to conclude the document does not exist.
            return SubscriptionOperationResult<SubscriptionInvoiceDocument>.Failure(
                PaymentFailureKind.Unavailable,
                "subscription_document_pdf_pending",
                "This document has been issued but its PDF is not ready yet.",
                correlationId);
        }

        var content = await _files.ReadAsync(storageId, cancellationToken);
        if (content is not { Length: > 0 })
        {
            return SubscriptionOperationResult<SubscriptionInvoiceDocument>.Failure(
                PaymentFailureKind.Unavailable,
                "subscription_document_pdf_unavailable",
                "This document's PDF could not be fetched right now.",
                correlationId);
        }

        return SubscriptionOperationResult<SubscriptionInvoiceDocument>.Success(
            new SubscriptionInvoiceDocument(
                content,
                "application/pdf",
                SubscriptionFinancialDocumentDeliveryService.FileNameFor(document)),
            correlationId);
    }

    private static SubscriptionFinancialDocumentResponse Map(
        SubscriptionFinancialDocument document,
        string? requestedOrganizationId)
    {
        var downloadUrl =
            $"/api/subscriptions/invoices/{Uri.EscapeDataString(document.ItemId)}/pdf";

        if (!string.IsNullOrWhiteSpace(requestedOrganizationId))
        {
            // Echoed back so a console client can follow the link without re-deciding whose
            // documents it was looking at.
            downloadUrl += $"?organizationId={Uri.EscapeDataString(requestedOrganizationId)}";
        }

        return new SubscriptionFinancialDocumentResponse
        {
            DocumentId = document.ItemId,
            DocumentNumber = document.DocumentNumber,
            DocumentType = document.DocumentType.ToString(),
            Status = document.Status.ToString(),
            PaymentStatus = document.PaymentStatus.ToString(),
            PaidAtUtc = document.PaidAtUtc,
            PaymentReference = document.PaymentReference,
            OrganizationId = document.OrganizationId,
            CollectionMethod = document.CollectionMethod.ToString(),
            IssuedAtUtc = document.IssuedAtUtc,
            SubscriptionId = document.SubscriptionId,
            CurrencyCode = document.CurrencyCode,
            PlanCode = document.Subject.PlanCode,
            PlanName = document.Subject.PlanName,
            PeriodStartUtc = Nullable(document.Period.StartUtc),
            PeriodEndUtc = Nullable(document.Period.EndUtc),
            PeriodLocalStart = Blank(document.Period.LocalStart),
            PeriodLocalEnd = Blank(document.Period.LocalEnd),
            TimeZoneId = document.Period.TimeZoneId,
            Amounts = new FinancialDocumentAmountsResponse
            {
                GrossSubtotalMinor = document.Amounts.GrossSubtotalMinor,
                AutomaticDiscountMinor = document.Amounts.AutomaticDiscountMinor,
                QuantityDiscountMinor = document.Amounts.QuantityDiscountMinor,
                PromotionalDiscountMinor = document.Amounts.PromotionalDiscountMinor,
                NetSubtotalMinor = document.Amounts.NetSubtotalMinor,
                TaxRateBasisPoints = document.Amounts.TaxRateBasisPoints,
                TaxMode = document.Amounts.TaxMode,
                TaxAmountMinor = document.Amounts.TaxAmountMinor,
                CreditAppliedMinor = document.Amounts.CreditAppliedMinor,
                RoundingAdjustmentMinor = document.Amounts.RoundingAdjustmentMinor,
                TotalMinor = document.Amounts.TotalMinor,
                AutomaticDiscountBasisPoints = document.Amounts.AutomaticDiscountBasisPoints,
                QuantityDiscountBasisPoints = document.Amounts.QuantityDiscountBasisPoints,
                DiscountCombination = document.Amounts.DiscountCombination,
                PromotionCode = document.Amounts.PromotionCode
            },
            Settlement = document.Settlement is { } settlement
                ? new FinancialDocumentSettlementResponse
                {
                    Outgoing = Side(settlement.Outgoing),
                    Target = Side(settlement.Target),
                    CreditConsumedMinor = settlement.CreditConsumedMinor,
                    NetSettlementMinor = settlement.NetSettlementMinor
                }
                : null,
            Lines = [.. document.Lines.Select(line => new FinancialDocumentLineResponse
            {
                Description = line.Description,
                Quantity = line.Quantity,
                UnitAmountMinor = line.UnitAmountMinor,
                AmountMinor = line.AmountMinor,
                ItemKey = line.ItemKey
            })],
            Trial = document.Trial is { } trial
                ? new FinancialDocumentTrialResponse
                {
                    StartsAtUtc = trial.StartsAtUtc,
                    EndsAtUtc = trial.EndsAtUtc,
                    RequiresPaymentMethod = trial.RequiresPaymentMethod,
                    FirstBillingAtUtc = trial.FirstBillingAtUtc
                }
                : null,
            SubscriberLegalName = document.Subscriber.LegalName,
            BillingContactName = document.BillingContact.Name,
            BillingContactEmail = document.BillingContact.Email,
            InitiatedByName = document.InitiatedBy.Name,
            InitiatedByUserId = document.InitiatedBy.UserId,
            PaymentDetailId = document.PaymentDetailId,
            RefundId = document.RefundId,
            OriginalDocumentId = document.OriginalDocumentId,
            OriginalDocumentNumber = document.OriginalDocumentNumber,
            IsPdfAvailable = document.Delivery.StorageId is { Length: > 0 },
            IsAbandoned = document.Delivery.State == FinancialDocumentDeliveryState.Abandoned,
            LastErrorCode = document.Delivery.LastErrorCode,
            PdfContentHash = document.Delivery.ContentHash,
            DownloadUrl = downloadUrl
        };
    }

    private static FinancialDocumentSettlementSideResponse Side(
        Payment.DomainService.Entities.SubscriptionSettlementSide side) =>
        new()
        {
            GrossAmountMinor = side.GrossAmountMinor,
            BuiltInDiscountMinor = side.BuiltInDiscountMinor,
            PromotionalDiscountMinor = side.PromotionalDiscountMinor,
            TaxAmountMinor = side.TaxAmountMinor,
            PeriodTotalMinor = side.PeriodTotalMinor,
            ProratedValueMinor = side.ProratedValueMinor
        };

    private static DateTime? Nullable(DateTime value) => value == default ? null : value;

    private static string? Blank(string value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;

    private static SubscriptionOperationResult<SubscriptionInvoiceDocument> NotFound(
        string correlationId) =>
        SubscriptionOperationResult<SubscriptionInvoiceDocument>.Failure(
            PaymentFailureKind.NotFound,
            "subscription_document_not_found",
            "No document was found.",
            correlationId);

    private static SubscriptionOperationResult<SubscriptionFinancialDocumentHistoryResponse> Invalid(
        string correlationId,
        string field,
        string message) =>
        SubscriptionOperationResult<SubscriptionFinancialDocumentHistoryResponse>.Failure(
            PaymentFailureKind.Validation,
            "subscription_document_query_invalid",
            "The document query is invalid.",
            correlationId,
            new Dictionary<string, string[]> { [field] = [message] });
}
