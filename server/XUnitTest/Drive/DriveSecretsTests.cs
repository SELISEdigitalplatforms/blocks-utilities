using Blocks.Secrets;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Utility.DomainService.Drive.Service;
using XUnitTest.Payment;

namespace XUnitTest.Drive;

/// <summary>
/// Spec 004, Amendment 1: the drive's two secrets are found by name in the calling project, not by
/// an id that only exists in the project it was created in.
/// </summary>
public class DriveSecretsTests
{
    private readonly Mock<ISecretService> _secretService = new();
    private readonly ControlledTimeProvider _clock = DriveTestSupport.Clock();

    [Fact]
    public async Task The_client_secret_is_found_by_its_name_and_read_by_the_id_found()
    {
        SecretsInProject(("id-client", "drive-client-secret", 1), ("id-key", "drive-token-encryption-key", 1));
        _secretService.Setup(s => s.GetValueAsync("id-client", It.IsAny<CancellationToken>())).ReturnsAsync("client-secret");

        var value = await CreateSecrets().GetClientSecretAsync(CancellationToken.None);

        value.Should().Be("client-secret");
        _secretService.Verify(s => s.FindAsync(
            It.Is<SecretFilter>(f => f.Search == "drive-client-secret" && f.Status == SecretStatuses.Active),
            It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task The_encryption_key_is_found_by_its_own_name()
    {
        SecretsInProject(("id-client", "drive-client-secret", 1), ("id-key", "drive-token-encryption-key", 1));
        _secretService.Setup(s => s.GetValueAsync("id-key", It.IsAny<CancellationToken>())).ReturnsAsync(DriveTestSupport.Key);

        var value = await CreateSecrets().GetTokenEncryptionKeyAsync(CancellationToken.None);

        value.Should().Be(DriveTestSupport.Key);
    }

    [Fact]
    public async Task Only_an_exact_name_counts_with_case_ignored()
    {
        SecretsInProject(("id-old", "drive-client-secret-old", 9), ("id-exact", "Drive-Client-Secret", 1));
        _secretService.Setup(s => s.GetValueAsync("id-exact", It.IsAny<CancellationToken>())).ReturnsAsync("exact");

        var value = await CreateSecrets().GetClientSecretAsync(CancellationToken.None);

        value.Should().Be("exact");
        _secretService.Verify(s => s.GetValueAsync("id-old", It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task With_two_exact_matches_the_most_recently_updated_wins()
    {
        SecretsInProject(("id-older", "drive-client-secret", 1), ("id-newer", "drive-client-secret", 5));
        _secretService.Setup(s => s.GetValueAsync("id-newer", It.IsAny<CancellationToken>())).ReturnsAsync("newer");

        var value = await CreateSecrets().GetClientSecretAsync(CancellationToken.None);

        value.Should().Be("newer");
    }

    [Fact]
    public async Task A_project_without_the_secret_gets_null_and_no_read_by_id()
    {
        SecretsInProject(("id-other", "geolocation-api-key", 1));

        var value = await CreateSecrets().GetClientSecretAsync(CancellationToken.None);

        value.Should().BeNull();
        _secretService.Verify(s => s.GetValueAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_failing_store_gives_null_instead_of_throwing()
    {
        _secretService
            .Setup(s => s.FindAsync(It.IsAny<SecretFilter>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("vault unreachable"));

        var value = await CreateSecrets().GetClientSecretAsync(CancellationToken.None);

        value.Should().BeNull();
    }

    [Fact]
    public async Task A_secret_created_after_a_miss_is_picked_up_once_the_cache_expires()
    {
        SecretsInProject();
        var secrets = CreateSecrets();

        (await secrets.GetClientSecretAsync(CancellationToken.None)).Should().BeNull();

        SecretsInProject(("id-client", "drive-client-secret", 1));
        _secretService.Setup(s => s.GetValueAsync("id-client", It.IsAny<CancellationToken>())).ReturnsAsync("client-secret");

        (await secrets.GetClientSecretAsync(CancellationToken.None)).Should().BeNull("the miss is cached");

        _clock.Advance(TimeSpan.FromSeconds(301));

        (await secrets.GetClientSecretAsync(CancellationToken.None)).Should().Be("client-secret");
    }

    private void SecretsInProject(params (string Id, string Name, int UpdatedDay)[] secrets) =>
        _secretService
            .Setup(store => store.FindAsync(It.IsAny<SecretFilter>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SecretListResult
            {
                Data = [.. secrets.Select(secret => new SecretResult
                {
                    SecretId = secret.Id,
                    Name = secret.Name,
                    Status = SecretStatuses.Active,
                    LastUpdatedDate = new DateTime(2026, 1, secret.UpdatedDay, 0, 0, 0, DateTimeKind.Utc)
                })],
                TotalCount = secrets.Length
            });

    private DriveSecrets CreateSecrets()
    {
        // A real container: DriveSecrets is a singleton that reaches the scoped ISecretService by
        // opening a scope, and that wiring is worth exercising.
        var services = new ServiceCollection();
        services.AddScoped(_ => _secretService.Object);

        return new DriveSecrets(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            DriveTestSupport.Options(),
            _clock,
            NullLogger<DriveSecrets>.Instance);
    }
}
