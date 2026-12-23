using Blocks.Genesis;
using Blocks.Genesis.Entities.Data;
using Blocks.Secrets;
using DomainService.Configuration;
using Microsoft.Extensions.Logging;
using Utility.DomainService.Shared.Utilities;

namespace Utility.DomainService.Storage;

/// <summary>
/// Resolves a project's platform-managed storage row against the root tenant, in front of the storage
/// driver (spec 013).
/// </summary>
/// <remarks>
/// Blocks OS keeps the platform's storage credential in the root tenant only: a project's row is marked
/// platform-managed and carries no secret ids. StorageDriver.OS 4.2.0 predates that and hands Azure a null
/// connection string. Until the driver with that branch is published, this decorator does what Blocks OS
/// does: when the driver returns a configuration with no credential and the row carries the mark, the root
/// tenant's row of the same name supplies the provider and its secrets, and the project's row keeps its own
/// expiry, size and verification settings.
/// </remarks>
public sealed class PlatformManagedStorageConfigurationProvider : IStorageConfigurationProvider
{
    private readonly IStorageConfigurationProvider _inner;
    private readonly IPlatformStorageRows _rows;
    private readonly IStorageSecretAccessor _secrets;
    private readonly ILogger<PlatformManagedStorageConfigurationProvider> _logger;

    public PlatformManagedStorageConfigurationProvider(
        IStorageConfigurationProvider inner,
        IPlatformStorageRows rows,
        IStorageSecretAccessor secrets,
        ILogger<PlatformManagedStorageConfigurationProvider> logger)
    {
        _inner = inner;
        _rows = rows;
        _secrets = secrets;
        _logger = logger;
    }

    public async Task<StorageConfiguration?> GetByNameAsync(string name, CancellationToken cancellationToken = default)
    {
        var own = await _inner.GetByNameAsync(name, cancellationToken).ConfigureAwait(false);
        if (own is null || HasCredential(own))
        {
            return own;
        }

        // Only a row Blocks OS marked platform-managed may borrow the root tenant's credential. A
        // credential-less row without the mark is broken, not shared, and stays unusable.
        if (!await _rows.IsPlatformManagedAsync(own.Name, cancellationToken).ConfigureAwait(false))
        {
            return Unusable(own.Name, "NoCredentialAndNotPlatformManaged");
        }

        return await ResolveFromRootAsync(own, cancellationToken).ConfigureAwait(false);
    }

    public Task<StorageConfiguration?> GetByStrategyAsync(string storageStrategy, CancellationToken cancellationToken = default) =>
        _inner.GetByStrategyAsync(storageStrategy, cancellationToken);

    public Task<IReadOnlyList<StorageConfiguration>> GetAllAsync(CancellationToken cancellationToken = default) =>
        _inner.GetAllAsync(cancellationToken);

    private static bool HasCredential(StorageConfiguration configuration) =>
        StorageSecretFields.All.Any(field => !string.IsNullOrEmpty(field.GetConfigurationValue(configuration)));

    private async Task<StorageConfiguration?> ResolveFromRootAsync(StorageConfiguration project, CancellationToken cancellationToken)
    {
        var rootTenantId = _rows.RootTenantId;
        if (rootTenantId is null)
        {
            return Unusable(project.Name, "RootTenantIdNotConfigured");
        }

        var root = await _rows.GetRootAsync(project.Name, cancellationToken).ConfigureAwait(false);
        if (root is null || StorageSecretFields.All.All(field => string.IsNullOrEmpty(field.GetSecretId(root))))
        {
            return Unusable(project.Name, "NoRootRow");
        }

        var configuration = root.ToConfiguration();
        configuration.ItemId = project.ItemId;
        configuration.Name = project.Name;
        configuration.UploadUrlExpirySeconds = project.UploadUrlExpirySeconds;
        configuration.DownloadUrlExpirySeconds = project.DownloadUrlExpirySeconds;
        configuration.MaxFileSizeInBytes = project.MaxFileSizeInBytes;
        configuration.UploadCompletionRequiredFor = project.UploadCompletionRequiredFor;
        configuration.CreatedDate = project.CreatedDate;
        configuration.LastUpdatedDate = project.LastUpdatedDate;
        configuration.CreatedBy = project.CreatedBy;
        configuration.LastUpdatedBy = project.LastUpdatedBy;
        configuration.OrganizationId = project.OrganizationId;

        foreach (var field in StorageSecretFields.All)
        {
            var secretId = field.GetSecretId(root);
            if (string.IsNullOrEmpty(secretId))
            {
                continue;
            }

            string value;
            try
            {
                value = await ReadRootSecretAsync(rootTenantId, secretId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SecretNotFoundException or SecretStateException)
            {
                return Unusable(project.Name, "RootSecret" + ex.GetType().Name);
            }

            field.SetConfigurationValue(configuration, value);
        }

        return configuration;
    }

    private async Task<string> ReadRootSecretAsync(string rootTenantId, string secretId, CancellationToken cancellationToken)
    {
        // Under an API request the ambient authenticated caller wins over ExecuteInContext, so the driver's
        // accessor would read in the project's tenant and miss. changeContext: true makes root the context.
        var ambient = BlocksContext.GetContext();
        try
        {
            BlocksContext.SetContext(StorageSecretAccessor.BuildServiceContext(rootTenantId), true);
            return await _secrets.ExecuteAsync(rootTenantId, secrets => secrets.GetValueAsync(secretId, cancellationToken)).ConfigureAwait(false);
        }
        finally
        {
            BlocksContext.SetContext(ambient, true);
        }
    }

    private StorageConfiguration? Unusable(string name, string reason)
    {
        _logger.LogError(
            "[storage-config] platform-row-unusable name={Name} reason={Reason}",
            LogSanitizer.Scrub(name),
            reason);
        return null;
    }
}
