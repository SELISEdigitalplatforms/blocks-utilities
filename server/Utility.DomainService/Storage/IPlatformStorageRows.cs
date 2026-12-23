using DomainService.Configuration;

namespace Utility.DomainService.Storage;

/// <summary>
/// The storage configuration rows a platform-managed resolution needs and the driver cannot read: the
/// project row's platform-managed mark, and the root tenant's row it borrows from (spec 013).
/// </summary>
public interface IPlatformStorageRows
{
    /// <summary>The root tenant id from configuration, or null when the host does not carry one.</summary>
    string? RootTenantId { get; }

    /// <summary>Whether the current tenant's <c>storage-config:&lt;name&gt;</c> row is marked platform-managed.</summary>
    Task<bool> IsPlatformManagedAsync(string name, CancellationToken cancellationToken);

    /// <summary>The root tenant's <c>storage-config:&lt;name&gt;</c> row, or null when it has none.</summary>
    Task<StorageSettings?> GetRootAsync(string name, CancellationToken cancellationToken);
}
