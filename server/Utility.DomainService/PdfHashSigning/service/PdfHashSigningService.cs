using System.Net.Mail;
using Blocks.Genesis;
using Microsoft.Extensions.Logging;
using Utility.DomainService.PdfHashSigning.Entities;
using Utility.DomainService.PdfHashSigning.Events;
using Utility.DomainService.PdfHashSigning.Utilities;
using Utility.DomainService.PdfIngestion;
using Utility.DomainService.Shared.Utilities;

namespace Utility.DomainService.PdfHashSigning.service
{
    /// <summary>
    /// The Api side of spec 011: validate, record, queue, and answer status. Unlike validation,
    /// a request is one job for all its documents, so a single bad entry rejects the request
    /// rather than one result in a batch: the signer certificate and the audit trail are per
    /// request, and half a request signed is worse than none.
    /// </summary>
    public sealed class PdfHashSigningService : IPdfHashSigningService
    {
        internal const int MaxDocuments = 50;
        private const int Sha256Length = 32;

        private readonly ILogger<PdfHashSigningService> _logger;
        private readonly IMessageClient _messageClient;
        private readonly IPdfHashSigningRepository _repository;
        private readonly TimeProvider _timeProvider;

        public PdfHashSigningService(
            ILogger<PdfHashSigningService> logger,
            IMessageClient messageClient,
            IPdfHashSigningRepository repository,
            TimeProvider timeProvider)
        {
            _logger = logger;
            _messageClient = messageClient;
            _repository = repository;
            _timeProvider = timeProvider;
        }

        public async Task<PdfIngestionResult<SignPdfHashesResponse>> RequestSigningAsync(
            SignPdfHashesRequest request,
            string correlationId,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);

            if (Validate(request) is { } failure)
            {
                return PdfIngestionResult<SignPdfHashesResponse>.Failure(
                    PdfIngestionFailureKind.Validation,
                    failure.Code,
                    failure.Message,
                    correlationId,
                    new Dictionary<string, string[]>(StringComparer.Ordinal) { [failure.Field] = [failure.Message] });
            }

            var context = BlocksContext.GetContext();
            var tenantId = context?.TenantId ?? string.Empty;
            var userId = context?.UserId;

            // A caller signs only as itself: the signer email is the token's email, nothing else.
            var callerEmail = context?.Email?.Trim();
            if (string.IsNullOrEmpty(callerEmail) || !string.Equals(callerEmail, request.SignerEmail.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return PdfIngestionResult<SignPdfHashesResponse>.Failure(
                    PdfIngestionFailureKind.Forbidden,
                    "pdf_hash_signing_signer_mismatch",
                    "signerEmail must be the email of the signed-in caller.",
                    correlationId);
            }

            var now = _timeProvider.GetUtcNow().UtcDateTime;

            var job = new PdfHashSigningJob
            {
                Id = request.RequestId,
                RunId = Guid.NewGuid().ToString("N"),
                MessageCoRelationId = request.MessageCoRelationId,
                Status = PdfIngestionStatus.Queued,
                TenantId = tenantId,
                UserId = userId,
                CreatedBy = userId,
                SignerEmail = request.SignerEmail.Trim(),
                SignerName = request.SignerName.Trim(),
                Documents = [.. request.Documents.Select(d => new PdfHashSigningDocument { Id = d.Id, Hash = d.Hash })],
                CreateDate = now,
                LastUpdateDate = now,
            };

            // Recorded before it is published: the worker must find the job, and its run id, already there.
            if (!await _repository.SaveJobAsync(job))
            {
                return Unavailable(correlationId, "The signing request could not be recorded and was not started.");
            }

            try
            {
                await _messageClient.SendToConsumerAsync(new ConsumerMessage<SignPdfHashesEvent>
                {
                    ConsumerName = PdfHashSigningConstants.SignPdfHashesQueue,
                    Payload = new SignPdfHashesEvent
                    {
                        RequestId = job.Id,
                        RunId = job.RunId,
                        MessageCoRelationId = job.MessageCoRelationId,
                        ProjectKey = tenantId,
                        UserId = userId,
                    },
                });
            }
            catch (Exception ex)
            {
                // Nothing will pick this run up, so it is failed rather than left Queued forever;
                // conditional on the run id like every other write.
                _logger.LogError(ex, "RequestSigningAsync: Failed to queue signing request {RequestId}", LogSanitizer.Scrub(job.Id));
                var failedAt = _timeProvider.GetUtcNow().UtcDateTime;
                job.Status = PdfIngestionStatus.Failed;
                job.ErrorCode = "pdf_hash_signing_queue_unavailable";
                job.ErrorMessage = "The signing request could not be queued.";
                job.CompletedDate = failedAt;
                job.LastUpdateDate = failedAt;
                await _repository.UpdateJobIfCurrentRunAsync(job);
                return Unavailable(correlationId, "The signing request could not be queued.");
            }

            _logger.LogInformation(
                "RequestSigningAsync: Queued signing request {RequestId} run {RunId} with {Count} document(s)",
                LogSanitizer.Scrub(job.Id),
                LogSanitizer.Scrub(job.RunId),
                job.Documents.Count);

            return PdfIngestionResult<SignPdfHashesResponse>.Success(
                new SignPdfHashesResponse
                {
                    RequestId = job.Id,
                    RunId = job.RunId,
                    Status = job.Status,
                    MessageCoRelationId = job.MessageCoRelationId,
                },
                correlationId);
        }

