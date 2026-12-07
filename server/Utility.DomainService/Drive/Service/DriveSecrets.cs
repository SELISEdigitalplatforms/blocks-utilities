using System.Collections.Concurrent;
using Blocks.Genesis;
using Blocks.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Utility.DomainService.Drive.Service;

public interface IDriveSecrets
{
    /// <summary>The Entra client secret for the calling project, or null when not provisioned.</summary>
    Task<string?> GetClientSecretAsync(CancellationToken cancellationToken);

    /// <summary>The AES-GCM key (base64) for the calling project, or null when not provisioned.</summary>
    Task<string?> GetTokenEncryptionKeyAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Reads the drive integration's two secret values from Blocks Secrets, the same way the
/// geolocation provider key and the signature app's IAM client secret are read.
/// </summary>
/// <remarks>
/// Each project keeps its own two secrets under fixed names (<see cref="DriveOptions.ClientSecretName"/>,
/// <see cref="DriveOptions.TokenEncryptionKeyName"/>), found by name in the calling project because
/// an id exists only in the project it was created in (spec 004, Amendment 1). The value lives in
/// blocks-os, rotatable from the console, and every read is audited there. <c>ISecretService</c>
/// is scoped and reads the ambient <see cref="BlocksContext"/>, so a scope is created per read and
/// the result is cached per tenant for <see cref="DriveOptions.SecretCacheSeconds"/>: a rotation
/// is picked up within that window, and a burst of token refreshes does not become a burst of
/// audit rows.
/// </remarks>
public sealed class DriveSecrets : IDriveSecrets
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptions<DriveOptions> _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<DriveSecrets> _logger;
    // shortcut: only the first page of search results is read; upgrade if a project ever holds >20 near-matches.
    private const int SecretSearchPageSize = 20;

    private readonly ConcurrentDictionary<string, (string? Value, DateTimeOffset ExpiresAt)> _cache = new(StringComparer.Ordinal);

    public DriveSecrets(
        IServiceScopeFactory scopeFactory,
        IOptions<DriveOptions> options,
        TimeProvider timeProvider,
        ILogger<DriveSecrets> logger)
    {
        _scopeFactory = scopeFactory;
        _options = options;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public Task<string?> GetClientSecretAsync(CancellationToken cancellationToken) =>
        ReadAsync(_options.Value.ClientSecretName, "client secret", cancellationToken);

    public Task<string?> GetTokenEncryptionKeyAsync(CancellationToken cancellationToken) =>
        ReadAsync(_options.Value.TokenEncryptionKeyName, "token encryption key", cancellationToken);

    private async Task<string?> ReadAsync(string? name, string what, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var tenantId = BlocksContext.GetContext()?.TenantId ?? string.Empty;
        var key = $"{tenantId}:{name}";
        var now = _timeProvider.GetUtcNow();
        if (_cache.TryGetValue(key, out var cached) && cached.ExpiresAt > now)
        {
            return cached.Value;
        }

        string? value = null;
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var secrets = scope.ServiceProvider.GetRequiredService<ISecretService>();
            var secretId = await FindSecretIdByNameAsync(secrets, name, what, cancellationToken);
            if (secretId is not null)
            {
                value = await secrets.GetValueAsync(secretId, cancellationToken);
                if (string.IsNullOrWhiteSpace(value))
                {
                    value = null;
                    _logger.LogWarning("Drive {What} is empty in Blocks Secrets Name={Name} SecretId={SecretId}", what, name, secretId);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // Not found, access denied, locked, vault unreachable, or no tenant in context.
            _logger.LogError(exception, "Reading the drive {What} from Blocks Secrets failed Name={Name}", what, name);
        }

        // Cached either way so an unprovisioned project does not pay a failed round trip per call.
        _cache[key] = (value, now.AddSeconds(_options.Value.SecretCacheSeconds));
        return value;
    }

    /// <summary>
    /// The id of the calling project's active secret with exactly this name, case ignored; the most
    /// recently updated one when there are several. Null when there is none.
    /// </summary>
    private async Task<string?> FindSecretIdByNameAsync(ISecretService secrets, string name, string what, CancellationToken cancellationToken)
    {
        var result = await secrets.FindAsync(
            new SecretFilter { Search = name, Status = SecretStatuses.Active, PageSize = SecretSearchPageSize },
            cancellationToken);

        // The search is a substring match over name and description; only an exact name counts.
        var matches = (result?.Data ?? [])
            .Where(secret => string.Equals(secret.Name, name, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(secret => secret.LastUpdatedDate)
            .ToList();

        if (matches.Count == 0)
        {
            _logger.LogWarning("Drive {What} not found in Blocks Secrets Name={Name}", what, name);
            return null;
        }

        if (matches.Count > 1)
        {
            _logger.LogWarning(
                "Several secrets carry the drive {What} name; using the most recently updated Name={Name} Count={Count} SecretId={SecretId}",
                what, name, matches.Count, matches[0].SecretId);
        }

        return matches[0].SecretId;
    }
}
