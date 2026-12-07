using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Payment.DomainService.Entities;
using Payment.DomainService.Enums;
using Payment.DomainService.Outbox;
using Payment.DomainService.Repositories;
using Payment.DomainService.Services;
using Payment.DomainService.Utilities;

namespace XUnitTest.Payment;

public sealed class PaymentWebhookStateTransitionServiceTests
{
    private readonly Mock<IPaymentRepository> _payments = new();
    private readonly Mock<IStoredPaymentMethodLifecycleService> _storedPaymentMethods = new();
    private readonly Mock<ICurrencyMinorUnitResolver> _minorUnits = new();
    private readonly Mock<IPaymentRefundWebhookStateTransitionService> _refundTransitions = new();
    private readonly Mock<IPaymentCaptureWebhookStateTransitionService> _captureTransitions = new();
    private readonly Mock<IPaymentMethodSetupWebhookStateTransitionService> _setupTransitions = new();

    private PaymentWebhookStateTransitionService CreateService() => new(
        _payments.Object,
        _storedPaymentMethods.Object,
        new PaymentOutboxEventFactory(),
        _minorUnits.Object,
        _refundTransitions.Object,
        _captureTransitions.Object,
        _setupTransitions.Object,
        NullLogger<PaymentWebhookStateTransitionService>.Instance);

    private static PaymentWebhookInbox Webhook(
        WebhookIntent intent,
        string eventCode = "EVENT",
        string webhookType = "standard",
        PaymentWebhookPayload? payload = null) => new()
    {
        TenantId = "tenant",
        WebhookType = webhookType,
        EventCode = eventCode,
        Intent = intent,
        EventDateUtc = DateTime.UtcNow,
        NormalizedPayload = payload ?? new PaymentWebhookPayload()
    };

