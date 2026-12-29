using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;

namespace Client.Views;

// Import only declarative settings. Never run wg-quick hooks, contact a peer,
// or echo a line that may contain private key material.
internal static class WireGuardFile
{
    internal static JsonObject? Read(string text, string name)
    {
        if (!text.Contains("[Interface]", StringComparison.OrdinalIgnoreCase) &&
            !text.Contains("[WireGuard", StringComparison.OrdinalIgnoreCase)) return null;
        var config = new JsonObject { ["name"] = string.IsNullOrWhiteSpace(name) ? "WireGuard" : name.Trim(),
            ["type"] = "wireguard", ["udp"] = true };
        var peers = new List<JsonObject>();
        var options = new JsonObject();
        bool started = false, surge = false;
        int lineNumber = 0;
        using var input = new StringReader(text.TrimStart('\uFEFF'));
        while (input.ReadLine() is { } raw)
        {
            lineNumber++;
            string line = Clean(raw);
            if (line.Length == 0) continue;
            if (!started)
            {
                surge = line.StartsWith("[WireGuard ", StringComparison.OrdinalIgnoreCase) && line.EndsWith(']');
                if (!surge && !line.Equals("[Interface]", StringComparison.OrdinalIgnoreCase)) return null;
                if (surge)
                {
                    var section = line[11..^1].Trim();
                    if (section.Length == 0) throw Error(lineNumber, L("缺少 WireGuard 名称。"));
                    config["name"] = section;
                }
                started = true;
                continue;
            }
            if (!surge && line.Equals("[Peer]", StringComparison.OrdinalIgnoreCase))
            {
                peers.Add(new JsonObject());
                continue;
            }
            try
            {
                var (key, value) = Field(line);
                if (surge && key == "peer")
                {
                    var groups = value.StartsWith('(') ? Split(value) : [value];
                    foreach (var group in groups)
                    {
                        var peer = new JsonObject();
                        var fields = group.StartsWith('(') && group.EndsWith(')') ? group[1..^1] : group;
                        foreach (var field in Split(fields))
                        {
                            var (k, v) = Field(field);
                            Peer(peer, k, v);
                        }
                        peers.Add(peer);
                    }
                }
                else if (!surge && peers.Count > 0) Peer(peers[^1], key, value);
                else switch (key)
                {
                    case "privatekey": Add(config, "private-key", value); break;
                    case "address" or "selfip" or "selfipv6":
                        foreach (var ip in List(value)) Add(config, Address(ip) ? "ipv6" : "ip", ip);
                        break;
                    case "dns" or "dnsserver":
                        foreach (var ip in List(value))
                        {
                            if (!IPAddress.TryParse(ip, out _) || ip.Contains('/'))
                                throw new InvalidOperationException(L("DNS 仅支持 IP 地址，请移除搜索域。"));
                            (config["dns"] ??= new JsonArray()).AsArray().Add(ip);
                        }
                        config["remote-dns-resolve"] = true;
                        break;
                    case "mtu": Add(config, "mtu", Number(value, 576, 9000)); break;
                    case "jc" or "jmin" or "jmax" or "s1" or "s2" or "s3" or "s4":
                        Add(options, key, Number(value)); break;
                    case "h1" or "h2" or "h3" or "h4" or "i1" or "i2" or "i3" or "i4" or "i5":
                        Add(options, key, value); break;
                    default: throw Unsupported();
                }
            }
            catch (InvalidOperationException error) { throw Error(lineNumber, error.Message); }
        }
        if (!started) return null;
        if (config["private-key"] == null) throw new InvalidOperationException(L("缺少 PrivateKey（本机私钥）"));
        if (config["ip"] == null && config["ipv6"] == null) throw new InvalidOperationException(L("缺少 Address（隧道内地址）"));
        if (peers.Count == 0 || peers.Any(p => p["public-key"] == null || p["server"] == null))
            throw new InvalidOperationException(L("每个 [Peer] 都需要 PublicKey 和 Endpoint。"));
        if (options.Count > 0) config["amnezia-wg-option"] = options;
        // The target format has only one keepalive for the entire interface.
        var times = peers.Select(p => p["persistent-keepalive"]?.GetValue<int>() ?? 0).Distinct().ToArray();
        if (times.Length != 1) throw new InvalidOperationException(L("多个 Peer 的 Keepalive 必须一致。"));
        if (times[0] > 0) config["persistent-keepalive"] = times[0];
        foreach (var peer in peers)
        {
            peer.Remove("persistent-keepalive");
            peer["allowed-ips"] ??= new JsonArray("0.0.0.0/0", "::/0");
        }
        if (peers.Count == 1)
            foreach (var (key, value) in peers[0]) config[key] = value?.DeepClone();
        else config["peers"] = new JsonArray(peers.ToArray());
        return config;
    }

