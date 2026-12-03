using FluentAssertions;
using Org.BouncyCastle.Asn1.X509;
using Utility.DomainService.PdfHashSigning.Certificates;

namespace XUnitTest.PdfHashSigning;

public sealed class CertificateFactoryTests
{
    private static readonly TestChain Chain = new();

    [Fact]
    public void Signer_certificate_carries_name_and_email_and_chains_to_the_intermediate()
    {
        var issued = CertificateFactory.IssueSigner(
            "Ada Lovelace", "ada@example.org", Chain.Intermediate.Certificate, Chain.Intermediate.PrivateKey,
            TestChain.Now, TestChain.Now.AddYears(3));

        var subject = issued.Certificate.SubjectDN;
        subject.GetValueList(X509Name.CN).Should().ContainSingle().Which.Should().Be("Ada Lovelace");
        subject.GetValueList(X509Name.EmailAddress).Should().ContainSingle().Which.Should().Be("ada@example.org");
        issued.Certificate.IssuerDN.Should().Be(Chain.Intermediate.Certificate.SubjectDN);
        issued.Certificate.NotAfter.Should().Be(TestChain.Now.AddYears(3));

        var verify = () => issued.Certificate.Verify(Chain.Intermediate.Certificate.GetPublicKey());
        verify.Should().NotThrow("the intermediate signed it");

        var basicConstraints = BasicConstraints.GetInstance(issued.Certificate.GetExtensionValue(X509Extensions.BasicConstraints).GetOctets());
        basicConstraints.IsCA().Should().BeFalse();
    }

    [Fact]
    public void Intermediate_chains_to_root_and_is_a_ca()
    {
        var verify = () => Chain.Intermediate.Certificate.Verify(Chain.Root.Certificate.GetPublicKey());
        verify.Should().NotThrow();
        BasicConstraints.GetInstance(Chain.Intermediate.Certificate.GetExtensionValue(X509Extensions.BasicConstraints).GetOctets()).IsCA().Should().BeTrue();
    }
}
