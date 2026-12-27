using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace Utility.DomainService.Shared.Utilities
{
    /// <summary>
    /// Keeps outbound requests built from caller-supplied URLs on the public internet.
    /// </summary>
    /// <remarks>
    /// Checking the URL's host string is not enough: a public-looking name can resolve to
    /// <c>10.x</c>, <c>127.0.0.1</c> or the cloud metadata address <c>169.254.169.254</c>, which would
    /// let a caller reach cluster-internal services through the Worker (SSRF).
    /// <see cref="ConnectAsync"/> runs after DNS resolution, on every connection the handler opens
    /// (redirects included), and refuses the connection unless every resolved address is public.
    /// </remarks>
    public static class PublicNetwork
    {
        /// <summary>Largest resource <see cref="FetchAsync"/> will download.</summary>
        public const int MaxResourceBytes = 10 * 1024 * 1024;

        // One client for the process, so connections are pooled; every new connection, redirects
        // included, still goes through ConnectAsync. Static rather than a named factory client
        // because the Subscription module builds the PDF engines without this module's registrations.
        private static readonly HttpClient ResourceClient = new(new SocketsHttpHandler
        {
            ConnectCallback = ConnectAsync,
            UseProxy = false,
            MaxAutomaticRedirections = 5,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        })
        {
            Timeout = TimeSpan.FromSeconds(10),
            MaxResponseContentBufferSize = MaxResourceBytes
        };

        /// <summary>
        /// Downloads an http(s) resource that caller-supplied content refers to, so a renderer never
        /// opens the connection itself. Null when <paramref name="location"/> is not an http(s) URL, the host is not public, or
        /// the download fails, times out or exceeds <see cref="MaxResourceBytes"/>.
        /// </summary>
        public static async Task<PublicResource?> FetchAsync(string? location, CancellationToken cancellationToken)
        {
            if (!Uri.TryCreate(location, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                return null;
            }

            try
            {
                using var response = await ResourceClient.GetAsync(uri, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    return null;
                }

                var body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                return new PublicResource(body, response.Content.Headers.ContentType?.ToString());
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                return null;
            }
        }

        /// <summary>
        /// False for loopback, private, link-local and every other range that is not routable on the
        /// public internet, and for Azure's internal WireServer address. Same ranges as
        /// Payment's <c>SafeHttpsUrl</c>; Payment references no other module, so it keeps its own copy.
        /// </summary>
        public static bool IsPublic(IPAddress address)
        {
            ArgumentNullException.ThrowIfNull(address);

            if (address.IsIPv4MappedToIPv6)
            {
                address = address.MapToIPv4();
            }

            var bytes = address.GetAddressBytes();

            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                // Only 2000::/3 is internet space. Inside it, Teredo and 6to4 can wrap a private IPv4
                // address, and 2001:db8::/32 is documentation.
                return (bytes[0] & 0xE0) == 0x20 &&
                       !address.IsIPv6Teredo &&
                       bytes is not [0x20, 0x02, ..] and not [0x20, 0x01, 0x0D, 0xB8, ..];
            }

            return bytes switch
            {
                [0 or 10 or 127, ..] => false,
                [100, >= 64 and <= 127, ..] => false,       // carrier-grade NAT, used inside some clouds
                [168, 63, 129, 16] => false,                // Azure WireServer: public range, internal service
                [169, 254, ..] => false,                    // link-local, cloud metadata
                [172, >= 16 and <= 31, ..] => false,
                [192, 168, ..] => false,
                [192, 0, 0 or 2, _] => false,               // protocol assignments, documentation
                [198, 18 or 19, ..] => false,               // benchmarking
                [198, 51, 100, _] or [203, 0, 113, _] => false, // documentation
                [>= 224, ..] => false,                      // multicast, reserved, broadcast
                _ => true
            };
        }

        /// <summary>
        /// A <see cref="SocketsHttpHandler.ConnectCallback"/> that connects only when every address
        /// the host resolves to is public. A host that mixes public and private answers is refused
        /// outright, since that is how DNS-rebinding attempts usually look.
        /// </summary>
        public static async ValueTask<Stream> ConnectAsync(
            SocketsHttpConnectionContext context,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(context);

            var host = context.DnsEndPoint.Host;
            var addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);

            if (addresses.Length == 0 || !addresses.All(IsPublic))
            {
                throw new HttpRequestException($"Refusing to connect to '{host}': it does not resolve to a public address.");
            }

            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, cancellationToken).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    }

    /// <summary>A resource downloaded by <see cref="PublicNetwork.FetchAsync"/>.</summary>
    public sealed record PublicResource(byte[] Body, string? ContentType);
}
