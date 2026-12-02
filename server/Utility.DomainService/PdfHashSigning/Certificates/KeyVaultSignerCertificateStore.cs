using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Utility.DomainService.PdfHashSigning.Utilities;
using Utility.DomainService.Shared.KeyVault;
using Utility.DomainService.Shared.Utilities;

namespace Utility.DomainService.PdfHashSigning.Certificates
{
    /// <summary>
    /// Signer certificates in Key Vault, one pair of secrets per tenant and signer, issued on
    /// first use and reused until they near expiry. A bounded sliding cache keeps active signers
    /// in process memory so Key Vault sees one read pair per signer per window (spec 011).
    /// </summary>
    /// <remarks>
    /// Key Vault has no create-if-absent write, so two instances issuing the same new signer at
    /// once may both write; each then re-reads and the later version wins for everyone. Both
    /// certificates are valid under the same intermediate. The key is written before the
    /// certificate, so a crash between the two leaves a key with no certificate, which reads as
    /// "no signer yet" and is simply issued over.
    /// </remarks>
    public sealed class KeyVaultSignerCertificateStore : ISignerCertificateStore, IDisposable
    {
        private readonly IKeyVaultSecretGateway _gateway;
        private readonly IOptionsMonitor<PdfHashSigningOptions> _options;
        private readonly ILogger<KeyVaultSignerCertificateStore> _logger;
        private readonly TimeProvider _time;
        private readonly MemoryCache _cache;

        public KeyVaultSignerCertificateStore(
            IKeyVaultSecretGateway gateway,
            IOptionsMonitor<PdfHashSigningOptions> options,
            ILogger<KeyVaultSignerCertificateStore> logger,
            TimeProvider? time = null)
        {
            _gateway = gateway;
            _options = options;
            _logger = logger;
            _time = time ?? TimeProvider.System;
            _cache = new MemoryCache(new MemoryCacheOptions
            {
                SizeLimit = Math.Max(1, options.CurrentValue.SignerCacheMaxEntries),
                Clock = new TimeProviderClock(_time),
            });
        }

        public async Task<SignerLoadResult> GetOrIssueAsync(
            string tenantId,
            string signerEmail,
            string signerName,
            CertificateChain chain,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(chain);
            var options = _options.CurrentValue;
            var now = _time.GetUtcNow().UtcDateTime;
            var cacheKey = SignerSecretNames.Certificate(tenantId, signerEmail);

            if (_cache.TryGetValue(cacheKey, out SignerCredential? cached) && cached != null && !NearsExpiry(cached, now, options))
            {
                return SignerLoadResult.Found(cached);
            }

            var certificateName = cacheKey;
            var keyName = SignerSecretNames.PrivateKey(tenantId, signerEmail);

            var certificateRead = await _gateway.TryReadAsync(certificateName, cancellationToken);
            if (certificateRead.Outcome == KeyVaultReadOutcome.Unavailable)
            {
                return SignerLoadResult.Unavailable;
            }

            SignerCredential? credential = null;
            if (certificateRead.Outcome == KeyVaultReadOutcome.Found)
            {
                var keyRead = await _gateway.TryReadAsync(keyName, cancellationToken);
                if (keyRead.Outcome == KeyVaultReadOutcome.Unavailable)
                {
                    return SignerLoadResult.Unavailable;
                }

                if (keyRead.Outcome == KeyVaultReadOutcome.NotFound)
                {
                    _logger.LogWarning(
                        "PdfHashSigning signer certificate {SecretName} has no private key; re-issuing both",
                        certificateName);
                }
                else
                {
                    credential = TryDecode(certificateRead.Value!, keyRead.Value!, certificateName);
                }
            }

            if (credential == null || NearsExpiry(credential, now, options))
            {
                var issued = await IssueAsync(tenantId, signerEmail, signerName, chain, certificateName, keyName, now, options, cancellationToken);
                if (issued == null)
                {
                    return SignerLoadResult.Unavailable;
                }

                credential = issued;
            }

            _cache.Set(cacheKey, credential, new MemoryCacheEntryOptions
            {
                Size = 1,
                SlidingExpiration = TimeSpan.FromMinutes(Math.Max(1, options.SignerCacheMinutes)),
            });

            return SignerLoadResult.Found(credential);
        }

        private async Task<SignerCredential?> IssueAsync(
            string tenantId,
            string signerEmail,
            string signerName,
            CertificateChain chain,
            string certificateName,
            string keyName,
            DateTime now,
            PdfHashSigningOptions options,
            CancellationToken cancellationToken)
        {
            var issued = CertificateFactory.IssueSigner(
                signerName,
                SignerSecretNames.NormaliseEmail(signerEmail),
                chain.Intermediate,
                chain.IntermediatePrivateKey,
                now,
                now.AddYears(Math.Max(1, options.SignerCertificateValidityYears)));

            if (!await _gateway.TrySetAsync(keyName, SecretCodec.EncodePrivateKey(issued.PrivateKey), cancellationToken, SecretCodec.PrivateKeyContentType) ||
                !await _gateway.TrySetAsync(certificateName, SecretCodec.EncodeCertificate(issued.Certificate), cancellationToken, SecretCodec.CertificateContentType))
            {
                _logger.LogError("PdfHashSigning could not store the signer certificate {SecretName}", certificateName);
                return null;
            }

            // Re-read so that when two instances issued at once, both settle on the version Key
            // Vault now holds rather than each signing with its own.
            var certificateRead = await _gateway.TryReadAsync(certificateName, cancellationToken);
            var keyRead = await _gateway.TryReadAsync(keyName, cancellationToken);
            if (certificateRead.Outcome == KeyVaultReadOutcome.Found && keyRead.Outcome == KeyVaultReadOutcome.Found)
            {
                var settled = TryDecode(certificateRead.Value!, keyRead.Value!, certificateName);
                if (settled != null)
                {
                    _cache.Remove(certificateName);
                    _logger.LogInformation(
                        "PdfHashSigning issued signer certificate {SecretName} serial {Serial} for tenant {TenantId}",
                        certificateName,
                        settled.Certificate.SerialNumber,
                        LogSanitizer.Scrub(tenantId));
                    return settled;
                }
            }

            return new SignerCredential(issued.Certificate, issued.PrivateKey);
        }

        private SignerCredential? TryDecode(string certificateValue, string keyValue, string certificateName)
        {
            try
            {
                return new SignerCredential(SecretCodec.DecodeCertificate(certificateValue), SecretCodec.DecodePrivateKey(keyValue));
            }
            catch (Exception exception) when (exception is FormatException or IOException or InvalidCastException)
            {
                _logger.LogWarning(exception, "PdfHashSigning signer secrets {SecretName} do not parse; re-issuing", certificateName);
                return null;
            }
        }

        private static bool NearsExpiry(SignerCredential credential, DateTime now, PdfHashSigningOptions options) =>
            credential.Certificate.NotAfter <= now.AddDays(Math.Max(0, options.SignerReissueWindowDays));

        public void Dispose() => _cache.Dispose();

        /// <summary>Lets the cache's sliding expiry follow the injected clock in tests.</summary>
        private sealed class TimeProviderClock : Microsoft.Extensions.Internal.ISystemClock
        {
            private readonly TimeProvider _time;

            public TimeProviderClock(TimeProvider time) => _time = time;

            public DateTimeOffset UtcNow => _time.GetUtcNow();
        }
    }
}
