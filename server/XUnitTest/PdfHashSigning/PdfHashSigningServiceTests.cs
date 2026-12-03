using Blocks.Genesis;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Utility.DomainService.PdfHashSigning;
using Utility.DomainService.PdfHashSigning.Entities;
using Utility.DomainService.PdfHashSigning.Events;
using Utility.DomainService.PdfHashSigning.service;
using Utility.DomainService.PdfHashSigning.Utilities;
using Utility.DomainService.PdfIngestion;

namespace XUnitTest.PdfHashSigning;

/// <remarks>Spec 011 at the accept and status seam: AC-8, AC-13, AC-14 (fresh run), AC-16 (shape).</remarks>
public sealed class PdfHashSigningServiceTests : IDisposable
{
    private static readonly string GoodHash = Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray());
    private readonly Mock<IMessageClient> _messageClient = new();
    private readonly Mock<IPdfHashSigningRepository> _repository = new();
    private readonly List<SignPdfHashesEvent> _published = [];
    private readonly List<PdfHashSigningJob> _saved = [];
    private readonly PdfHashSigningService _service;

    public PdfHashSigningServiceTests()
    {
        _repository.Setup(x => x.SaveJobAsync(It.IsAny<PdfHashSigningJob>(), null))
            .Callback<PdfHashSigningJob, string?>((job, _) => _saved.Add(job)).ReturnsAsync(true);
        _messageClient.Setup(x => x.SendToConsumerAsync(It.IsAny<ConsumerMessage<SignPdfHashesEvent>>()))
            .Callback<ConsumerMessage<SignPdfHashesEvent>>(m => _published.Add(m.Payload)).Returns(Task.CompletedTask);
        _service = new PdfHashSigningService(NullLogger<PdfHashSigningService>.Instance, _messageClient.Object, _repository.Object, new FixedTimeProvider(TestChain.Now));
        SetCaller("Ada@Example.org");
    }

    public void Dispose() => BlocksContext.SetContext(null);

    private static void SetCaller(string? email) => BlocksContext.SetContext(BlocksContext.Create(
        "tenant-1", null, "user-1", true, null, "org-1",
        DateTime.UtcNow.AddHours(1), email, null, null, null, null, null, null));

    [Fact] // the caller signs only as itself
    public async Task A_signer_email_other_than_the_callers_is_forbidden_and_queues_nothing()
    {
        SetCaller("grace@example.org");

        var result = await _service.RequestSigningAsync(Request(("d1", GoodHash)), "corr");

        result.IsSuccess.Should().BeFalse();
        result.FailureKind.Should().Be(PdfIngestionFailureKind.Forbidden);
        result.ErrorCode.Should().Be("pdf_hash_signing_signer_mismatch");
        _saved.Should().BeEmpty();
        _published.Should().BeEmpty();
    }

    [Fact] // a token without an email (client credentials) cannot sign
    public async Task A_caller_without_an_email_is_forbidden()
    {
        SetCaller(null);

        var result = await _service.RequestSigningAsync(Request(("d1", GoodHash)), "corr");

        result.FailureKind.Should().Be(PdfIngestionFailureKind.Forbidden);
        _saved.Should().BeEmpty();
    }

    private static SignPdfHashesRequest Request(params (string Id, string Hash)[] documents) => new()
    {
        RequestId = "req-1",
        SignerEmail = "ada@example.org",
        SignerName = "Ada Lovelace",
        MessageCoRelationId = "corr-9",
        Documents = [.. documents.Select(d => new PdfHashSigningDocument { Id = d.Id, Hash = d.Hash })],
    };

    [Fact]
    public async Task A_valid_request_is_recorded_queued_and_published_with_its_run_id()
    {
        var result = await _service.RequestSigningAsync(Request(("d1", GoodHash), ("d2", GoodHash)), "corr");

        result.IsSuccess.Should().BeTrue();
        result.Value!.Status.Should().Be(PdfIngestionStatus.Queued);
        result.Value.StatusUrl.Should().Be("/pdf-hash-signatures/status");
        var job = _saved.Should().ContainSingle().Subject;
        job.Id.Should().Be("req-1");
        job.Documents.Should().HaveCount(2);
        job.RunId.Should().Be(result.Value.RunId);
        var evt = _published.Should().ContainSingle().Subject;
        evt.RunId.Should().Be(job.RunId);
        evt.MessageCoRelationId.Should().Be("corr-9");
        _messageClient.Verify(x => x.SendToConsumerAsync(It.Is<ConsumerMessage<SignPdfHashesEvent>>(m => m.ConsumerName == PdfHashSigningConstants.SignPdfHashesQueue)), Times.Once);
    }

    [Fact] // AC-14: re-sending starts a fresh run
    public async Task Re_sending_a_request_id_gets_a_new_run_id()
    {
        var first = await _service.RequestSigningAsync(Request(("d1", GoodHash)), "corr");
        var second = await _service.RequestSigningAsync(Request(("d1", GoodHash)), "corr");

        second.Value!.RunId.Should().NotBe(first.Value!.RunId);
        _saved.Select(j => j.RunId).Should().OnlyHaveUniqueItems();
    }

    [Theory] // AC-8 and the other accept-time rejections
    [InlineData("not base64!", "pdf_hash_signing_invalid_hash")]
    [InlineData("AQID", "pdf_hash_signing_invalid_hash")]
    public async Task A_bad_hash_rejects_the_whole_request_and_queues_nothing(string hash, string code)
    {
        var result = await _service.RequestSigningAsync(Request(("d1", GoodHash), ("d2", hash)), "corr");

        result.IsSuccess.Should().BeFalse();
        result.FailureKind.Should().Be(PdfIngestionFailureKind.Validation);
        result.ErrorCode.Should().Be(code);
        result.ValidationErrors.Should().ContainKey("documents");
        _saved.Should().BeEmpty();
        _published.Should().BeEmpty();
    }

    [Fact]
    public async Task Duplicate_document_ids_blank_signer_and_too_many_documents_are_rejected()
    {
        (await _service.RequestSigningAsync(Request(("d1", GoodHash), ("d1", GoodHash)), "corr")).ErrorCode.Should().Be("pdf_hash_signing_duplicate_document");

        var noSigner = Request(("d1", GoodHash));
        noSigner.SignerEmail = "not-an-email";
        (await _service.RequestSigningAsync(noSigner, "corr")).ErrorCode.Should().Be("pdf_hash_signing_invalid_signer");

        var tooMany = Request([.. Enumerable.Range(0, 51).Select(i => ($"d{i}", GoodHash))]);
        (await _service.RequestSigningAsync(tooMany, "corr")).ErrorCode.Should().Be("pdf_hash_signing_too_many_documents");

        (await _service.RequestSigningAsync(Request(), "corr")).ErrorCode.Should().Be("pdf_hash_signing_documents_required");
        _saved.Should().BeEmpty();
    }

    [Fact]
    public async Task A_publish_failure_fails_the_job_under_its_run_id_and_answers_unavailable()
    {
        _messageClient.Setup(x => x.SendToConsumerAsync(It.IsAny<ConsumerMessage<SignPdfHashesEvent>>())).ThrowsAsync(new InvalidOperationException("bus down"));
        PdfHashSigningJob? failed = null;
        _repository.Setup(x => x.UpdateJobIfCurrentRunAsync(It.IsAny<PdfHashSigningJob>(), null))
            .Callback<PdfHashSigningJob, string?>((job, _) => failed = job).ReturnsAsync(true);

        var result = await _service.RequestSigningAsync(Request(("d1", GoodHash)), "corr");

        result.IsSuccess.Should().BeFalse();
        result.FailureKind.Should().Be(PdfIngestionFailureKind.Unavailable);
        failed!.Status.Should().Be(PdfIngestionStatus.Failed);
        failed.RunId.Should().Be(_saved.Single().RunId);
        failed.CompletedDate.Should().NotBeNull();
    }

    [Fact] // AC-13, AC-16
    public async Task Status_answers_queued_without_results_and_unknown_as_not_found()
    {
        _repository.Setup(x => x.GetJobsAsync(It.IsAny<IEnumerable<string>>(), null)).ReturnsAsync(
        [
            new PdfHashSigningJob { Id = "queued", RunId = "r", Status = PdfIngestionStatus.Queued, CreateDate = TestChain.Now, Results = [new PdfHashSigningResult { Id = "x" }] },
            new PdfHashSigningJob
            {
                Id = "done", RunId = "r", Status = PdfIngestionStatus.Completed, CreateDate = TestChain.Now, CompletedDate = TestChain.Now.AddSeconds(3),
                Signer = new PdfHashSigningSignerSummary { CertificateSerial = "1" },
                Results = [new PdfHashSigningResult { Id = "d1", Signature = "AAA=", SignatureLevel = "CAdES-BASELINE-T" }],
            },
        ]);

        var result = await _service.GetStatusAsync(new GetPdfHashSigningStatusRequest { RequestIds = ["queued", "", "done", "queued", "other-tenant"] }, "corr");

        result.IsSuccess.Should().BeTrue();
        result.Value!.Results.Select(r => r.RequestId).Should().Equal(["queued", "done", "other-tenant"], "blanks ignored, repeats answered once");
        var queued = result.Value.Results[0];
        queued.Found.Should().BeTrue();
        queued.IsComplete.Should().BeFalse();
        queued.Results.Should().BeNull("nothing is returned before completion, whatever the job holds");
        queued.Signer.Should().BeNull();
        var done = result.Value.Results[1];
        done.IsComplete.Should().BeTrue();
        done.Results.Should().ContainSingle().Which.SignatureLevel.Should().Be("CAdES-BASELINE-T");
        done.Signer!.CertificateSerial.Should().Be("1");
        var missing = result.Value.Results[2];
        missing.Found.Should().BeFalse();
        missing.ErrorCode.Should().Be("pdf_hash_signing_not_found");
    }

    [Fact]
    public async Task Status_with_no_usable_ids_is_a_validation_failure()
    {
        var result = await _service.GetStatusAsync(new GetPdfHashSigningStatusRequest { RequestIds = ["", "  "] }, "corr");

        result.IsSuccess.Should().BeFalse();
        result.FailureKind.Should().Be(PdfIngestionFailureKind.Validation);
        result.ValidationErrors.Should().ContainKey("requestIds");
    }
}
