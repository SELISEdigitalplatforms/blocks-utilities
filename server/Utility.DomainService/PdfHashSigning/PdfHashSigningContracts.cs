using Utility.DomainService.PdfHashSigning.Entities;
using Utility.DomainService.PdfIngestion;

namespace Utility.DomainService.PdfHashSigning
{
    /// <summary>Request to sign the SHA-256 hashes of one or more documents for one signer.</summary>
    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
    public sealed class SignPdfHashesRequest
    {
        /// <summary>The caller's id for this request; re-sending it replaces the earlier job.</summary>
        public string RequestId { get; set; } = string.Empty;

        public string SignerEmail { get; set; } = string.Empty;

        public string SignerName { get; set; } = string.Empty;

        /// <summary>One to fifty documents; <c>hash</c> is base64 of a 32-byte SHA-256; ids must be distinct.</summary>
        public IReadOnlyList<PdfHashSigningDocument> Documents { get; init; } = [];

        /// <summary>Optional. Gets one completion notification, carrying the outcome only.</summary>
        public string? MessageCoRelationId { get; set; }
    }

    /// <summary>The acknowledgement that a request is recorded and queued; nothing is signed yet.</summary>
    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
    public sealed class SignPdfHashesResponse
    {
        public string RequestId { get; set; } = string.Empty;

        public string RunId { get; set; } = string.Empty;

        public PdfIngestionStatus Status { get; set; } = PdfIngestionStatus.Queued;

        public string StatusUrl { get; set; } = "/pdf-hash-signatures/status";

        public string? MessageCoRelationId { get; set; }
    }

    /// <summary>A POST because the query carries a list, as the other PDF status endpoints do.</summary>
    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
    public sealed class GetPdfHashSigningStatusRequest
    {
        /// <summary>Blank ids are ignored and a repeated id is answered once.</summary>
        public IReadOnlyList<string> RequestIds { get; init; } = [];
    }

    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
    public sealed class PdfHashSigningStatusResult
    {
        public string RequestId { get; set; } = string.Empty;

        /// <summary>False when the caller's tenant never submitted this request, or its job has expired.</summary>
        public bool Found { get; set; }

        public PdfIngestionStatus? Status { get; set; }

        public bool IsComplete { get; set; }

        public string? ErrorCode { get; set; }

        public string? ErrorMessage { get; set; }

        public DateTime? RequestedAtUtc { get; set; }

        public DateTime? CompletedAtUtc { get; set; }

        /// <summary>Present once <see cref="Status"/> is <c>Completed</c>.</summary>
        public PdfHashSigningSignerSummary? Signer { get; set; }

        /// <summary>Present once <see cref="Status"/> is <c>Completed</c>, in request order.</summary>
        public IReadOnlyList<PdfHashSigningResult>? Results { get; set; }
    }

    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
    public sealed class PdfHashSigningStatusBatchResponse
    {
        public IReadOnlyList<PdfHashSigningStatusResult> Results { get; init; } = [];
    }
}
