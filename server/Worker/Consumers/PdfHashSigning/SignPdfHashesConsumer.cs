using System.Security.Cryptography;
using Blocks.Genesis;
using Microsoft.Extensions.Options;
using Utility.DomainService.PdfGenerator.service;
using Utility.DomainService.PdfHashSigning.Certificates;
using Utility.DomainService.PdfHashSigning.Entities;
using Utility.DomainService.PdfHashSigning.Events;
using Utility.DomainService.PdfHashSigning.service;
using Utility.DomainService.PdfHashSigning.Signing;
using Utility.DomainService.PdfHashSigning.Utilities;
using Utility.DomainService.PdfIngestion;
using Utility.DomainService.Shared.Utilities;

namespace Worker.Consumers.PdfHashSigning
{
    /// <summary>
    /// Signs one request: loads the job, refuses a superseded run, loads the chain and the
    /// signer, signs every hash, timestamps, writes the job and the audit records, notifies once.
    /// All or nothing: any document failing fails the job and nothing is recorded for that run.
    /// Every write is conditional on the run id, as the validation consumer's are.
    /// </summary>
    public sealed class SignPdfHashesConsumer : IConsumer<SignPdfHashesEvent>
    {
        private readonly ILogger<SignPdfHashesConsumer> _logger;
        private readonly IPdfHashSigningRepository _repository;
        private readonly IChainStore _chainStore;
        private readonly ISignerCertificateStore _signerStore;
        private readonly ICadesHashSigner _signer;
        private readonly IPdfGeneratorNotificationService _notifications;
        private readonly IOptionsMonitor<PdfHashSigningOptions> _options;
        private readonly TimeProvider _time;
        private readonly SemaphoreSlim _gate;

        public SignPdfHashesConsumer(
            ILogger<SignPdfHashesConsumer> logger,
            IPdfHashSigningRepository repository,
            IChainStore chainStore,
            ISignerCertificateStore signerStore,
            ICadesHashSigner signer,
            IPdfGeneratorNotificationService notifications,
            IOptionsMonitor<PdfHashSigningOptions> options,
            TimeProvider time)
        {
            ArgumentNullException.ThrowIfNull(options);
            _logger = logger;
            _repository = repository;
            _chainStore = chainStore;
            _signerStore = signerStore;
            _signer = signer;
            _notifications = notifications;
            _options = options;
            _time = time;
            var concurrency = Math.Max(1, options.CurrentValue.WorkerConcurrency);
            _gate = new SemaphoreSlim(concurrency, concurrency);
        }

