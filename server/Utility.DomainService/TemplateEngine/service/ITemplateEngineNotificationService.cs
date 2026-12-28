namespace Utility.DomainService.TemplateEngine.service
{
    public interface ITemplateEngineNotificationService
    {
        Task NotifyRenderWithJsonEvent(bool success, string renderedFileId, string? subscriptionFilterId, string? projectKey);
        Task NotifyRenderWithJsonBulkEvent(bool success, string referenceId, string? subscriptionFilterId, string? projectKey, int successCount, int failureCount);
    }
}