    private static InvalidOperationException Error(int line, string message) => new(LF($"WireGuard 第 {line} 行：{message}"));
    private static InvalidOperationException Unsupported() => new(L("无法转换此 WireGuard 配置项，请检查字段或分段。"));

    private static void Add(JsonObject target, string key, JsonNode value)
    {
        if (target.ContainsKey(key)) throw new InvalidOperationException(L("WireGuard 字段重复，无法无损导入。"));
        target[key] = value;
    }

    private static int Number(string value, int min = 0, int max = int.MaxValue) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n >= min && n <= max
            ? n : throw new InvalidOperationException(LF($"请输入 {min} 到 {max} 之间的整数。"));

    private static bool Address(string token)
    {
        int slash = token.IndexOf('/');
        string address = slash < 0 ? token : token[..slash];
        if (!IPAddress.TryParse(address, out var ip) ||
            (ip.AddressFamily == AddressFamily.InterNetwork && address.Count(c => c == '.') != 3))
            throw new InvalidOperationException(L("请检查 WireGuard IP 地址和网段。"));
        bool v6 = ip.AddressFamily == AddressFamily.InterNetworkV6;
        if (slash >= 0) Number(token[(slash + 1)..], 0, v6 ? 128 : 32);
        return v6;
    }

    private static void Peer(JsonObject peer, string key, string value)
    {
        switch (key)
        {
            case "publickey": Add(peer, "public-key", value); break;
            case "presharedkey": Add(peer, "pre-shared-key", value); break;
            case "allowedips":
                foreach (var ip in List(value))
                {
                    Address(ip);
                    (peer["allowed-ips"] ??= new JsonArray()).AsArray().Add(ip);
                }
                break;
            case "endpoint":
                int colon = value.LastIndexOf(':');
                var host = colon > 0 ? value[..colon] : "";
                bool bracketed = host.StartsWith('[') && host.EndsWith(']');
                if (bracketed) host = host[1..^1];
                var kind = Uri.CheckHostName(host);
                if (kind == UriHostNameType.Unknown || bracketed != (kind == UriHostNameType.IPv6))
                    throw new InvalidOperationException(L("Endpoint 需要 主机:端口 或 [IPv6]:端口。"));
                Add(peer, "server", host);
                Add(peer, "port", Number(value[(colon + 1)..], 1, 65535));
                break;
            case "keepalive" or "persistentkeepalive":
                Add(peer, "persistent-keepalive", value.Equals("off", StringComparison.OrdinalIgnoreCase) ? 0 : Number(value, 0, 65535));
                break;
            case "reserved" or "clientid":
                var bytes = value.Trim('[', ']').Split(['/', ',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (bytes.Length == 3) Add(peer, "reserved", new JsonArray(bytes.Select(b => (JsonNode)Number(b, 0, 255)).ToArray()));
                else if (value.Length == 4 && Convert.TryFromBase64String(value, stackalloc byte[3], out int count) && count == 3)
                    Add(peer, "reserved", value);
                else throw new InvalidOperationException(L("Reserved 需要三个字节或对应的 Base64 值。"));
                break;
            default: throw Unsupported();
        }
    }

    private static string Clean(string raw)
    {
        var line = raw.Trim();
        if (line.StartsWith("//", StringComparison.Ordinal)) return "";
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] == '"') quoted = !quoted;
            if (!quoted && line[i] is '#' or ';' && (i == 0 || char.IsWhiteSpace(line[i - 1]))) return line[..i].TrimEnd();
        }
        return line;
    }

    private static (string, string) Field(string text)
    {
        int eq = text.IndexOf('=');
        if (eq < 1) throw Unsupported();
        var key = text[..eq].Trim().ToLowerInvariant().Replace("-", "");
        var value = text[(eq + 1)..].Trim();
        if (value.StartsWith('"') && value.EndsWith('"') && value.Length >= 2) value = value[1..^1].Trim();
        if (value.Length == 0) throw new InvalidOperationException(L("WireGuard 配置项不能为空。"));
        return (key, value);
    }

    private static string[] List(string text)
    {
        var values = text.Split(',', StringSplitOptions.TrimEntries);
        if (values.Any(string.IsNullOrEmpty)) throw Unsupported();
        return values;
    }

    // Surge allows several peers on one line and quoted comma-separated IPs.
    private static IEnumerable<string> Split(string text)
    {
        int start = 0, depth = 0;
        bool quoted = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '"') quoted = !quoted;
            if (quoted) continue;
            if (c is '(' or '[') depth++;
            if (c is ')' or ']' && --depth < 0) throw Unsupported();
            if (c != ',' || depth != 0) continue;
            yield return text[start..i].Trim();
            start = i + 1;
        }
        if (quoted || depth != 0) throw Unsupported();
        yield return text[start..].Trim();
    }

    internal static void Check()
    {
        const string sample = "[Interface]\nPrivateKey = sample==\nAddress=10.1.0.2/24, fd00::2/128\n" +
            "DNS=192.0.2.2, 2001:db8::1\nJc=3\nH1=1234\n[Peer]\nPublicKey=public\nEndpoint=[2001:db8::3]:51820\n";
        var one = Read(sample + "Reserved = [1, 2, 3] # note", "Office")!;
        if (one["private-key"]?.ToString() != "sample==" || one["server"]?.ToString() != "2001:db8::3" ||
            one["dns"]?.AsArray().Count != 2 || one["reserved"]?[2]?.GetValue<int>() != 3 ||
            one["amnezia-wg-option"]?["h1"]?.GetValue<string>() != "1234" || one["allowed-ips"]?.AsArray().Count != 2)
            throw new InvalidOperationException("WireGuard single-peer conversion lost fields.");
        var multi = Read("[WireGuard Example]\r\nprivate-key=sample\r\nself-ip=10.0.0.1\r\n" +
            "peer = (public-key=a, endpoint=one.example:1234, allowed-ips=\"10.0.0.0/8, fd00::/8\", client-id=83/12/235)," +
            " (public-key=b, endpoint=two.example:443, allowed-ips=192.0.2.0/24)", "")!;
        if (multi["name"]?.ToString() != "Example" || multi["peers"]?[0]?["allowed-ips"]?.AsArray().Count != 2 ||
            multi["peers"]?[1]?["port"]?.GetValue<int>() != 443 || Read("proxies: []", "") != null)
            throw new InvalidOperationException("Surge peer sections were merged or detected incorrectly.");
        foreach (var invalid in new[] { "[Peer]\nPublicKey=sample", "[Peer]\nPublicKey=b\nEndpoint=bad:65536", "Unknown=sample" })
        {
            try { Read(sample + invalid, ""); }
            catch (InvalidOperationException e) when (!e.Message.Contains("sample", StringComparison.Ordinal)) { continue; }
            throw new InvalidOperationException("Imported part of an invalid WireGuard file.");
        }
    }
}
