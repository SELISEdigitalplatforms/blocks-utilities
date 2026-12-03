using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using Utility.DomainService.PdfIngestion;

namespace Utility.DomainService.PdfHashSigning.Entities
{
    /// <summary>
    /// Where the signing of one request has got to. Mirrors <c>PdfSignatureValidationJob</c>: keyed by
    /// the caller's request id, replaced on re-request under a new <see cref="RunId"/>, every worker
    /// write conditional on that run still being current. Holds the CMS blobs for the job's
    /// 30-day life; the audit records keep only their hash.
    /// </summary>
    [BsonIgnoreExtraElements]
    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
    public sealed class PdfHashSigningJob
    {
        /// <summary>The caller's request id, and this record's key within the tenant.</summary>
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public string Id { get; set; } = string.Empty;

        public string RunId { get; set; } = string.Empty;

        public string? MessageCoRelationId { get; set; }

        [BsonRepresentation(BsonType.String)]
        public PdfIngestionStatus Status { get; set; } = PdfIngestionStatus.Queued;

        public string TenantId { get; set; } = string.Empty;

        public string? UserId { get; set; }

        public string? CreatedBy { get; set; }

        public string SignerEmail { get; set; } = string.Empty;

        public string SignerName { get; set; } = string.Empty;

        /// <summary>What was asked for, in request order.</summary>
        public List<PdfHashSigningDocument> Documents { get; init; } = [];

        /// <summary>Filled when <see cref="Status"/> is <c>Completed</c>, one per document, in request order.</summary>
        public List<PdfHashSigningResult>? Results { get; set; }

        public PdfHashSigningSignerSummary? Signer { get; set; }

        public string? ErrorCode { get; set; }

        public string? ErrorMessage { get; set; }

        public DateTime CreateDate { get; set; }

        public DateTime LastUpdateDate { get; set; }

        /// <summary>Set on Completed or Failed. The TTL index expires the job 30 days after it.</summary>
        public DateTime? CompletedDate { get; set; }
    }

    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
    public sealed class PdfHashSigningDocument
    {
        public string Id { get; set; } = string.Empty;

        /// <summary>Base64 of the 32-byte SHA-256 the caller computed.</summary>
        public string Hash { get; set; } = string.Empty;
    }

    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
    public sealed class PdfHashSigningResult
    {
        public string Id { get; set; } = string.Empty;

        /// <summary>Base64 of the detached CMS.</summary>
        public string Signature { get; set; } = string.Empty;

        public DateTime SignedAtUtc { get; set; }

        public string SignatureLevel { get; set; } = string.Empty;
    }

    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
    public sealed class PdfHashSigningSignerSummary
    {
        public string CertificateSerial { get; set; } = string.Empty;

        public string Subject { get; set; } = string.Empty;

        public string Issuer { get; set; } = string.Empty;

        public DateTime ValidTo { get; set; }
    }
}
