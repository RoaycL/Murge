using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System.Text.Json.Nodes;
using static Client.Views.LocalForms;

namespace Client.Views;

internal sealed partial class LocalNodesPage
{
    internal static (string Id, string Label)[] NodeProtocols() =>
    [
        ("http", "HTTP"), ("https", "HTTPS"), ("socks5", "SOCKS5"), ("socks5-tls", "SOCKS5-TLS"),
        ("ssh", "SSH"), ("snell", "Snell"), ("ss", "Shadowsocks"), ("vmess", "VMess"), ("vless", "VLESS"),
        ("trojan", "Trojan"), ("anytls", "AnyTLS"), ("tuic", "TUIC v5"), ("hysteria2", "Hysteria 2"),
        ("wireguard", "WireGuard"), ("tailscale", "Tailscale"), ("direct", L("绑定网络接口"))
    ];

    internal static async Task Node(FrameworkElement owner, JsonElement state, JsonElement item, string? start = null)
    {
        if (owner.XamlRoot == null) return;
        var editor = new NodeEditor(state, item);
        if (!await editor.ShowAsync(start)) return;
        if (owner.IsLoaded) await Ui.Window.RefreshAsync();
        await LocalStore.Feedback(editor.Warning);
    }

    private sealed class NodeEditor
    {
        private readonly JsonElement item;
        private readonly string profile;
        private readonly string[] groups;
        private readonly string[] targets;
        private readonly HashSet<string> taken;
        private readonly List<string> membership;
        private readonly Button formTab, textTab;
        private readonly AppDialog dialog;
        private readonly ScrollViewer scroll = ScrollContent(new Grid(), double.PositiveInfinity);
        private readonly TextBox source = Field("", "", 13);
        private readonly TextBlock note = Label("", true);
        private readonly List<Action> conditions = [];
        private bool tailnet, textMode, busy;
        private JsonObject config = new();
        private bool Creating => item.Str("id").Length == 0;
        internal string Warning { get; private set; } = "";

        internal NodeEditor(JsonElement state, JsonElement item)
        {
            this.item = item;
            profile = state.Get("profile").Str("id");
            tailnet = item.Bool("tailnetRules", true);
            groups = state.Get("groups").Rows().Select(g => g.Str("name")).Where(n => n.Length != 0).Distinct().ToArray();
            membership = Strings(item.Get("groups")).Distinct().ToList();
            targets = LocalStore.Targets(state).Where(n => n is not ("" or "DIRECT" or "REJECT" or "REJECT-DROP" or "PASS" or "COMPATIBLE")).Distinct().ToArray();
            taken = state.Get("settings").Get(Nodes).Rows().Where(n => n.Str("id") != item.Str("id"))
                .Select(n => n.Get("config").Str("name")).ToHashSet(StringComparer.Ordinal);
            scroll.SizeChanged += (_, args) => source.Height = Math.Max(220, args.NewSize.Height - 152);
            source.PlaceholderText = L("支持以下任一种内容，可以一次粘贴多个节点：\n· mihomo YAML（单个节点、列表或带 proxies: 的片段）\n· 分享链接：ss:// vmess:// vless:// trojan:// hysteria2:// tuic:// anytls://\n· Surge 代理行：香港 = snell, 1.2.3.4, 443, psk=xxx, version=3\n· WireGuard 配置（wg-quick .conf 或 Surge [WireGuard] 段落）");
            AutomationProperties.SetName(source, L("节点内容"));
            source.TextWrapping = TextWrapping.NoWrap;
            ScrollViewer.SetHorizontalScrollBarVisibility(source, ScrollBarVisibility.Auto);
            ScrollViewer.SetHorizontalScrollMode(source, ScrollMode.Enabled);

            formTab = Dashboard.Quiet(L("表单"), () => RunAsync(ShowFormAsync));
            textTab = Dashboard.Quiet(L("文本"), () => RunAsync(ShowTextAsync));
            var tabs = Dashboard.Columns(formTab, textTab);
            tabs.ColumnSpacing = 2;
            tabs.CornerRadius = new(7);
            tabs.Padding = new(2);
            tabs.Background = BrushFor("ButtonBackground");
            AutomationProperties.SetName(tabs, L("编辑方式"));
            foreach (var tab in new[] { formTab, textTab })
            {
                tab.MinWidth = 56;
                tab.MinHeight = 24;
                tab.FontSize = Ui.Scale(12);
                tab.Padding = new Thickness(10, 2, 10, 2);
                tab.HorizontalAlignment = HorizontalAlignment.Stretch;
            }
            note.MaxLines = 2;
            note.TextTrimming = TextTrimming.CharacterEllipsis;
            note.FontSize = Ui.Scale(12);
            var import = Creating ? ActionButton(L("从文件导入…"), () => RunAsync(ImportAsync)) : null;
            dialog = Ui.Dialog(Creating ? L("增加代理") : L("编辑代理"), scroll, L("完成"), 920);
            dialog.Panel.MaxHeight = 720;
            dialog.Panel.VerticalAlignment = VerticalAlignment.Stretch;
            dialog.CustomizeEditor(tabs, L("按协议填写，必填项留空会提示"), footerNote: note, beforeAccept: import);
            dialog.CanCancel = () => !busy;
            dialog.Apply = async () =>
            {
                bool saved = false;
                await RunAsync(async () => { await SaveAsync(); saved = true; });
                return saved;
            };
        }

        private static Brush BrushFor(string name) => (Brush)Application.Current.Resources[name];

        private void Message(string text = "", bool error = false)
        {
            note.Text = text;
            note.Foreground = BrushFor(error ? "SystemFillColorCriticalBrush" : "TextFillColorSecondaryBrush");
            ToolTipService.SetToolTip(note, text.Length == 0 ? null : text);
        }