        public async Task<PdfIngestionResult<PdfHashSigningStatusBatchResponse>> GetStatusAsync(
            GetPdfHashSigningStatusRequest request,
            string correlationId,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);

            var requestIds = (request.RequestIds ?? [])
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (requestIds.Count == 0)
            {
                return StatusValidationFailure(correlationId, "pdf_hash_signing_request_ids_required", "requestIds must contain at least one request id.");
            }

            if (requestIds.Count > MaxDocuments)
            {
                return StatusValidationFailure(correlationId, "pdf_hash_signing_too_many_request_ids", $"A single request can query at most {MaxDocuments} request ids; {requestIds.Count} were sent.");
            }

            // The repository reads the caller's tenant database, so another tenant's job is not
            // there and answers found: false, as does one the TTL index has expired.
            var jobsById = (await _repository.GetJobsAsync(requestIds)).ToDictionary(j => j.Id, StringComparer.Ordinal);

            return PdfIngestionResult<PdfHashSigningStatusBatchResponse>.Success(
                new PdfHashSigningStatusBatchResponse { Results = [.. requestIds.Select(id => BuildStatus(id, jobsById))] },
                correlationId);
        }

        private static PdfHashSigningStatusResult BuildStatus(string requestId, Dictionary<string, PdfHashSigningJob> jobsById)
        {
            if (!jobsById.TryGetValue(requestId, out var job))
            {
                return new PdfHashSigningStatusResult
                {
                    RequestId = requestId,
                    Found = false,
                    ErrorCode = "pdf_hash_signing_not_found",
                    ErrorMessage = "That request id has not been submitted for signing, or its job has expired.",
                };
            }

            var complete = job.Status == PdfIngestionStatus.Completed;
            return new PdfHashSigningStatusResult
            {
                RequestId = job.Id,
                Found = true,
                Status = job.Status,
                IsComplete = job.Status is PdfIngestionStatus.Completed or PdfIngestionStatus.Failed,
                ErrorCode = job.ErrorCode,
                ErrorMessage = job.ErrorMessage,
                RequestedAtUtc = job.CreateDate,
                CompletedAtUtc = job.CompletedDate,
                Signer = complete ? job.Signer : null,
                Results = complete ? job.Results : null,
            };
        }

        private static (string Field, string Code, string Message)? Validate(SignPdfHashesRequest request)
        {
            if (string.IsNullOrWhiteSpace(request.RequestId))
            {
                return ("requestId", "pdf_hash_signing_request_id_required", "requestId is required.");
            }

            if (string.IsNullOrWhiteSpace(request.SignerName) || !MailAddress.TryCreate(request.SignerEmail?.Trim(), out _))
            {
                return ("signerEmail", "pdf_hash_signing_invalid_signer", "signerEmail must be an email address and signerName must not be blank.");
            }

            var documents = request.Documents ?? [];
            if (documents.Count == 0)
            {
                return ("documents", "pdf_hash_signing_documents_required", "documents must contain at least one entry.");
            }

            if (documents.Count > MaxDocuments)
            {
                return ("documents", "pdf_hash_signing_too_many_documents", $"A single request can sign at most {MaxDocuments} documents; {documents.Count} were sent.");
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var document in documents)
            {
                if (string.IsNullOrWhiteSpace(document?.Id))
                {
                    return ("documents", "pdf_hash_signing_invalid_document_id", "A document id in the list was blank.");
                }

                if (!seen.Add(document.Id))
                {
                    return ("documents", "pdf_hash_signing_duplicate_document", $"Document id '{document.Id}' appears more than once.");
                }

                if (!IsSha256Base64(document.Hash))
                {
                    return ("documents", "pdf_hash_signing_invalid_hash", $"Document '{document.Id}' hash must be base64 of a 32-byte SHA-256.");
                }
            }

            return null;
        }

        private static bool IsSha256Base64(string? hash)
        {
            if (string.IsNullOrWhiteSpace(hash))
            {
                return false;
            }

            Span<byte> buffer = stackalloc byte[Sha256Length + 2];
            return Convert.TryFromBase64String(hash.Trim(), buffer, out var written) && written == Sha256Length;
        }

        private static PdfIngestionResult<SignPdfHashesResponse> Unavailable(string correlationId, string message) =>
            PdfIngestionResult<SignPdfHashesResponse>.Failure(PdfIngestionFailureKind.Unavailable, "pdf_hash_signing_queue_unavailable", message, correlationId);

        private static PdfIngestionResult<PdfHashSigningStatusBatchResponse> StatusValidationFailure(string correlationId, string code, string message) =>
            PdfIngestionResult<PdfHashSigningStatusBatchResponse>.Failure(
                PdfIngestionFailureKind.Validation, code, message, correlationId,
                new Dictionary<string, string[]>(StringComparer.Ordinal) { ["requestIds"] = [message] });
    }
}
