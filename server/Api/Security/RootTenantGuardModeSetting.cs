using Blocks.Genesis;
using Microsoft.Extensions.Configuration;

namespace Api.Security;

/// <summary>
/// Lets configuration set the Genesis root tenant guard mode (<c>Off</c>, <c>Audit</c> or <c>Enforce</c>).
/// <para>
/// Genesis reads the mode only from the <c>RootTenantGuardMode</c> environment variable. This copies
/// <c>RootTenantGuardMode</c> from configuration (appsettings or the service's key-value store document) into that
/// variable, so the mode can be set per environment there. A variable that is already set wins, so the pod
/// environment stays an override. Call it after the key-value store document is added to configuration and before
/// the app is built; the mode is read once, at startup.
/// </para>
/// </summary>
public static class RootTenantGuardModeSetting
{
    /// <summary>The configuration key, the same name as the environment variable Genesis reads.</summary>
    public const string Key = BlocksConstants.RootTenantGuardModeEnvironmentVariable;

    /// <summary>
    /// Copies the configured mode into the environment variable when that variable is not set.
    /// Returns the value copied, or <c>null</c> when nothing was copied.
    /// </summary>
    public static string? Apply(
        IConfiguration configuration,
        Func<string, string?>? readEnvironment = null,
        Action<string, string?>? writeEnvironment = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        readEnvironment ??= Environment.GetEnvironmentVariable;
        writeEnvironment ??= Environment.SetEnvironmentVariable;

        if (!string.IsNullOrWhiteSpace(readEnvironment(Key)))
        {
            return null;
        }

        var configured = configuration[Key]?.Trim();
        if (string.IsNullOrEmpty(configured))
        {
            return null;
        }

        writeEnvironment(Key, configured);
        return configured;
    }
}
