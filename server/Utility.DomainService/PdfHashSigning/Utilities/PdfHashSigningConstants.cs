using Blocks.Genesis;
using Utility.DomainService.Messaging;

namespace Utility.DomainService.PdfHashSigning.Utilities
{
    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
    public static class PdfHashSigningConstants
    {
        public const string SignPdfHashesQueue = "blocks_pdf_hash_signing_listener";

        /// <summary>
        /// Must be spread into <c>GetCombinedMessageConfiguration</c> in <c>Worker/Program.cs</c>
        /// (both bus branches), as the other PDF constants classes note. Only the Worker listens;
        /// the Api publishes without subscribing.
        /// </summary>
        public static MessageConfiguration GetMessageConfiguration(string messageConnectionString) =>
            MessageConfigurationHelper.GetMessageConfiguration(messageConnectionString, SignPdfHashesQueue);
    }
}
