using System.Text;
using FluentAssertions;
using Org.BouncyCastle.OpenSsl;
using Utility.DomainService.PdfHashSigning.Certificates;

namespace XUnitTest.PdfHashSigning;

public sealed class SecretCodecTests
{
    private static readonly TestChain Chain = new();

    [Fact]
    public void Certificate_and_key_round_trip()
    {
        var certificate = SecretCodec.DecodeCertificate(SecretCodec.EncodeCertificate(Chain.Root.Certificate));
        certificate.Should().Be(Chain.Root.Certificate);

        var key = SecretCodec.DecodePrivateKey(SecretCodec.EncodePrivateKey(Chain.Root.PrivateKey));
        key.Should().Be(Chain.Root.PrivateKey);
    }

    [Fact]
    public void Pem_certificate_and_tsp_style_base64_pem_key_pair_load()
    {
        using var certificateWriter = new StringWriter();
        new PemWriter(certificateWriter).WriteObject(Chain.Root.Certificate);
        SecretCodec.DecodeCertificate(certificateWriter.ToString()).Should().Be(Chain.Root.Certificate);

        using var keyWriter = new StringWriter();
        new PemWriter(keyWriter).WriteObject(Chain.Root.PrivateKey);
        var tspStyle = Convert.ToBase64String(Encoding.UTF8.GetBytes(keyWriter.ToString()));
        SecretCodec.DecodePrivateKey(tspStyle).Should().Be(Chain.Root.PrivateKey);
    }

    [Fact]
    public void Secret_names_hash_the_email_and_differ_per_tenant()
    {
        var a = SignerSecretNames.Certificate("tenant-a", " Ada@Example.org ");
        var b = SignerSecretNames.Certificate("tenant-b", "ada@example.org");
        var aAgain = SignerSecretNames.Certificate("tenant-a", "ada@example.org");

        a.Should().Be(aAgain, "the email is normalised before hashing");
        a.Should().NotBe(b);
        a.Should().NotContain("ada").And.MatchRegex("^[A-Za-z0-9-]+$");
        SignerSecretNames.PrivateKey("tenant-a", "ada@example.org").Should().EndWith("-key");
    }
}
