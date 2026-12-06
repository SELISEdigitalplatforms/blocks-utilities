using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using Utility.DomainService.PdfHashSigning.Entities;
using Utility.DomainService.PdfHashSigning.service;
using Utility.DomainService.PdfIngestion;

namespace XUnitTest.Integration;

/// <remarks>
/// Spec 011 at the repository seam: the run-id guard (AC-14), record read-back (AC-12) and the
/// 30-day TTL index definition (AC-17), against a real MongoDB. Tenant isolation (AC-11, AC-16)
/// is Genesis routing each tenant to its own database; this fixture maps every tenant to one
/// database, so it cannot be shown here and is not asserted.
/// </remarks>
[Collection(MongoIntegrationCollection.Name)]
public sealed class PdfHashSigningRepositoryIntegrationTests
{
    private readonly MongoIntegrationFixture _fixture;
    private readonly PdfHashSigningRepository _repository;

    public PdfHashSigningRepositoryIntegrationTests(MongoIntegrationFixture fixture)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        _fixture = fixture;
        _repository = new PdfHashSigningRepository(NullLogger<PdfHashSigningRepository>.Instance, fixture.DbContextProvider);
    }

    private static PdfHashSigningJob Queued(string requestId, string tenantId) => new()
    {
        Id = requestId,
        RunId = Guid.NewGuid().ToString("N"),
        TenantId = tenantId,
        SignerEmail = "ada@example.org",
        SignerName = "Ada Lovelace",
        Documents = { new PdfHashSigningDocument { Id = "d1", Hash = Convert.ToBase64String(new byte[32]) } },
        CreateDate = DateTime.UtcNow,
        LastUpdateDate = DateTime.UtcNow,
    };

    [Fact] // AC-14
    public async Task A_superseded_run_finishing_last_does_not_overwrite_the_newer_request()
    {
        var tenantId = MongoIntegrationFixture.NewTenantId();
        var requestId = Guid.NewGuid().ToString("N");
        var firstRun = Queued(requestId, tenantId);
        (await _repository.SaveJobAsync(firstRun, tenantId)).Should().BeTrue();
        var secondRun = Queued(requestId, tenantId);
        (await _repository.SaveJobAsync(secondRun, tenantId)).Should().BeTrue();

        firstRun.Status = PdfIngestionStatus.Completed;
        firstRun.CompletedDate = DateTime.UtcNow;
        var written = await _repository.UpdateJobIfCurrentRunAsync(firstRun, tenantId);

        written.Should().BeFalse();
        var stored = (await _repository.GetJobsAsync([requestId], tenantId)).Should().ContainSingle().Subject;
        stored.RunId.Should().Be(secondRun.RunId);
        stored.Status.Should().Be(PdfIngestionStatus.Queued);
    }

    [Fact] // AC-12
    public async Task Records_read_back_by_request_id()
    {
        var tenantId = MongoIntegrationFixture.NewTenantId();
        var job = Queued(Guid.NewGuid().ToString("N"), tenantId);
        await _repository.SaveJobAsync(job, tenantId);
        var record = new PdfHashSignatureRecord
        {
            Id = Guid.NewGuid().ToString("N"),
            TenantId = tenantId,
            RequestId = job.Id,
            RunId = job.RunId,
            DocumentId = "d1",
            SignerEmail = job.SignerEmail,
            DocumentHash = job.Documents[0].Hash,
            SignatureSha256 = new string('a', 64),
            SignedAtUtc = DateTime.UtcNow,
            CertificateSerial = "1",
            CertificateSubject = "CN=Ada Lovelace,E=ada@example.org",
            CertificateIssuer = "CN=SELISE Intermediate",
            ChainSubjects = { "CN=Ada Lovelace,E=ada@example.org", "CN=SELISE Intermediate", "CN=SELISE Root" },
            SignatureLevel = "CAdES-BASELINE-T",
            CreateDate = DateTime.UtcNow,
        };

        (await _repository.InsertRecordsAsync([record], tenantId)).Should().BeTrue();

        var read = (await _repository.GetRecordsAsync(job.Id, tenantId)).Should().ContainSingle().Subject;
        read.SignatureSha256.Should().Be(record.SignatureSha256);
        read.ChainSubjects.Should().HaveCount(3);
        (await _repository.GetRecordsAsync(Guid.NewGuid().ToString("N"), tenantId)).Should().BeEmpty();
    }

    [Fact] // AC-17: asserted on the index definition, not by waiting 30 days
    public async Task Completed_jobs_carry_a_thirty_day_ttl_index()
    {
        var tenantId = MongoIntegrationFixture.NewTenantId();
        await _repository.SaveJobAsync(Queued(Guid.NewGuid().ToString("N"), tenantId), tenantId);

        var indexes = await _fixture.DbContextProvider.GetDatabase(tenantId)
            .GetCollection<BsonDocument>(PdfHashSigningRepository.JobsCollection).Indexes.List().ToListAsync();

        var ttl = indexes.Should().ContainSingle(i => i["name"] == PdfHashSigningRepository.JobExpiryIndexName).Subject;
        ttl["key"].AsBsonDocument.Names.Should().ContainSingle().Which.Should().Be(nameof(PdfHashSigningJob.CompletedDate));
        ttl["expireAfterSeconds"].ToInt64().Should().Be((long)PdfHashSigningRepository.JobRetention.TotalSeconds);
    }
}
