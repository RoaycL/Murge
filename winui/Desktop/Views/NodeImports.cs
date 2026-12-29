using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Client.Views;

// Parse pasted node data locally. No network requests, no input in exceptions.
internal static class NodeImports
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static JsonArray? ParseLines(string text)
    {
        static bool Token(string value) => value.Length > 0 && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
        static bool Link(string line) => line.IndexOf("://", StringComparison.Ordinal) is > 0 and var i && Token(line[..i]);
        static bool Surge(string line)
        {
            int eq = line.IndexOf('=');
            int comma = line.IndexOf(',');
            return eq > 0 && comma > eq && Token(line[(eq + 1)..comma].Trim());
        }

        static (string Text, int Line)[] Lines(string input) => input.TrimStart('\ufeff').ReplaceLineEndings("\n").Split('\n')
            .Select((s, index) => (Text: s.Trim(), Line: index + 1))
            .Where(x => x.Text.Length > 0 && x.Text[0] is not ('#' or ';') && !x.Text.StartsWith("//", StringComparison.Ordinal)
                && !(x.Text.StartsWith('[') && x.Text.EndsWith(']'))).ToArray();

        var lines = Lines(text);
        if (!lines.Any(x => Link(x.Text) || Surge(x.Text)))
        {
            // A subscription file can wrap the base64 string over several lines.
            // Decode only once. Other formats belong to the YAML / JSON reader.
            if (lines.Length == 0 || lines.Any(x => x.Text.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('+' or '/' or '-' or '_' or '='))))
                return null;
            var decoded = Decode(string.Concat(lines.Select(x => x.Text)));
            if (decoded == null) return null;
            lines = Lines(decoded);
            if (!lines.Any(x => Link(x.Text) || Surge(x.Text))) return null;
        }

        var nodes = new JsonArray();
        foreach (var (line, number) in lines)
        {
            try
            {
                nodes.Add(Link(line) ? ShareLink(line) : Surge(line) ? SurgeLine(line)
                    : throw new InvalidDataException(L("请勿混合粘贴节点行和其他配置。")));
            }
            catch (Exception error) when (error is InvalidDataException or FormatException or OverflowException or JsonException or ArgumentException or InvalidOperationException)
            {
                var reason = error is InvalidDataException ? error.Message : L("请检查分享链接、Base64 编码或 Surge 节点格式。");
                throw new InvalidOperationException(LF($"第 {number} 行节点导入失败。{reason}"));
            }
        }
        return nodes;
    }

    private static string? Decode(string value)
    {
        var normalized = value.Replace('-', '+').Replace('_', '/');
        normalized += new string('=', (4 - normalized.Length % 4) % 4);
        try { return Utf8.GetString(Convert.FromBase64String(normalized)); }
        catch (Exception error) when (error is FormatException or DecoderFallbackException) { return null; }
    }

    private static InvalidDataException Unsupported() => new(L("不支持此节点类型或传输方式。"));
    private static InvalidDataException AddressError() => new(L("请检查节点地址，端口应为 1 至 65535 的整数。"));

    private static string Required(string? value) => !string.IsNullOrWhiteSpace(value)
        ? value : throw new InvalidDataException(L("缺少节点必需的身份或认证参数。"));

    private static JsonObject Node(string name, string type, string server, int port)
    {
        server = server.Trim().Trim('[', ']');
        if (port is < 1 or > 65535 || Uri.CheckHostName(server) == UriHostNameType.Unknown) throw AddressError();
        return new JsonObject { ["name"] = name, ["type"] = type, ["server"] = server, ["port"] = port };
    }

    private static int Number(string? text, int fallback = 0) => string.IsNullOrEmpty(text)
        ? fallback : int.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);

    private static void Set(JsonObject node, string key, string? value)
    {
        if (!string.IsNullOrEmpty(value)) node[key] = value;
    }

    private static void SetList(JsonObject node, string key, string? value, string? fallback = null)
    {
        var items = (value ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (items.Length > 0) node[key] = new JsonArray(items.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());
        else if (fallback != null) node[key] = new JsonArray(JsonValue.Create(fallback));
    }

    private static bool Yes(string? value) => value == "1" || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    private static void Transport(JsonObject node, Func<string, string?> get, string sniKey)
    {
        string? path = get("path"), host = get("host");
        var network = get("type") ?? get("net") ?? "tcp";
        switch (network)
        {
            case "ws" or "httpupgrade":
                node["network"] = "ws";
                var ws = new JsonObject { ["path"] = string.IsNullOrEmpty(path) ? "/" : path };
                if (!string.IsNullOrEmpty(host)) ws["headers"] = new JsonObject { ["Host"] = host };
                if (network == "httpupgrade") ws["v2ray-http-upgrade"] = true;
                node["ws-opts"] = ws;
                break;
            case "grpc":
                node["network"] = network;
                node["grpc-opts"] = new JsonObject { ["grpc-service-name"] = get("serviceName") ?? path ?? "" };
                break;
            case "h2":
                node["network"] = network;
                var h2 = new JsonObject();
                Set(h2, "path", path);
                SetList(h2, "host", host);
                node["h2-opts"] = h2;
                break;
            case "http":
            case "tcp" when get("headerType") == "http":
                node["network"] = "http";
                var http = new JsonObject();
                SetList(http, "path", path);
                var headers = new JsonObject();
                SetList(headers, "Host", host);
                if (headers.Count > 0) http["headers"] = headers;
                node["http-opts"] = http;
                break;
            case "tcp" or "": break;
            default: throw Unsupported();
        }
        Set(node, sniKey, get("sni") ?? get("peer"));
        SetList(node, "alpn", get("alpn"));
        Set(node, "client-fingerprint", get("fp"));
        if (Yes(get("allowInsecure")) || Yes(get("insecure"))) node["skip-cert-verify"] = true;
        if (get("pbk") is { Length: > 0 } key)
        {
            var options = new JsonObject { ["public-key"] = key };
            Set(options, "short-id", get("sid"));
            node["reality-opts"] = options;
        }
    }

    private static JsonObject Vmess(string body)
    {
        using var doc = JsonDocument.Parse(Decode(body) ?? throw new FormatException());
        string? Read(string key) => doc.RootElement.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null
            ? value.ToString() : null;
        var node = Node(Read("ps") is { Length: > 0 } name ? name : "VMess", "vmess", Read("add") ?? "", Number(Read("port")));
        node["uuid"] = Required(Read("id"));
        node["alterId"] = Number(Read("aid"));
        node["cipher"] = Read("scy") is { Length: > 0 } cipher ? cipher : "auto";
        node["udp"] = true;
        Transport(node, key => Read(key switch { "type" => "net", "headerType" => "type", _ => key }), "servername");
        if (Read("tls") == "tls")
        {
            node["tls"] = true;
            if (node["servername"] == null && Read("net") != "ws") Set(node, "servername", Read("host"));
        }
        return node;
    }

    private static JsonObject Obfs(string mode, string? host)
    {
        var options = new JsonObject { ["mode"] = mode };
        Set(options, "host", host);
        return options;
    }

    private static void Plugin(JsonObject node, string text)
    {
        var parts = text.Split(';');
        var options = new Dictionary<string, string>();
        foreach (var part in parts.Skip(1))
        {
            var pair = part.Split('=', 2);
            options[pair[0]] = pair.ElementAtOrDefault(1) ?? "";
        }
        string? Get(string key) => options.GetValueOrDefault(key);
        switch (parts[0])
        {
            case "obfs-local" or "simple-obfs":
                node["plugin"] = "obfs";
                node["plugin-opts"] = Obfs(Get("obfs") ?? "http", Get("obfs-host"));
                break;
            case "v2ray-plugin":
                node["plugin"] = parts[0];
                var ws = Obfs(Get("mode") ?? "websocket", Get("host"));
                Set(ws, "path", Get("path"));
                if (options.ContainsKey("tls")) ws["tls"] = true;
                node["plugin-opts"] = ws;
                break;
            case "shadow-tls":
                node["plugin"] = parts[0];
                node["plugin-opts"] = new JsonObject { ["host"] = Get("host") ?? "", ["password"] = Get("password") ?? "",
                    ["version"] = Number(Get("version"), 3) };
                break;
            default: throw Unsupported();
        }
    }

    private static JsonObject ShareLink(string line)
    {
        var colon = line.IndexOf(':');
        var scheme = line[..colon].ToLowerInvariant();
        var parts = line[(colon + 3)..].Split('#', 2);
        var split = parts[0].Split('?', 2);
        var body = split[0];
        if (scheme == "vmess") return Vmess(Uri.UnescapeDataString(body));
        var label = Uri.UnescapeDataString(parts.ElementAtOrDefault(1) ?? "").Trim();
        var (type, fallback, defaultPort) = scheme switch
        {
            "ss" => ("ss", "Shadowsocks", -1),
            "vless" => ("vless", "VLESS", -1),
            "trojan" => ("trojan", "Trojan", 443),
            "hysteria2" or "hy2" => ("hysteria2", "Hysteria 2", 443),
            "tuic" => ("tuic", "TUIC", -1),
            "anytls" => ("anytls", "AnyTLS", 443),
            "socks" or "socks5" or "socks5-tls" => ("socks5", "SOCKS5", scheme == "socks5-tls" ? 443 : 1080),
            "http" or "https" => ("http", scheme.ToUpperInvariant(), scheme == "https" ? 443 : 80),
            _ => throw Unsupported()
        };
        // Split before URL decoding; escaped colons and @ can be part of a password.
        bool legacy = scheme == "ss" && !body.Contains('@');
        if (legacy) body = Decode(Uri.UnescapeDataString(body)) ?? throw new FormatException();
        var at = body.LastIndexOf('@');
        var authority = body[(at + 1)..];
        if (type == "http" && (authority.TrimEnd('/').Contains('/') || split.Length > 1))
            throw new InvalidDataException(L("请粘贴节点内容，不能导入订阅网址。"));
        if (!Uri.TryCreate("node://" + authority, UriKind.Absolute, out var uri)
            || uri.AbsolutePath is not ("" or "/") || authority.TrimEnd('/').EndsWith(':')) throw AddressError();
        var node = Node(label.Length == 0 ? fallback : label, type, uri.Host, uri.Port < 0 ? defaultPort : uri.Port);
        var auth = at < 0 ? "" : body[..at];
        var pair = auth.Split(':', 2);
        string UserPart(string value) => legacy ? value : Uri.UnescapeDataString(value);
        string user = UserPart(pair[0]), pass = UserPart(pair.ElementAtOrDefault(1) ?? "");
        var query = new Dictionary<string, string>();
        if (split.Length > 1)
            foreach (var item in split[1].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = item.Replace('+', ' ').Split('=', 2);
                query.TryAdd(Uri.UnescapeDataString(kv[0]), Uri.UnescapeDataString(kv.ElementAtOrDefault(1) ?? ""));
            }
        string? Get(string key) => query.GetValueOrDefault(key);
        switch (type)
        {
            case "ss":
                if (pair.Length == 1)
                {
                    var decoded = (user.Contains(':') ? user : Decode(user))?.Split(':', 2);
                    if (decoded is not [var method, var password]) throw new FormatException();
                    (user, pass) = (method, password);
                }
                node["cipher"] = Required(user);
                node["password"] = Required(pass);
                node["udp"] = true;
                if (Get("plugin") is { Length: > 0 } plugin) Plugin(node, plugin);
                break;
            case "vless":
                node["uuid"] = Required(user);
                node["udp"] = true;
                if (Get("security") is "tls" or "reality") node["tls"] = true;
                Set(node, "flow", Get("flow"));
                if (Get("encryption") != "none") Set(node, "encryption", Get("encryption"));
                Transport(node, Get, "servername");
                break;
            case "trojan":
                node["password"] = Required(UserPart(auth));
                node["udp"] = true;
                Transport(node, Get, "sni");
                break;
            case "hysteria2":
                node["password"] = Required(UserPart(auth));
                Set(node, "ports", Get("mport"));
                Set(node, "sni", Get("sni"));
                Set(node, "obfs", Get("obfs"));
                Set(node, "obfs-password", Get("obfs-password"));
                SetList(node, "alpn", Get("alpn"));
                Set(node, "fingerprint", Get("pinSHA256"));
                if (Yes(Get("insecure"))) node["skip-cert-verify"] = true;
                break;
            case "tuic":
                node["uuid"] = Required(user);
                node["password"] = Required(pass);
                SetList(node, "alpn", Get("alpn"), "h3");
                Set(node, "sni", Get("sni"));
                Set(node, "congestion-controller", Get("congestion_control"));
                Set(node, "udp-relay-mode", Get("udp_relay_mode"));
                if (Yes(Get("allow_insecure")) || Yes(Get("insecure"))) node["skip-cert-verify"] = true;
                if (Yes(Get("disable_sni"))) node["disable-sni"] = true;
                break;
            case "anytls":
                node["password"] = Required(UserPart(auth));
                node["udp"] = true;
                Set(node, "sni", Get("sni"));
                Set(node, "client-fingerprint", Get("fp"));
                if (Yes(Get("insecure")) || Yes(Get("allowInsecure"))) node["skip-cert-verify"] = true;
                break;
            case "http" or "socks5":
                if (user.Length > 0 && pair.Length == 1 && Decode(user)?.Split(':', 2) is [var username, var secret])
                    (user, pass) = (username, secret);
                Set(node, "username", user);
                Set(node, "password", pass);
                if (scheme is "https" or "socks5-tls") node["tls"] = true;
                if (type == "socks5") node["udp"] = true;
                break;
        }
        return node;
    }

    // Surge permits commas and '=' in quoted positional fields and values.
    private static IEnumerable<string> SplitFields(string source)
    {
        bool quoted = false;
        int start = 0;
        for (int i = 0; i < source.Length; i++)
        {
            if (source[i] == '"') quoted = !quoted;
            if (source[i] != ',' || quoted) continue;
            yield return source[start..i].Trim();
            start = i + 1;
        }
        if (quoted) throw new FormatException();
        yield return source[start..].Trim();
    }

    private static JsonObject SurgeLine(string line)
    {
        int index = line.IndexOf('=');
        var name = line[..index].Trim();
        var fields = SplitFields(line[(index + 1)..]).ToArray();
        string kind = fields[0].ToLowerInvariant();
        var positional = new List<string>();
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        static string Value(string text) => text.Length >= 2 && text[0] == '"' && text[^1] == '"' ? text[1..^1] : text;
        foreach (var field in fields.Skip(1))
        {
            int eq = field.IndexOf('=');
            if (eq > 0 && !field.StartsWith('"')) options[field[..eq].Trim()] = Value(field[(eq + 1)..].Trim());
            else positional.Add(Value(field));
        }
        string? Get(string key) => options.GetValueOrDefault(key);
        if (positional.Count < 2) throw AddressError();
        var node = Node(name, kind, positional[0], Number(positional[1]));
        switch (kind)
        {
            case "http" or "https" or "socks5" or "socks5-tls":
                node["type"] = kind.StartsWith("socks5", StringComparison.Ordinal) ? "socks5" : "http";
                Set(node, "username", positional.ElementAtOrDefault(2) ?? Get("username"));
                Set(node, "password", positional.ElementAtOrDefault(3) ?? Get("password"));
                if (kind is "https" or "socks5-tls") node["tls"] = true;
                if (kind is "socks5" or "socks5-tls") node["udp"] = true;
                break;
            case "ss" or "shadowsocks":
                node["type"] = "ss";
                node["cipher"] = Get("encrypt-method") ?? "aes-128-gcm";
                node["password"] = Required(Get("password"));
                if (Get("obfs") is { Length: > 0 } mode)
                {
                    node["plugin"] = "obfs";
                    node["plugin-opts"] = Obfs(mode, Get("obfs-host"));
                }
                node["udp"] = Yes(Get("udp-relay") ?? "true");
                break;
            case "snell":
                node["psk"] = Required(Get("psk"));
                int version = Number(Get("version"), 1);
                if (version is < 1 or > 3) throw new InvalidDataException(L("Snell 仅支持版本 1 至 3。"));
                node["version"] = version;
                if (version == 3) node["udp"] = true;
                if (Get("obfs") is { Length: > 0 } obfs) node["obfs-opts"] = Obfs(obfs, Get("obfs-host"));
                break;
            case "vmess":
                node["uuid"] = Required(Get("username"));
                node["alterId"] = Yes(Get("vmess-aead") ?? "true") ? 0 : 1;
                node["cipher"] = Get("encryption") ?? "auto";
                if (Yes(Get("tls"))) node["tls"] = true;
                node["udp"] = true;
                break;
            case "trojan" or "anytls":
                node["password"] = Required(Get("password"));
                node["udp"] = true;
                break;
            case "tuic" or "tuic-v5":
                node["type"] = "tuic";
                node["uuid"] = Get("uuid") ?? "";
                node["password"] = Required(Get("password") ?? Get("token"));
                SetList(node, "alpn", Get("alpn"), "h3");
                break;
            case "hysteria2":
                node["password"] = Required(Get("password"));
                if (Get("download-bandwidth") is { Length: > 0 } bandwidth) node["down"] = bandwidth + " Mbps";
                Set(node, "ports", Get("port-hopping")?.Replace(';', ','));
                if (Get("port-hopping-interval") is { Length: > 0 } interval) node["hop-interval"] = Number(interval);
                break;
            default: throw Unsupported();
        }
        if (kind is "https" or "socks5-tls" or "vmess" or "trojan" or "tuic" or "tuic-v5" or "hysteria2" or "anytls")
        {
            if (kind != "socks5-tls" && Get("sni") != "off") Set(node, kind == "vmess" ? "servername" : "sni", Get("sni"));
            if (Yes(Get("skip-cert-verify"))) node["skip-cert-verify"] = true;
            Set(node, "fingerprint", Get("server-cert-fingerprint-sha256"));
        }
        if (kind is "vmess" or "trojan" && Yes(Get("ws")))
        {
            var ws = new JsonObject { ["path"] = Get("ws-path") is { Length: > 0 } path ? path : "/" };
            var headers = new JsonObject();
            foreach (var header in (Get("ws-headers") ?? "").Split('|'))
            {
                int colon = header.IndexOf(':');
                if (colon > 0) headers[header[..colon].Trim()] = header[(colon + 1)..].Trim();
            }
            if (headers.Count != 0) ws["headers"] = headers;
            node["network"] = "ws";
            node["ws-opts"] = ws;
        }
        if (Yes(Get("tfo"))) node["tfo"] = true;
        Set(node, "interface-name", Get("interface"));
        Set(node, "dialer-proxy", Get("underlying-proxy"));
        if (Get("ip-version") is { Length: > 0 } ip)
            node["ip-version"] = ip switch
            {
                "v4" or "v4-only" => "ipv4", "v6" or "v6-only" => "ipv6",
                "prefer-v4" => "ipv4-prefer", "prefer-v6" => "ipv6-prefer", _ => "dual"
            };
        return node;
    }

    internal static void Check()
    {
        static string Encode(string value) => Convert.ToBase64String(Utf8.GetBytes(value))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        static JsonNode One(string text) => ParseLines(text) is { Count: 1 } pair && pair[0] != null
            ? pair[0]! : throw new InvalidOperationException("Node import did not return one node.");
        var ss = One($"ss://{Encode("aes-128-gcm:a:b")}@[2001:db8::1]:8443?plugin=obfs-local%3Bobfs%3Dhttp#%E6%B5%8B%E8%AF%95");
        var legacy = One("ss://" + Encode("aes-128-gcm:a:b@example.test:8443"));
        if (ss["password"]?.ToString() != "a:b" || ss["server"]?.ToString() != "2001:db8::1" ||
            ss["name"]?.ToString() != "测试" || ss["plugin-opts"]?["mode"]?.ToString() != "http" ||
            legacy["password"]?.ToString() != "a:b" || legacy["port"]?.GetValue<int>() != 8443)
            throw new InvalidOperationException("Shadowsocks fields were not preserved.");
        var vm = Encode("""{"add":"test.example","port":"443","id":"id","net":"ws","path":"/socket","tls":"tls"}""");
        var nodes = ParseLines(Encode($"vmess://{vm}\nvless://id@test.example:8443?type=grpc&serviceName=app"));
        if (nodes?.Count != 2 || nodes[0]?["ws-opts"]?["path"]?.ToString() != "/socket" ||
            nodes[1]?["grpc-opts"]?["grpc-service-name"]?.ToString() != "app")
            throw new InvalidOperationException("Subscription transport fields were not preserved.");
        var surge = One("[Proxy]\nSample = https, test.example, 443, user, \"abc,=123\", ip-version=prefer-v6");
        if (surge["password"]?.ToString() != "abc,=123" || surge["ip-version"]?.ToString() != "ipv6-prefer" ||
            ParseLines("proxies:\n  - {name: A, type: direct}") != null)
            throw new InvalidOperationException("Surge quoting or YAML fallback failed.");
        foreach (var bad in new[] { "ss://hidden", "https://test.example/sub?key=hidden", "hidden = snell,test.example,80,psk=a,version=4",
            "http://test.example\nsocks://hidden@test.example:65536", "vmess://hidden", "http://test.example\nhidden" })
        {
            try { ParseLines(bad); }
            catch (InvalidOperationException error) when (!error.Message.Contains("hidden", StringComparison.Ordinal)) { continue; }
            throw new InvalidOperationException("Invalid node data was accepted or echoed.");
        }
    }
}
