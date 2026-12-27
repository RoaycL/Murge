using Microsoft.UI.Xaml.Controls;
using System.Text.Json.Nodes;

namespace Client.Views;

internal sealed partial class DnsSnifferPage : NativePage
{
    protected override async Task LoadAsync(CancellationToken token)
    {
        var dns = new SettingsForm((await Call("dns:get")).Get("enhancement"), this);
        var sniffer = new SettingsForm((await Call("sniffer:get")).Get("enhancement"), this);
        token.ThrowIfCancellationRequested();
        Body.Children.Clear();
        Body.Children.Add(Card("DNS 设置",
            Row(dns.Flag("enabled", "启用本地 DNS 设置"), dns.Flag("ipv6", "IPv6"),
                dns.Flag("respectRules", "DNS 查询遵循分流规则")),
            Label("启用后，本组设置会覆盖订阅中的同名 DNS 参数。", true),
            dns.Pick("enhancedMode", "解析模式", ("fake-ip", "Fake-IP"), ("redir-host", "真实 IP")),
            dns.Lines("nameserver", "上游 DNS（每行一项）"),
            SettingsForm.Group("分流与备用服务器",
                dns.Lines("defaultNameserver", "解析 DNS 服务器域名"),
                dns.Lines("proxyServerNameserver", "解析代理节点域名"),
                Label("启用分流并留空代理节点 DNS 时，自动使用上游 DNS。", true),
                dns.Lines("directNameserver", "直连 DNS"),
                dns.Lines("fallback", "备用 DNS"),
                Label("每行填写一个域名和对应的 DNS 服务器，用空格分隔。", true),
                dns.Lines("nameserverPolicy", "按域名指定服务器", pairKey: "server")),
            SettingsForm.Group("Fake-IP 地址与过滤",
                Row(dns.Input("fakeIpRange", "地址范围"),
                    dns.Pick("fakeIpFilterMode", "域名列表用途", ("blacklist", "排除列表中的域名"), ("whitelist", "仅包含列表中的域名"))),
                dns.Lines("fakeIpFilter", "域名（每行一项）")),
            SettingsForm.Group("Hosts",
                dns.Flag("useHosts", "使用 Hosts 记录"),
                Label("每行填写一个域名和对应的地址，用空格分隔。", true),
                dns.Lines("hosts", "域名映射", pairKey: "address")),
            dns.Actions("dns:set", "已保存 DNS 设置。", "dns:preview", PrepareDns,
                inspect: SettingsForm.Inspect("dns", "DNS"))));

        Body.Children.Add(Card("域名嗅探",
            Label("启用域名嗅探后，内核才会按本组设置识别连接域名并匹配分流规则。", true),
            Row(sniffer.Flag("enabled", "启用域名嗅探"), sniffer.Flag("overrideDestination", "使用识别出的域名作为目的地址")),
            Row(sniffer.Flag("forceDnsMapping", "对 DNS 映射地址强制识别"), sniffer.Flag("parsePureIp", "识别纯 IP 连接")),
            SettingsForm.Group("协议端口",
                Label("每行一个端口或端口范围。", true),
                sniffer.Lines("http", "HTTP", "ports"), sniffer.Lines("tls", "TLS", "ports"),
                sniffer.Lines("quic", "QUIC", "ports")),
            SettingsForm.Group("域名与地址例外",
                sniffer.Lines("skipDomain", "跳过的域名"), sniffer.Lines("forceDomain", "强制识别的域名"),
                sniffer.Lines("skipSrcAddress", "跳过的来源地址"), sniffer.Lines("skipDstAddress", "跳过的目标地址")),
            sniffer.Actions("sniffer:set", "已保存域名嗅探设置。", "sniffer:preview",
                inspect: SettingsForm.Inspect("sniffer", "域名嗅探"))));
    }

    private static void PrepareDns(JsonObject model)
    {
        if (model["respectRules"]!.GetValue<bool>() && model["proxyServerNameserver"]!.AsArray().Count == 0)
            model["proxyServerNameserver"] = model["nameserver"]!.DeepClone();
        if (model["enabled"]!.GetValue<bool>() && model["nameserver"]!.AsArray().Count == 0)
            throw new InvalidOperationException("启用本地 DNS 设置时，请至少填写一个上游服务器。");
    }
}
