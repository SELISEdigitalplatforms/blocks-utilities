namespace Utility.DomainService.PdfHashSigning.Signing
{
    /// <summary>Obtains an RFC 3161 timestamp token over a signature value.</summary>
    public interface ITimestampClient
    {
        Task<TimestampResult> RequestAsync(byte[] signatureValue, CancellationToken cancellationToken);
    }

    /// <summary>The DER-encoded token (a CMS ContentInfo) or why there is none.</summary>
    public sealed record TimestampResult(byte[]? Token, string? Error)
    {
        public bool Succeeded => Token != null;

        public static TimestampResult Granted(byte[] token) => new(token, null);

        public static TimestampResult Failed(string error) => new(null, error);
    }
}
