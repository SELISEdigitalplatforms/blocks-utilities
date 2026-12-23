using Blocks.Genesis;
using DomainService.Configuration;
using Microsoft.Extensions.Configuration;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

namespace Utility.DomainService.Storage;

/// <summary>
/// Reads storage rows straight from the <c>KeyValueStores</c> collections: the current tenant's through
/// Genesis tenant routing, the root tenant's through the root database, reached the same way the
/// subscription roster reaches it.
/// </summary>
public sealed class PlatformStorageRows : IPlatformStorageRows
{
    private const string RootTenantIdKey = "RootTenantId";
    private const string FallbackRootDatabase = "BlocksRootDb";
    private const string CollectionName = "KeyValueStores";
    private const string PlatformManagedField = "IsPlatformManaged";

    private readonly IConfiguration _configuration;
    private readonly IBlocksSecret _secret;
    private readonly IDbContextProvider _dbContextProvider;

    public PlatformStorageRows(IConfiguration configuration, IBlocksSecret secret, IDbContextProvider dbContextProvider)
    {
        _configuration = configuration;
        _secret = secret;
        _dbContextProvider = dbContextProvider;
    }

    public string? RootTenantId
    {
        get
        {
            var value = _configuration[RootTenantIdKey]?.Trim();
            return string.IsNullOrEmpty(value) ? null : value;
        }
    }

    public async Task<bool> IsPlatformManagedAsync(string name, CancellationToken cancellationToken)
    {
        var value = await RowValueAsync(_dbContextProvider.GetCollection<BsonDocument>(CollectionName), name, cancellationToken).ConfigureAwait(false);
        return value is not null
            && value.TryGetValue(PlatformManagedField, out var mark)
            && mark.IsBoolean
            && mark.AsBoolean;
    }

    public async Task<StorageSettings?> GetRootAsync(string name, CancellationToken cancellationToken)
    {
        var rootDatabase = string.IsNullOrWhiteSpace(_secret.RootDatabaseName) ? FallbackRootDatabase : _secret.RootDatabaseName;
        var collection = _dbContextProvider
            .GetDatabase(_secret.DatabaseConnectionString, rootDatabase)
            .GetCollection<BsonDocument>(CollectionName);

        var value = await RowValueAsync(collection, name, cancellationToken).ConfigureAwait(false);
        return value is null ? null : BsonSerializer.Deserialize<StorageSettings>(value);
    }

    /// <summary>The row's settings document, which sits under <c>Value</c> as the driver's own reader expects.</summary>
    private static async Task<BsonDocument?> RowValueAsync(IMongoCollection<BsonDocument> collection, string name, CancellationToken cancellationToken)
    {
        var entry = await collection
            .Find(Builders<BsonDocument>.Filter.Eq("Key", StorageConfigurationKeys.KeyFor(name)))
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

        return entry is not null && entry.TryGetValue("Value", out var value) && value.IsBsonDocument
            ? value.AsBsonDocument
            : null;
    }
}
