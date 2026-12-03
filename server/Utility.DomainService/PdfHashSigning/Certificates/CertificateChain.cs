using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.X509;

namespace Utility.DomainService.PdfHashSigning.Certificates
{
    /// <summary>The SELISE CA chain a tenant signs under: root, intermediate, and the intermediate's key.</summary>
    public sealed record CertificateChain(
        X509Certificate Root,
        X509Certificate Intermediate,
        AsymmetricKeyParameter IntermediatePrivateKey)
    {
        /// <summary>False outside the intermediate's validity; the spec forbids signing under it then.</summary>
        public bool IsIntermediateValidAt(DateTime utc) =>
            utc >= Intermediate.NotBefore && utc <= Intermediate.NotAfter;
    }

    /// <summary>"Not there" (a provisioning gap), "could not ask" (Key Vault) and "there" are three answers.</summary>
    public enum ChainLoadOutcome
    {
        Found = 0,
        Missing = 1,
        Unavailable = 2,
    }

    public sealed record ChainLoadResult(ChainLoadOutcome Outcome, CertificateChain? Chain, string? MissingSecretName = null)
    {
        public static ChainLoadResult Found(CertificateChain chain) => new(ChainLoadOutcome.Found, chain);

        public static ChainLoadResult Missing(string secretName) => new(ChainLoadOutcome.Missing, null, secretName);

        public static readonly ChainLoadResult Unavailable = new(ChainLoadOutcome.Unavailable, null);
    }

    public interface IChainStore
    {
        Task<ChainLoadResult> LoadAsync(string tenantId, CancellationToken cancellationToken);
    }
}
