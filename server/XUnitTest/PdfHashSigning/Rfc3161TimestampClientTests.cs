using System.Security.Cryptography;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Org.BouncyCastle.Asn1.Cms;
using Org.BouncyCastle.Tsp;
using Utility.DomainService.PdfHashSigning.Signing;
using Utility.DomainService.PdfHashSigning.Utilities;

namespace XUnitTest.PdfHashSigning;

public sealed class Rfc3161TimestampClientTests : IDisposable
{
    private static readonly TestChain Chain = new();
    private static readonly byte[] SignatureValue = [9, 8, 7, 6, 5];
    private readonly FakeTimestampAuthority _tsa = new(Chain);
    private readonly Rfc3161TimestampClient _client;

    public Rfc3161TimestampClientTests()
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(Rfc3161TimestampClient.HttpClientName)).Returns(() => _tsa.CreateClient());
        var options = new PdfHashSigningOptions { TimestampAuthorityUrl = "https://tsa.test/rfc3161" };
        _client = new Rfc3161TimestampClient(factory.Object, Mock.Of<IOptionsMonitor<PdfHashSigningOptions>>(o => o.CurrentValue == options), NullLogger<Rfc3161TimestampClient>.Instance);
    }

    public void Dispose() => _tsa.Dispose();

    [Fact]
    public async Task A_granted_token_covers_the_sha256_of_the_signature_value()
    {
        var result = await _client.RequestAsync(SignatureValue, CancellationToken.None);

        result.Succeeded.Should().BeTrue(result.Error);
        var token = new TimeStampToken(ContentInfo.GetInstance(Org.BouncyCastle.Asn1.Asn1Object.FromByteArray(result.Token!)));
        token.TimeStampInfo.GetMessageImprintDigest().Should().Equal(SHA256.HashData(SignatureValue));
        _tsa.LastRequest!.CertReq.Should().BeTrue("the token must carry the TSA certificate for validation");
    }

    [Fact]
    public async Task A_refusal_is_reported_not_embedded()
    {
        _tsa.Next = FakeTimestampAuthority.Behaviour.Reject;

        var result = await _client.RequestAsync(SignatureValue, CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().StartWith("tsa_");
    }

    [Fact] // AC-9 negative: a token over other bytes is rejected
    public async Task A_token_whose_imprint_does_not_match_is_rejected()
    {
        _tsa.Next = FakeTimestampAuthority.Behaviour.WrongImprint;

        var result = await _client.RequestAsync(SignatureValue, CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Be("tsa_token_invalid");
    }

    [Fact]
    public async Task An_http_error_is_unavailable()
    {
        _tsa.Next = FakeTimestampAuthority.Behaviour.HttpError;

        var result = await _client.RequestAsync(SignatureValue, CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Be("tsa_http_503");
    }
}
