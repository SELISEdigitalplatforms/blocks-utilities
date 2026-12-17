using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Blocks.Genesis;
using Utility.DomainService.TemplateEngine.service;
using Utility.DomainService.TemplateEngine;

namespace Api.Controllers
{
    /// <summary>
    /// API Controller for managing template engine operations
    /// </summary>
    [ApiController]
    [Route("[controller]/[action]")]
    [ApiExplorerSettings(IgnoreApi = true)]
    public class TemplateEngineController : ControllerBase
    {
        private readonly ITemplateEngineService _templateEngineService;

        /// <summary>
        /// Initializes a new instance of the <see cref="TemplateEngineController"/> class.
        /// </summary>
        /// <param name="templateEngineService">The service used for template engine operations.</param>
        public TemplateEngineController(
            ITemplateEngineService templateEngineService)
        {
            _templateEngineService = templateEngineService;
        }

        /// <summary>
        /// Render a template with JSON data
        /// </summary>
        /// <remarks>
        /// <param name="request"></param> Request parameters:
        /// 
        /// TemplateFileId: ID of the template file to render
        /// RenderedFileId: ID for the output rendered file
        /// JSONString: JSON data to be used in rendering
        /// FileNameExtension: Extension for the output file (default: .html)
        /// ProjectKey: Project key for multi-tenancy
        /// SubscriptionFilterId: Filter ID for notifications
        /// NotifyOnProcessEnding: Whether to notify when processing completes
        /// RaiseEventOnProcessEnding: Whether to raise event when processing completes
        /// </remarks>
        /// <returns>RenderWithJsonResponse</returns>
        [HttpPost]
        [Authorize]
        public async Task<RenderWithJsonResponse> RenderWithJSON([FromBody] RenderWithJsonRequest request)
        {
            return await _templateEngineService.RenderWithJsonAsync(request);
        }

        /// <summary>
        /// Render multiple templates with JSON data in bulk
        /// </summary>
        /// <remarks>
        /// <param name="request"></param> Bulk request with multiple payloads
        /// </remarks>
        /// <returns>RenderWithJsonBulkResponse</returns>
        [HttpPost]
        [Authorize]
        public async Task<RenderWithJsonBulkResponse> RenderWithJSONBulk([FromBody] RenderWithJsonBulkRequest request)
        {
            return await _templateEngineService.RenderWithJsonBulkAsync(request);
        }

        // The five actions below are turned off: each one always answers 403 and never reaches
        // the template engine service. RenderWithJSON and RenderWithJSONBulk above stay on.

        /// <summary>
        /// Turned off. Always answers 403.
        /// </summary>
        [HttpPost]
        [Authorize]
        public IActionResult GenerateRenderedFile() => StatusCode(StatusCodes.Status403Forbidden);

        /// <summary>
        /// Turned off. Always answers 403.
        /// </summary>
        [HttpPost]
        [Authorize]
        public IActionResult GenerateRenderedFileBulk() => StatusCode(StatusCodes.Status403Forbidden);

        /// <summary>
        /// Turned off. Always answers 403.
        /// </summary>
        [HttpPost]
        [Authorize]
        public IActionResult CreateFileWithFilteredMongoQuery() => StatusCode(StatusCodes.Status403Forbidden);

        /// <summary>
        /// Turned off. Always answers 403.
        /// </summary>
        [HttpPost]
        [Authorize]
        public IActionResult CreateFileWithFilteredMongoQueryBulk() => StatusCode(StatusCodes.Status403Forbidden);

        /// <summary>
        /// Turned off. Always answers 403.
        /// </summary>
        [HttpPost]
        [Authorize]
        public IActionResult CreateMultipleFileWithFilteredMongoQuery() => StatusCode(StatusCodes.Status403Forbidden);
    }
}

