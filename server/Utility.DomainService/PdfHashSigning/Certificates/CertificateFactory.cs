using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Operators;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Utilities;
using Org.BouncyCastle.X509;
using Org.BouncyCastle.X509.Extension;

namespace Utility.DomainService.PdfHashSigning.Certificates
{
    /// <summary>A certificate with the private key that goes with it.</summary>
    public sealed record IssuedCertificate(X509Certificate Certificate, AsymmetricKeyParameter PrivateKey);

    /// <summary>
    /// Issues the three kinds of certificate the SELISE CA uses: a self-signed root, an
    /// intermediate under it, and a signer certificate under the intermediate. Port of the TSP's
    /// <c>X509Certificate2Builder</c> onto BouncyCastle only, with no .NET crypto types.
    /// </summary>
    public static class CertificateFactory
    {
        private const string SignatureAlgorithm = "SHA256WITHRSA";
        private const int KeyBits = 2048;

        public static IssuedCertificate CreateRoot(string subject, DateTime notBeforeUtc, DateTime notAfterUtc)
        {
            var key = GenerateKeyPair();
            var certificate = Build(new X509Name(subject), key.Public, new X509Name(subject), key.Private, null, isCa: true, notBeforeUtc, notAfterUtc);
            return new IssuedCertificate(certificate, key.Private);
        }

        public static IssuedCertificate CreateIntermediate(string subject, IssuedCertificate issuer, DateTime notBeforeUtc, DateTime notAfterUtc)
        {
            ArgumentNullException.ThrowIfNull(issuer);
            var key = GenerateKeyPair();
            var certificate = Build(new X509Name(subject), key.Public, issuer.Certificate.SubjectDN, issuer.PrivateKey, issuer.Certificate, isCa: true, notBeforeUtc, notAfterUtc);
            return new IssuedCertificate(certificate, key.Private);
        }

        /// <summary>Subject is <c>CN=&lt;name&gt;, E=&lt;email&gt;</c>, as spec 011 fixes it.</summary>
        public static IssuedCertificate IssueSigner(
            string signerName,
            string signerEmail,
            X509Certificate intermediate,
            AsymmetricKeyParameter intermediateKey,
            DateTime notBeforeUtc,
            DateTime notAfterUtc)
        {
            var subject = new X509Name(
                [X509Name.CN, X509Name.EmailAddress],
                [signerName, signerEmail]);
            return IssueEndEntity(subject, intermediate, intermediateKey, notBeforeUtc, notAfterUtc, KeyPurposeID.id_kp_emailProtection, extendedKeyUsageCritical: false);
        }

        /// <summary>A leaf under an issuer with the extended key usage the caller names; RFC 3161 needs timeStamping, critical.</summary>
        public static IssuedCertificate IssueEndEntity(
            X509Name subject,
            X509Certificate issuer,
            AsymmetricKeyParameter issuerKey,
            DateTime notBeforeUtc,
            DateTime notAfterUtc,
            KeyPurposeID extendedKeyUsage,
            bool extendedKeyUsageCritical)
        {
            ArgumentNullException.ThrowIfNull(issuer);
            var key = GenerateKeyPair();
            var certificate = Build(subject, key.Public, issuer.SubjectDN, issuerKey, issuer, isCa: false, notBeforeUtc, notAfterUtc, extendedKeyUsage, extendedKeyUsageCritical);
            return new IssuedCertificate(certificate, key.Private);
        }

        private static AsymmetricCipherKeyPair GenerateKeyPair()
        {
            var generator = new RsaKeyPairGenerator();
            generator.Init(new KeyGenerationParameters(new SecureRandom(), KeyBits));
            return generator.GenerateKeyPair();
        }

        private static X509Certificate Build(
            X509Name subject,
            AsymmetricKeyParameter subjectPublicKey,
            X509Name issuerName,
            AsymmetricKeyParameter issuerPrivateKey,
            X509Certificate? issuerCertificate,
            bool isCa,
            DateTime notBeforeUtc,
            DateTime notAfterUtc,
            KeyPurposeID? extendedKeyUsage = null,
            bool extendedKeyUsageCritical = false)
        {
            var random = new SecureRandom();
            var generator = new X509V3CertificateGenerator();
            generator.SetSerialNumber(BigIntegers.CreateRandomInRange(BigInteger.One, BigInteger.ValueOf(long.MaxValue), random));
            generator.SetIssuerDN(issuerName);
            generator.SetSubjectDN(subject);
            generator.SetNotBefore(notBeforeUtc);
            generator.SetNotAfter(notAfterUtc);
            generator.SetPublicKey(subjectPublicKey);

            generator.AddExtension(X509Extensions.SubjectKeyIdentifier, false, new SubjectKeyIdentifierStructure(subjectPublicKey));
            if (issuerCertificate != null)
            {
                generator.AddExtension(X509Extensions.AuthorityKeyIdentifier, false, new AuthorityKeyIdentifierStructure(issuerCertificate.GetPublicKey()));
            }

            generator.AddExtension(X509Extensions.BasicConstraints, true, new BasicConstraints(isCa));
            if (isCa)
            {
                generator.AddExtension(X509Extensions.KeyUsage, true, new KeyUsage(KeyUsage.KeyCertSign | KeyUsage.CrlSign));
            }
            else
            {
                generator.AddExtension(X509Extensions.KeyUsage, true, new KeyUsage(KeyUsage.DigitalSignature | KeyUsage.NonRepudiation));
                generator.AddExtension(X509Extensions.ExtendedKeyUsage, extendedKeyUsageCritical, new ExtendedKeyUsage(extendedKeyUsage ?? KeyPurposeID.id_kp_emailProtection));
            }

            return generator.Generate(new Asn1SignatureFactory(SignatureAlgorithm, issuerPrivateKey, random));
        }
    }
}
