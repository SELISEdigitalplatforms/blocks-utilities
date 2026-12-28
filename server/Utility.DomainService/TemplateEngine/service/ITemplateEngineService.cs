
namespace Utility.DomainService.TemplateEngine.service
{
    /// <summary>
    /// Service interface for template engine operations
    /// </summary>
    public interface ITemplateEngineService
    {
        // Render operations
        Task<RenderWithJsonResponse> RenderWithJsonAsync(RenderWithJsonRequest request);
        Task<RenderWithJsonBulkResponse> RenderWithJsonBulkAsync(RenderWithJsonBulkRequest request);
    }
}



