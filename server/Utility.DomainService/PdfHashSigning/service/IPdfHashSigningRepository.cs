using Utility.DomainService.PdfHashSigning.Entities;

namespace Utility.DomainService.PdfHashSigning.service
{
    public interface IPdfHashSigningRepository
    {
        /// <summary>Records a request, replacing any earlier job with the same request id.</summary>
        Task<bool> SaveJobAsync(PdfHashSigningJob job, string? tenantId = null);

        Task<List<PdfHashSigningJob>> GetJobsAsync(IEnumerable<string> requestIds, string? tenantId = null);

        /// <summary>Writes only if the stored <see cref="PdfHashSigningJob.RunId"/> still matches; false means the run was superseded.</summary>
        Task<bool> UpdateJobIfCurrentRunAsync(PdfHashSigningJob job, string? tenantId = null);

        Task<bool> InsertRecordsAsync(IReadOnlyCollection<PdfHashSignatureRecord> records, string? tenantId = null);

        Task<List<PdfHashSignatureRecord>> GetRecordsAsync(string requestId, string? tenantId = null);
    }
}
