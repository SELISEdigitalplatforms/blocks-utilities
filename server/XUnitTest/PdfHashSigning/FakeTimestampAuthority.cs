using System.Net;
using System.Security.Cryptography;
using Org.BouncyCastle.Asn1.Cmp;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Tsp;
using Org.BouncyCastle.Utilities.Collections;
using Org.BouncyCastle.X509;
using Utility.DomainService.PdfHashSigning.Certificates;

namespace XUnitTest.PdfHashSigning;

/// <summary>
/// An RFC 3161 authority answering over a fake HTTP handler, issuing real tokens under the test
/// chain, so the client and the signer are exercised against what a TSA actually returns.
/// </summary>
internal sealed class FakeTimestampAuthority : HttpMessageHandler
{
    private const string PolicyOid = "1.3.6.1.4.1.99999.1";
    private readonly IssuedCertificate _tsa;
    private readonly X509Certificate _intermediate;

    public FakeTimestampAuthority(TestChain chain)
    {
        _tsa = CertificateFactory.IssueEndEntity(
            new X509Name("CN=SELISE Test TSA"),
            chain.Intermediate.Certificate,
            chain.Intermediate.PrivateKey,
            TestChain.Now.AddYears(-1),
            TestChain.Now.AddYears(5),
            KeyPurposeID.id_kp_timeStamping,
            extendedKeyUsageCritical: true);
        _intermediate = chain.Intermediate.Certificate;
    }

    /// <summary>What the next request gets: a good token, a refusal, a token over other bytes, or an HTTP error.</summary>
    public Behaviour Next { get; set; } = Behaviour.Grant;

    public TimeStampRequest? LastRequest { get; private set; }

    public enum Behaviour { Grant, Reject, WrongImprint, HttpError }

    public HttpClient CreateClient() => new(this) { BaseAddress = new Uri("https://tsa.test/") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Next == Behaviour.HttpError)
        {
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        }

        var tsRequest = new TimeStampRequest(await request.Content!.ReadAsByteArrayAsync(cancellationToken));
        LastRequest = tsRequest;

        var tokenGenerator = new TimeStampTokenGenerator(_tsa.PrivateKey, _tsa.Certificate, TspAlgorithms.Sha256, PolicyOid);
        tokenGenerator.SetCertificates(CollectionUtilities.CreateStore(new[] { _tsa.Certificate, _intermediate }));
        var responseGenerator = new TimeStampResponseGenerator(tokenGenerator, TspAlgorithms.Allowed);

        TimeStampResponse response;
        if (Next == Behaviour.Reject)
        {
            response = responseGenerator.GenerateFailResponse(PkiStatus.Rejection, PkiFailureInfo.BadRequest, "no");
        }
        else
        {
            var answered = Next == Behaviour.WrongImprint
                ? new TimeStampRequestGenerator().Generate(TspAlgorithms.Sha256, SHA256.HashData([1, 2, 3]), tsRequest.Nonce)
                : tsRequest;
            response = responseGenerator.Generate(answered, BigInteger.One, TestChain.Now);
        }

        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(response.GetEncoded()) { Headers = { ContentType = new("application/timestamp-reply") } },
        };
    }
}
