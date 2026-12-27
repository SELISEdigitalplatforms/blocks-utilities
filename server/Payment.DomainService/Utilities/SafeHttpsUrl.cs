using System.Net;
using System.Net.Sockets;

namespace Payment.DomainService.Utilities;

/// <summary>
/// Shared transport-safety gate for every outbound payment URL. Rejects non-HTTPS schemes,
/// embedded credentials, loopback and private address space, so that no per-provider
/// allowlist can accidentally admit an SSRF target. Provider allowlists narrow this further;
/// none of them may bypass it.
/// </summary>
public static class SafeHttpsUrl
{
    public static bool TryParse(string? value, out Uri uri)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out uri!) ||
            !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            uri.IsLoopback)
        {
            return false;
        }

        return !IPAddress.TryParse(uri.Host, out var address) || IsPublic(address);
    }

    private static bool IsPublic(IPAddress address)
    {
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
}
