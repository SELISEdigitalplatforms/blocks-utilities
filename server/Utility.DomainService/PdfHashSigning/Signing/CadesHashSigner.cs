using System.Security.Cryptography;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Asn1.Cms;
using Org.BouncyCastle.Asn1.Ess;
using Org.BouncyCastle.Asn1.Nist;
using Org.BouncyCastle.Asn1.Pkcs;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Security;
using Utility.DomainService.PdfHashSigning.Certificates;
using CmsAttribute = Org.BouncyCastle.Asn1.Cms.Attribute;
using CmsContentInfo = Org.BouncyCastle.Asn1.Cms.ContentInfo;
using CmsIssuerAndSerialNumber = Org.BouncyCastle.Asn1.Cms.IssuerAndSerialNumber;
using CmsSignedData = Org.BouncyCastle.Asn1.Cms.SignedData;
using CmsSignerInfo = Org.BouncyCastle.Asn1.Cms.SignerInfo;
using CmsTime = Org.BouncyCastle.Asn1.Cms.Time;

namespace Utility.DomainService.PdfHashSigning.Signing
{
    public interface ICadesHashSigner
    {
        /// <summary>Signs one SHA-256 document hash. The result is a detached CMS the caller embeds as PAdES.</summary>
        Task<HashSigningResult> SignAsync(byte[] documentHash, SignerCredential signer, CertificateChain chain, CancellationToken cancellationToken);
    }

    public sealed record HashSignature(byte[] Cms, DateTime SigningTimeUtc)
    {
        public const string Level = "CAdES-BASELINE-T";
    }

    public sealed record HashSigningResult(HashSignature? Signature, string? Error)
    {
        public bool Succeeded => Signature != null;

        public static HashSigningResult Signed(HashSignature signature) => new(signature, null);

        public static HashSigningResult TimestampUnavailable(string error) => new(null, error);
    }

    /// <summary>
    /// Builds the CMS by hand at the ASN.1 level rather than through <c>CmsSignedDataGenerator</c>,
    /// because the content is never present: the caller sends the digest, and the generator
    /// insists on computing it. Everything spec 011 names is here and nothing else: SHA-256 with
    /// RSA PKCS#1 v1.5; signed attributes content-type, message-digest, signing-time and ESS
    /// signing-certificate-v2; the full chain; the timestamp token as the unsigned
    /// signature-time-stamp attribute. That is CAdES-BASELINE-T.
    /// </summary>
    public sealed class CadesHashSigner : ICadesHashSigner
    {
        private const string SignatureAlgorithm = "SHA256WITHRSA";
        private static readonly AlgorithmIdentifier Sha256 = new(NistObjectIdentifiers.IdSha256, DerNull.Instance);
        private static readonly AlgorithmIdentifier Sha256WithRsa = new(PkcsObjectIdentifiers.Sha256WithRsaEncryption, DerNull.Instance);

        private readonly ITimestampClient _timestampClient;
        private readonly TimeProvider _time;

        public CadesHashSigner(ITimestampClient timestampClient, TimeProvider? time = null)
        {
            _timestampClient = timestampClient;
            _time = time ?? TimeProvider.System;
        }

        public async Task<HashSigningResult> SignAsync(byte[] documentHash, SignerCredential signer, CertificateChain chain, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(documentHash);
            ArgumentNullException.ThrowIfNull(signer);
            ArgumentNullException.ThrowIfNull(chain);
            if (documentHash.Length != 32)
            {
                throw new ArgumentException("A SHA-256 document hash is 32 bytes.", nameof(documentHash));
            }

            var signingTime = _time.GetUtcNow().UtcDateTime;
            var signedAttributes = new DerSet(
                new CmsAttribute(CmsAttributes.ContentType, new DerSet(CmsObjectIdentifiers.Data)),
                new CmsAttribute(CmsAttributes.MessageDigest, new DerSet(new DerOctetString(documentHash))),
                new CmsAttribute(CmsAttributes.SigningTime, new DerSet(new CmsTime(signingTime))),
                new CmsAttribute(
                    PkcsObjectIdentifiers.IdAASigningCertificateV2,
                    new DerSet(new SigningCertificateV2(new EssCertIDv2(SHA256.HashData(signer.Certificate.GetEncoded()))))));

            var rsa = SignerUtilities.GetSigner(SignatureAlgorithm);
            rsa.Init(true, signer.PrivateKey);
            var attributeBytes = signedAttributes.GetEncoded(Asn1Encodable.Der);
            rsa.BlockUpdate(attributeBytes, 0, attributeBytes.Length);
            var signatureValue = rsa.GenerateSignature();

            var timestamp = await _timestampClient.RequestAsync(signatureValue, cancellationToken);
            if (!timestamp.Succeeded)
            {
                return HashSigningResult.TimestampUnavailable(timestamp.Error!);
            }

            var unsignedAttributes = new DerSet(
                new CmsAttribute(
                    PkcsObjectIdentifiers.IdAASignatureTimeStampToken,
                    new DerSet(CmsContentInfo.GetInstance(Asn1Object.FromByteArray(timestamp.Token!)))));

            var signerInfo = new CmsSignerInfo(
                new SignerIdentifier(new CmsIssuerAndSerialNumber(signer.Certificate.IssuerDN, signer.Certificate.SerialNumber)),
                Sha256,
                signedAttributes,
                Sha256WithRsa,
                new DerOctetString(signatureValue),
                unsignedAttributes);

            var certificates = new DerSet(
                X509CertificateStructure.GetInstance(signer.Certificate.GetEncoded()),
                X509CertificateStructure.GetInstance(chain.Intermediate.GetEncoded()),
                X509CertificateStructure.GetInstance(chain.Root.GetEncoded()));

            var signedData = new CmsSignedData(
                new DerSet(Sha256),
                new CmsContentInfo(CmsObjectIdentifiers.Data, null),
                certificates,
                null,
                new DerSet(signerInfo));

            var cms = new CmsContentInfo(CmsObjectIdentifiers.SignedData, signedData).GetEncoded(Asn1Encodable.Der);
            return HashSigningResult.Signed(new HashSignature(cms, signingTime));
        }
    }
}
