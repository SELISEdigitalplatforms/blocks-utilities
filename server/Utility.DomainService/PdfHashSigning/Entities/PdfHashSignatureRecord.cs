using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace Utility.DomainService.PdfHashSigning.Entities
{
    /// <summary>
    /// The audit record of one signed hash, kept forever. It proves what was signed, by which
    /// certificate and when, and carries the SHA-256 of the CMS rather than the CMS: the PDF
    /// holds the signature, and at the design volume the blobs would be tens of gigabytes a year.
    /// </summary>
    [BsonIgnoreExtraElements]
    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
    public sealed class PdfHashSignatureRecord
    {
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public string Id { get; set; } = string.Empty;

        public string TenantId { get; set; } = string.Empty;

        public string RequestId { get; set; } = string.Empty;

        public string RunId { get; set; } = string.Empty;

        public string DocumentId { get; set; } = string.Empty;

        public string SignerEmail { get; set; } = string.Empty;

        /// <summary>Base64 of the document hash that was signed.</summary>
        public string DocumentHash { get; set; } = string.Empty;

        /// <summary>Hex SHA-256 of the CMS that was returned.</summary>
        public string SignatureSha256 { get; set; } = string.Empty;

        public DateTime SignedAtUtc { get; set; }

        public string CertificateSerial { get; set; } = string.Empty;

        public string CertificateSubject { get; set; } = string.Empty;

        public string CertificateIssuer { get; set; } = string.Empty;

        /// <summary>Signer, intermediate, root.</summary>
        public List<string> ChainSubjects { get; init; } = [];

        public string SignatureLevel { get; set; } = string.Empty;

        public string? CreatedBy { get; set; }

        public DateTime CreateDate { get; set; }
    }
}
