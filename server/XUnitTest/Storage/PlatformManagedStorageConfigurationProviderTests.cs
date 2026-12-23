using Blocks.Genesis;
using Blocks.Genesis.Entities.Data;
using Blocks.Secrets;
using DomainService.Configuration;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Utility.DomainService.Storage;

namespace XUnitTest.Storage;

/// <summary>
/// Spec 013: a project row with no credential of its own borrows the root tenant's row of the same name.
/// </summary>
public sealed class PlatformManagedStorageConfigurationProviderTests : IDisposable
{
    private const string RootTenant = "root-tenant";
    private const string ConnectionSecretId = "secret-conn";

    private readonly Mock<IStorageConfigurationProvider> _inner = new();
    private readonly Mock<IPlatformStorageRows> _rows = new();
    private readonly Mock<IStorageSecretAccessor> _secrets = new();
    private readonly Mock<ISecretService> _secretService = new();

    public PlatformManagedStorageConfigurationProviderTests()
    {
        BlocksContext.SetContext(BlocksContext.Create(
            "project-tenant", [], "user-1", true, null, "org-1",
            DateTime.UtcNow.AddHours(1), null, null, null, null, null, null, "project-tenant"));

        _rows.SetupGet(x => x.RootTenantId).Returns(RootTenant);
        _rows.Setup(x => x.IsPlatformManagedAsync("Default", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _secrets
            .Setup(x => x.ExecuteAsync(RootTenant, It.IsAny<Func<ISecretService, Task<string>>>()))
            .Returns<string, Func<ISecretService, Task<string>>>((_, operation) => operation(_secretService.Object));
        _secretService
            .Setup(x => x.GetValueAsync(ConnectionSecretId, It.IsAny<CancellationToken>()))
            .ReturnsAsync("DefaultEndpointsProtocol=https;AccountName=root");
    }

    public void Dispose() => BlocksContext.SetContext(null);

    private PlatformManagedStorageConfigurationProvider Provider() =>
        new(_inner.Object, _rows.Object, _secrets.Object, NullLogger<PlatformManagedStorageConfigurationProvider>.Instance);

    private static StorageConfiguration ProjectRow(string? connectionString = null) => new()
    {
        ItemId = "project-item",
        Name = "Default",
        StorageStrategy = "Azure",
        ConnectionString = connectionString!,
        UploadUrlExpirySeconds = 600,
        DownloadUrlExpirySeconds = 300,
        MaxFileSizeInBytes = 5 * 1024 * 1024,
        OrganizationId = "org-1"
    };

    private static StorageSettings RootRow() => new()
    {
        ItemId = "root-item",
        Name = "Default",
        StorageStrategy = "Azure",
        ConnectionStringSecretId = ConnectionSecretId,
        UploadUrlExpirySeconds = 60,
        MaxFileSizeInBytes = 1
    };

    [Fact]
    public async Task GetByNameAsync_RowWithOwnCredential_ReturnsDriverConfigurationUnchanged()
    {
        var own = ProjectRow("DefaultEndpointsProtocol=https;AccountName=project");
        _inner.Setup(x => x.GetByNameAsync("Default", It.IsAny<CancellationToken>())).ReturnsAsync(own);

        var result = await Provider().GetByNameAsync("Default");

        result.Should().BeSameAs(own);
        _rows.Verify(x => x.GetRootAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetByNameAsync_NoConfiguration_ReturnsNull()
    {
        _inner.Setup(x => x.GetByNameAsync("Default", It.IsAny<CancellationToken>())).ReturnsAsync((StorageConfiguration?)null);

        var result = await Provider().GetByNameAsync("Default");

        result.Should().BeNull();
    }

    [Fact]
    public async Task GetByNameAsync_CredentialLessRow_TakesProviderAndSecretFromRootAndKeepsProjectSettings()
    {
        _inner.Setup(x => x.GetByNameAsync("Default", It.IsAny<CancellationToken>())).ReturnsAsync(ProjectRow());
        _rows.Setup(x => x.GetRootAsync("Default", It.IsAny<CancellationToken>())).ReturnsAsync(RootRow());

        var result = await Provider().GetByNameAsync("Default");

        result.Should().NotBeNull();
        result!.ConnectionString.Should().Be("DefaultEndpointsProtocol=https;AccountName=root");
        result.StorageStrategy.Should().Be("Azure");
        result.ItemId.Should().Be("project-item");
        result.UploadUrlExpirySeconds.Should().Be(600);
        result.DownloadUrlExpirySeconds.Should().Be(300);
        result.MaxFileSizeInBytes.Should().Be(5 * 1024 * 1024);
        result.OrganizationId.Should().Be("org-1");
    }

    [Fact]
    public async Task GetByNameAsync_CredentialLessRow_ReadsRootSecretInRootTenantContextAndRestoresCaller()
    {
        string? tenantAtRead = null;
        _secretService
            .Setup(x => x.GetValueAsync(ConnectionSecretId, It.IsAny<CancellationToken>()))
            .Callback(() => tenantAtRead = BlocksContext.GetContext()?.TenantId)
            .ReturnsAsync("conn");
        _inner.Setup(x => x.GetByNameAsync("Default", It.IsAny<CancellationToken>())).ReturnsAsync(ProjectRow());
        _rows.Setup(x => x.GetRootAsync("Default", It.IsAny<CancellationToken>())).ReturnsAsync(RootRow());

        await Provider().GetByNameAsync("Default");

        tenantAtRead.Should().Be(RootTenant);
        BlocksContext.GetContext()!.TenantId.Should().Be("project-tenant");
    }

    [Fact]
    public async Task GetByNameAsync_CredentialLessRowWithoutPlatformMark_ReturnsNullWithoutReadingRoot()
    {
        _rows.Setup(x => x.IsPlatformManagedAsync("Default", It.IsAny<CancellationToken>())).ReturnsAsync(false);
        _inner.Setup(x => x.GetByNameAsync("Default", It.IsAny<CancellationToken>())).ReturnsAsync(ProjectRow());

        var result = await Provider().GetByNameAsync("Default");

        result.Should().BeNull();
        _rows.Verify(x => x.GetRootAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _secrets.Verify(x => x.ExecuteAsync(It.IsAny<string>(), It.IsAny<Func<ISecretService, Task<string>>>()), Times.Never);
    }

    [Fact]
    public async Task GetByNameAsync_CredentialLessRow_NoRootRow_ReturnsNull()
    {
        _inner.Setup(x => x.GetByNameAsync("Default", It.IsAny<CancellationToken>())).ReturnsAsync(ProjectRow());
        _rows.Setup(x => x.GetRootAsync("Default", It.IsAny<CancellationToken>())).ReturnsAsync((StorageSettings?)null);

        var result = await Provider().GetByNameAsync("Default");

        result.Should().BeNull();
    }

    [Fact]
    public async Task GetByNameAsync_CredentialLessRow_RootTenantNotConfigured_ReturnsNull()
    {
        _rows.SetupGet(x => x.RootTenantId).Returns((string?)null);
        _inner.Setup(x => x.GetByNameAsync("Default", It.IsAny<CancellationToken>())).ReturnsAsync(ProjectRow());

        var result = await Provider().GetByNameAsync("Default");

        result.Should().BeNull();
        _rows.Verify(x => x.GetRootAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetByNameAsync_CredentialLessRow_RootSecretMissing_ReturnsNull()
    {
        _secretService
            .Setup(x => x.GetValueAsync(ConnectionSecretId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new SecretNotFoundException(ConnectionSecretId));
        _inner.Setup(x => x.GetByNameAsync("Default", It.IsAny<CancellationToken>())).ReturnsAsync(ProjectRow());
        _rows.Setup(x => x.GetRootAsync("Default", It.IsAny<CancellationToken>())).ReturnsAsync(RootRow());

        var result = await Provider().GetByNameAsync("Default");

        result.Should().BeNull();
    }
}