    [Fact]
    public async Task ApplyAsync_TokenWebhook_DelegatesToStoredPaymentMethods()
    {
        var webhook = Webhook(WebhookIntent.StoredMethod, "ANY", "token");

        await CreateService().ApplyAsync(webhook, CancellationToken.None);

        _storedPaymentMethods.Verify(s => s.ApplyTokenEventAsync(webhook, It.IsAny<CancellationToken>()), Times.Once);
        _refundTransitions.VerifyNoOtherCalls();
        _captureTransitions.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ApplyAsync_RefundIntent_DelegatesToRefundTransitions()
    {
        var webhook = Webhook(WebhookIntent.Refund);

        await CreateService().ApplyAsync(webhook, CancellationToken.None);

        _refundTransitions.Verify(r => r.ApplyAsync(webhook, It.IsAny<CancellationToken>()), Times.Once);
        _captureTransitions.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ApplyAsync_CaptureIntent_DelegatesToCaptureTransitions()
    {
        var webhook = Webhook(WebhookIntent.Capture);

        await CreateService().ApplyAsync(webhook, CancellationToken.None);

        _captureTransitions.Verify(c => c.ApplyAsync(webhook, It.IsAny<CancellationToken>()), Times.Once);
        _refundTransitions.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ApplyAsync_UnsupportedStandardEvent_IsSkipped()
    {
        var webhook = Webhook(WebhookIntent.Ignored, "SOMETHING_ELSE");

        await CreateService().ApplyAsync(webhook, CancellationToken.None);

        _payments.Verify(p => p.GetByIdAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _refundTransitions.VerifyNoOtherCalls();
        _captureTransitions.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ApplyAsync_IncompleteAuthorisation_Throws()
    {
        var webhook = Webhook(WebhookIntent.Authorization, payload: new PaymentWebhookPayload
        {
            PaymentDetailId = "pay-1",
            PspReference = null,
            Success = true
        });

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateService().ApplyAsync(webhook, CancellationToken.None));
    }

    [Fact]
    public async Task ApplyAsync_AuthorisationPaymentNotFound_Throws()
    {
        var webhook = Webhook(WebhookIntent.Authorization, payload: new PaymentWebhookPayload
        {
            PaymentDetailId = "pay-1",
            PspReference = "psp",
            Success = true,
            AmountMinorUnits = 1000,
            CurrencyCode = "EUR"
        });
        _payments.Setup(p => p.GetByIdAsync("tenant", "pay-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync((PaymentDetail?)null);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateService().ApplyAsync(webhook, CancellationToken.None));
    }

    [Fact]
    public async Task ApplyAsync_AuthorisationCurrencyConversionFails_Throws()
    {
        var webhook = Webhook(WebhookIntent.Authorization, payload: new PaymentWebhookPayload
        {
            PaymentDetailId = "pay-1",
            PspReference = "psp",
            Success = true,
            AmountMinorUnits = 1000,
            CurrencyCode = "EUR"
        });
        var payment = new PaymentDetail { ItemId = "pay-1", TenantId = "tenant", CurrencyCode = "EUR", PreciseAmount = 10 };
        _payments.Setup(p => p.GetByIdAsync("tenant", "pay-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(payment);
        long unused;
        _minorUnits.Setup(m => m.TryConvert(10, "EUR", out unused)).Returns(false);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateService().ApplyAsync(webhook, CancellationToken.None));
    }

    [Fact]
    public async Task ApplyAsync_AuthorisationAmountMismatch_Throws()
    {
        var webhook = Webhook(WebhookIntent.Authorization, payload: new PaymentWebhookPayload
        {
            PaymentDetailId = "pay-1",
            PspReference = "psp",
            Success = true,
            AmountMinorUnits = 999,
            CurrencyCode = "EUR"
        });
        var payment = new PaymentDetail { ItemId = "pay-1", TenantId = "tenant", CurrencyCode = "EUR", PreciseAmount = 10 };
        _payments.Setup(p => p.GetByIdAsync("tenant", "pay-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(payment);
        SetupConvert(10, "EUR", 1000);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateService().ApplyAsync(webhook, CancellationToken.None));
    }

    [Theory]
    [InlineData(true, PaymentCaptureModes.AutomaticImmediate, PaymentStatuses.Captured)]
    [InlineData(true, "MANUAL", PaymentStatuses.Authorized)]
    [InlineData(false, "MANUAL", PaymentStatuses.Refused)]
    public async Task ApplyAsync_AuthorisationApplied_TransitionsAndSyncsToken(bool success, string captureMode, string expectedStatus)
    {
        var webhook = Webhook(WebhookIntent.Authorization, payload: new PaymentWebhookPayload
        {
            PaymentDetailId = "pay-1",
            PspReference = "psp",
            Success = success,
            AmountMinorUnits = 1000,
            CurrencyCode = "EUR",
            PaymentMethodType = "scheme",
            Brand = "visa",
            LastFour = "4242"
        });
        var payment = new PaymentDetail
        {
            ItemId = "pay-1",
            TenantId = "tenant",
            CurrencyCode = "EUR",
            PreciseAmount = 10,
            CaptureMode = captureMode
        };
        _payments.Setup(p => p.GetByIdAsync("tenant", "pay-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(payment);
        SetupConvert(10, "EUR", 1000);
        var capturedAutomatically = captureMode == PaymentCaptureModes.AutomaticImmediate;
        _payments.Setup(p => p.ApplyAuthorisationAsync(
                "tenant",
                "pay-1",
                success,
                10,
                capturedAutomatically,
                "psp",
                It.IsAny<DateTime>(),
                It.Is<PaymentInstrument>(i => i.Brand == "visa" && i.LastFour == "4242"),
                It.IsAny<string?>(),
                It.IsAny<PaymentOutboxEvent>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true)
            .Verifiable();

        await CreateService().ApplyAsync(webhook, CancellationToken.None);

        _payments.Verify();
        _storedPaymentMethods.Verify(s => s.ApplyAuthorisationTokenAsync(webhook, payment, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("do_not_honor")]
    [InlineData(null)]
    public async Task ApplyAsync_Refusal_PassesProviderFailureCodeThrough(string? failureCode)
    {
        var webhook = Webhook(WebhookIntent.Authorization, payload: new PaymentWebhookPayload
        {
            PaymentDetailId = "pay-1",
            PspReference = "psp",
            Success = false,
            AmountMinorUnits = 1000,
            CurrencyCode = "EUR",
            PaymentMethodType = "scheme",
            ProviderFailureCode = failureCode
        });
        _payments.Setup(p => p.GetByIdAsync("tenant", "pay-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaymentDetail
            {
                ItemId = "pay-1",
                TenantId = "tenant",
                CurrencyCode = "EUR",
                PreciseAmount = 10,
                CaptureMode = "MANUAL"
            });
        SetupConvert(10, "EUR", 1000);
        _payments.Setup(p => p.ApplyAuthorisationAsync(
                "tenant", "pay-1", false, 10, false, "psp",
                It.IsAny<DateTime>(), It.IsAny<PaymentInstrument>(),
                failureCode,
                It.IsAny<PaymentOutboxEvent>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true)
            .Verifiable();

        await CreateService().ApplyAsync(webhook, CancellationToken.None);

        _payments.Verify();
    }

    /// <summary>
    /// A declined card inside a hosted session the shopper can retry in. Refusing the payment
    /// here abandoned the subscription before the second card's success arrived.
    /// </summary>
    [Fact]
    public async Task ApplyAsync_AttemptOnlyFailureInOpenHostedCheckout_LeavesPaymentInFlight()
    {
        var webhook = AttemptOnlyFailure();
        _payments.Setup(p => p.GetByIdAsync("tenant", "pay-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaidRecord(PaymentFlows.HostedCheckout));

        await CreateService().ApplyAsync(webhook, CancellationToken.None);

        _payments.Verify(p => p.ApplyAuthorisationAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<decimal>(),
            It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<DateTime>(),
            It.IsAny<PaymentInstrument?>(), It.IsAny<string?>(), It.IsAny<PaymentOutboxEvent>(),
            It.IsAny<CancellationToken>()), Times.Never);
        _storedPaymentMethods.Verify(s => s.ApplyAuthorisationTokenAsync(
            It.IsAny<PaymentWebhookInbox>(), It.IsAny<PaymentDetail>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// An off-session charge has no session to retry in, so its failure is the final answer.
    /// </summary>
    [Fact]
    public async Task ApplyAsync_AttemptOnlyFailureOnOffSessionCharge_StillRefuses()
    {
        _payments.Setup(p => p.GetByIdAsync("tenant", "pay-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaidRecord(PaymentFlows.RecurringCharge));
        SetupConvert(10, "EUR", 1000);
        _payments.Setup(p => p.ApplyAuthorisationAsync(
                "tenant", "pay-1", false, 10, It.IsAny<bool>(), "pi_1", It.IsAny<DateTime>(),
                It.IsAny<PaymentInstrument?>(),
                It.IsAny<string?>(),
                It.Is<PaymentOutboxEvent>(e => e.EventType == PaymentConstants.PaymentRefused),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true)
            .Verifiable();

        await CreateService().ApplyAsync(AttemptOnlyFailure(), CancellationToken.None);

        _payments.Verify();
    }

    /// <summary>
    /// A hosted checkout nobody paid: Stripe expires the session. Without recording that, the
    /// payment stays PROCESSING for good and whatever waits on it (a credit purchase) is stuck.
    /// </summary>
    [Fact]
    public async Task ApplyAsync_ExpiredCheckoutSession_RefusesTheWaitingPayment()
    {
        _payments.Setup(p => p.GetByIdAsync("tenant", "pay-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaidRecord(PaymentFlows.HostedCheckout));
        SetupConvert(10, "EUR", 1000);
        _payments.Setup(p => p.ApplyAuthorisationAsync(
                "tenant", "pay-1", false, 10, It.IsAny<bool>(), "cs_1", It.IsAny<DateTime>(),
                It.IsAny<PaymentInstrument?>(),
                It.IsAny<string?>(),
                It.Is<PaymentOutboxEvent>(e => e.EventType == PaymentConstants.PaymentRefused),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true)
            .Verifiable();

        var webhook = ExpiredSession();
        await CreateService().ApplyAsync(webhook, CancellationToken.None);

        _payments.Verify();
        _setupTransitions.Verify(s => s.ApplyAsync(webhook, It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// Only a hosted checkout still waiting is ended by its session expiring. A card-setup
    /// record is its own handler's, and a decided payment keeps its outcome.
    /// </summary>
    [Theory]
    [InlineData(PaymentFlows.PaymentMethodSetup, PaymentStatuses.Processing, false)]
    [InlineData(PaymentFlows.HostedCheckout, PaymentStatuses.Captured, false)]
    [InlineData(PaymentFlows.HostedCheckout, PaymentStatuses.Processing, true)]
    public async Task ApplyAsync_ExpiredCheckoutSession_LeavesAnythingElseAlone(
        string flow, string status, bool confirmed)
    {
        var payment = PaidRecord(flow);
        payment.PaymentStatus = status;
        payment.WebhookConfirmedAtUtc = confirmed ? DateTime.UtcNow : null;
        _payments.Setup(p => p.GetByIdAsync("tenant", "pay-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(payment);

        await CreateService().ApplyAsync(ExpiredSession(), CancellationToken.None);

        VerifyNoAuthorisationWritten();
    }

    /// <summary>A cancelled intent is not a session expiry and changes nothing here.</summary>
    [Fact]
    public async Task ApplyAsync_CancelledIntentOtherThanSessionExpiry_DoesNotLoadThePayment()
    {
        var webhook = Webhook(WebhookIntent.Cancelled, "payment_intent.canceled", payload: new PaymentWebhookPayload
        {
            PaymentDetailId = "pay-1",
            PspReference = "pi_1",
            Success = false,
            AmountMinorUnits = 1000,
            CurrencyCode = "EUR"
        });

        await CreateService().ApplyAsync(webhook, CancellationToken.None);

        _setupTransitions.Verify(s => s.ApplyAsync(webhook, It.IsAny<CancellationToken>()), Times.Once);
        _payments.Verify(p => p.GetByIdAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        VerifyNoAuthorisationWritten();
    }

    private void VerifyNoAuthorisationWritten() =>
        _payments.Verify(p => p.ApplyAuthorisationAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<decimal>(),
            It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<DateTime>(),
            It.IsAny<PaymentInstrument?>(), It.IsAny<string?>(), It.IsAny<PaymentOutboxEvent>(),
            It.IsAny<CancellationToken>()), Times.Never);

    private static PaymentWebhookInbox ExpiredSession() =>
        Webhook(WebhookIntent.Cancelled, "checkout.session.expired", payload: new PaymentWebhookPayload
        {
            PaymentDetailId = "pay-1",
            PspReference = "cs_1",
            Success = false,
            AmountMinorUnits = 1000,
            CurrencyCode = "EUR"
        });

    private static PaymentWebhookInbox AttemptOnlyFailure() =>
        Webhook(WebhookIntent.Authorization, "payment_intent.payment_failed", payload: new PaymentWebhookPayload
        {
            PaymentDetailId = "pay-1",
            PspReference = "pi_1",
            Success = false,
            FailureIsAttemptOnly = true,
            AmountMinorUnits = 1000,
            CurrencyCode = "EUR",
            ProviderFailureCode = "card_declined"
        });

    private static PaymentDetail PaidRecord(string flow) => new()
    {
        ItemId = "pay-1",
        TenantId = "tenant",
        PaymentFlow = flow,
        PaymentStatus = PaymentStatuses.Processing,
        CurrencyCode = "EUR",
        PreciseAmount = 10
    };

    /// <summary>
    /// A provider that reports authorisation and capture through the same event is the only
    /// thing that knows which happened, including when the capture was made outside this
    /// service. Deciding from the configured mode recorded such a capture as merely
    /// authorised; deciding from the event records it as captured.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task ApplyAsync_ManualCapture_FollowsWhatTheProviderReported(
        bool fundsCaptured,
        bool expectedCaptured)
    {
        var webhook = Webhook(WebhookIntent.Authorization, payload: new PaymentWebhookPayload
        {
            PaymentDetailId = "pay-1",
            PspReference = "psp",
            Success = true,
            FundsCaptured = fundsCaptured,
            AmountMinorUnits = 1000,
            CurrencyCode = "EUR",
            PaymentMethodType = "scheme"
        });
        var payment = new PaymentDetail
        {
            ItemId = "pay-1",
            TenantId = "tenant",
            CurrencyCode = "EUR",
            PreciseAmount = 10,
            CaptureMode = "MANUAL"
        };
        _payments.Setup(p => p.GetByIdAsync("tenant", "pay-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(payment);
        SetupConvert(10, "EUR", 1000);
        _payments.Setup(p => p.ApplyAuthorisationAsync(
                "tenant", "pay-1", true, 10, expectedCaptured, "psp",
                It.IsAny<DateTime>(), It.IsAny<PaymentInstrument>(),
                It.IsAny<string?>(),
                It.IsAny<PaymentOutboxEvent>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true)
            .Verifiable();

        await CreateService().ApplyAsync(webhook, CancellationToken.None);

        _payments.Verify();
    }

    private void SetupConvert(decimal amount, string currency, long minorUnits)
    {
        _minorUnits.Setup(m => m.TryConvert(amount, currency, out It.Ref<long>.IsAny))
            .Callback(new TryConvertCallback((decimal _, string _, out long value) => value = minorUnits))
            .Returns(true);
    }

    private delegate void TryConvertCallback(decimal amount, string currency, out long value);

    [Theory]
    [InlineData(WebhookIntent.AuthorizationExpired, PaymentStatuses.Expired, PaymentConstants.PaymentExpired)]
    [InlineData(WebhookIntent.AuthorizationCancelled, PaymentStatuses.Cancelled, PaymentConstants.PaymentCancelled)]
    public async Task ApplyAsync_AuthorizationReleased_ReleasesTheOriginalAuthorization(
        WebhookIntent intent, string expectedStatus, string expectedEvent)
    {
        var webhook = Webhook(intent, payload: new PaymentWebhookPayload
        {
            PaymentDetailId = "pay-1",
            PspReference = "psp-modification",
            OriginalPspReference = "psp-auth",
            Success = true
        });
        _payments.Setup(p => p.GetByIdAsync("tenant", "pay-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaymentDetail
            {
                ItemId = "pay-1",
                TenantId = "tenant",
                PaymentStatus = PaymentStatuses.Authorized,
                PspReference = "psp-auth"
            });
        _payments.Setup(p => p.TryReleaseAuthorizationAsync(
                "tenant",
                "pay-1",
                "psp-auth",
                expectedStatus,
                It.Is<PaymentOutboxEvent>(e =>
                    e.EventType == expectedEvent &&
                    e.DeduplicationKey == $"pay-1:{expectedEvent}:psp-auth"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true)
            .Verifiable();

        await CreateService().ApplyAsync(webhook, CancellationToken.None);

        _payments.Verify();
        _setupTransitions.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ApplyAsync_FailedCancellation_LeavesThePaymentAlone()
    {
        var webhook = Webhook(WebhookIntent.AuthorizationCancelled, payload: new PaymentWebhookPayload
        {
            PaymentDetailId = "pay-1",
            OriginalPspReference = "psp-auth",
            Success = false
        });

        await CreateService().ApplyAsync(webhook, CancellationToken.None);

        _payments.VerifyNoOtherCalls();
    }
}
