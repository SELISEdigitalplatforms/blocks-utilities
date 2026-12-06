using System.Text;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.OpenSsl;
using Org.BouncyCastle.Pkcs;
using Org.BouncyCastle.X509;

namespace Utility.DomainService.PdfHashSigning.Certificates
{
    /// <summary>
    /// How certificates and keys are written to and read from Key Vault secret values.
    /// </summary>
    /// <remarks>
    /// Writes are one shape each: a certificate is base64 DER, a key is PKCS#8 PEM. Reads are
    /// lenient so the chain can be provisioned by hand in either PEM or base64 DER, and so a key
    /// stored the TSP's way (base64 of a PEM key pair) still loads.
    /// </remarks>
    public static class SecretCodec
    {
        public const string CertificateContentType = "application/pkix-cert";
        public const string PrivateKeyContentType = "application/x-pem-file";

        public static string EncodeCertificate(X509Certificate certificate)
        {
            ArgumentNullException.ThrowIfNull(certificate);
            return Convert.ToBase64String(certificate.GetEncoded());
        }

        public static X509Certificate DecodeCertificate(string value)
        {
            ArgumentNullException.ThrowIfNull(value);
            var text = value.Trim();
            if (text.Contains("-----BEGIN", StringComparison.Ordinal))
            {
                using var reader = new StringReader(text);
                return new PemReader(reader).ReadObject() as X509Certificate
                    ?? throw new FormatException("The secret is PEM but not a certificate.");
            }

            return new X509CertificateParser().ReadCertificate(Convert.FromBase64String(text));
        }

        public static string EncodePrivateKey(AsymmetricKeyParameter privateKey)
        {
            ArgumentNullException.ThrowIfNull(privateKey);
            using var writer = new StringWriter();
            new PemWriter(writer).WriteObject(PrivateKeyInfoFactory.CreatePrivateKeyInfo(privateKey));
            return writer.ToString();
        }

        public static AsymmetricKeyParameter DecodePrivateKey(string value)
        {
            ArgumentNullException.ThrowIfNull(value);
            var text = value.Trim();
            if (!text.Contains("-----BEGIN", StringComparison.Ordinal))
            {
                // The TSP stored base64(PEM); unwrap once and read it as PEM.
                text = Encoding.UTF8.GetString(Convert.FromBase64String(text));
            }

            using var reader = new StringReader(text);
            return new PemReader(reader).ReadObject() switch
            {
                AsymmetricCipherKeyPair pair => pair.Private,
                AsymmetricKeyParameter { IsPrivate: true } key => key,
                _ => throw new FormatException("The secret is not a private key."),
            };
        }
    }
}
