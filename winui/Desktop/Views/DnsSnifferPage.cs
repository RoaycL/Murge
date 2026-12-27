using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static Client.Views.SettingsLayout;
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
        Body.Children.Add(Hint("设置内核 DNS 解析、虚拟 IP、上游服务器、域名分流及嗅探规则。也可在概览页快速切换。"));
        Body.Children.Add(Divider());
        Body.Children.Add(SectionIntro("DNS 增强", "统一配置 DNS 解析模式、虚拟 IP 范围、服务器与域名分流。启用后会覆盖订阅中的同名 DNS 参数。"));
        Body.Children.Add(dns.Flag("enabled", "启用本地 DNS 设置"));
        Body.Children.Add(FieldGroup("基础",
            Fields(dns.Pick("enhancedMode", "增强模式", ("fake-ip", "虚拟 IP"), ("redir-host", "真实 IP")),
                dns.Input("fakeIpRange", "虚拟 IP 地址范围"),
                dns.Pick("fakeIpFilterMode", "虚拟 IP 过滤模式", ("blacklist", "排除匹配项"), ("whitelist", "仅包含匹配项"))),
            Fields(dns.Flag("ipv6", "IPv6"), dns.Flag("respectRules", "DNS 查询遵循分流规则"), dns.Flag("useHosts", "使用静态域名映射"))));
        Body.Children.Add(FieldGroup("虚拟 IP 过滤",
            Hint("每行填写一条规则，支持域名、通配符以及 geosite: / geoip: 规则。"),
            Entries(dns.Lines("fakeIpFilter", "过滤规则"))));
        Body.Children.Add(FieldGroup("DNS 服务器",
            Hint("每行填写一个服务器地址。启用分流并留空代理节点 DNS 时，自动使用上游 DNS。"),
            Fields(Entries(dns.Lines("defaultNameserver", "默认解析服务器")),
                Entries(dns.Lines("nameserver", "常规解析服务器（上游 DNS）")),
                Entries(dns.Lines("fallback", "备用解析服务器"))),
            Dashboard.Pair(Entries(dns.Lines("proxyServerNameserver", "解析代理节点域名")),
                Entries(dns.Lines("directNameserver", "直连 DNS")), 440)));
        Body.Children.Add(FieldGroup("域名分流与静态映射",
            Hint("每行填写一个域名和对应的 DNS 服务器或地址，用空格分隔。"),
            Dashboard.Pair(Entries(dns.Lines("nameserverPolicy", "按域名指定服务器", pairKey: "server")),
                Entries(dns.Lines("hosts", "Hosts 域名映射", pairKey: "address")), 440)));
        var dnsActions = dns.Actions("dns:set", "已保存 DNS 设置。", "dns:preview", PrepareDns,
            inspect: SettingsForm.Inspect("dns", "DNS"));
        dnsActions.HorizontalAlignment = HorizontalAlignment.Right;
        Body.Children.Add(dnsActions);

        Body.Children.Add(Divider());
        Body.Children.Add(SectionIntro("域名嗅探", "启用后，内核会按本组设置识别连接域名并匹配分流规则。"));
        Body.Children.Add(sniffer.Flag("enabled", "启用域名嗅探"));
        Body.Children.Add(FieldGroup("基础",
            Fields(sniffer.Flag("overrideDestination", "使用识别出的域名作为目的地址"),
                sniffer.Flag("forceDnsMapping", "对 DNS 映射地址强制识别"), sniffer.Flag("parsePureIp", "识别纯 IP 连接"))));
        Body.Children.Add(FieldGroup("协议端口", Hint("每行填写一个端口或端口范围。"),
            Fields(Entries(sniffer.Lines("http", "HTTP", "ports")), Entries(sniffer.Lines("tls", "TLS", "ports")),
                Entries(sniffer.Lines("quic", "QUIC", "ports")))));
        Body.Children.Add(FieldGroup("域名与地址例外",
            Dashboard.Pair(Entries(sniffer.Lines("skipDomain", "跳过的域名")), Entries(sniffer.Lines("forceDomain", "强制识别的域名")), 440),
            Dashboard.Pair(Entries(sniffer.Lines("skipSrcAddress", "跳过的来源地址")), Entries(sniffer.Lines("skipDstAddress", "跳过的目标地址")), 440)));
        var snifferActions = sniffer.Actions("sniffer:set", "已保存域名嗅探设置。", "sniffer:preview",
            inspect: SettingsForm.Inspect("sniffer", "域名嗅探"));
        snifferActions.HorizontalAlignment = HorizontalAlignment.Right;
        Body.Children.Add(snifferActions);
    }

    private static TextBox Entries(TextBox field)
    {
        if (field.Header is string title) field.Header = Hint(title);
        field.FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas");
        field.FontSize = Ui.Scale(12);
        field.Height = Ui.Scale(112);
        return field;
    }

    private static void PrepareDns(JsonObject model)
    {
        if (model["respectRules"]!.GetValue<bool>() && model["proxyServerNameserver"]!.AsArray().Count == 0)
            model["proxyServerNameserver"] = model["nameserver"]!.DeepClone();
        if (model["enabled"]!.GetValue<bool>() && model["nameserver"]!.AsArray().Count == 0)
            throw new InvalidOperationException("启用本地 DNS 设置时，请至少填写一个上游服务器。");
    }
}
