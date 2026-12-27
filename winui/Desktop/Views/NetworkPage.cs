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
        Body.Children.Add(Caption("管理 TUN 虚拟网卡、网络接管、网关模式和系统代理绕过设置。也可在概览页快速切换。"));
        Body.Children.Add(new Border
        {
            Height = 1, Margin = new Thickness(0, 8, 0, 0),
            Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"]
        });

        var tun = new SettingsForm(config, this);
        var title = Dashboard.Heading("TUN 设置");
        title.FontSize = Ui.Scale(15);
        Body.Children.Add(new StackPanel { Spacing = 4, Children =
        {
            title, Caption("设置虚拟网卡的协议栈、设备名称、最大传输单元、自动路由和 DNS 劫持。保存后在下次启用 TUN 时生效。")
        }});
        var protocol = tun.Pick("stack", "协议栈", ("mixed", "mixed"), ("system", "system"), ("gvisor", "gVisor"));
        protocol.HorizontalAlignment = HorizontalAlignment.Stretch;
        var device = tun.Input("device", "设备名称");
        device.MinWidth = 0;
        device.IsSpellCheckEnabled = false;
        device.IsTextPredictionEnabled = false;
        var mtu = tun.Number("mtu", "最大传输单元", 576);
        mtu.Width = double.NaN;
        mtu.Header = Caption("最大传输单元（576–65535）");
        protocol.Header = Caption("协议栈");
        device.Header = Caption("设备名称");
        Body.Children.Add(Group("栈与设备", TileGrid(new FrameworkElement[] { protocol, device, mtu }, 168, 10)));
        Body.Children.Add(Group("路由行为", TileGrid(new FrameworkElement[]
        {
            tun.Flag("autoRoute", "自动设置路由"), tun.Flag("autoDetectInterface", "自动检测出口网卡"),
            tun.Flag("strictRoute", "严格路由")
        }, 168, 10)));
        Body.Children.Add(Group("DNS 劫持", tun.Lines("dnsHijack", "劫持地址（每行一个）")));
        var routes = tun.Lines("routeAddress", "接管地址（每行一个 IP 或 CIDR）");
        var exclusions = tun.Lines("routeExcludeAddress", "排除地址（每行一个 IP 或 CIDR）");
        routes.PlaceholderText = "192.168.0.0/16";
        exclusions.PlaceholderText = "10.0.0.0/8";
        Body.Children.Add(Group("路由地址", Dashboard.Pair(routes, exclusions, 460)));
        var actions = tun.Actions("tun-config:set", "已保存网卡参数，下次启动 TUN 时生效。", "tun-config:preview",
            inspect: SettingsForm.Inspect("tun", "TUN"));
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        Body.Children.Add(actions);

        var proxy = new SettingsForm(bypass, this);
        Body.Children.Add(Card("系统代理例外",
            proxy.Flag("enabled", "使用自定义例外列表"),
            Label("始终保留本机和内网的默认例外。启用后使用下方列表，关闭后沿用 Windows 原有设置。", true),
            proxy.Lines("customEntries", "例外地址（每行一项）"),
            proxy.Actions("system-proxy:set-proxy-bypass", "已保存系统代理例外。", "system-proxy:preview-proxy-bypass")));

        Body.Children.Add(_runtime.View);
        await _runtime.RefreshAsync(token);
        var addresses = (await Call("app:list-local-addresses")).Rows()
            .Where(a => a.Bool("lan")).Select(a => $"{a.Str("name")} · {a.Str("address")}").ToArray();
        var state = await Call("lan-gateway:get-state");
        token.ThrowIfCancellationRequested();
        Body.Children.Insert(Body.Children.Count - 1, GatewayCard(state, addresses));
    }

    private static TextBlock Caption(string text) => new()
    {
        Text = text, Style = StyleFor("ColumnLabel"), FontSize = Ui.Scale(11), TextWrapping = TextWrapping.Wrap
    };

    private static Border Group(string title, FrameworkElement fields)
    {
        var card = Card("", new StackPanel { Spacing = 5, Children = { Caption(title), fields } });
        card.CornerRadius = new CornerRadius(10);
        card.Padding = new Thickness(12, 8, 12, 12);
        return card;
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
