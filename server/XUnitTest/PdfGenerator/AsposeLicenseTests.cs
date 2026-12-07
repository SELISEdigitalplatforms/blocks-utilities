using Blocks.Genesis;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Utility.DomainService.PdfGenerator.service;

namespace XUnitTest.PdfGenerator
{
    // The licence state is process-wide, so these tests must not run alongside each other or
    // alongside anything else that converts through Aspose.
    [CollectionDefinition(Name, DisableParallelization = true)]
    public class AsposeLicenseCollection
    {
        public const string Name = "AsposeLicense";
    }

    [Collection(AsposeLicenseCollection.Name)]
    public sealed class AsposeLicenseTests : IDisposable
    {
        // Captured per instance: a static initializer may run lazily, after a test changed the value.
        private readonly TimeSpan _defaultRetryInterval = AsposeLicense.RetryInterval;
        private static readonly IConfiguration NoConfiguration = new ConfigurationBuilder().Build();

        public AsposeLicenseTests() => AsposeLicense.Reset();

        public void Dispose()
        {
            AsposeLicense.RetryInterval = _defaultRetryInterval;
            AsposeLicense.Reset();
        }

        [Fact]
        public async Task EnsureAppliedAsync_WithNoLicenceAvailable_DoesNotThrow()
        {
            // CI has no licence anywhere. A missing licence must degrade to watermarked output
            // rather than taking the process down.
            var act = () => AsposeLicense.EnsureAppliedAsync(NoConfiguration, VaultReturning(), NullLogger.Instance);

            await act.Should().NotThrowAsync();
            AsposeLicense.IsLicensed.Should().BeFalse();
        }

        [Fact]
        public async Task EnsureAppliedAsync_WithGarbageBase64InVault_DoesNotThrow()
        {
            var vault = VaultReturning(new() { [AsposeLicense.VaultSecretName] = "this-is-not-base64!!" });

            var act = () => AsposeLicense.EnsureAppliedAsync(NoConfiguration, vault, NullLogger.Instance);

            await act.Should().NotThrowAsync();
            AsposeLicense.IsLicensed.Should().BeFalse();
        }

        [Fact]
        public async Task EnsureAppliedAsync_WhenVaultThrows_DoesNotThrow()
        {
            // A vault that is unreachable or not configured (local runs) must not fail the conversion.
            var vault = new Mock<IVault>();
            vault.Setup(v => v.ProcessSecretsAsync(It.IsAny<List<string>>()))
                .ThrowsAsync(new InvalidOperationException("KeyVaultUrl missing"));

            var act = () => AsposeLicense.EnsureAppliedAsync(NoConfiguration, vault.Object, NullLogger.Instance);

            await act.Should().NotThrowAsync();
        }

        [Fact]
        public async Task EnsureAppliedAsync_WhileUnlicensed_AsksVaultOnlyOnceWithinRetryInterval()
        {
            // Dev and stg have no licence in their vault; asking on every conversion would be a
            // Key Vault round trip (and an error log) per document.
            var vault = Mock.Get(VaultReturning());

            await AsposeLicense.EnsureAppliedAsync(NoConfiguration, vault.Object, NullLogger.Instance);
            await AsposeLicense.EnsureAppliedAsync(NoConfiguration, vault.Object, NullLogger.Instance);

            vault.Verify(
                v => v.ProcessSecretsAsync(It.Is<List<string>>(keys => keys.Contains(AsposeLicense.VaultSecretName))),
                Times.Once);
        }

        [Fact]
        public async Task EnsureAppliedAsync_WhileUnlicensed_AsksVaultAgainAfterRetryInterval()
        {
            // The Genesis vault reports a transient failure as "no secret", so an unlicensed result
            // must be retried, or a vault blip at the first conversion would watermark until restart.
            AsposeLicense.RetryInterval = TimeSpan.Zero;
            var vault = Mock.Get(VaultReturning());

            await AsposeLicense.EnsureAppliedAsync(NoConfiguration, vault.Object, NullLogger.Instance);
            await AsposeLicense.EnsureAppliedAsync(NoConfiguration, vault.Object, NullLogger.Instance);

            vault.Verify(v => v.ProcessSecretsAsync(It.IsAny<List<string>>()), Times.Exactly(2));
        }

        private static IVault VaultReturning(Dictionary<string, string>? secrets = null)
        {
            var vault = new Mock<IVault>();
            vault.Setup(v => v.ProcessSecretsAsync(It.IsAny<List<string>>()))
                .ReturnsAsync(secrets ?? new Dictionary<string, string>());
            return vault.Object;
        }
    }
}
