using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Utility.DomainService.PdfGenerator.service;
using Utility.DomainService.PdfHashSigning.Certificates;
using Utility.DomainService.PdfHashSigning.Entities;
using Utility.DomainService.PdfHashSigning.Events;
using Utility.DomainService.PdfHashSigning.service;
using Utility.DomainService.PdfHashSigning.Signing;
using Utility.DomainService.PdfHashSigning.Utilities;
using Utility.DomainService.PdfIngestion;
using Worker.Consumers.PdfHashSigning;

namespace XUnitTest.PdfHashSigning;

/// <remarks>
/// Spec 011 at the consume seam: AC-7, AC-9, AC-10, AC-14, AC-15, plus chain-missing and
/// redelivery. The in-memory repository applies the real run-id rule so the superseded-run test
/// exercises the rule rather than a mock's answer. Retry backoff is zero so retries are counted,
/// not waited for.
/// </remarks>
public sealed class SignPdfHashesConsumerTests
{
    private const string Tenant = "tenant-1";
    private static readonly TestChain Chain = new();
    private static readonly IssuedCertificate Signer = CertificateFactory.IssueSigner(
        "Ada Lovelace", "ada@example.org", Chain.Intermediate.Certificate, Chain.Intermediate.PrivateKey, TestChain.Now, TestChain.Now.AddYears(3));
    private static readonly byte[] Cms = [0x30, 0x82, 0x01, 0x00, 0x06, 0x09];

    private readonly InMemoryRepository _repository = new();
    private readonly Mock<IChainStore> _chainStore = new();
    private readonly Mock<ISignerCertificateStore> _signerStore = new();
    private readonly Mock<ICadesHashSigner> _signer = new();
    private readonly Mock<IPdfGeneratorNotificationService> _notifications = new();
    private readonly PdfHashSigningOptions _options = new() { WorkerRetryBackoffSeconds = 0, WorkerRetryCount = 3 };
    private readonly SignPdfHashesEvent _event;

