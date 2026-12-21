namespace Utility.DomainService.TemplateEngine.Events
{
    /// <summary>
    /// Event for rendering template with JSON
    /// </summary>
    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
    public record RenderWithJsonEvent
    {
        public string TemplateFileId { get; set; } = string.Empty;
        public string RenderedFileId { get; set; } = string.Empty;
        public string JSONString { get; set; } = string.Empty;
        public string FileNameExtension { get; set; } = ".html";
        public string? SubscriptionFilterId { get; set; }
        public string? ProjectKey { get; set; }
        public bool NotifyOnProcessEnding { get; set; } = false;
        public bool RaiseEventOnProcessEnding { get; set; } = false;
        public Dictionary<string, string>? EventReferenceData { get; set; }
    }

    /// <summary>
    /// Event for bulk rendering templates with JSON
    /// </summary>
    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
    public record RenderWithJsonBulkEvent
    {
        public string ReferenceId { get; set; } = string.Empty;
        public string? SubscriptionFilterId { get; set; }
        public string? ProjectKey { get; set; }
        public List<RenderWithJsonPayload> Payloads { get; set; } = new();
        public bool NotifyOnProcessEnding { get; set; } = false;
        public bool RaiseEventOnProcessEnding { get; set; } = false;
        public Dictionary<string, string>? EventReferenceData { get; set; }
    }
}
