using Blocks.Genesis;
using Microsoft.Extensions.Logging;
using Utility.DomainService.TemplateEngine.Events;
using Utility.DomainService.TemplateEngine.Utilities;
using Utility.DomainService.Shared.Utilities;

namespace Utility.DomainService.TemplateEngine.service
{
    /// <summary>
    /// Service implementation for template engine operations
    /// </summary>
    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
    public class TemplateEngineService : ITemplateEngineService
    {
        private readonly ILogger<TemplateEngineService> _logger;
        private readonly IMessageClient _messageClient;

        public TemplateEngineService(
            ILogger<TemplateEngineService> logger,
            IMessageClient messageClient)
        {
            _logger = logger;
            _messageClient = messageClient;
        }

        public async Task<RenderWithJsonResponse> RenderWithJsonAsync(RenderWithJsonRequest request)
        {
            try
            {
                var projectKey = CallerTenant.Resolve(request.ProjectKey);
                if (projectKey == null)
                {
                    return new RenderWithJsonResponse { IsSuccess = false, Message = CallerTenant.MismatchMessage };
                }

                // The Worker opens this tenant's database and storage for the job
                request.ProjectKey = projectKey;

                _logger.LogInformation("RenderWithJsonAsync started for RenderedFileId: {RenderedFileId}", request.RenderedFileId);

                // Validate JSON
                if (!IsValidJson(request.JSONString))
                {
                    return new RenderWithJsonResponse
                    {
                        IsSuccess = false,
                        Message = "Invalid JSON string provided"
                    };
                }

                // Send event to worker for async processing
                await SendRenderWithJsonEvent(request);

                _logger.LogInformation("RenderWithJsonAsync event sent for RenderedFileId: {RenderedFileId}", request.RenderedFileId);

                return new RenderWithJsonResponse
                {
                    IsSuccess = true,
                    RenderedFileId = request.RenderedFileId,
                    Message = "Render request queued successfully"
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in RenderWithJsonAsync for RenderedFileId: {RenderedFileId}", request.RenderedFileId);
                return new RenderWithJsonResponse
                {
                    IsSuccess = false,
                    Message = $"Error: {ex.Message}"
                };
            }
        }

        public async Task<RenderWithJsonBulkResponse> RenderWithJsonBulkAsync(RenderWithJsonBulkRequest request)
        {
            try
            {
                var projectKey = CallerTenant.Resolve(request.ProjectKey);
                if (projectKey == null)
                {
                    return new RenderWithJsonBulkResponse { IsSuccess = false, Message = CallerTenant.MismatchMessage };
                }

                // The Worker opens this tenant's database and storage for the job
                request.ProjectKey = projectKey;

                _logger.LogInformation("RenderWithJsonBulkAsync started for ReferenceId: {ReferenceId}", request.ReferenceId);

                // Validate all JSON strings
                foreach (var payload in request.Payloads)
                {
                    if (!IsValidJson(payload.JSONString))
                    {
                        return new RenderWithJsonBulkResponse
                        {
                            IsSuccess = false,
                            Message = $"Invalid JSON string in payload for RenderedFileId: {payload.RenderedFileId}"
                        };
                    }
                }

                // Send event to worker
                await SendRenderWithJsonBulkEvent(request);

                _logger.LogInformation("RenderWithJsonBulkAsync event sent for ReferenceId: {ReferenceId}", request.ReferenceId);

                return new RenderWithJsonBulkResponse
                {
                    IsSuccess = true,
                    ReferenceId = request.ReferenceId,
                    Message = "Bulk render request queued successfully"
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in RenderWithJsonBulkAsync for ReferenceId: {ReferenceId}", request.ReferenceId);
                return new RenderWithJsonBulkResponse
                {
                    IsSuccess = false,
                    Message = $"Error: {ex.Message}"
                };
            }
        }

        #region Private Helper Methods - Send Events

        private async Task SendRenderWithJsonEvent(RenderWithJsonRequest request)
        {
            await _messageClient.SendToConsumerAsync(
                new ConsumerMessage<RenderWithJsonEvent>
                {
                    ConsumerName = TemplateEngineConstants.RenderWithJsonQueue,
                    Payload = new RenderWithJsonEvent
                    {
                        TemplateFileId = request.TemplateFileId,
                        RenderedFileId = request.RenderedFileId,
                        JSONString = request.JSONString,
                        FileNameExtension = request.FileNameExtension,
                        SubscriptionFilterId = request.SubscriptionFilterId,
                        ProjectKey = request.ProjectKey,
                        NotifyOnProcessEnding = request.NotifyOnProcessEnding,
                        RaiseEventOnProcessEnding = request.RaiseEventOnProcessEnding,
                        EventReferenceData = request.EventReferenceData
                    }
                }
            );
        }

        private async Task SendRenderWithJsonBulkEvent(RenderWithJsonBulkRequest request)
        {
            await _messageClient.SendToConsumerAsync(
                new ConsumerMessage<RenderWithJsonBulkEvent>
                {
                    ConsumerName = TemplateEngineConstants.BulkOperationsQueue,
                    Payload = new RenderWithJsonBulkEvent
                    {
                        ReferenceId = request.ReferenceId,
                        SubscriptionFilterId = request.SubscriptionFilterId,
                        ProjectKey = request.ProjectKey,
                        Payloads = request.Payloads,
                        NotifyOnProcessEnding = request.NotifyOnProcessEnding,
                        RaiseEventOnProcessEnding = request.RaiseEventOnProcessEnding,
                        EventReferenceData = request.EventReferenceData
                    }
                }
            );
        }

        #endregion

        private static bool IsValidJson(string jsonString)
        {
            if (string.IsNullOrWhiteSpace(jsonString))
                return false;

            jsonString = jsonString.Trim();
            if ((jsonString.StartsWith("{") && jsonString.EndsWith("}")) ||
                (jsonString.StartsWith("[") && jsonString.EndsWith("]")))
            {
                try
                {
                    System.Text.Json.JsonDocument.Parse(jsonString);
                    return true;
                }
                catch
                {
                    return false;
                }
            }

            return false;
        }
    }
}


