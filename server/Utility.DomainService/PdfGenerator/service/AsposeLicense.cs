using Blocks.Genesis;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Utility.DomainService.PdfGenerator.service
{
    /// <summary>
    /// Applies the Aspose.Words licence to the process on first use, and keeps it.
    /// </summary>
    /// <remarks>
    /// Aspose.Words is licensed per process, not per document: an unlicensed instance renders an
    /// evaluation watermark onto every page and truncates long documents, so a converter that skips
    /// this produces output that looks plausible in a test and is unusable for a customer. The
    /// licence is read from the vault or configuration rather than committed, because it is a
    /// purchased credential — the repository's secret scan would flag it and Aspose's own terms mark
    /// it "not redistributable".
    ///
    /// Four sources are tried in order, so production can keep the licence in Key Vault while a
    /// container or a developer machine can still supply it locally:
    /// <list type="number">
    ///   <item>The vault secret <see cref="VaultSecretName"/> — the .lic file's bytes, base64 encoded.</item>
    ///   <item><c>Aspose:LicenseBase64</c> — the same, from configuration.</item>
    ///   <item><c>Aspose:LicensePath</c> — an absolute or relative path to the .lic file.</item>
    ///   <item><c>Aspose.Words.lic</c> beside the running assembly.</item>
    /// </list>
    ///
    /// The licence is read on the first conversion, not at startup, so a process that never
    /// converts never asks the vault. Once applied, Aspose holds it for the life of the process
    /// and no source is read again.
    ///
    /// A missing licence is deliberately not fatal. The process still starts and every other feature
    /// keeps working; only Aspose-backed output is watermarked, and the warning below says so
    /// plainly rather than letting the watermark be discovered by a customer.
    /// </remarks>
    public static class AsposeLicense
    {
        private const string LicenseFileName = "Aspose.Words.lic";

        /// <summary>
        /// The vault secret holding the .lic file's bytes, base64 encoded. Key Vault names allow
        /// only letters, digits and dashes, hence not the configuration key itself.
        /// </summary>
        public const string VaultSecretName = "AsposeWordsLicenseBase64";

        /// <summary>
        /// How long an unlicensed process waits before looking again. The Genesis vault answers
        /// "no such secret" and "vault unreachable" alike with an empty result, so an unlicensed
        /// outcome is retried rather than trusted; the interval keeps vaults that have no licence
        /// (dev, stg) from being asked on every conversion.
        /// </summary>
        internal static TimeSpan RetryInterval { get; set; } = TimeSpan.FromMinutes(15);

        private static readonly SemaphoreSlim Gate = new(1, 1);
        private static volatile bool _isLicensed;
        private static long _nextAttemptTicks;

        /// <summary>
        /// True when a licence was found and accepted by Aspose. False means the process is in
        /// evaluation mode and Aspose output carries a watermark.
        /// </summary>
        public static bool IsLicensed => _isLicensed;

        /// <summary>
        /// Applies the licence if it has not been applied already. Safe to call from every
        /// conversion: once licensed it returns at once, and while unlicensed it looks again at
        /// most once per <see cref="RetryInterval"/>.
        /// </summary>
        public static async Task EnsureAppliedAsync(IConfiguration configuration, IVault vault, ILogger logger)
        {
            if (!ShouldAttempt())
            {
                return;
            }

            await Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!ShouldAttempt())
                {
                    return;
                }

                var vaultBase64 = await ReadFromVaultAsync(vault, logger).ConfigureAwait(false);
                _isLicensed = TryApply(vaultBase64, configuration, logger);
                Interlocked.Exchange(ref _nextAttemptTicks, (DateTime.UtcNow + RetryInterval).Ticks);
            }
            finally
            {
                Gate.Release();
            }
        }

        /// <summary>Forgets the outcome, so tests can start from an unlicensed process.</summary>
        internal static void Reset()
        {
            _isLicensed = false;
            Interlocked.Exchange(ref _nextAttemptTicks, 0);
        }

        private static bool ShouldAttempt() =>
            !_isLicensed && DateTime.UtcNow.Ticks >= Interlocked.Read(ref _nextAttemptTicks);

        private static async Task<string?> ReadFromVaultAsync(IVault vault, ILogger logger)
        {
            try
            {
                var secrets = await vault.ProcessSecretsAsync([VaultSecretName]).ConfigureAwait(false);
                return secrets.TryGetValue(VaultSecretName, out var base64) ? base64 : null;
            }
            catch (Exception ex)
            {
                // Not fatal: the configuration and file sources are still tried below.
                logger.LogWarning(ex, "AsposeLicense: Could not read {SecretName} from the vault", VaultSecretName);
                return null;
            }
        }

        private static bool TryApply(string? vaultBase64, IConfiguration configuration, ILogger logger)
        {
            try
            {
                var license = new Aspose.Words.License();

                if (!string.IsNullOrWhiteSpace(vaultBase64))
                {
                    using var stream = new MemoryStream(Convert.FromBase64String(vaultBase64));
                    license.SetLicense(stream);
                    logger.LogInformation("AsposeLicense: Applied licence from vault secret {SecretName}", VaultSecretName);
                    return true;
                }

                var base64 = configuration["Aspose:LicenseBase64"];
                if (!string.IsNullOrWhiteSpace(base64))
                {
                    using var stream = new MemoryStream(Convert.FromBase64String(base64));
                    license.SetLicense(stream);
                    logger.LogInformation("AsposeLicense: Applied licence from Aspose:LicenseBase64");
                    return true;
                }

                var configuredPath = configuration["Aspose:LicensePath"];
                if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath))
                {
                    license.SetLicense(configuredPath);
                    logger.LogInformation("AsposeLicense: Applied licence from {LicensePath}", configuredPath);
                    return true;
                }

                var localPath = Path.Combine(AppContext.BaseDirectory, LicenseFileName);
                if (File.Exists(localPath))
                {
                    license.SetLicense(localPath);
                    logger.LogInformation("AsposeLicense: Applied licence from {LicensePath}", localPath);
                    return true;
                }

                logger.LogWarning(
                    "AsposeLicense: No Aspose licence found (checked vault secret {SecretName}, Aspose:LicenseBase64, Aspose:LicensePath and {LocalPath}). "
                        + "Aspose output will carry an evaluation watermark and long documents will be truncated.",
                    VaultSecretName,
                    localPath);

                return false;
            }
            catch (Exception ex)
            {
                // The most common cause is a licence whose subscription expired before this
                // Aspose.Words release was published — Aspose rejects the pairing rather than
                // falling back — so the version is logged alongside the failure.
                logger.LogError(
                    ex,
                    "AsposeLicense: Failed to apply the Aspose licence. Output will carry an evaluation watermark. "
                        + "If this is a subscription-expiry error, the installed Aspose.Words version is newer than the licence allows.");

                return false;
            }
        }
    }
}
