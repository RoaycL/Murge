using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static Client.Views.SettingsLayout;

namespace Client.Views;

internal sealed partial class NetworkPage : EditorPage
{
    private readonly RuntimePanel _runtime = new();

    protected override async Task LoadAsync(CancellationToken token)
    {
        var config = (await Call("tun-config:get")).Get("config");
        var bypass = await Call("system-proxy:get-proxy-bypass");
        token.ThrowIfCancellationRequested();
        ResetEditors();
        Body.Spacing = 12;
        Body.Children.Add(Hint(L("管理 TUN 虚拟网卡、网络接管、网关模式和系统代理绕过设置。也可在概览页快速切换。")));
        var line = Divider();
        line.Margin = new Thickness(0, 12, 0, 4);
        Body.Children.Add(line);

        var tun = new SettingsForm(config, this);
        Body.Children.Add(SectionIntro(L("TUN 设置"), L("设置虚拟网卡的协议栈、设备名称、最大传输单元、自动路由和 DNS 劫持。保存后在下次启用 TUN 时生效。")));
        var protocol = tun.Pick("stack", L("协议栈"), ("mixed", "mixed"), ("system", "system"), ("gvisor", "gVisor"));
        var device = tun.Input("device", L("设备名称"));
        device.MinWidth = 0;
        device.IsSpellCheckEnabled = false;
        device.IsTextPredictionEnabled = false;
        var mtu = tun.Number("mtu", L("最大传输单元"), 576);
        mtu.Width = double.NaN;
        mtu.HorizontalAlignment = HorizontalAlignment.Stretch;
        mtu.Header = Hint(L("最大传输单元（576–65535）"));
        Body.Children.Add(FieldGroup(L("栈与设备"), Fields(protocol, device, mtu)));
        Body.Children.Add(FieldGroup(L("路由行为"), Fields(
            tun.Flag("autoRoute", L("自动设置路由")), tun.Flag("autoDetectInterface", L("自动检测出口网卡")),
            tun.Flag("strictRoute", L("严格路由")))));
        Body.Children.Add(FieldGroup(L("DNS 劫持"), tun.Lines("dnsHijack", L("劫持地址（每行一个）"))));
        var routes = tun.Lines("routeAddress", L("接管地址（每行一个 IP 或 CIDR）"));
        var exclusions = tun.Lines("routeExcludeAddress", L("排除地址（每行一个 IP 或 CIDR）"));
        routes.PlaceholderText = "192.168.0.0/16";
        exclusions.PlaceholderText = "10.0.0.0/8";
        Body.Children.Add(FieldGroup(L("路由地址"), Dashboard.Pair(routes, exclusions, 460)));
        var actions = tun.Actions("tun-config:set", L("已保存网卡参数，下次启动 TUN 时生效。"), "tun-config:preview",
            inspect: SettingsForm.Inspect("tun", "TUN"));
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        Body.Children.Add(actions);

        var proxy = new SettingsForm(bypass, this);
        Body.Children.Add(FieldGroup(L("系统代理例外"),
            proxy.Flag("enabled", L("使用自定义例外列表")),
            Hint(L("始终保留本机和内网的默认例外。启用后使用下方列表，关闭后沿用 Windows 原有设置。")),
            proxy.Lines("customEntries", L("例外地址（每行一项）")),
            proxy.Actions("system-proxy:set-proxy-bypass", L("已保存系统代理例外。"), "system-proxy:preview-proxy-bypass")));

        Body.Children.Add(_runtime.View);
        await _runtime.RefreshAsync(token);
        var addresses = (await Call("app:list-local-addresses")).Rows()
            .Where(a => a.Bool("lan")).Select(a => $"{a.Str("name")} · {a.Str("address")}").ToArray();
        var state = await Call("lan-gateway:get-state");
        token.ThrowIfCancellationRequested();
        Body.Children.Insert(Body.Children.Count - 1, GatewayCard(state, addresses));
    }

    private static Border GatewayCard(JsonElement initial, string[] addresses)
    {
        var details = Stack();
        void Display(JsonElement state)
        {
            var enabled = state.Bool("enabled");
            details.Children.Clear();
            details.Children.Add(Label(enabled ? L("网关模式已开启") : L("网关模式未开启")));
            if (state.Str("mode") == "unsupported")
            {
                details.Children.Add(Label(L("当前系统不支持网关模式。"), true));
                return;
            }
            if (state.Str("error").Length > 0) details.Children.Add(Label(state.Str("error")));
            if (enabled && state.Get("tunPresent").ValueKind == JsonValueKind.False)
                details.Children.Add(Label(L("当前未检测到 TUN 网卡。"), true));
            details.Children.Add(ActionButton(enabled ? L("关闭网关模式") : L("开启网关模式"), async () =>
            {
                if (!enabled && !await Confirm(L("开启网关模式"), L("将为本机局域网和 TUN 网卡启用 IPv4 转发，可能需要管理员权限。请确认你有权管理此网络。"))) return;
                var device = (await Call("tun-config:get")).Get("config").Str("device");
                if (device == "Mihomo") device = $"{(await Call("app:get-brand")).Str("shortName")} TUN";
                Display(await Call("lan-gateway:set-enabled", !enabled, device));
            }));
            foreach (var item in state.Get("interfaces").Rows())
                details.Children.Add(Label($"{item.Str("name")} · {(item.Bool("forwarding") ? L("允许转发") : L("未转发"))}", true));
        }
        Display(initial);
        return Card(L("局域网网关"), Label(L("网关模式需要 TUN 和可用的局域网网卡。"), true), details,
            Label(addresses.Length == 0 ? L("未找到局域网地址") : string.Join(Environment.NewLine, addresses)));
    }
}
