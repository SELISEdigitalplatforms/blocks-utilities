using Blocks.Genesis;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using Utility.DomainService.Shared.DTOs;
using Utility.DomainService.Shared.Services;

namespace Utility.DomainService.TemplateEngine.service
{
    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
    public class TemplateEngineNotificationService : ITemplateEngineNotificationService
    {
        private readonly ILogger<TemplateEngineNotificationService> _logger;
        private readonly ICryptoService _cryptoService;
        private readonly ITenants _tenants;
        private readonly IConfiguration _configuration;
        private readonly IHttpHelperServices _httpHelperServices;

        public TemplateEngineNotificationService(
            ILogger<TemplateEngineNotificationService> logger,
            ICryptoService cryptoService,
            ITenants tenants,
            IConfiguration configuration,
            IHttpHelperServices httpHelperServices)
        {
            _logger = logger;
            _cryptoService = cryptoService;
            _tenants = tenants;
            _configuration = configuration;
            _httpHelperServices = httpHelperServices;
        }

        public async Task NotifyRenderWithJsonEvent(bool success, string renderedFileId, string? subscriptionFilterId, string? projectKey)
        {
            _logger.LogInformation("NotifyRenderWithJsonEvent: Sending notification for renderedFileId={RenderedFileId}, success={Success}", renderedFileId, success);

            if (string.IsNullOrEmpty(subscriptionFilterId))
            {
                _logger.LogInformation("NotifyRenderWithJsonEvent: No subscriptionFilterId provided, skipping notification");
                return;
            }

            await SendNotificationAsync("Template Render with JSON", success, subscriptionFilterId, new
            {
                RenderedFileId = renderedFileId,
                Success = success
            });
        }

        public async Task NotifyRenderWithJsonBulkEvent(bool success, string referenceId, string? subscriptionFilterId, string? projectKey, int successCount, int failureCount)
        {
            _logger.LogInformation("NotifyRenderWithJsonBulkEvent: Sending notification for referenceId={ReferenceId}, success={Success}", referenceId, success);

            if (string.IsNullOrEmpty(subscriptionFilterId))
            {
                _logger.LogInformation("NotifyRenderWithJsonBulkEvent: No subscriptionFilterId provided, skipping notification");
                return;
            }

            await SendNotificationAsync("Template Render Bulk", success, subscriptionFilterId, new
            {
                ReferenceId = referenceId,
                SuccessCount = successCount,
                FailureCount = failureCount
            });
        }

        private async Task SendNotificationAsync(string title, bool success, string subscriptionFilterId, object additionalData)
        {
            try
            {
                var requestData = new
                {
                    ConnectionId = subscriptionFilterId,
                    Roles = new List<string> { },
                    UserIds = new List<string> { BlocksContext.GetContext()?.UserId ?? "" },
                    DenormalizedPayload = JsonSerializer.Serialize(new
                    {
                        IsSuccess = success,
                        title = title,
                        description = success ? $"{title} completed successfully" : $"{title} failed",
                        data = additionalData
                    }),
                    SaveDenormalizedPayloadAsAnObject = false,
                    ConfigurationName = _configuration["BlocksAppNotificationReceiver"] ?? "template-engine",
                    ContentAvailable = true,
                    ResponseKey = subscriptionFilterId,
                    ResponseValue = success.ToString()
                };

                var blocksKey = _configuration["RootTenantId"];
                var rootTenantId = _configuration["RootTenantId"];
                var salt = _tenants.GetTenantByID(rootTenantId)?.TenantSalt;
                var actualSecret = _cryptoService.Hash(rootTenantId, salt);

                var url = _configuration["NotificationServiceUrl"];
                var headers = new Dictionary<string, string>
                {
                    { "x-blocks-key", blocksKey },
                    { "Secret", actualSecret }
                };

                var (result, _) = await _httpHelperServices.MakeHttpPostRequest<NotificationResponse>(
                    requestData, url, headers);

                if (result != null && result.isSuccess)
                {
                    _logger.LogInformation("Notification sent successfully for: {Title}", title);
                }
                else
                {
                    _logger.LogWarning("Failed to send notification for: {Title}. Error: {Errors}", title, result?.errors);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error sending notification for: {Title}", title);
            }
        }
    }
}

