using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Org.BouncyCastle.Asn1.X509;
using Utility.DomainService.PdfHashSigning.Certificates;
using Utility.DomainService.PdfHashSigning.Utilities;
using Utility.DomainService.Shared.KeyVault;

namespace XUnitTest.PdfHashSigning;

public sealed class KeyVaultSignerCertificateStoreTests : IDisposable
{
    private const string Tenant = "tenant-1";
    private const string Email = "ada@example.org";
    private static readonly TestChain Chain = new();
    private static readonly string CertName = SignerSecretNames.Certificate(Tenant, Email);
    private static readonly string KeyName = SignerSecretNames.PrivateKey(Tenant, Email);

    private readonly Mock<IKeyVaultSecretGateway> _gateway = new();
    private readonly Mock<ILogger<KeyVaultSignerCertificateStore>> _logger = new();
    private readonly PdfHashSigningOptions _options = new();
    private readonly FixedTimeProvider _time = new(TestChain.Now);
    private readonly Dictionary<string, string> _vault = new(StringComparer.Ordinal);
    private readonly KeyVaultSignerCertificateStore _store;

    public KeyVaultSignerCertificateStoreTests()
    {
        // An in-memory vault: writes land, reads see them, so the store's re-read after issue works.
        _gateway.Setup(x => x.TryReadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string name, CancellationToken _) =>
                _vault.TryGetValue(name, out var value) ? KeyVaultSecretRead.Found(value) : KeyVaultSecretRead.NotFound);
        _gateway.Setup(x => x.TrySetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync((string name, string value, CancellationToken _, string _) => { _vault[name] = value; return true; });

        _store = new KeyVaultSignerCertificateStore(
            _gateway.Object,
            Mock.Of<IOptionsMonitor<PdfHashSigningOptions>>(o => o.CurrentValue == _options),
            _logger.Object,
            _time);
    }

    public void Dispose() => _store.Dispose();

    [Fact] // AC-1
    public async Task A_new_signer_gets_a_certificate_under_the_intermediate_valid_three_years()
    {
        var result = await Load("Ada Lovelace");

        result.Outcome.Should().Be(SignerLoadOutcome.Found);
        var certificate = result.Credential!.Certificate;
        certificate.SubjectDN.GetValueList(X509Name.CN).Should().ContainSingle().Which.Should().Be("Ada Lovelace");
        certificate.SubjectDN.GetValueList(X509Name.EmailAddress).Should().ContainSingle().Which.Should().Be(Email);
        certificate.NotAfter.Should().Be(TestChain.Now.AddYears(3));
        var verify = () => certificate.Verify(Chain.Intermediate.Certificate.GetPublicKey());
        verify.Should().NotThrow();

        _vault.Should().ContainKeys(CertName, KeyName);
        _gateway.Verify(x => x.TrySetAsync(KeyName, It.IsAny<string>(), It.IsAny<CancellationToken>(), SecretCodec.PrivateKeyContentType), Times.Once);
        _gateway.Verify(x => x.TrySetAsync(CertName, It.IsAny<string>(), It.IsAny<CancellationToken>(), SecretCodec.CertificateContentType), Times.Once);
    }

    [Fact] // AC-2, AC-19
    public async Task An_existing_signer_is_reused_even_under_a_different_name()
    {
        var first = await Load("Ada Lovelace");
        using var fresh = NewStore();

        var second = await fresh.GetOrIssueAsync(Tenant, Email, "A. Lovelace", Chain.Chain, CancellationToken.None);

        second.Credential!.Certificate.SerialNumber.Should().Be(first.Credential!.Certificate.SerialNumber);
        _gateway.Verify(x => x.TrySetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Exactly(2), "only the first issue wrote");
    }

    [Fact] // AC-18
    public async Task A_cached_signer_is_not_read_from_key_vault_within_the_window()
    {
        await Load("Ada Lovelace");
        _gateway.Invocations.Clear();

        await Load("Ada Lovelace");

        _gateway.Verify(x => x.TryReadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        _time.Advance(TimeSpan.FromMinutes(16));
        await Load("Ada Lovelace");

        _gateway.Verify(x => x.TryReadAsync(CertName, It.IsAny<CancellationToken>()), Times.Once, "the sliding window has passed");
    }

    [Fact] // AC-3
    public async Task A_signer_near_expiry_is_reissued_and_the_old_secret_left_in_place()
    {
        var first = await Load("Ada Lovelace");
        _time.Advance(TimeSpan.FromDays(3 * 365 - 10));
        using var fresh = NewStore();

        var second = await fresh.GetOrIssueAsync(Tenant, Email, "Ada Lovelace", Chain.Chain, CancellationToken.None);

        second.Credential!.Certificate.SerialNumber.Should().NotBe(first.Credential!.Certificate.SerialNumber);
        second.Credential.Certificate.NotAfter.Should().Be(_time.GetUtcNow().UtcDateTime.AddYears(3));
        _gateway.Verify(x => x.TrySetAsync(CertName, It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Exactly(2), "a new version, never a delete");
    }

    [Fact] // AC-4
    public async Task A_certificate_without_its_key_is_reissued_with_a_warning()
    {
        await Load("Ada Lovelace");
        _vault.Remove(KeyName);
        _gateway.Invocations.Clear();
        using var fresh = NewStore();

        var result = await fresh.GetOrIssueAsync(Tenant, Email, "Ada Lovelace", Chain.Chain, CancellationToken.None);

        result.Outcome.Should().Be(SignerLoadOutcome.Found);
        _vault.Should().ContainKey(KeyName);
        _gateway.Verify(x => x.TrySetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Exactly(2));
        _logger.Verify(l => l.Log(LogLevel.Warning, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(), null, It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
    }

    [Fact] // AC-10 (signer side)
    public async Task Key_vault_unavailable_issues_nothing()
    {
        _gateway.Setup(x => x.TryReadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(KeyVaultSecretRead.Unavailable);

        var result = await Load("Ada Lovelace");

        result.Outcome.Should().Be(SignerLoadOutcome.Unavailable);
        _gateway.Verify(x => x.TrySetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Never);
    }

    [Fact] // AC-11 (secret side)
    public async Task Two_tenants_with_the_same_email_get_different_certificates()
    {
        var a = await Load("Ada Lovelace");
        var b = await _store.GetOrIssueAsync("tenant-2", Email, "Ada Lovelace", Chain.Chain, CancellationToken.None);

        b.Credential!.Certificate.SerialNumber.Should().NotBe(a.Credential!.Certificate.SerialNumber);
        _vault.Keys.Should().HaveCount(4);
    }

    private Task<SignerLoadResult> Load(string name) =>
        _store.GetOrIssueAsync(Tenant, Email, name, Chain.Chain, CancellationToken.None);

    private KeyVaultSignerCertificateStore NewStore() =>
        new(_gateway.Object, Mock.Of<IOptionsMonitor<PdfHashSigningOptions>>(o => o.CurrentValue == _options), _logger.Object, _time);
}
