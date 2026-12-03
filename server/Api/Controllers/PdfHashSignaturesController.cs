using Api.Utilities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Payment.DomainService.Responses;
using Utility.DomainService.PdfHashSigning;
using Utility.DomainService.PdfHashSigning.service;

namespace Api.Controllers;

/// <summary>
/// Signing SHA-256 document hashes under the SELISE certificate authority (spec 011). The caller
/// prepares the PDF, hashes its byte range and embeds the returned CAdES-BASELINE-T blob; this
/// service never sees the file.
/// </summary>
/// <remarks>
/// Shaped on <c>PdfSignatureValidationsController</c>: a POST that returns 202 once the job is
/// recorded and queued, and a POST status endpoint to poll. Unlike validation, a request is one
/// job for all its documents, so a bad entry rejects the whole request with 400 and nothing is
/// queued. See docs/specs/011-pdf-hash-signing/README.md.
/// </remarks>
[ApiController]
[Authorize]
[Route("pdf-hash-signatures")]
public sealed class PdfHashSignaturesController : ControllerBase
{
    private readonly IPdfHashSigningService _signing;

    public PdfHashSignaturesController(IPdfHashSigningService signing) => _signing = signing;

    /// <summary>
    /// Queues the hashes of one to fifty documents for signing by one signer.
    /// </summary>
    /// <remarks>
    /// Returns 202 with a <c>runId</c> as soon as the job is recorded and queued; nothing is signed
    /// yet. Re-sending a <c>requestId</c> replaces its job under a new run, and only that run's
    /// outcome is kept. Supplying <c>messageCoRelationId</c> gets one completion notification
    /// carrying the outcome only; signatures are read from the status endpoint.
    /// </remarks>
    [HttpPost]
    [ProducesResponseType(typeof(ApiResponse<SignPdfHashesResponse>), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ApiResponse<SignPdfHashesResponse>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiResponse<SignPdfHashesResponse>), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiResponse<SignPdfHashesResponse>), StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Sign(
        [FromBody] SignPdfHashesRequest request,
        CancellationToken cancellationToken)
    {
        var correlationId = HttpContext.TraceIdentifier;
        var result = await _signing.RequestSigningAsync(request, correlationId, cancellationToken);

        return result.ToActionResult(correlationId, StatusCodes.Status202Accepted);
    }

    /// <summary>
    /// Reads the state of one or more signing requests, with the signatures once complete.
    /// </summary>
    /// <remarks>
    /// A request still running answers <c>Queued</c> or <c>Processing</c> with <c>isComplete: false</c>
    /// and no results. One never submitted by the caller's tenant, or whose job has expired after
    /// 30 days, answers <c>found: false</c>. Blank ids are ignored and a repeated id is answered once.
    /// </remarks>
    [HttpPost("status")]
    [ProducesResponseType(typeof(ApiResponse<PdfHashSigningStatusBatchResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<PdfHashSigningStatusBatchResponse>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetStatus(
        [FromBody] GetPdfHashSigningStatusRequest request,
        CancellationToken cancellationToken)
    {
        var correlationId = HttpContext.TraceIdentifier;
        var result = await _signing.GetStatusAsync(request, correlationId, cancellationToken);

        return result.ToActionResult(correlationId);
    }
}
