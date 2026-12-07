using Microsoft.Extensions.Logging;
using Payment.DomainService.Entities;
using Payment.DomainService.Enums;
using Payment.DomainService.Outbox;
using Payment.DomainService.Repositories;
using Payment.DomainService.Utilities;

namespace Payment.DomainService.Services;

public sealed class PaymentWebhookStateTransitionService : IPaymentWebhookStateTransitionService
{
    private readonly IPaymentRepository _payments;
    private readonly IStoredPaymentMethodLifecycleService
        _storedPaymentMethods;
    private readonly IPaymentOutboxEventFactory _events;
    private readonly ICurrencyMinorUnitResolver _minorUnits;
    private readonly IPaymentRefundWebhookStateTransitionService
        _refundTransitions;
    private readonly IPaymentCaptureWebhookStateTransitionService
        _captureTransitions;
    private readonly IPaymentMethodSetupWebhookStateTransitionService
        _setupTransitions;
    private readonly ILogger<PaymentWebhookStateTransitionService> _logger;

    public PaymentWebhookStateTransitionService(
        IPaymentRepository payments,
        IStoredPaymentMethodLifecycleService storedPaymentMethods,
        IPaymentOutboxEventFactory events,
        ICurrencyMinorUnitResolver minorUnits,
        IPaymentRefundWebhookStateTransitionService
            refundTransitions,
        IPaymentCaptureWebhookStateTransitionService
            captureTransitions,
        IPaymentMethodSetupWebhookStateTransitionService
            setupTransitions,
        ILogger<PaymentWebhookStateTransitionService> logger)
    {
        _payments = payments;
        _storedPaymentMethods = storedPaymentMethods;
        _events = events;
        _minorUnits = minorUnits;
        _refundTransitions = refundTransitions;
        _captureTransitions = captureTransitions;
        _setupTransitions = setupTransitions;
        _logger = logger;
    }

    private const string CheckoutSessionExpired = "checkout.session.expired";

