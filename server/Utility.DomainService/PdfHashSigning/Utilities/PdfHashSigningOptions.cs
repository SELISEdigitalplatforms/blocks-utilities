namespace Utility.DomainService.PdfHashSigning.Utilities
{
    /// <summary>
    /// Platform settings for PDF hash signing (spec 011), bound from the <c>PdfHashSigning</c>
    /// section. Secret names may be overridden per tenant under <c>Tenants:&lt;tenantId&gt;</c>;
    /// everything else is platform-wide.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
    public sealed class PdfHashSigningOptions
    {
        public const string SectionName = "PdfHashSigning";

        public ChainSecretNames Chain { get; set; } = new();

        /// <summary>Per-tenant chain secret names; a tenant absent here uses <see cref="Chain"/>.</summary>
        public Dictionary<string, ChainSecretNames> Tenants { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string TimestampAuthorityUrl { get; set; } = "https://rfc3161.ai.moda";

        public int SignerCertificateValidityYears { get; set; } = 3;

        /// <summary>A signer certificate this close to expiry is re-issued before it signs.</summary>
        public int SignerReissueWindowDays { get; set; } = 30;

        public int SignerCacheMinutes { get; set; } = 15;

        public int SignerCacheMaxEntries { get; set; } = 1000;

        public ChainSecretNames ChainFor(string tenantId) =>
            Tenants.TryGetValue(tenantId, out var names) ? names : Chain;
    }

    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
    public sealed class ChainSecretNames
    {
        public string CaCertificateName { get; set; } = "pdfsign-ca-cert";

        public string IntermediateCertificateName { get; set; } = "pdfsign-int-cert";

        public string IntermediatePrivateKeyName { get; set; } = "pdfsign-int-key";
    }
}