        private async Task RunAsync(Func<Task> action)
        {
            if (busy) return;
            busy = true;
            Message();
            scroll.IsEnabled = dialog.Accept.IsEnabled = false;
            try { await action(); }
            catch (Exception error) { Message(error.Message, true); }
            finally { busy = false; scroll.IsEnabled = dialog.Accept.IsEnabled = true; }
        }

        internal async Task<bool> ShowAsync(string? start)
        {
            config = item.Get("config").ValueKind == JsonValueKind.Object
                ? LocalStore.Object(item.Get("config"))
                : NewConfig(start is null or "text" ? "ss" : start);
            if (item.Get("config").ValueKind != JsonValueKind.Object && start == "text") Display(true);
            else if (Protocol(config) == null || start == "text")
            {
                await ShowTextAsync();
                if (Protocol(config) == null) Message(NoForm(config));
            }
            else Display(false);
            return await dialog.ShowAsync();
        }

        private static string? Protocol(JsonObject node)
        {
            var kind = node["type"]?.ToString().ToLowerInvariant();
            if (kind == "wireguard" && node["peers"] is JsonArray) return null;
            if (kind == "shadowsocks") return "ss";
            if (kind == "http" && On(node, "tls")) return "https";
            if (kind == "socks5" && On(node, "tls")) return "socks5-tls";
            return NodeProtocols().Any(p => p.Id == kind) ? kind : null;
        }

        private static string NoForm(JsonObject node) => node["peers"] is JsonArray
            ? L("多 Peer 的 WireGuard 配置请直接编辑内容。") : LF($"{node["type"]} 的这份配置没有表单，请直接编辑内容");

        private static bool HasServer(string protocol) => protocol is not ("tailscale" or "direct");

        private static JsonObject NewConfig(string protocol, JsonObject? previous = null)
        {
            var node = new JsonObject
            {
                ["name"] = "",
                ["type"] = protocol switch { "https" => "http", "socks5-tls" => "socks5", _ => protocol }
            };
            if (protocol is "https" or "socks5-tls" or "vless") node["tls"] = true;
            if (protocol is "socks5" or "socks5-tls" or "snell" or "ss" or "vmess" or "vless" or "trojan" or "anytls" or "tailscale" or "wireguard")
                node["udp"] = true;
            switch (protocol)
            {
                case "ssh": node["port"] = 22; break;
                case "snell": node["version"] = 3; break;
                case "ss": node["cipher"] = "aes-128-gcm"; break;
                case "vmess": node["uuid"] = ""; node["alterId"] = 0; node["cipher"] = "auto"; break;
                case "vless": node["uuid"] = ""; break;
                case "tuic":
                    node["uuid"] = ""; node["password"] = "";
                    node["alpn"] = Values(["h3"]);
                    node["congestion-controller"] = "bbr";
                    node["udp-relay-mode"] = "native";
                    break;
                case "wireguard":
                    node["port"] = 51820;
                    node["allowed-ips"] = Values(["0.0.0.0/0", "::/0"]);
                    break;
                case "tailscale":
                    node["hostname"] = "murge";
                    node["accept-routes"] = true;
                    break;
            }
            if (previous != null)
                foreach (var key in new[] { "name", "server", "port", "dialer-proxy", "interface-name", "routing-mark", "ip-version", "tfo", "mptcp" })
                    if ((HasServer(protocol) || key is not ("server" or "port")) && previous[key] is { } value)
                        node[key] = value.DeepClone();
            return node;
        }

        private async Task ShowTextAsync()
        {
            if (textMode) return;
            CheckDraft();
            source.Text = await NodeTextAsync(config);
            Display(true);
        }

        private async Task ShowFormAsync()
        {
            if (!textMode) return;
            if (!Creating || !string.IsNullOrWhiteSpace(source.Text))
            {
                var nodes = (await ParseNodesAsync(Document(source), draft: true)).Rows().ToArray();
                if (nodes.Length != 1) throw new InvalidOperationException(L("内容里有多个节点，请直接保存，或只保留一个再切换到表单"));
                var parsed = LocalStore.Object(nodes[0]);
                if (Protocol(parsed) == null) throw new InvalidOperationException(NoForm(parsed));
                config = parsed;
            }
            Display(false);
        }

        private async Task ImportAsync()
        {
            var file = await PickConfigFile(nodes: true);
            if (file == null) return;
            var content = await Windows.Storage.FileIO.ReadTextAsync(file);
            var nodes = (await ParseNodesAsync(content, name: System.IO.Path.GetFileNameWithoutExtension(file.Name))).Rows().ToArray();
            if (nodes.Length == 0) throw new InvalidOperationException(L("未找到节点。"));
            if (nodes.Length == 1) config = LocalStore.Object(nodes[0]);
            bool raw = nodes.Length != 1 || Protocol(config) == null;
            if (raw) source.Text = nodes.Length == 1 ? await NodeTextAsync(config) : content;
            Display(raw);
            Message(LF($"已导入「{file.Name}」"));
        }

        private async Task SaveAsync()
        {
            CheckDraft();
            JsonObject[] nodes = textMode ? (await ParseNodesAsync(Document(source))).Rows().Select(LocalStore.Object).ToArray()
                : [(JsonObject)config.DeepClone()];
            if (nodes.Length == 0) throw new InvalidOperationException(L("未找到节点。"));
            if (nodes.Length > 1 && !Creating) throw new InvalidOperationException(L("编辑已有节点时只能包含一个节点"));
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var node in nodes)
            {
                string name = Required(node["name"]?.ToString() ?? "", L("名称"));
                if (taken.Contains(name)) throw new InvalidOperationException(LF($"已有名为「{name}」的本地节点"));
                if (!names.Add(name)) throw new InvalidOperationException(LF($"内容里有两个节点都叫「{name}」"));
                node["name"] = name;
                if (Protocol(node) is { } protocol) Validate(node, protocol);
            }
            JsonObject Draft(JsonObject node)
            {
                var draft = Creating ? new JsonObject() : LocalStore.Object(item);
                draft["config"] = node;
                draft["groups"] = Values(membership);
                draft["tailnetRules"] = tailnet;
                return draft;
            }
            Warning = nodes.Length == 1 ? await Upsert(Nodes, item, Draft(nodes[0]), profile)
                : await AddNodes(nodes.Select(Draft), profile);
        }