    public async Task ApplyAsync(PaymentWebhookInbox webhook, CancellationToken cancellationToken)
    {
        using var scope = _logger.BeginScope(new Dictionary<string, object?>
        {
            ["TenantId"] = PaymentLogValue.Id(webhook.TenantId),
            ["WebhookIdHash"] = PaymentLogValue.Hash(webhook.WebhookId),
            ["WebhookType"] = PaymentLogValue.Label(webhook.WebhookType),
            ["EventCode"] = PaymentLogValue.Label(webhook.EventCode),
            ["PaymentId"] = PaymentLogValue.Id(
                webhook.NormalizedPayload.PaymentDetailId),
            ["ProviderEventIdHash"] = PaymentLogValue.Hash(
                webhook.PspReference ?? webhook.NormalizedPayload.EventId)
        });

        _logger.LogInformation(
            "Webhook state transition evaluation started EventDateUtc={EventDateUtc}",
            webhook.EventDateUtc);

        switch (webhook.Intent)
        {
            case WebhookIntent.StoredMethod:
                _logger.LogInformation(
                    "Webhook state transition selected Flow=stored_payment_method");

                await _storedPaymentMethods.ApplyTokenEventAsync(
                    webhook,
                    cancellationToken);

                _logger.LogInformation(
                    "Webhook state transition completed Flow=stored_payment_method");

                return;

            case WebhookIntent.Refund:
                _logger.LogInformation(
                    "Webhook state transition selected Flow=payment_refund");

                await _refundTransitions.ApplyAsync(webhook, cancellationToken);

                return;

            case WebhookIntent.Capture:
                _logger.LogInformation(
                    "Webhook state transition selected Flow=payment_capture");

                await _captureTransitions.ApplyAsync(webhook, cancellationToken);

                return;

            case WebhookIntent.PaymentMethodSetup:
                _logger.LogInformation(
                    "Webhook state transition selected Flow=payment_method_setup");

                await _setupTransitions.ApplyAsync(webhook, cancellationToken);

                return;

            // A session that ended without being used. A card-setup session is closed by its own
            // handler, which leaves every other flow alone. An expired charge session is then
            // recorded below as a refusal, exactly as the checkout reconciler records one it
            // finds expired; without that the payment stays PROCESSING for good.
            case WebhookIntent.Cancelled:
                await _setupTransitions.ApplyAsync(webhook, cancellationToken);

                if (!string.Equals(webhook.EventCode, CheckoutSessionExpired, StringComparison.Ordinal))
                {
                    return;
                }

                break;

            case WebhookIntent.AuthorizationExpired:
            case WebhookIntent.AuthorizationCancelled:
                await ApplyAuthorizationReleaseAsync(webhook, cancellationToken);

                return;

            case WebhookIntent.Authorization:
                break;

            default:
                _logger.LogInformation(
                    "Webhook state transition skipped Reason=unsupported_event Intent={Intent}",
                    webhook.Intent);

                return;
        }

        var payload = webhook.NormalizedPayload;
        if (string.IsNullOrWhiteSpace(payload.PaymentDetailId) ||
            string.IsNullOrWhiteSpace(payload.PspReference) ||
            !payload.Success.HasValue)
        {
            _logger.LogError(
                "Webhook state transition rejected Reason=incomplete_normalized_authorisation HasPaymentId={HasPaymentId} HasPspReference={HasPspReference} HasSuccess={HasSuccess}",
                !string.IsNullOrWhiteSpace(payload.PaymentDetailId),
                !string.IsNullOrWhiteSpace(payload.PspReference),
                payload.Success.HasValue);

            throw new InvalidOperationException("Incomplete normalized authorisation event.");
        }

        _logger.LogInformation(
            "Webhook state transition loading payment");

        var payment = await _payments.GetByIdAsync(
            webhook.TenantId,
            payload.PaymentDetailId,
            cancellationToken);

        if (payment == null)
        {
            _logger.LogError(
                "Webhook state transition rejected Reason=payment_not_found");

            throw new InvalidOperationException("Payment reference was not found.");
        }

        _logger.LogInformation(
            "Webhook state transition payment loaded CurrentPaymentStatus={CurrentPaymentStatus} Currency={Currency}",
            PaymentLogValue.Label(payment.PaymentStatus),
            PaymentLogValue.Label(payment.CurrencyCode));

        // Only a hosted checkout still waiting on its session is ended by that session expiring.
        // A setup record was handled above; anything already decided keeps its outcome, because
        // the authorisation write does not check the current status.
        if (webhook.Intent == WebhookIntent.Cancelled &&
            !(payment.PaymentFlow == PaymentFlows.HostedCheckout &&
              payment.PaymentStatus == PaymentStatuses.Processing &&
              payment.WebhookConfirmedAtUtc is null))
        {
            _logger.LogInformation(
                "Webhook state transition skipped Reason=checkout_expiry_not_applicable PaymentFlow={PaymentFlow} CurrentPaymentStatus={CurrentPaymentStatus}",
                PaymentLogValue.Label(payment.PaymentFlow),
                PaymentLogValue.Label(payment.PaymentStatus));

            return;
        }

        // A declined attempt in a hosted session the shopper can still retry in. Only a hosted
        // checkout has such a session: an off-session charge's failure is its final answer. Once
        // the provider has confirmed anything, the existing path handles the event as before.
        if (payload is { Success: false, FailureIsAttemptOnly: true } &&
            payment.PaymentFlow == PaymentFlows.HostedCheckout &&
            payment.WebhookConfirmedAtUtc is null)
        {
            _logger.LogInformation(
                "Webhook state transition skipped Reason=attempt_failed_session_open FailureCode={FailureCode}",
                PaymentLogValue.Label(payload.ProviderFailureCode));

            return;
        }

        if (!_minorUnits.TryConvert(
                payment.PreciseAmount,
                payment.CurrencyCode,
                out var expectedAmount))
        {
            _logger.LogError(
                "Webhook state transition rejected Reason=currency_minor_unit_conversion_failed Currency={Currency}",
                PaymentLogValue.Label(payment.CurrencyCode));

            throw new InvalidOperationException("Payment amount could not be converted to minor units.");
        }

        if (payload.AmountMinorUnits != expectedAmount ||
            !string.Equals(
                payload.CurrencyCode,
                payment.CurrencyCode,
                StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogError(
                "Webhook state transition rejected Reason=amount_or_currency_mismatch ExpectedAmountMinor={ExpectedAmountMinor} ActualAmountMinor={ActualAmountMinor} ExpectedCurrency={ExpectedCurrency} ActualCurrency={ActualCurrency}",
                expectedAmount,
                payload.AmountMinorUnits,
                PaymentLogValue.Label(payment.CurrencyCode),
                PaymentLogValue.Label(payload.CurrencyCode));

            throw new InvalidOperationException("Authorisation amount did not match the payment.");
        }

        _logger.LogInformation(
            "Webhook authorisation amount and currency validated AmountMinor={AmountMinor} Currency={Currency}",
            expectedAmount,
            PaymentLogValue.Label(payment.CurrencyCode));

        // What the provider says beats what the payment was configured to do. A provider that
        // reports capture separately says nothing here and the configured mode still decides;
        // one that reports authorisation and capture through the same event is the only thing
        // that knows which happened — including when the capture was made outside this service.
        var capturedAutomatically =
            payload.FundsCaptured ??
            payment.CaptureMode == PaymentCaptureModes.AutomaticImmediate;
        var status = payload.Success.Value
            ? capturedAutomatically
                ? PaymentStatuses.Captured
                : PaymentStatuses.Authorized
            : PaymentStatuses.Refused;
        var eventType = payload.Success.Value ? PaymentConstants.PaymentAuthorized : PaymentConstants.PaymentRefused;
        var instrument = ToInstrument(payload);
        var outbox = _events.Create(payment, eventType, status);
        outbox.DeduplicationKey = $"{payment.ItemId}:{eventType}:{payload.PspReference}";

        _logger.LogInformation(
            "Webhook atomic payment transition started TargetPaymentStatus={TargetPaymentStatus} OutboxEventType={OutboxEventType} OutboxEventIdHash={OutboxEventIdHash}",
            status,
            eventType,
            PaymentLogValue.Hash(outbox.EventId));

        var transitionApplied = await _payments.ApplyAuthorisationAsync(
            webhook.TenantId,
            payment.ItemId,
            payload.Success.Value,
            payment.PreciseAmount,
            capturedAutomatically,
            payload.PspReference,
            webhook.EventDateUtc,
            instrument,
            payload.ProviderFailureCode,
            outbox,
            cancellationToken);

        _logger.LogInformation(
            "Webhook atomic payment transition completed Applied={Applied} TargetPaymentStatus={TargetPaymentStatus} ReasonWhenNotApplied=duplicate_or_stale_event",
            transitionApplied,
            status);

        if (transitionApplied && !payload.Success.Value)
        {
            _logger.LogWarning(
                "Payment refused by provider Provider={Provider} FailureCode={FailureCode} PaymentId={PaymentId}",
                PaymentLogValue.Label(webhook.ProviderName),
                PaymentLogValue.Label(payload.ProviderFailureCode),
                PaymentLogValue.Id(payment.ItemId));
        }

        _logger.LogInformation(
            "Webhook stored payment method synchronization started Source=authorisation");

        await _storedPaymentMethods.ApplyAuthorisationTokenAsync(
            webhook,
            payment,
            cancellationToken);

        _logger.LogInformation(
            "Webhook stored payment method synchronization completed Source=authorisation");
    }

    private async Task ApplyAuthorizationReleaseAsync(
        PaymentWebhookInbox webhook,
        CancellationToken cancellationToken)
    {
        var payload = webhook.NormalizedPayload;

        // A cancellation that failed leaves the hold standing, so there is nothing to record.
        if (payload.Success != true || string.IsNullOrWhiteSpace(payload.PaymentDetailId))
        {
            _logger.LogInformation(
                "Webhook state transition skipped Reason=authorization_release_not_successful Intent={Intent}",
                webhook.Intent);

            return;
        }

        var payment = await _payments.GetByIdAsync(
            webhook.TenantId,
            payload.PaymentDetailId,
            cancellationToken);

        if (payment == null)
        {
            _logger.LogError(
                "Webhook state transition rejected Reason=payment_not_found");

            throw new InvalidOperationException("Payment reference was not found.");
        }

        // A modification names the authorization it acts on as its original reference.
        var releasedReference = payload.OriginalPspReference ?? payload.PspReference;
        var expired = webhook.Intent == WebhookIntent.AuthorizationExpired;
        var status = expired ? PaymentStatuses.Expired : PaymentStatuses.Cancelled;
        var eventType = expired ? PaymentConstants.PaymentExpired : PaymentConstants.PaymentCancelled;
        var outbox = _events.Create(payment, eventType, status);
        outbox.DeduplicationKey = $"{payment.ItemId}:{eventType}:{releasedReference}";

        var applied = !string.IsNullOrWhiteSpace(releasedReference) &&
            await _payments.TryReleaseAuthorizationAsync(
                webhook.TenantId,
                payment.ItemId,
                releasedReference,
                status,
                outbox,
                cancellationToken);

        // Not applied is expected for a duplicate, or a payment already captured or released.
        _logger.LogInformation(
            "Webhook authorization release completed Applied={Applied} TargetPaymentStatus={TargetPaymentStatus} CurrentPaymentStatus={CurrentPaymentStatus}",
            applied,
            status,
            PaymentLogValue.Label(payment.PaymentStatus));
    }

    private static PaymentInstrument ToInstrument(PaymentWebhookPayload payload) => new()
    {
        Type = payload.PaymentMethodType,
        Brand = payload.Brand,
        LastFour = payload.LastFour,
        ExpiryMonth = payload.ExpiryMonth,
        ExpiryYear = payload.ExpiryYear,
        HolderName = payload.HolderName,
        FundingSource = payload.FundingSource,
        IssuerCountry = payload.IssuerCountry,
        IssuerName = payload.IssuerName,
        AuthorizationCode = payload.AuthorizationCode
    };

}
