using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Utility.DomainService.PdfHashSigning.Certificates
{
    /// <summary>
    /// Key Vault secret names for a signer: tenant plus a hash of the normalised email, never the
    /// raw email the TSP used, so two tenants never collide and no personal data sits in a name.
    /// Key Vault allows only letters, digits and dashes, up to 127 characters.
    /// </summary>
    public static partial class SignerSecretNames
    {
        private const string Prefix = "pdfsign";

        public static string Certificate(string tenantId, string signerEmail) => $"{Stem(tenantId, signerEmail)}-cert";

        public static string PrivateKey(string tenantId, string signerEmail) => $"{Stem(tenantId, signerEmail)}-key";

        public static string NormaliseEmail(string signerEmail) =>
            (signerEmail ?? string.Empty).Trim().ToLowerInvariant();

        private static string Stem(string tenantId, string signerEmail)
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(NormaliseEmail(signerEmail))))[..16].ToLowerInvariant();
            var tenant = NotAllowed().Replace(tenantId ?? string.Empty, "-").Trim('-');
            return $"{Prefix}-{tenant}-{hash}";
        }

        [GeneratedRegex("[^A-Za-z0-9-]+")]
        private static partial Regex NotAllowed();
    }
}
