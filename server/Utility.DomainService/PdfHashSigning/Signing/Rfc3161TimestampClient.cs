using System.Net.Http.Headers;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Tsp;
using Utility.DomainService.PdfHashSigning.Utilities;

namespace Utility.DomainService.PdfHashSigning.Signing
{
    /// <summary>
    /// RFC 3161 over HTTP against the configured authority. The response is validated against
    /// the request (nonce and message imprint) before it is accepted, so a token over the wrong
    /// bytes is reported as unavailable rather than embedded.
    /// </summary>
    public sealed class Rfc3161TimestampClient : ITimestampClient
    {
        public const string HttpClientName = "PdfHashSigning.Tsa";
        private const string RequestMediaType = "application/timestamp-query";

        private readonly IHttpClientFactory _httpClientFactory;
        private readonly IOptionsMonitor<PdfHashSigningOptions> _options;
        private readonly ILogger<Rfc3161TimestampClient> _logger;

        public Rfc3161TimestampClient(
            IHttpClientFactory httpClientFactory,
            IOptionsMonitor<PdfHashSigningOptions> options,
            ILogger<Rfc3161TimestampClient> logger)
        {
            _httpClientFactory = httpClientFactory;
            _options = options;
            _logger = logger;
        }

        public async Task<TimestampResult> RequestAsync(byte[] signatureValue, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(signatureValue);
            var url = _options.CurrentValue.TimestampAuthorityUrl;

            var generator = new TimeStampRequestGenerator();
            generator.SetCertReq(true);
            var nonce = new BigInteger(64, new SecureRandom());
            var request = generator.Generate(TspAlgorithms.Sha256, SHA256.HashData(signatureValue), nonce);

            byte[] body;
            try
            {
                using var content = new ByteArrayContent(request.GetEncoded());
                content.Headers.ContentType = new MediaTypeHeaderValue(RequestMediaType);
                using var response = await _httpClientFactory.CreateClient(HttpClientName).PostAsync(new Uri(url), content, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning("PdfHashSigning TSA {Url} answered HTTP {Status}", url, (int)response.StatusCode);
                    return TimestampResult.Failed($"tsa_http_{(int)response.StatusCode}");
                }

                body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or UriFormatException)
            {
                _logger.LogWarning(exception, "PdfHashSigning TSA {Url} could not be reached", url);
                return TimestampResult.Failed("tsa_unreachable");
            }

            try
            {
                var response = new TimeStampResponse(body);
                // Checks status, nonce and that the imprint in the token is the one requested.
                response.Validate(request);
                if (response.TimeStampToken == null)
                {
                    _logger.LogWarning("PdfHashSigning TSA {Url} refused: status {Status} {Reason}", url, response.Status, response.GetStatusString());
                    return TimestampResult.Failed($"tsa_status_{response.Status}");
                }

                return TimestampResult.Granted(response.TimeStampToken.GetEncoded());
            }
            catch (Exception exception) when (exception is TspException or IOException or ArgumentException)
            {
                _logger.LogWarning(exception, "PdfHashSigning TSA {Url} returned a token that does not validate", url);
                return TimestampResult.Failed("tsa_token_invalid");
            }
        }
    }
}