        private enum Kind { Text, Number, Secret, Check, List, Headers, Multiline, Reserved, Choice }
        private sealed record Entry(string Key, string Label, Kind As = Kind.Text, bool Required = false,
            string? Hint = null, string? Placeholder = null, int Min = 0, int Max = int.MaxValue,
            string[]? Choices = null, string? Fallback = null, Func<bool>? When = null);
        private sealed record Section(string Title, bool Right, params Entry[] Fields);

        // The same visible fields drive validation for the form and pasted nodes.
        private IEnumerable<Section> Sections(JsonObject node, string protocol)
        {
            bool Tls() => protocol is not ("vmess" or "vless") || On(node, "tls");
            string Value(string key) => At(node, key)?.ToString() ?? "";
            bool Has(string key) => !string.IsNullOrWhiteSpace(Value(key));
            var password = new Entry("password", L("密码"), Kind.Secret, Required: true);
            var uuid = new Entry("uuid", "UUID", Required: true);

            switch (protocol)
            {
                case "http": case "https": case "socks5": case "socks5-tls":
                    yield return new(L("凭证"), false, new("username", L("用户名")), password with { Required = false });
                    break;
                case "ssh":
                    yield return new(L("凭证"), false,
                        new("username", L("用户名"), Required: true), password with { Required = false },
                        new("private-key", L("私钥"), Kind.Multiline, Placeholder: L("可选，粘贴私钥内容或填写文件路径")),
                        new("private-key-passphrase", L("私钥密码"), Kind.Secret),
                        new("host-key", L("主机公钥"), Kind.List, Hint: L("填写后会校验服务器身份")));
                    break;
                case "snell":
                    yield return new("Snell", false,
                        new("psk", "PSK", Kind.Secret, Required: true),
                        new("version", L("版本"), Kind.Choice, Choices: ["1", "2", "3"]),
                        new("obfs-opts.mode", L("混淆"), Kind.Choice, Choices: ["", "http", "tls"]),
                        new("obfs-opts.host", L("混淆 Host"), When: () => Has("obfs-opts.mode")));
                    break;
                case "ss":
                    yield return new("Shadowsocks", false,
                        new("cipher", L("加密方式"), Kind.Choice, Required: true, Choices: [
                            "aes-128-gcm", "aes-192-gcm", "aes-256-gcm", "chacha20-ietf-poly1305", "xchacha20-ietf-poly1305",
                            "2022-blake3-aes-128-gcm", "2022-blake3-aes-256-gcm", "2022-blake3-chacha20-poly1305",
                            "aes-128-ctr", "aes-192-ctr", "aes-256-ctr", "aes-128-cfb", "aes-192-cfb", "aes-256-cfb",
                            "chacha20-ietf", "xchacha20", "rc4-md5", "none"]),
                        password, new("udp-over-tcp", "UDP over TCP", Kind.Check, Hint: L("服务端需要支持")));
                    yield return new(L("插件"), false,
                        new("plugin", L("插件"), Kind.Choice, Choices: ["", "obfs", "v2ray-plugin", "shadow-tls"]),
                        new("plugin-opts.mode", L("模式"), Kind.Choice, Choices: ["http", "tls"], When: () => Value("plugin") == "obfs"),
                        new("plugin-opts.mode", L("模式"), Kind.Choice, Choices: ["websocket"], When: () => Value("plugin") == "v2ray-plugin"),
                        new("plugin-opts.host", "Host", When: () => Value("plugin") is "obfs" or "v2ray-plugin" or "shadow-tls"),
                        new("plugin-opts.path", L("路径"), When: () => Value("plugin") == "v2ray-plugin"),
                        new("plugin-opts.tls", "TLS", Kind.Check, When: () => Value("plugin") == "v2ray-plugin"),
                        new("plugin-opts.password", L("ShadowTLS 密码"), Kind.Secret, When: () => Value("plugin") == "shadow-tls"),
                        new("plugin-opts.version", L("ShadowTLS 版本"), Kind.Choice, Choices: ["1", "2", "3"], Fallback: "2", When: () => Value("plugin") == "shadow-tls"));
                    break;
                case "vmess":
                    yield return new("VMess", false, uuid, new("alterId", "Alter ID", Kind.Number, Max: 65535, Placeholder: "0"),
                        new("cipher", L("加密方式"), Kind.Choice, Choices: ["auto", "none", "zero", "aes-128-gcm", "chacha20-poly1305"]));
                    break;
                case "vless":
                    yield return new("VLESS", false, uuid,
                        new("flow", "Flow", Kind.Choice, Choices: ["", "xtls-rprx-vision"]),
                        new("packet-encoding", L("UDP 封装"), Kind.Choice, Choices: ["", "xudp", "packetaddr"]));
                    break;
                case "trojan": yield return new("Trojan", false, password); break;
                case "anytls":
                    yield return new("AnyTLS", false, password,
                        new("idle-session-check-interval", L("空闲检查间隔（秒）"), Kind.Number, Placeholder: "30"),
                        new("idle-session-timeout", L("空闲会话超时（秒）"), Kind.Number, Placeholder: "30"),
                        new("min-idle-session", L("最少空闲会话"), Kind.Number, Placeholder: "0"));
                    break;
                case "tuic":
                    yield return new("TUIC", false, uuid, password,
                        new("congestion-controller", L("拥塞控制"), Kind.Choice, Choices: ["bbr", "cubic", "new_reno"], Fallback: "cubic"),
                        new("udp-relay-mode", L("UDP 转发模式"), Kind.Choice, Choices: ["native", "quic"]),
                        new("reduce-rtt", "0-RTT", Kind.Check, Hint: L("减少握手延迟，有被重放的风险")),
                        new("heartbeat-interval", L("心跳间隔（毫秒）"), Kind.Number, Placeholder: "10000"),
                        new("request-timeout", L("请求超时（毫秒）"), Kind.Number, Placeholder: "8000"));
                    break;
                case "hysteria2":
                    yield return new("Hysteria 2", false, password,
                        new("ports", L("端口跳跃"), Hint: L("填写后在这些端口之间跳跃"), Placeholder: L("可选，例如 20000-30000")),
                        new("hop-interval", L("跳跃间隔（秒）"), Kind.Number, Placeholder: "30", When: () => Has("ports")),
                        new("up", L("上行带宽"), Hint: L("同时填写上下行时使用 Brutal 拥塞控制"), Placeholder: L("可选，例如 50 Mbps")),
                        new("down", L("下行带宽"), Placeholder: L("可选，例如 200 Mbps")),
                        new("obfs", L("混淆"), Kind.Choice, Choices: ["", "salamander"]),
                        new("obfs-password", L("混淆密码"), Kind.Secret, When: () => Has("obfs")));
                    break;
                case "wireguard":
                    yield return new(L("密钥"), false,
                        new("private-key", L("本机私钥"), Kind.Secret, Required: true),
                        new("public-key", L("对端公钥"), Required: true),
                        new("pre-shared-key", L("预共享密钥"), Kind.Secret));
                    yield return new(L("隧道"), false,
                        new("ip", L("隧道 IPv4"), Hint: L("IPv4 和 IPv6 至少填一个"), Placeholder: L("例如 10.0.0.2/32")),
                        new("ipv6", L("隧道 IPv6")),
                        new("allowed-ips", L("允许的 IP"), Kind.List, Hint: L("只填内网段时，这个节点只能访问这些地址"), Placeholder: "0.0.0.0/0, ::/0"),
                        new("dns", L("隧道内 DNS"), Kind.List, Placeholder: L("可选，例如 1.1.1.1")),
                        new("remote-dns-resolve", L("在隧道内解析域名"), Kind.Check, When: () => node["dns"] is JsonArray { Count: > 0 }),
                        new("mtu", "MTU", Kind.Number, Min: 576, Max: 9000, Placeholder: "1408"),
                        new("persistent-keepalive", L("Keepalive（秒）"), Kind.Number, Min: 1, Max: 3600),
                        new("reserved", "Reserved", Kind.Reserved, Placeholder: L("可选，WARP 用，如 1/2/3")));
                    break;
                case "tailscale":
                    yield return new("Tailscale", false,
                        new("auth-key", "Auth Key", Kind.Secret, Hint: L("不填时，首次启动的登录链接会出现在“日志”页"), Placeholder: L("可选，tskey-auth-…")),
                        new("control-url", "Control URL", Placeholder: L("可选，Headscale 等自建控制服务器")),
                        new("hostname", "Hostname", Placeholder: L("设备名")),
                        new("exit-node", "Exit Node", Hint: L("不设置时只能访问 tailnet 内的设备"), Placeholder: L("可选，节点名或 100.x 地址")),
                        new("exit-node-allow-lan-access", L("使用 Exit Node 时仍可访问局域网"), Kind.Check, Fallback: "true", When: () => Has("exit-node")),
                        new("accept-routes", L("接受子网路由"), Kind.Check, Fallback: "true"),
                        new("ephemeral", L("临时设备"), Kind.Check, Hint: L("离线后自动从 tailnet 移除")),
                        new("$tailnetRules", L("自动添加 MagicDNS 和 tailnet 规则"), Kind.Check, Hint: L("*.ts.net、100.64.0.0/10、fd7a:115c:a1e0::/48 走此节点，MagicDNS 也经由它解析")));
                    break;
            }
            if (protocol is "vmess" or "vless" or "trojan")
            {
                yield return new(L("传输层"), false,
                    new("network", L("传输方式"), Kind.Choice, Choices: protocol == "trojan" ? ["tcp", "ws", "grpc"] : ["tcp", "ws", "grpc", "h2", "http"]),
                    new("ws-opts.path", L("WebSocket 路径"), Placeholder: "/", When: () => Value("network") == "ws"),
                    new("ws-opts.headers.Host", "WebSocket Host", When: () => Value("network") == "ws"),
                    new("ws-opts.v2ray-http-upgrade", "HTTPUpgrade", Kind.Check, Hint: L("使用 v2ray HTTPUpgrade 而不是 WebSocket"), When: () => Value("network") == "ws"),
                    new("grpc-opts.grpc-service-name", L("gRPC 服务名"), When: () => Value("network") == "grpc"),
                    new("h2-opts.path", L("HTTP/2 路径"), Placeholder: "/", When: () => Value("network") == "h2"),
                    new("h2-opts.host", "HTTP/2 Host", Kind.List, When: () => Value("network") == "h2"),
                    new("http-opts.path", L("HTTP 路径"), Kind.List, Placeholder: "/", When: () => Value("network") == "http"),
                    new("http-opts.headers.Host", "HTTP Host", Kind.List, When: () => Value("network") == "http"));
            }
            if (protocol is "https" or "socks5-tls" or "vmess" or "vless" or "trojan" or "anytls" or "tuic" or "hysteria2")
            {
                List<Entry> fields = [];
                if (protocol is "vmess" or "vless") fields.Add(new("tls", L("启用 TLS"), Kind.Check));
                if (protocol != "socks5-tls") fields.Add(new(protocol is "vmess" or "vless" ? "servername" : "sni", L("自定义 TLS SNI"), Placeholder: L("默认使用服务器地址"), When: Tls));
                fields.Add(new("fingerprint", L("证书固定"), Placeholder: L("SHA-256 指纹，可选"), When: Tls));
                fields.Add(new("skip-cert-verify", L("跳过服务器证书验证"), Kind.Check, When: Tls));
                if (protocol is not ("https" or "socks5-tls")) fields.Add(new("alpn", "ALPN", Kind.List, Placeholder: L("可选，例如 h2, http/1.1"), When: Tls));
                if (protocol is "vmess" or "vless" or "trojan" or "anytls")
                    fields.Add(new("client-fingerprint", L("TLS 指纹（uTLS）"), Kind.Choice, Choices: ["", "chrome", "firefox", "safari", "ios", "android", "edge", "360", "qq", "random"], When: Tls));
                if (protocol is "vmess" or "vless" or "trojan")
                {
                    fields.Add(new("reality-opts.public-key", L("REALITY 公钥"), Hint: L("填写后使用 REALITY"), When: Tls));
                    fields.Add(new("reality-opts.short-id", "REALITY Short ID", When: () => Tls() && Has("reality-opts.public-key")));
                }
                if (protocol == "tuic") fields.Add(new("disable-sni", L("不发送 SNI"), Kind.Check));
                yield return new("TLS", false, fields.ToArray());
            }
            if (protocol is "http" or "https")
                yield return new("HTTP", false, new Entry("headers", "Headers", Kind.Headers, Placeholder: L("User-Agent: …\n每行一个")));
            if (protocol != "direct")
                yield return new(L("代理链"), true, new Entry("dialer-proxy", L("跳板代理"), Kind.Choice, Hint: L("先经过这个代理再连接本节点"),
                    Choices: ["", .. targets.Where(t => t != Value("name").Trim())]));
            yield return new(L("出站设置"), true,
                new("interface-name", L("网络接口"), Required: protocol == "direct", Hint: protocol == "direct" ? L("经此策略的连接直接从这个网卡发出") : L("强制从指定网卡连接服务器，例如另一个网卡或 VPN"),
                    Placeholder: protocol == "direct" ? L("必填，例如 以太网") : L("可选，例如 以太网")),
                new("routing-mark", L("路由标记"), Kind.Number, Hint: L("Windows 上不生效")),
                new("ip-version", L("IP 版本"), Kind.Choice, Hint: L("只影响到服务器的连接，服务器填域名时才有意义"), Choices: ["", "dual", "ipv4", "ipv6", "ipv4-prefer", "ipv6-prefer"]));
            List<Entry> options = [];
            if (protocol is "socks5" or "socks5-tls" or "snell" or "ss" or "vmess" or "vless" or "trojan" or "anytls")
                options.Add(new("udp", L("转发 UDP"), Kind.Check, Hint: L("关闭后 UDP 流量不经过此节点")));
            if (protocol is not ("tailscale" or "wireguard")) options.Add(new("tfo", L("TCP Fast Open（实验性）"), Kind.Check));
            if (protocol != "tailscale") options.Add(new("mptcp", "Multipath TCP", Kind.Check));
            if (protocol is "ss" or "vmess" or "vless" or "trojan")
            {
                options.Add(new("smux.enabled", L("多路复用（sing-mux）"), Kind.Check, Hint: L("服务端需要支持")));
                options.Add(new("smux.protocol", L("多路复用协议"), Kind.Choice, Choices: ["h2mux", "smux", "yamux"], When: () => On(node, "smux.enabled")));
            }
            if (options.Count > 0) yield return new(L("选项"), true, options.ToArray());
        }