    public SignPdfHashesConsumerTests()
    {
        _chainStore.Setup(x => x.LoadAsync(Tenant, It.IsAny<CancellationToken>())).ReturnsAsync(ChainLoadResult.Found(Chain.Chain));
        _signerStore.Setup(x => x.GetOrIssueAsync(Tenant, "ada@example.org", "Ada Lovelace", Chain.Chain, It.IsAny<CancellationToken>()))
            .ReturnsAsync(SignerLoadResult.Found(new SignerCredential(Signer.Certificate, Signer.PrivateKey)));
        _signer.Setup(x => x.SignAsync(It.IsAny<byte[]>(), It.IsAny<SignerCredential>(), It.IsAny<CertificateChain>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(HashSigningResult.Signed(new HashSignature(Cms, TestChain.Now)));

        var job = Job(10);
        _repository.Jobs[job.Id] = job;
        _event = new SignPdfHashesEvent { RequestId = job.Id, RunId = job.RunId, MessageCoRelationId = "corr-9", ProjectKey = Tenant, UserId = "user-1" };
    }

    private static PdfHashSigningJob Job(int documents) => new()
    {
        Id = "req-1",
        RunId = Guid.NewGuid().ToString("N"),
        MessageCoRelationId = "corr-9",
        TenantId = Tenant,
        UserId = "user-1",
        CreatedBy = "user-1",
        SignerEmail = "ada@example.org",
        SignerName = "Ada Lovelace",
        Documents = [.. Enumerable.Range(1, documents).Select(i => new PdfHashSigningDocument { Id = $"d{i}", Hash = Convert.ToBase64String(Enumerable.Repeat((byte)i, 32).ToArray()) })],
        CreateDate = TestChain.Now,
        LastUpdateDate = TestChain.Now,
    };

    private SignPdfHashesConsumer Consumer() => new(
        NullLogger<SignPdfHashesConsumer>.Instance, _repository, _chainStore.Object, _signerStore.Object, _signer.Object,
        _notifications.Object, Mock.Of<IOptionsMonitor<PdfHashSigningOptions>>(o => o.CurrentValue == _options), new FixedTimeProvider(TestChain.Now));

    [Fact] // AC-7, AC-15
    public async Task Ten_hashes_complete_in_order_with_ten_records_and_one_notification()
    {
        await Consumer().Consume(_event);

        var job = _repository.Jobs["req-1"];
        job.Status.Should().Be(PdfIngestionStatus.Completed);
        job.CompletedDate.Should().Be(TestChain.Now);
        job.Results!.Select(r => r.Id).Should().Equal(Enumerable.Range(1, 10).Select(i => $"d{i}"));
        job.Results.Should().OnlyContain(r => r.Signature == Convert.ToBase64String(Cms) && r.SignatureLevel == "CAdES-BASELINE-T");
        job.Signer!.CertificateSerial.Should().Be(Signer.Certificate.SerialNumber.ToString());
        job.Signer.ValidTo.Should().Be(Signer.Certificate.NotAfter);

        _repository.Records.Should().HaveCount(10).And.OnlyContain(r => r.RequestId == "req-1" && r.RunId == job.RunId && r.SignatureSha256.Length == 64);
        _repository.Records.Select(r => r.DocumentId).Should().Equal(job.Results.Select(r => r.Id));
        _repository.Records[0].ChainSubjects.Should().HaveCount(3);
        _notifications.Verify(n => n.NotifySignPdfHashesEvent(true, "req-1", null, "corr-9", "user-1", Tenant), Times.Once);
        _notifications.VerifyNoOtherCalls();
    }

    [Fact] // AC-14
    public async Task A_superseded_run_changes_nothing_and_tells_nobody()
    {
        _repository.Jobs["req-1"].RunId = "newer-run";

        await Consumer().Consume(_event);

        _repository.Jobs["req-1"].Status.Should().Be(PdfIngestionStatus.Queued);
        _repository.Records.Should().BeEmpty();
        _signer.VerifyNoOtherCalls();
        _notifications.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_redelivery_of_a_finished_run_is_ignored()
    {
        _repository.Jobs["req-1"].Status = PdfIngestionStatus.Completed;

        await Consumer().Consume(_event);

        _signer.VerifyNoOtherCalls();
        _notifications.VerifyNoOtherCalls();
    }

    [Fact] // AC-9
    public async Task A_timestamp_failure_is_retried_then_fails_the_job_with_no_records()
    {
        _signer.Setup(x => x.SignAsync(It.IsAny<byte[]>(), It.IsAny<SignerCredential>(), It.IsAny<CertificateChain>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(HashSigningResult.TimestampUnavailable("tsa_unreachable"));

        await Consumer().Consume(_event);

        var job = _repository.Jobs["req-1"];
        job.Status.Should().Be(PdfIngestionStatus.Failed);
        job.ErrorCode.Should().Be("pdf_hash_signing_timestamp_unavailable");
        job.Results.Should().BeNull();
        _repository.Records.Should().BeEmpty();
        _signer.Verify(x => x.SignAsync(It.IsAny<byte[]>(), It.IsAny<SignerCredential>(), It.IsAny<CertificateChain>(), It.IsAny<CancellationToken>()), Times.Exactly(4), "one attempt plus three retries, then stop");
        _notifications.Verify(n => n.NotifySignPdfHashesEvent(false, "req-1", "pdf_hash_signing_timestamp_unavailable", "corr-9", "user-1", Tenant), Times.Once);
    }

    [Fact] // AC-10
    public async Task Key_vault_unavailable_fails_the_job_after_retries()
    {
        _chainStore.Setup(x => x.LoadAsync(Tenant, It.IsAny<CancellationToken>())).ReturnsAsync(ChainLoadResult.Unavailable);

        await Consumer().Consume(_event);

        _repository.Jobs["req-1"].ErrorCode.Should().Be("pdf_hash_signing_key_vault_unavailable");
        _chainStore.Verify(x => x.LoadAsync(Tenant, It.IsAny<CancellationToken>()), Times.Exactly(4));
    }

    [Fact]
    public async Task A_missing_or_expired_chain_fails_without_retry()
    {
        _chainStore.Setup(x => x.LoadAsync(Tenant, It.IsAny<CancellationToken>())).ReturnsAsync(ChainLoadResult.Missing("pdfsign-int-key"));
        await Consumer().Consume(_event);
        _repository.Jobs["req-1"].ErrorCode.Should().Be("pdf_hash_signing_chain_missing");
        _chainStore.Verify(x => x.LoadAsync(Tenant, It.IsAny<CancellationToken>()), Times.Once);

        var expired = new TestChain(TestChain.Now.AddYears(-3), TestChain.Now.AddDays(-1));
        _chainStore.Setup(x => x.LoadAsync(Tenant, It.IsAny<CancellationToken>())).ReturnsAsync(ChainLoadResult.Found(expired.Chain));
        _repository.Jobs["req-1"] = Job(1);
        var evt = _event with { RunId = _repository.Jobs["req-1"].RunId };
        await Consumer().Consume(evt);
        _repository.Jobs["req-1"].ErrorCode.Should().Be("pdf_hash_signing_chain_missing");
    }

    [Fact]
    public async Task Without_a_correlation_id_nothing_is_notified()
    {
        _repository.Jobs["req-1"].MessageCoRelationId = null;

        await Consumer().Consume(_event);

        _repository.Jobs["req-1"].Status.Should().Be(PdfIngestionStatus.Completed);
        _notifications.VerifyNoOtherCalls();
    }

    private sealed class InMemoryRepository : IPdfHashSigningRepository
    {
        public Dictionary<string, PdfHashSigningJob> Jobs { get; } = [];

        public List<PdfHashSignatureRecord> Records { get; } = [];

        private static PdfHashSigningJob Copy(PdfHashSigningJob job) => JsonSerializer.Deserialize<PdfHashSigningJob>(JsonSerializer.Serialize(job))!;

        public Task<bool> SaveJobAsync(PdfHashSigningJob job, string? tenantId = null)
        {
            Jobs[job.Id] = Copy(job);
            return Task.FromResult(true);
        }

        public Task<List<PdfHashSigningJob>> GetJobsAsync(IEnumerable<string> requestIds, string? tenantId = null) =>
            Task.FromResult(requestIds.Where(Jobs.ContainsKey).Select(id => Copy(Jobs[id])).ToList());

        public Task<bool> UpdateJobIfCurrentRunAsync(PdfHashSigningJob job, string? tenantId = null)
        {
            if (!Jobs.TryGetValue(job.Id, out var stored) || stored.RunId != job.RunId)
            {
                return Task.FromResult(false);
            }

            Jobs[job.Id] = Copy(job);
            return Task.FromResult(true);
        }

        public Task<bool> InsertRecordsAsync(IReadOnlyCollection<PdfHashSignatureRecord> records, string? tenantId = null)
        {
            Records.AddRange(records);
            return Task.FromResult(true);
        }

        public Task<List<PdfHashSignatureRecord>> GetRecordsAsync(string requestId, string? tenantId = null) =>
            Task.FromResult(Records.Where(r => r.RequestId == requestId).ToList());
    }
}
