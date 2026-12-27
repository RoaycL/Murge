using Client.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Client;

internal sealed record Route(string Id, string Title, string Glyph, Func<Page> Create, string Group = "", bool Hidden = false)
{
    internal static readonly Route[] All =
    [
        new("activity", "活动", "\uE9D9", () => new ActivityPage(), "客户端"),
        new("overview", "概览", "\uE80F", () => new OverviewPage(), "客户端"),
        new("connections", "连接", "\uE968", () => new ConnectionsPage(), "客户端"),
        new("processes", "进程", "\uE7C1", () => new ProcessesPage(), "客户端"),
        new("devices", "设备", "\uE772", () => new DevicesPage(), "客户端", true),
        new("policies", "策略", "\uE8AB", () => new PoliciesPage(), "代理"),
        new("rules", "规则", "\uE9D5", () => new RulesPage(), "代理"),
        new("mitm", "解密", "\uE72E", () => new MitmPage(), "HTTP"),
        new("rewrite", "重写", "\uE70F", () => new RewritePage(), "HTTP"),
        new("profiles", "配置", "\uE8F1", () => new ProfilesPage(), "配置"),
        new("overrides", "覆写", "\uE943", () => new OverridesPage(), "配置"),
        new("resources", "外部资源", "\uE8B7", () => new ResourcesPage(), "配置"),
        new("substore", "Sub-Store", "\uE753", () => new SubStorePage(), "配置", true),
        new("more", "更多", "\uE712", () => new MorePage()),
        new("general", "通用", "\uE713", () => new GeneralPage()),
        new("appearance", "外观", "\uE790", () => new AppearancePage()),
        new("network", "网络", "\uE774", () => new NetworkPage()),
        new("dns-sniffer", "DNS 与域名嗅探", "\uE721", () => new DnsSnifferPage()),
        new("kernel-settings", "内核设置", "\uE950", () => new KernelSettingsPage()),
        new("logs", "日志", "\uE9F9", () => new LogsPage()),
        new("about", "关于", "\uE946", () => new AboutPage()),
        new("dns", "DNS 查询", "\uE71B", () => new DnsPage()),
        new("providers", "资源提供方", "\uE8B7", () => new ProvidersPage()),
        new("local-rules", "本地规则", "\uE9D5", () => new LocalRulesPage()),
        new("local-nodes", "本地节点与策略组", "\uE8AB", () => new LocalNodesPage()),
        new("sidebar", "侧边栏布局", "\uE700", () => new SidebarPage())
    ];

    internal static Route Find(string id) => All.FirstOrDefault(r => r.Id == id)
        ?? throw new ArgumentException($"找不到页面 {id}。");
}

internal sealed partial class MorePage : NativePage
{
    private static Button Link(Route route)
    {
        var button = ActionButton(route.Title, () => { Navigate(route.Id); return Task.CompletedTask; });
        button.Style = (Style)Application.Current.Resources["SubtleButtonStyle"];
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        var grid = new Grid { ColumnSpacing = 14, Padding = new Thickness(4, 6, 4, 6) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = new TextBlock { Text = route.Title, VerticalAlignment = VerticalAlignment.Center };
        var arrow = new FontIcon { Glyph = "\uE76C", FontSize = 12 };
        Grid.SetColumn(title, 1);
        Grid.SetColumn(arrow, 2);
        grid.Children.Add(new FontIcon { Glyph = route.Glyph, FontSize = 18 });
        grid.Children.Add(title);
        grid.Children.Add(arrow);
        button.Content = grid;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, route.Title);
        return button;
    }

    protected override Task LoadAsync(CancellationToken token)
    {
        Body.Children.Clear();
        Body.Children.Add(Card("应用设置", Route.All.Where(r => r.Group == "" && r.Id is not ("more" or "sidebar" or "local-rules" or "local-nodes" or "providers" or "dns")).Select(Link).ToArray()));
        Body.Children.Add(Card("常用工具", new[] { "dns", "providers", "local-rules", "local-nodes" }.Select(id => Link(Route.Find(id))).ToArray()));
        var hidden = Ui.Window.Layout.Where(e => !e.Visible).Select(e => Link(Route.Find(e.Id))).ToArray();
        if (hidden.Length != 0) Body.Children.Add(Card("未在侧边栏显示", hidden));
        Body.Children.Add(Row(ActionButton("退出应用", () => Call("winui:quit"))));
        return Task.CompletedTask;
    }
}