        private static JsonNode? At(JsonObject node, string path)
        {
            JsonNode? current = node;
            foreach (var key in path.Split('.')) current = (current as JsonObject)?[key];
            return current;
        }

        private static bool On(JsonObject node, string path) => At(node, path)?.GetValueKind() == JsonValueKind.True;

        private static void Put(JsonObject node, string path, JsonNode? value)
        {
            int dot = path.IndexOf('.');
            if (dot < 0)
            {
                if (value == null) node.Remove(path);
                else node[path] = value;
                return;
            }
            var key = path[..dot];
            if (node[key] is not (null or JsonObject))
                throw new InvalidOperationException(LF($"请在文本中编辑 {key}。"));
            var child = (JsonObject)(node[key] ??= new JsonObject());
            Put(child, path[(dot + 1)..], value);
            if (child.Count == 0) node.Remove(key);
        }

        private static string FormatValue(JsonNode? value, Kind kind = Kind.Text) => value switch
        {
            JsonArray list => string.Join(kind == Kind.Reserved ? "/" : ", ", list.Select(v => v?.ToString())),
            JsonObject map when kind == Kind.Headers => string.Join("\n", map.Select(p => $"{p.Key}: {FormatValue(p.Value)}")),
            _ => value?.ToString() ?? ""
        };

