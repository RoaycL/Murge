using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Client.Views;

internal sealed partial class NetworkPage : NativePage
{
    private readonly RuntimePanel _runtime = new();

    protected override async Task LoadAsync(CancellationToken token)
    {
        var config = (await Call("tun-config:get")).Get("config");
        var bypass = await Call("system-proxy:get-proxy-bypass");
        token.ThrowIfCancellationRequested();
        Body.Children.Clear();
        Body.Children.Add(_runtime.View);

        var tun = new SettingsForm(config, this);
        var device = tun.Input("device", "设备名称");
        device.MaxWidth = 300;
        device.IsSpellCheckEnabled = false;
        device.IsTextPredictionEnabled = false;
        Body.Children.Add(Card("TUN 网卡",
            Row(tun.Pick("stack", "协议栈", ("mixed", "混合"), ("system", "系统"), ("gvisor", "gVisor")),
                device, tun.Number("mtu", "MTU", 576)),
            Row(tun.Flag("autoRoute", "自动路由"), tun.Flag("strictRoute", "严格路由"),
                tun.Flag("autoDetectInterface", "自动检测出站网卡")),
            SettingsForm.Group("路由与 DNS",
                Label("每行一项。路由地址支持 IPv4、IPv6 和 CIDR 网段。", true),
                tun.Lines("routeAddress", "包含的路由地址"),
                tun.Lines("routeExcludeAddress", "排除的路由地址"),
                tun.Lines("dnsHijack", "TUN DNS 端点")),
            tun.Actions("tun-config:set", "已保存网卡参数，下次启动 TUN 时生效。", "tun-config:preview",
                inspect: SettingsForm.Inspect("tun", "TUN"))));

        var proxy = new SettingsForm(bypass, this);
        Body.Children.Add(Card("系统代理例外",
            proxy.Flag("enabled", "使用自定义例外列表"),
            Label("始终保留本机和内网的默认例外。启用后使用下方列表，关闭后沿用 Windows 原有设置。", true),
            proxy.Lines("customEntries", "例外地址（每行一项）"),
            proxy.Actions("system-proxy:set-proxy-bypass", "已保存系统代理例外。", "system-proxy:preview-proxy-bypass")));

        await _runtime.RefreshAsync(token);
        var addresses = (await Call("app:list-local-addresses")).Rows()
            .Where(a => a.Bool("lan")).Select(a => $"{a.Str("name")} · {a.Str("address")}").ToArray();
        var state = await Call("lan-gateway:get-state");
        token.ThrowIfCancellationRequested();
        Body.Children.Add(GatewayCard(state, addresses));
    }

    private static Border GatewayCard(JsonElement initial, string[] addresses)
    {
        var details = Stack();
        void Display(JsonElement state)
        {
            var enabled = state.Bool("enabled");
            details.Children.Clear();
            details.Children.Add(Label(enabled ? "网关模式已开启" : "网关模式未开启"));
            if (state.Str("mode") == "unsupported")
            {
                details.Children.Add(Label("当前系统不支持网关模式。", true));
                return;
            }
            if (state.Str("error").Length > 0) details.Children.Add(Label(state.Str("error")));
            if (enabled && state.Get("tunPresent").ValueKind == JsonValueKind.False)
                details.Children.Add(Label("当前未检测到 TUN 网卡。", true));
            details.Children.Add(ActionButton(enabled ? "关闭网关模式" : "开启网关模式", async () =>
            {
                if (!enabled && !await Confirm("开启网关模式", "将为本机局域网和 TUN 网卡启用 IPv4 转发，可能需要管理员权限。请确认你有权管理此网络。")) return;
                var device = (await Call("tun-config:get")).Get("config").Str("device");
                if (device == "Mihomo") device = $"{(await Call("app:get-brand")).Str("shortName")} TUN";
                Display(await Call("lan-gateway:set-enabled", !enabled, device));
            }));
            foreach (var item in state.Get("interfaces").Rows())
                details.Children.Add(Label($"{item.Str("name")} · {(item.Bool("forwarding") ? "允许转发" : "未转发")}", true));
        }
        Display(initial);
        return Card("局域网网关", Label("网关模式需要 TUN 和可用的局域网网卡。", true), details,
            Label(addresses.Length == 0 ? "未找到局域网地址" : string.Join(Environment.NewLine, addresses)));
    }
}
