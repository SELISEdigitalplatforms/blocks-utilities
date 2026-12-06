namespace Utility.DomainService.PdfHashSigning.Events
{
    /// <summary>One queued signing request. The worker reloads the job by request id and refuses the run if <see cref="RunId"/> is no longer current.</summary>
    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
    public record SignPdfHashesEvent
    {
        public string RequestId { get; set; } = string.Empty;

        public string RunId { get; set; } = string.Empty;

        public string? MessageCoRelationId { get; set; }

        public string? ProjectKey { get; set; }

        public string? UserId { get; set; }
    }
}