        private static JsonNode? ReadInput(Entry field, string text, JsonNode? old)
        {
            if (text.Length == 0 || field.As != Kind.Secret && string.IsNullOrWhiteSpace(text)) return null;
            switch (field.As)
            {
                case Kind.List:
                    var entries = text.Split([',', '\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                    return entries.Length == 0 ? null : Values(entries);
                case Kind.Headers:
                    var result = new JsonObject();
                    foreach (var line in text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries))
                    {
                        int split = line.IndexOf(':');
                        if (split < 1 || line[..split].Trim() is not { Length: > 0 } key || result.ContainsKey(key))
                            throw new InvalidOperationException(L("请每行填写一个不重复的请求头，格式为名称: 值。"));
                        string value = line[(split + 1)..].Trim();
                        var original = (old as JsonObject)?[key];
                        result[key] = original != null && FormatValue(original) == value ? original.DeepClone() : value;
                    }
                    return result;
                case Kind.Number:
                    return int.TryParse(text.Trim(), out var number) ? JsonValue.Create(number) : JsonValue.Create(text);
                case Kind.Reserved:
                    var bytes = text.Split(['/', ',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                    if (bytes.Length == 3 && bytes.All(part => byte.TryParse(part, out _)))
                        return new JsonArray(bytes.Select(part => (JsonNode?)JsonValue.Create(int.Parse(part))).ToArray());
                    if (text.Trim() is { Length: 4 } token && token.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/'))
                        return token;
                    throw new InvalidOperationException(L("Reserved 应为 1/2/3 形式的三个字节，或 4 位 base64"));
                default: return text;
            }
        }

        private readonly Dictionary<string, string> invalid = [];
        private void CheckDraft()
        {
            if (invalid.Count > 0) throw new InvalidOperationException(invalid.Values.First());
        }

        private void Edit(Entry field, Func<JsonNode?> read)
        {
            try
            {
                var value = read();
                if (field.Key == "$tailnetRules") tailnet = value?.GetValueKind() == JsonValueKind.True;
                else Put(config, field.Key, value);
                invalid.Remove(field.Key);
                foreach (var refresh in conditions) refresh();
            }
            catch (Exception error) { invalid[field.Key] = error.Message; }
            Message(invalid.Values.FirstOrDefault() ?? "", invalid.Count > 0);
        }

        private void Validate(JsonObject node, string protocol)
        {
            if (node["dialer-proxy"]?.ToString() == node["name"]?.ToString())
                throw new InvalidOperationException(L("不能将节点自身设为跳板代理。"));
            if (HasServer(protocol))
            {
                node["server"] = Required(node["server"]?.ToString() ?? "", L("服务器地址"));
                if (node["port"] == null)
                {
                    if (protocol != "hysteria2" || string.IsNullOrWhiteSpace(node["ports"]?.ToString()))
                        throw new InvalidOperationException(L("请填写端口"));
                }
                else if (node["port"]!.GetValueKind() != JsonValueKind.Number ||
                    !int.TryParse(node["port"]!.ToString(), out var port) || port is < 1 or > 65535)
                    throw new InvalidOperationException(L("端口应为 1-65535 的整数"));
            }
            foreach (var field in Sections(node, protocol).SelectMany(s => s.Fields))
            {
                if (field.When?.Invoke() == false) continue;
                var value = At(node, field.Key);
                if (field.Required && (value?.GetValueKind() != JsonValueKind.String || string.IsNullOrWhiteSpace(value.ToString())))
                    throw new InvalidOperationException(LF($"请填写{field.Label}。"));
                if (value == null) continue;
                if (field.As == Kind.Number && (value.GetValueKind() != JsonValueKind.Number ||
                    !int.TryParse(value.ToString(), out int n) || n < field.Min || n > field.Max))
                    throw new InvalidOperationException(LF($"{field.Label}应在 {field.Min}-{field.Max} 之间"));
                if (field.As == Kind.Reserved) ReadInput(field, FormatValue(value, Kind.Reserved), null);
            }
            if (protocol == "wireguard" && string.IsNullOrWhiteSpace(node["ip"]?.ToString()) && string.IsNullOrWhiteSpace(node["ipv6"]?.ToString()))
                throw new InvalidOperationException(L("请至少填写一个隧道地址（IPv4 或 IPv6）"));
            if (protocol == "ss") node["type"] = "ss";
        }

        private static string Option(string key, string value) => (key, value) switch
        {
            ("ip-version" or "client-fingerprint" or "packet-encoding", "") => L("默认"),
            (_, "") => L("不使用"),
            ("version" or "plugin-opts.version", _) => "v" + value,
            ("network", "tcp") => L("TCP（默认）"), ("network", "ws") => "WebSocket",
            ("network", "grpc") => "gRPC", ("network", "http") => "HTTP", ("network", "h2") => "HTTP/2",
            ("plugin", "obfs") => "simple-obfs",
            ("ip-version", "dual") => L("双栈"), ("ip-version", "ipv4") => L("仅 IPv4"), ("ip-version", "ipv6") => L("仅 IPv6"),
            ("ip-version", "ipv4-prefer") => L("IPv4 优先"), ("ip-version", "ipv6-prefer") => L("IPv6 优先"),
            _ => value
        };

        private static T Identify<T>(T control, Entry field) where T : Control
        {
            AutomationProperties.SetName(control, field.Label);
            AutomationProperties.SetAutomationId(control, "node-" + field.Key);
            control.MinWidth = 0;
            control.FontSize = Ui.Scale(13);
            return control;
        }

        private Control Input(Entry field)
        {
            string key = field.Key;
            var initial = At(config, key);
            if (field.As == Kind.Check)
            {
                bool value = key == "$tailnetRules" ? tailnet : initial == null ? field.Fallback == "true" : On(config, key);
                var toggle = Identify(SettingsLayout.Switch(field.Label, value, false), field);
                toggle.HorizontalAlignment = HorizontalAlignment.Right;
                toggle.MinHeight = 26;
                toggle.Width = 38;
                toggle.Toggled += (_, _) => Edit(field, () => toggle.IsOn || field.Fallback == "true" ? JsonValue.Create(toggle.IsOn) : null);
                return toggle;
            }
            if (field.Choices is { } choices)
            {
                string selected = initial?.ToString() ?? field.Fallback ?? choices[0];
                if (!choices.Contains(selected)) choices = [.. choices, selected];
                var select = Identify(new ComboBox
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = choices.Select(s => Option(key, s)).ToArray(),
                    SelectedIndex = Array.IndexOf(choices, selected), MinHeight = 28, Padding = new Thickness(8, 2, 6, 2)
                }, field);
                select.SelectionChanged += (_, _) =>
                {
                    if (select.SelectedIndex < 0) return;
                    var choice = choices[select.SelectedIndex];
                    Edit(field, () => choice == "" ? null : key is "version" or "plugin-opts.version"
                        ? JsonValue.Create(int.Parse(choice)) : JsonValue.Create(choice));
                };
                return select;
            }

            string hint = field.Placeholder ?? (field.Required ? L("必填") : field.As == Kind.List ? L("可选，多个用逗号分隔") : L("可选"));
            if (field.As == Kind.Secret)
            {
                var secret = Identify(new PasswordBox { Password = initial?.ToString() ?? "", PlaceholderText = hint, MinHeight = 28 }, field);
                secret.PasswordChanged += (_, _) => Edit(field, () => ReadInput(field, secret.Password, initial));
                return secret;
            }
            bool multiline = field.As is Kind.Headers or Kind.Multiline;
            var input = Identify(Field("", FormatValue(initial, field.As), multiline ? 4 : 1), field);
            input.Header = null;
            input.PlaceholderText = hint;
            input.MinHeight = 28;
            input.Padding = new Thickness(8, 3, 6, 3);
            // TextChanged can arrive after the selector has replaced this form.
            // Commit the value as soon as the text property changes.
            input.RegisterPropertyChangedCallback(TextBox.TextProperty, (_, _) =>
                Edit(field, () => ReadInput(field, multiline ? Document(input) : input.Text, initial)));
            return input;
        }

        private static Grid FieldRow(string title, FrameworkElement control, string? hint = null)
        {
            var caption = Label(title);
            caption.IsTextSelectionEnabled = false;
            caption.FontSize = Ui.Scale(13);
            var label = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { caption } };
            if (hint != null) label.Children.Add(SettingsLayout.Hint(hint));
            var row = Dashboard.Columns(label, control);
            row.ColumnDefinitions[1].Width = control is ToggleSwitch ? GridLength.Auto : new GridLength(1.25, GridUnitType.Star);
            row.ColumnSpacing = 12;
            row.MinHeight = 38;
            row.Padding = new Thickness(0, 5, 0, 5);
            control.VerticalAlignment = VerticalAlignment.Center;
            return row;
        }

        private static StackPanel CardSection(string title, params FrameworkElement[] rows)
        {
            var heading = SettingsLayout.Hint(title);
            heading.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            heading.Margin = new Thickness(4, 0, 0, 0);
            var panel = new StackPanel();
            foreach (var row in rows)
            {
                if (panel.Children.Count > 0 && row is Grid grid)
                {
                    grid.BorderThickness = new Thickness(0, 1, 0, 0);
                    grid.BorderBrush = BrushFor("DividerStrokeColorDefaultBrush");
                }
                panel.Children.Add(row);
            }
            var card = new Border
            {
                CornerRadius = new(10), BorderThickness = new Thickness(1), Padding = new Thickness(14, 0, 14, 0),
                Background = BrushFor("FormPanelBrush"), BorderBrush = BrushFor("DividerStrokeColorDefaultBrush"), Child = panel
            };
            return new StackPanel { Spacing = 6, Children = { heading, card } };
        }

        private FrameworkElement Membership()
        {
            var checks = Row();
            foreach (var name in groups)
            {
                var check = new CheckBox { Content = name, IsChecked = membership.Contains(name), FontSize = Ui.Scale(12), MinWidth = 0 };
                ToolTipService.SetToolTip(check, name);
                check.Click += (_, _) =>
                {
                    membership.Remove(name);
                    if (check.IsChecked == true) membership.Add(name);
                };
                checks.Children.Add(check);
            }
            var result = CardSection(L("加入策略组"), groups.Length == 0 ? SettingsLayout.Hint(L("启动内核或选择订阅后可以选择策略组。")) : checks);
            var missing = membership.Except(groups).ToArray();
            if (missing.Length > 0)
                result.Children.Add(SettingsLayout.Hint(LF($"当前配置中没有策略组「{string.Join("、", missing)}」。设置会保留，切换到有这些组的配置后自动加入。")));
            return result;
        }

        private FrameworkElement Form()
        {
            string protocol = Protocol(config)!;
            var name = (TextBox)Input(new("name", L("名称"), Required: true));
            dialog.InitialFocus = name;
            var options = NodeProtocols();
            var type = Identify(new ComboBox
            {
                ItemsSource = options.Select(p => p.Label).ToArray(), SelectedIndex = Array.FindIndex(options, p => p.Id == protocol),
                HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 28, Padding = new Thickness(8, 2, 6, 2)
            }, new Entry("protocol", L("协议")));
            type.SelectionChanged += (_, _) =>
            {
                if (type.SelectedIndex < 0 || busy) return;
                var next = options[type.SelectedIndex].Id;
                if (next == protocol) return;
                config = NewConfig(next, config);
                config["name"] = name.Text;
                Display(false);
            };
            var left = new StackPanel { Spacing = 16 };
            var right = new StackPanel { Spacing = 16 };
            left.Children.Add(CardSection(L("基本信息"),
                FieldRow(L("名称"), name), FieldRow(L("协议"), type)));
            if (HasServer(protocol))
            {
                var host = Input(new("server", L("服务器地址"), Placeholder: L("地址")));
                var port = Input(new("port", L("端口"), Kind.Number, Placeholder: L("端口")));
                var address = Dashboard.Columns(host, Label(":"), port);
                address.ColumnSpacing = 6;
                address.ColumnDefinitions[1].Width = GridLength.Auto;
                address.ColumnDefinitions[2].Width = new GridLength(Ui.Scale(74));
                left.Children.Add(CardSection(L("服务器信息"), FieldRow(L("服务器地址"), address)));
            }
            foreach (var section in Sections(config, protocol))
            {
                var rows = section.Fields.Select(field =>
                {
                    var row = FieldRow(field.Label, Input(field), field.Hint);
                    if (field.When != null)
                        conditions.Add(() => row.Visibility = field.When() ? Visibility.Visible : Visibility.Collapsed);
                    return row;
                }).ToArray();
                (section.Right ? right : left).Children.Add(CardSection(section.Title, rows));
            }
            if (protocol == "tailscale")
            {
                var alert = SettingsLayout.Hint(L("名称含空格或 / ? # @ : 等字符，MagicDNS 无法使用此节点解析 *.ts.net。"));
                conditions.Add(() => alert.Visibility = tailnet && (config["name"]?.ToString().Trim() ?? "")
                    .Any(c => char.IsWhiteSpace(c) || "/?#@:%[]".Contains(c)) ? Visibility.Visible : Visibility.Collapsed);
                left.Children.Add(alert);
            }
            right.Children.Add(Membership());
            foreach (var refresh in conditions) refresh();
            var columns = Dashboard.Pair(left, right, 720);
            columns.ColumnSpacing = 18;
            return columns;
        }

        private void Display(bool text)
        {
            textMode = text;
            invalid.Clear();
            conditions.Clear();
            Message();
            dialog.Subtitle.Text = text ? L("粘贴 mihomo YAML、分享链接、Surge 代理行或 WireGuard 配置") : L("按协议填写，必填项留空会提示");
            foreach (var tab in new[] { formTab, textTab })
            {
                bool selected = tab == (text ? textTab : formTab);
                if (selected) tab.Background = BrushFor("DesktopPopoverBrush");
                else tab.ClearValue(Control.BackgroundProperty);
                AutomationProperties.SetName(tab, (string)tab.Content + (selected ? L("，已选中") : ""));
            }
            if (source.Parent is Panel previous) previous.Children.Remove(source);
            if (text)
            {
                string hint = L("mihomo 的 proxies 格式支持内核的全部协议和参数。") + (Creating ? " " + L("粘贴多个节点会一次全部添加，并加入下面勾选的策略组。") : "");
                dialog.InitialFocus = source;
                scroll.Content = Stack(source, SettingsLayout.Hint(hint), Membership());
            }
            else scroll.Content = Form();
            scroll.ChangeView(null, 0, null, true);
        }
    }

    internal static async Task CheckNodeAsync(FrameworkElement owner, JsonElement state, Func<string, Task> capture)
    {
        var pending = Node(owner, state, default, "ss");
        var window = Ui.Window;
        await window.WaitForViewAsync(() => window.ActiveDialog is { IsLoaded: true, Panel.ActualWidth: > 0 },
            "The native node editor did not open.");
        var dialog = window.ActiveDialog!;
        T ControlFor<T>(string key) where T : Control => MainWindow.Descendants<T>(dialog)
            .Single(c => AutomationProperties.GetAutomationId(c) == "node-" + key);
        Button ButtonFor(string text) => MainWindow.Descendants<Button>(dialog).Single(b => b.Content as string == text);
        var selector = ControlFor<ComboBox>("protocol");
        if (selector.Items.Count != NodeProtocols().Length || selector.SelectedItem as string != "Shadowsocks" ||
            ControlFor<ComboBox>("cipher").SelectedItem as string != "aes-128-gcm" || !ControlFor<ToggleSwitch>("udp").IsOn ||
            ControlFor<PasswordBox>("password").ActualWidth <= 0 || ControlFor<TextBox>("server").ActualWidth <= 0 ||
            !dialog.Accept.IsEnabled || ButtonFor(L("从文件导入…")).ActualWidth <= 0)
            throw new InvalidOperationException("The native node editor lost a required field or protocol default.");
        await capture("node");
        ControlFor<TextBox>("name").Text = "Fixture";
        selector.SelectedIndex = Array.FindIndex(NodeProtocols(), p => p.Id == "vless");
        await window.WaitForViewAsync(() => MainWindow.Descendants<TextBox>(dialog)
            .Any(c => AutomationProperties.GetAutomationId(c) == "node-uuid" && c.IsLoaded), "VLESS fields did not mount.");
        if (ControlFor<TextBox>("name").Text != "Fixture")
            throw new InvalidOperationException("Changing protocol lost the last input in the name field.");
        if (!ControlFor<ToggleSwitch>("tls").IsOn)
            throw new InvalidOperationException("Changing to VLESS lost the TLS default.");
        ControlFor<ComboBox>("network").SelectedIndex = 1;
        await window.WaitForViewAsync(() => ControlFor<TextBox>("ws-opts.path").ActualWidth > 0,
            "WebSocket settings did not appear.");
        ControlFor<TextBox>("ws-opts.path").Text = "/fixture";
        MainWindow.InvokeSmokeButton(ButtonFor(L("文本")));
        await window.WaitForViewAsync(() => MainWindow.Descendants<TextBox>(dialog).Any(c =>
            c.IsLoaded && c.ActualWidth > 0 && c.Text.Contains("/fixture") && c.Text.Contains("vless") && c.AcceptsReturn),
            "The node editor lost nested fields when switching to raw YAML.");
        await capture("node-text");
        MainWindow.InvokeSmokeButton(ButtonFor(L("表单")));
        await window.WaitForViewAsync(() => MainWindow.Descendants<TextBox>(dialog)
            .Any(c => c.IsLoaded && c.Text == "/fixture" && c.ActualWidth > 0), "Cannot round-trip the node through YAML.");
        MainWindow.InvokeSmokeButton(ButtonFor(L("取消")));
        await pending.WaitAsync(TimeSpan.FromSeconds(3));
        if (window.ActiveDialog != null || !owner.IsLoaded)
            throw new InvalidOperationException("The native node editor did not dismiss.");
    }
}
