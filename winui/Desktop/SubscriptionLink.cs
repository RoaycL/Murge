using System.Text;

namespace Client;

// The protocol is deliberately limited to one action. Never treat query
// parameters as command-line arguments, a YAML payload, or activation flags.
internal sealed class SubscriptionLink
{
    internal const string Flag = "--open-subscription";
    internal const int MaxBytes = 8192;
    internal string Url { get; }
    internal string Origin { get; }
    internal string Name { get; }

    private SubscriptionLink(string url, Uri uri, string name)
    {
        Url = url;
        var host = uri.HostNameType == UriHostNameType.IPv6 ? $"[{uri.IdnHost}]" : uri.IdnHost;
        Origin = $"{uri.Scheme}://{host}" + (uri.IsDefaultPort ? "" : $":{uri.Port}");
        Name = name;
    }

    internal static SubscriptionLink? Parse(string input)
    {
        if (input.Length > MaxBytes || Encoding.UTF8.GetByteCount(input) > MaxBytes ||
            input.IndexOfAny(['#', '"', '\\']) >= 0 || input.Any(char.IsControl)) return null;
        var q = input.IndexOf('?');
        if (q <= 0 || !(input[..q].Equals("murge://install-config", StringComparison.OrdinalIgnoreCase) ||
                         input[..q].Equals("murge://install-config/", StringComparison.OrdinalIgnoreCase))) return null;
        string? url = null, name = null;
        foreach (var pair in input[(q + 1)..].Split('&'))
        {
            var equal = pair.IndexOf('=');
            if (equal <= 0) return null;
            var raw = pair[(equal + 1)..];
            for (int i = 0; i < raw.Length; ++i)
                if (raw[i] == '%' && (i + 2 >= raw.Length || !Uri.IsHexDigit(raw[++i]) || !Uri.IsHexDigit(raw[++i])))
                    return null;
            var value = Uri.UnescapeDataString(raw.Replace('+', ' '));
            if (value.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format)) return null;
            switch (pair[..equal])
            {
                case "url" when url == null: url = value; break;
                case "name" when name == null && value.Length <= 256 && !value.Contains("://"): name = value.Trim(); break;
                default: return null;
            }
        }
        if (url == null || Encoding.UTF8.GetByteCount(url) > 2048 || url.Any(char.IsWhiteSpace) ||
            url.IndexOfAny(['#', '"', '\\']) >= 0 || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0 || uri.IsLoopback ||
            !uri.IsWellFormedOriginalString() || uri.HostNameType is UriHostNameType.Unknown or UriHostNameType.Basic)
            return null;
        // Use the same normalized ASCII authority for the prompt and download.
        try
        {
            var normalized = new UriBuilder(uri) { Host = uri.IdnHost }.Uri;
            if (Encoding.UTF8.GetByteCount(normalized.AbsoluteUri) > 2048) return null;
            return new SubscriptionLink(normalized.AbsoluteUri, normalized, name ?? "");
        }
        catch (UriFormatException) { return null; }
    }
}