        public async Task Consume(SignPdfHashesEvent @event)
        {
            ArgumentNullException.ThrowIfNull(@event);
            var tenantId = @event.ProjectKey ?? BlocksContext.GetContext()?.TenantId ?? string.Empty;

            var job = (await _repository.GetJobsAsync([@event.RequestId], @event.ProjectKey)).FirstOrDefault();
            if (job == null)
            {
                _logger.LogError("SignPdfHashesConsumer: No job for request {RequestId}; skipping", LogSanitizer.Scrub(@event.RequestId));
                return;
            }

            if (!string.Equals(job.RunId, @event.RunId, StringComparison.Ordinal))
            {
                _logger.LogInformation(
                    "SignPdfHashesConsumer: Request {RequestId} was sent again since run {RunId} was queued; skipping it",
                    LogSanitizer.Scrub(@event.RequestId),
                    LogSanitizer.Scrub(@event.RunId));
                return;
            }

            if (job.Status is PdfIngestionStatus.Completed or PdfIngestionStatus.Failed)
            {
                _logger.LogInformation("SignPdfHashesConsumer: Run {RunId} already finished; skipping the redelivery", LogSanitizer.Scrub(@event.RunId));
                return;
            }

            await _gate.WaitAsync();
            try
            {
                job.Status = PdfIngestionStatus.Processing;
                job.LastUpdateDate = _time.GetUtcNow().UtcDateTime;
                if (!await _repository.UpdateJobIfCurrentRunAsync(job, @event.ProjectKey))
                {
                    return;
                }

                await SignAsync(job, @event, tenantId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "SignPdfHashesConsumer: Signing request {RequestId} threw", LogSanitizer.Scrub(job.Id));
                await FailAsync(job, @event, "pdf_hash_signing_error", "The signing failed unexpectedly.");
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task SignAsync(PdfHashSigningJob job, SignPdfHashesEvent @event, string tenantId)
        {
            ChainLoadResult chain = ChainLoadResult.Unavailable;
            await RetryAsync(async () => (chain = await _chainStore.LoadAsync(tenantId, CancellationToken.None)).Outcome != ChainLoadOutcome.Unavailable);
            if (chain.Outcome == ChainLoadOutcome.Unavailable)
            {
                await FailAsync(job, @event, "pdf_hash_signing_key_vault_unavailable", "The certificate store could not be reached.");
                return;
            }

            var now = _time.GetUtcNow().UtcDateTime;
            if (chain.Outcome == ChainLoadOutcome.Missing || !chain.Chain!.IsIntermediateValidAt(now))
            {
                await FailAsync(job, @event, "pdf_hash_signing_chain_missing", "The signing chain is not provisioned or its intermediate is outside its validity.");
                return;
            }

            SignerLoadResult signer = SignerLoadResult.Unavailable;
            await RetryAsync(async () => (signer = await _signerStore.GetOrIssueAsync(tenantId, job.SignerEmail, job.SignerName, chain.Chain!, CancellationToken.None)).Outcome == SignerLoadOutcome.Found);
            if (signer.Outcome != SignerLoadOutcome.Found)
            {
                await FailAsync(job, @event, "pdf_hash_signing_key_vault_unavailable", "The signer certificate could not be read or issued.");
                return;
            }

            var credential = signer.Credential!;
            var results = new List<PdfHashSigningResult>(job.Documents.Count);
            var records = new List<PdfHashSignatureRecord>(job.Documents.Count);
            foreach (var document in job.Documents)
            {
                var hash = Convert.FromBase64String(document.Hash);
                HashSigningResult signed = HashSigningResult.TimestampUnavailable("not_attempted");
                await RetryAsync(async () => (signed = await _signer.SignAsync(hash, credential, chain.Chain!, CancellationToken.None)).Succeeded);
                if (!signed.Succeeded)
                {
                    await FailAsync(job, @event, "pdf_hash_signing_timestamp_unavailable", $"The timestamp authority did not answer ({signed.Error}).");
                    return;
                }

                var signature = signed.Signature!;
                results.Add(new PdfHashSigningResult
                {
                    Id = document.Id,
                    Signature = Convert.ToBase64String(signature.Cms),
                    SignedAtUtc = signature.SigningTimeUtc,
                    SignatureLevel = HashSignature.Level,
                });
                records.Add(new PdfHashSignatureRecord
                {
                    Id = Guid.NewGuid().ToString("N"),
                    TenantId = tenantId,
                    RequestId = job.Id,
                    RunId = job.RunId,
                    DocumentId = document.Id,
                    SignerEmail = job.SignerEmail,
                    DocumentHash = document.Hash,
                    SignatureSha256 = Convert.ToHexString(SHA256.HashData(signature.Cms)).ToLowerInvariant(),
                    SignedAtUtc = signature.SigningTimeUtc,
                    CertificateSerial = credential.Certificate.SerialNumber.ToString(),
                    CertificateSubject = credential.Certificate.SubjectDN.ToString(),
                    CertificateIssuer = credential.Certificate.IssuerDN.ToString(),
                    ChainSubjects = { credential.Certificate.SubjectDN.ToString(), chain.Chain!.Intermediate.SubjectDN.ToString(), chain.Chain.Root.SubjectDN.ToString() },
                    SignatureLevel = HashSignature.Level,
                    CreatedBy = job.CreatedBy,
                    CreateDate = now,
                });
            }

            var completedAt = _time.GetUtcNow().UtcDateTime;
            job.Status = PdfIngestionStatus.Completed;
            job.Results = results;
            job.Signer = new PdfHashSigningSignerSummary
            {
                CertificateSerial = credential.Certificate.SerialNumber.ToString(),
                Subject = credential.Certificate.SubjectDN.ToString(),
                Issuer = credential.Certificate.IssuerDN.ToString(),
                ValidTo = credential.Certificate.NotAfter,
            };
            job.CompletedDate = completedAt;
            job.LastUpdateDate = completedAt;

            // The job write is the guarded one: a superseded run stops here and records nothing.
            if (!await _repository.UpdateJobIfCurrentRunAsync(job, @event.ProjectKey))
            {
                return;
            }

            if (!await _repository.InsertRecordsAsync(records, @event.ProjectKey))
            {
                // The signatures are delivered; the audit gap is logged rather than hidden.
                _logger.LogError("SignPdfHashesConsumer: Audit records for request {RequestId} could not be written", LogSanitizer.Scrub(job.Id));
            }

            _logger.LogInformation("SignPdfHashesConsumer: Completed request {RequestId}, {Count} document(s)", LogSanitizer.Scrub(job.Id), results.Count);
            await NotifyAsync(job, @event, success: true);
        }

        private async Task FailAsync(PdfHashSigningJob job, SignPdfHashesEvent @event, string errorCode, string errorMessage)
        {
            _logger.LogError("SignPdfHashesConsumer: Request {RequestId} failed: {ErrorCode}", LogSanitizer.Scrub(job.Id), errorCode);
            var now = _time.GetUtcNow().UtcDateTime;
            job.Status = PdfIngestionStatus.Failed;
            job.ErrorCode = errorCode;
            job.ErrorMessage = errorMessage;
            job.Results = null;
            job.CompletedDate = now;
            job.LastUpdateDate = now;
            if (await _repository.UpdateJobIfCurrentRunAsync(job, @event.ProjectKey))
            {
                await NotifyAsync(job, @event, success: false);
            }
        }

        private async Task NotifyAsync(PdfHashSigningJob job, SignPdfHashesEvent @event, bool success)
        {
            if (string.IsNullOrEmpty(job.MessageCoRelationId))
            {
                return;
            }

            try
            {
                await _notifications.NotifySignPdfHashesEvent(success, job.Id, job.ErrorCode, job.MessageCoRelationId, @event.UserId ?? job.UserId, @event.ProjectKey);
            }
            catch (Exception ex)
            {
                // The job is already written; a lost notification is recoverable from the status endpoint.
                _logger.LogError(ex, "SignPdfHashesConsumer: Notification for request {RequestId} failed", LogSanitizer.Scrub(job.Id));
            }
        }

        /// <summary>Runs the attempt until it reports success or the configured retries are spent, doubling the wait each time.</summary>
        private async Task RetryAsync(Func<Task<bool>> attempt)
        {
            var options = _options.CurrentValue;
            var wait = TimeSpan.FromSeconds(Math.Max(0, options.WorkerRetryBackoffSeconds));
            for (var i = 0; ; i++)
            {
                if (await attempt() || i >= Math.Max(0, options.WorkerRetryCount))
                {
                    return;
                }

                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, _time);
                    wait += wait;
                }
            }
        }
    }
}
