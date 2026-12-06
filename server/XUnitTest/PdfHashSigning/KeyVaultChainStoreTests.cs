using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Utility.DomainService.PdfHashSigning.Certificates;
using Utility.DomainService.PdfHashSigning.Utilities;
using Utility.DomainService.Shared.KeyVault;

namespace XUnitTest.PdfHashSigning;

public sealed class KeyVaultChainStoreTests
{
    private static readonly TestChain Chain = new();
    private readonly Mock<IKeyVaultSecretGateway> _gateway = new();
    private readonly PdfHashSigningOptions _options = new();

    public KeyVaultChainStoreTests()
    {
        Found(_options.Chain.CaCertificateName, SecretCodec.EncodeCertificate(Chain.Root.Certificate));
        Found(_options.Chain.IntermediateCertificateName, SecretCodec.EncodeCertificate(Chain.Intermediate.Certificate));
        Found(_options.Chain.IntermediatePrivateKeyName, SecretCodec.EncodePrivateKey(Chain.Intermediate.PrivateKey));
    }

    [Fact]
    public async Task A_found_chain_is_read_once_per_process()
    {
        var store = Store();

        var first = await store.LoadAsync("t1", CancellationToken.None);
        var second = await store.LoadAsync("t1", CancellationToken.None);

        first.Outcome.Should().Be(ChainLoadOutcome.Found);
        first.Chain!.Intermediate.Should().Be(Chain.Intermediate.Certificate);
        second.Chain.Should().BeSameAs(first.Chain);
        _gateway.Verify(x => x.TryReadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    [Fact]
    public async Task A_missing_secret_is_reported_and_not_cached()
    {
        _gateway.Setup(x => x.TryReadAsync(_options.Chain.IntermediatePrivateKeyName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(KeyVaultSecretRead.NotFound);
        var store = Store();

        var result = await store.LoadAsync("t1", CancellationToken.None);
        await store.LoadAsync("t1", CancellationToken.None);

        result.Outcome.Should().Be(ChainLoadOutcome.Missing);
        result.MissingSecretName.Should().Be(_options.Chain.IntermediatePrivateKeyName);
        _gateway.Verify(x => x.TryReadAsync(_options.Chain.CaCertificateName, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task Key_vault_unavailable_is_its_own_answer()
    {
        _gateway.Setup(x => x.TryReadAsync(_options.Chain.CaCertificateName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(KeyVaultSecretRead.Unavailable);

        (await Store().LoadAsync("t1", CancellationToken.None)).Outcome.Should().Be(ChainLoadOutcome.Unavailable);
    }

    [Fact]
    public async Task A_tenant_override_reads_its_own_secret_names()
    {
        _options.Tenants["t2"] = new ChainSecretNames { CaCertificateName = "t2-ca", IntermediateCertificateName = "t2-int", IntermediatePrivateKeyName = "t2-key" };
        Found("t2-ca", SecretCodec.EncodeCertificate(Chain.Root.Certificate));
        Found("t2-int", SecretCodec.EncodeCertificate(Chain.Intermediate.Certificate));
        Found("t2-key", SecretCodec.EncodePrivateKey(Chain.Intermediate.PrivateKey));

        (await Store().LoadAsync("t2", CancellationToken.None)).Outcome.Should().Be(ChainLoadOutcome.Found);
        _gateway.Verify(x => x.TryReadAsync("t2-ca", It.IsAny<CancellationToken>()), Times.Once);
        _gateway.Verify(x => x.TryReadAsync(_options.Chain.CaCertificateName, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_secret_that_does_not_parse_counts_as_missing()
    {
        Found(_options.Chain.IntermediateCertificateName, "not a certificate");

        (await Store().LoadAsync("t1", CancellationToken.None)).Outcome.Should().Be(ChainLoadOutcome.Missing);
    }

    [Fact]
    public void Intermediate_validity_is_checked_at_use()
    {
        Chain.Chain.IsIntermediateValidAt(TestChain.Now).Should().BeTrue();
        Chain.Chain.IsIntermediateValidAt(TestChain.Now.AddYears(20)).Should().BeFalse();
    }

    private void Found(string name, string value) =>
        _gateway.Setup(x => x.TryReadAsync(name, It.IsAny<CancellationToken>())).ReturnsAsync(KeyVaultSecretRead.Found(value));

    private KeyVaultChainStore Store() =>
        new(_gateway.Object, Mock.Of<IOptionsMonitor<PdfHashSigningOptions>>(o => o.CurrentValue == _options), NullLogger<KeyVaultChainStore>.Instance);
}
