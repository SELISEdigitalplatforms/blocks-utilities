using Utility.DomainService.PdfIngestion;

namespace Utility.DomainService.PdfHashSigning.service
{
    public interface IPdfHashSigningService
    {
        /// <summary>Validates the whole request, records the job and queues it. All or nothing: a bad entry rejects the request.</summary>
        Task<PdfIngestionResult<SignPdfHashesResponse>> RequestSigningAsync(SignPdfHashesRequest request, string correlationId, CancellationToken cancellationToken = default);

        Task<PdfIngestionResult<PdfHashSigningStatusBatchResponse>> GetStatusAsync(GetPdfHashSigningStatusRequest request, string correlationId, CancellationToken cancellationToken = default);
    }
}
