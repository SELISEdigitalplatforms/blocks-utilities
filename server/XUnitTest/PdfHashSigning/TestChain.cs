using Org.BouncyCastle.Crypto;
using Utility.DomainService.PdfHashSigning.Certificates;

namespace XUnitTest.PdfHashSigning;

/// <summary>A SELISE-style root and intermediate generated once per test class.</summary>
internal sealed class TestChain
{
    public static readonly DateTime Now = new(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc);

    public IssuedCertificate Root { get; }

    public IssuedCertificate Intermediate { get; }

    public CertificateChain Chain { get; }

    public TestChain(DateTime? notBefore = null, DateTime? notAfter = null)
    {
        var from = notBefore ?? Now.AddYears(-1);
        var to = notAfter ?? Now.AddYears(10);
        Root = CertificateFactory.CreateRoot("CN=SELISE Test Root", from, to);
        Intermediate = CertificateFactory.CreateIntermediate("CN=SELISE Test Intermediate", Root, from, to);
        Chain = new CertificateChain(Root.Certificate, Intermediate.Certificate, Intermediate.PrivateKey);
    }
}

internal sealed class FixedTimeProvider : TimeProvider
{
    public DateTimeOffset Current { get; set; }

    public FixedTimeProvider(DateTime utc) => Current = new DateTimeOffset(utc, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Current;

    public void Advance(TimeSpan by) => Current = Current.Add(by);
}
