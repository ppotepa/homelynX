using System.Net;

namespace TorrentBot.Plugins.Downloads;

/// <summary>
/// Decides whether a URL may be handed to yt-dlp. yt-dlp supports far more
/// extractors than a hard-coded provider list, but the bot must not become an
/// SSRF helper for localhost or private network addresses.
/// </summary>
public static class MediaUrlPolicy
{
    public static bool IsLikelyTorrentUrl(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        return uri.AbsolutePath.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase)
            || uri.AbsolutePath.Contains("/dl/", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Contains("jackett", StringComparison.OrdinalIgnoreCase)
            || uri.Query.Contains(".torrent", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsPublicHttpUrl(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrWhiteSpace(uri.Host)
            || !string.IsNullOrWhiteSpace(uri.UserInfo))
        {
            return false;
        }

        var host = uri.Host.TrimEnd('.');
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (IPAddress.TryParse(host, out var address))
            return !IsPrivateOrReserved(address);

        return true;
    }

    private static bool IsPrivateOrReserved(IPAddress address)
    {
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
            return true;

        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            return bytes[0] == 10
                || bytes[0] == 127
                || bytes[0] == 169 && bytes[1] == 254
                || bytes[0] == 172 && bytes[1] is >= 16 and <= 31
                || bytes[0] == 192 && bytes[1] == 168
                || bytes[0] == 0
                || bytes[0] >= 224;
        }

        var text = address.ToString();
        return text.Equals("::1", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("fc", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("fd", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("fe8", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("fe9", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("fea", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("feb", StringComparison.OrdinalIgnoreCase);
    }
}
