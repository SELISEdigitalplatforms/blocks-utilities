namespace Utility.DomainService.PdfGenerator.service
{
    /// <summary>
    /// Notification service interface for PDF generator operations
    /// </summary>
    public interface IPdfGeneratorNotificationService
    {
        Task NotifyMergePdfsEvent(bool success, string outputPdfFileId, string messageCoRelationId, string? projectKey);
        Task NotifyCreatePdfsFromHtmlEvent(bool success, string messageCoRelationId, string? projectKey, int successCount, int failureCount);
        Task NotifyExtractTextFromPdfsEvent(bool success, string messageCoRelationId, string? projectKey);
        Task NotifyCreatePdfsFromHtmlUsingTEEvent(bool success, string messageCoRelationId, string? projectKey);
        Task NotifyCreatePdfsFromHtmlUsingTEBulkEvent(bool success, string messageCoRelationId, string? projectKey, int successCount, int failureCount);
        Task NotifyFixPdfsEvent(bool success, string messageCorrelationId, string? projectKey);
        Task NotifyStampImageToPdfEvent(bool success, string outputPdfFileId, string messageCoRelationId, string? projectKey);
        Task NotifyStampTextToPdfEvent(bool success, string outputPdfFileId, string messageCoRelationId, string? projectKey);
        Task NotifyStampIntoPdfEvent(bool success, string outputPdfFileId, string messageCoRelationId, string? projectKey);
        Task NotifyConvertDocumentToPdfEvent(bool success, string fileId, string messageCoRelationId, string? projectKey);

        /// <summary>
        /// Notifies the requesting user that one file's ingestion finished. Unlike
        /// <see cref="NotifyConvertDocumentToPdfEvent"/>, the user is supplied explicitly rather than
        /// read from ambient <c>BlocksContext</c> - see <c>IngestPdfEvent.UserId</c> for why.
        /// </summary>
        Task NotifyIngestPdfEvent(bool success, string fileId, string messageCoRelationId, string? userId, string? projectKey);

        /// <summary>
        /// Notifies the requesting user that one file's signature validation finished, with the
        /// user supplied explicitly for the reason <see cref="NotifyIngestPdfEvent"/> takes it. The
        /// payload names its event type, because the same notification channel also carries
        /// ingestion and conversion results and a receiver has to be able to tell them apart.
        /// </summary>
        Task NotifyValidatePdfSignaturesEvent(bool success, string fileId, string messageCoRelationId, string? userId, string? projectKey);

        /// <summary>
        /// Notifies the requesting user that one hash-signing request finished (spec 011). Outcome
        /// only: the signatures are read from the status endpoint, never carried on the bus.
        /// </summary>
        Task NotifySignPdfHashesEvent(bool success, string requestId, string? errorCode, string messageCoRelationId, string? userId, string? projectKey);
    }
}


