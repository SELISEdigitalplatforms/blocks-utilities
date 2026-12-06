using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.X509;

namespace Utility.DomainService.PdfHashSigning.Certificates
{
    /// <summary>What a signature needs from the signer: their certificate and its private key.</summary>
    public sealed record SignerCredential(X509Certificate Certificate, AsymmetricKeyParameter PrivateKey);

    public enum SignerLoadOutcome
    {
        Found = 0,
        Unavailable = 1,
    }

    public sealed record SignerLoadResult(SignerLoadOutcome Outcome, SignerCredential? Credential)
    {
        public static SignerLoadResult Found(SignerCredential credential) => new(SignerLoadOutcome.Found, credential);

        public static readonly SignerLoadResult Unavailable = new(SignerLoadOutcome.Unavailable, null);
    }

    public interface ISignerCertificateStore
    {
        /// <summary>Loads the signer's certificate, issuing one under the chain when there is none or it is about to expire.</summary>
        Task<SignerLoadResult> GetOrIssueAsync(
            string tenantId,
            string signerEmail,
            string signerName,
            CertificateChain chain,
            CancellationToken cancellationToken);
    }
}
