using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static Client.Views.SettingsLayout;
using System.Text.Json.Nodes;

namespace Client.Views;

internal sealed partial class DnsSnifferPage : EditorPage
{
    protected override async Task LoadAsync(CancellationToken token)
    {
        var dnsState = (await Call("dns:get")).Get("enhancement");
        var snifferState = (await Call("sniffer:get")).Get("enhancement");
        token.ThrowIfCancellationRequested();
        ResetEditors();
        var dns = new SettingsForm(dnsState, this);
        var sniffer = new SettingsForm(snifferState, this);
        Body.Children.Add(Hint(L("设置内核 DNS 解析、虚拟 IP、上游服务器、域名分流及嗅探规则。也可在概览页快速切换。")));
        Body.Children.Add(Divider());
        Body.Children.Add(SectionIntro(L("DNS 增强"), L("统一配置 DNS 解析模式、虚拟 IP 范围、服务器与域名分流。启用后会覆盖订阅中的同名 DNS 参数。")));
        Body.Children.Add(dns.Flag("enabled", L("启用本地 DNS 设置")));
        Body.Children.Add(FieldGroup(L("基础"),
            Fields(dns.Pick("enhancedMode", L("增强模式"), ("fake-ip", L("虚拟 IP")), ("redir-host", L("真实 IP"))),
                dns.Input("fakeIpRange", L("虚拟 IP 地址范围")),
                dns.Pick("fakeIpFilterMode", L("虚拟 IP 过滤模式"), ("blacklist", L("排除匹配项")), ("whitelist", L("仅包含匹配项")))),
            Fields(dns.Flag("ipv6", "IPv6"), dns.Flag("respectRules", L("DNS 查询遵循分流规则")), dns.Flag("useHosts", L("使用静态域名映射")))));
        Body.Children.Add(FieldGroup(L("虚拟 IP 过滤"),
            Hint(L("每行填写一条规则，支持域名、通配符以及 geosite: / geoip: 规则。")),
            Entries(dns.Lines("fakeIpFilter", L("过滤规则")))));
        Body.Children.Add(FieldGroup(L("DNS 服务器"),
            Hint(L("每行填写一个服务器地址。启用分流并留空代理节点 DNS 时，自动使用上游 DNS。")),
            Fields(Entries(dns.Lines("defaultNameserver", L("默认解析服务器"))),
                Entries(dns.Lines("nameserver", L("常规解析服务器（上游 DNS）"))),
                Entries(dns.Lines("fallback", L("备用解析服务器")))),
            Dashboard.Pair(Entries(dns.Lines("proxyServerNameserver", L("解析代理节点域名"))),
                Entries(dns.Lines("directNameserver", L("直连 DNS"))), 440)));
        Body.Children.Add(FieldGroup(L("域名分流与静态映射"),
            Hint(L("每行填写一个域名和对应的 DNS 服务器或地址，用空格分隔。")),
            Dashboard.Pair(Entries(dns.Lines("nameserverPolicy", L("按域名指定服务器"), pairKey: "server")),
                Entries(dns.Lines("hosts", L("Hosts 域名映射"), pairKey: "address")), 440)));
        var dnsActions = dns.Actions("dns:set", L("已保存 DNS 设置。"), "dns:preview", PrepareDns,
            inspect: SettingsForm.Inspect("dns", "DNS"));
        dnsActions.HorizontalAlignment = HorizontalAlignment.Right;
        Body.Children.Add(dnsActions);

        Body.Children.Add(Divider());
        Body.Children.Add(SectionIntro(L("域名嗅探"), L("启用后，内核会按本组设置识别连接域名并匹配分流规则。")));
        Body.Children.Add(sniffer.Flag("enabled", L("启用域名嗅探")));
        Body.Children.Add(FieldGroup(L("基础"),
            Fields(sniffer.Flag("overrideDestination", L("使用识别出的域名作为目的地址")),
                sniffer.Flag("forceDnsMapping", L("对 DNS 映射地址强制识别")), sniffer.Flag("parsePureIp", L("识别纯 IP 连接")))));
        Body.Children.Add(FieldGroup(L("协议端口"), Hint(L("每行填写一个端口或端口范围。")),
            Fields(Entries(sniffer.Lines("http", "HTTP", "ports")), Entries(sniffer.Lines("tls", "TLS", "ports")),
                Entries(sniffer.Lines("quic", "QUIC", "ports")))));
        Body.Children.Add(FieldGroup(L("域名与地址例外"),
            Dashboard.Pair(Entries(sniffer.Lines("skipDomain", L("跳过的域名"))), Entries(sniffer.Lines("forceDomain", L("强制识别的域名"))), 440),
            Dashboard.Pair(Entries(sniffer.Lines("skipSrcAddress", L("跳过的来源地址"))), Entries(sniffer.Lines("skipDstAddress", L("跳过的目标地址"))), 440)));
        var snifferActions = sniffer.Actions("sniffer:set", L("已保存域名嗅探设置。"), "sniffer:preview",
            inspect: SettingsForm.Inspect("sniffer", L("域名嗅探")));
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
            throw new InvalidOperationException(L("启用本地 DNS 设置时，请至少填写一个上游服务器。"));
    }
}
