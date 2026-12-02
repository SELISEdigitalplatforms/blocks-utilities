using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Moq;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Asn1.Cms;
using ContentInfo = Org.BouncyCastle.Asn1.Cms.ContentInfo;
using Org.BouncyCastle.Asn1.Ess;
using Org.BouncyCastle.Asn1.Pkcs;
using Org.BouncyCastle.Cms;
using Org.BouncyCastle.Tsp;
using Utility.DomainService.PdfHashSigning.Certificates;
using Utility.DomainService.PdfHashSigning.Signing;

namespace XUnitTest.PdfHashSigning;

public sealed class CadesHashSignerTests
{
    private static readonly TestChain Chain = new();
    private static readonly byte[] Content = Encoding.UTF8.GetBytes("the byte range of a prepared PDF");
    private static readonly byte[] Hash = SHA256.HashData(Content);
    private static readonly IssuedCertificate Signer = CertificateFactory.IssueSigner(
        "Ada Lovelace", "ada@example.org", Chain.Intermediate.Certificate, Chain.Intermediate.PrivateKey, TestChain.Now, TestChain.Now.AddYears(3));

    [Fact] // AC-5
    public async Task The_signature_is_a_detached_cades_t_over_the_hash()
    {
        var tsa = new Mock<ITimestampClient>();
        byte[]? signatureValue = null;
        tsa.Setup(t => t.RequestAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((byte[] value, CancellationToken _) => { signatureValue = value; return TimestampResult.Granted(RealToken(value)); });
        var signer = new CadesHashSigner(tsa.Object, new FixedTimeProvider(TestChain.Now));

        var result = await signer.SignAsync(Hash, new SignerCredential(Signer.Certificate, Signer.PrivateKey), Chain.Chain, CancellationToken.None);

        result.Succeeded.Should().BeTrue(result.Error);
        result.Signature!.SigningTimeUtc.Should().Be(TestChain.Now);

        // Re-attach the content: BouncyCastle then recomputes the digest and checks the whole signer info.
        var cms = new CmsSignedData(new CmsProcessableByteArray(Content), result.Signature.Cms);
        var info = cms.GetSignerInfos().GetSigners().Should().ContainSingle().Subject;
        info.Verify(Signer.Certificate).Should().BeTrue("message-digest, signing time and the RSA signature all hold");
        cms.GetCertificates().EnumerateMatches(null).Should().HaveCount(3);

        var signed = info.SignedAttributes;
        signed[CmsAttributes.ContentType].Should().NotBeNull();
        ((DerOctetString)signed[CmsAttributes.MessageDigest].AttrValues[0]).GetOctets().Should().Equal(Hash);
        signed[CmsAttributes.SigningTime].Should().NotBeNull();
        var signingCertificate = SigningCertificateV2.GetInstance(signed[PkcsObjectIdentifiers.IdAASigningCertificateV2].AttrValues[0]);
        signingCertificate.GetCerts().Should().ContainSingle().Which.GetCertHash().Should().Equal(SHA256.HashData(Signer.Certificate.GetEncoded()));

        var tokenAttribute = info.UnsignedAttributes[PkcsObjectIdentifiers.IdAASignatureTimeStampToken];
        var token = new TimeStampToken(ContentInfo.GetInstance(tokenAttribute.AttrValues[0]));
        token.TimeStampInfo.GetMessageImprintDigest().Should().Equal(SHA256.HashData(signatureValue!));
        token.TimeStampInfo.GetMessageImprintDigest().Should().Equal(SHA256.HashData(info.GetSignature()));
    }

    [Fact] // AC-9: no timestamp, no signature
    public async Task Without_a_timestamp_nothing_is_signed()
    {
        var tsa = new Mock<ITimestampClient>();
        tsa.Setup(t => t.RequestAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>())).ReturnsAsync(TimestampResult.Failed("tsa_unreachable"));
        var signer = new CadesHashSigner(tsa.Object, new FixedTimeProvider(TestChain.Now));

        var result = await signer.SignAsync(Hash, new SignerCredential(Signer.Certificate, Signer.PrivateKey), Chain.Chain, CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Be("tsa_unreachable");
    }

    [Fact]
    public async Task A_hash_that_is_not_32_bytes_is_refused()
    {
        var signer = new CadesHashSigner(Mock.Of<ITimestampClient>());
        var act = () => signer.SignAsync([1, 2, 3], new SignerCredential(Signer.Certificate, Signer.PrivateKey), Chain.Chain, CancellationToken.None);
        await act.Should().ThrowAsync<ArgumentException>();
    }

    private static byte[] RealToken(byte[] signatureValue)
    {
        using var tsa = new FakeTimestampAuthority(Chain);
        var request = new TimeStampRequestGenerator().Generate(TspAlgorithms.Sha256, SHA256.HashData(signatureValue));
        using var client = tsa.CreateClient();
        var body = client.PostAsync(new Uri("https://tsa.test/rfc3161"), new ByteArrayContent(request.GetEncoded())).GetAwaiter().GetResult()
            .Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
        return new TimeStampResponse(body).TimeStampToken.GetEncoded();
    }
}
