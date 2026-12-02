using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Utility.DomainService.PdfHashSigning.Utilities;
using Utility.DomainService.Shared.KeyVault;
using Utility.DomainService.Shared.Utilities;

namespace Utility.DomainService.PdfHashSigning.Certificates
{
    /// <summary>
    /// Reads a tenant's chain from Key Vault and keeps it for the life of the process. Only a
    /// Found chain is cached: a Missing or Unavailable answer is asked again next time, so a
    /// provisioning gap or an outage never sticks.
    /// </summary>
    public sealed class KeyVaultChainStore : IChainStore
    {
        private readonly IKeyVaultSecretGateway _gateway;
        private readonly IOptionsMonitor<PdfHashSigningOptions> _options;
        private readonly ILogger<KeyVaultChainStore> _logger;
        private readonly ConcurrentDictionary<string, CertificateChain> _chains = new(StringComparer.Ordinal);

        public KeyVaultChainStore(
            IKeyVaultSecretGateway gateway,
            IOptionsMonitor<PdfHashSigningOptions> options,
            ILogger<KeyVaultChainStore> logger)
        {
            _gateway = gateway;
            _options = options;
            _logger = logger;
        }

        public async Task<ChainLoadResult> LoadAsync(string tenantId, CancellationToken cancellationToken)
        {
            var names = _options.CurrentValue.ChainFor(tenantId);
            var cacheKey = $"{names.CaCertificateName}|{names.IntermediateCertificateName}|{names.IntermediatePrivateKeyName}";
            if (_chains.TryGetValue(cacheKey, out var cached))
            {
                return ChainLoadResult.Found(cached);
            }

            var root = await _gateway.TryReadAsync(names.CaCertificateName, cancellationToken);
            var intermediate = await _gateway.TryReadAsync(names.IntermediateCertificateName, cancellationToken);
            var key = await _gateway.TryReadAsync(names.IntermediatePrivateKeyName, cancellationToken);

            foreach (var (read, name) in new[] { (root, names.CaCertificateName), (intermediate, names.IntermediateCertificateName), (key, names.IntermediatePrivateKeyName) })
            {
                switch (read.Outcome)
                {
                    case KeyVaultReadOutcome.Unavailable:
                        return ChainLoadResult.Unavailable;
                    case KeyVaultReadOutcome.NotFound:
                        _logger.LogError("PdfHashSigning chain secret {SecretName} is missing for tenant {TenantId}", name, LogSanitizer.Scrub(tenantId));
                        return ChainLoadResult.Missing(name);
                }
            }

            try
            {
                var chain = new CertificateChain(
                    SecretCodec.DecodeCertificate(root.Value!),
                    SecretCodec.DecodeCertificate(intermediate.Value!),
                    SecretCodec.DecodePrivateKey(key.Value!));
                _chains.TryAdd(cacheKey, chain);
                return ChainLoadResult.Found(chain);
            }
            catch (Exception exception) when (exception is FormatException or IOException or InvalidCastException)
            {
                // A secret that exists but does not parse is a provisioning gap, not an outage.
                _logger.LogError(exception, "PdfHashSigning chain secrets for tenant {TenantId} do not parse", LogSanitizer.Scrub(tenantId));
                return ChainLoadResult.Missing(names.IntermediateCertificateName);
            }
        }
    }
}
