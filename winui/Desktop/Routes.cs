using Client.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Client;

internal sealed record Route(string Id, string Title, string Glyph, Func<Page> Create, string Group = "", bool Hidden = false)
{
    internal static readonly Route[] All =
    [
        new("activity", "活动", "\uE9D9", () => new ActivityPage(), "客户端"),
        new("overview", "概览", "\uECA5", () => new OverviewPage(), "客户端"),
        new("connections", "连接", "\uE968", () => new ConnectionsPage(), "客户端"),
        new("processes", "进程", "\uECAA", () => new ProcessesPage(), "客户端"),
        new("devices", "设备", "\uE772", () => new DevicesPage(), "客户端", true),
        new("policies", "策略", "\uE8AB", () => new PoliciesPage(), "代理"),
        new("rules", "规则", "\uE8FD", () => new RulesPage(), "代理"),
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
        new("local-rules", "本地规则", "\uE8FD", () => new LocalRulesPage()),
        new("local-nodes", "本地节点与策略组", "\uE8AB", () => new LocalNodesPage()),
        new("sidebar", "侧边栏布局", "\uE700", () => new SidebarPage())
    ];

    internal static Route Find(string id) => All.FirstOrDefault(r => r.Id == id)
        ?? throw new ArgumentException($"找不到页面 {id}。");
}

internal sealed partial class MorePage : NativePage
{
    private static string Hint(string id) => id switch
    {
        "general" => "启动、窗口、代理守护与备份",
        "appearance" => "主题、字体、动态效果与侧边栏布局",
        "network" => "TUN、系统代理例外与局域网网关",
        "dns-sniffer" => "解析模式、服务器与域名嗅探",
        "kernel-settings" => "端口、控制器与内核版本",
        "logs" => "筛选运行日志，导出诊断报告",
        "about" => "应用版本、更新与诊断信息",
        "dns" => "测试域名解析，管理 DNS 缓存",
        "providers" => "查看和更新代理集合与规则集合",
        "local-rules" => "管理本地分流规则与订阅修改",
        "local-nodes" => "导入节点，创建和编辑策略组",
        "devices" => "局域网设备与流量",
        "substore" => "订阅管理与转换",
        _ => "可在“外观”中恢复侧边栏入口"
    };

    private static Button Link(Route route)
    {
        static Brush Color(string key) => (Brush)Application.Current.Resources[key];
        var button = ActionButton(route.Title, () => { Navigate(route.Id); return Task.CompletedTask; });
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.VerticalAlignment = VerticalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.MinHeight = 72;
        button.Padding = new Thickness(14, 10, 14, 10);
        button.CornerRadius = new CornerRadius(14);
        button.Background = Color("CardBackgroundFillColorDefaultBrush");
        button.BorderBrush = Color("DividerStrokeColorDefaultBrush");
        button.Foreground = Color("TextFillColorPrimaryBrush");
        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = new Border
        {
            Width = 32, Height = 32, CornerRadius = new CornerRadius(8),
            Background = Color("ButtonBackground"), BorderBrush = Color("DividerStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1), Child = new FontIcon { Glyph = route.Glyph, FontSize = 20 }
        };
        var hint = Hint(route.Id);
        var text = Stack(
            new TextBlock { Text = route.Title, Style = StyleFor("BodyStrongTextBlockStyle"), TextWrapping = TextWrapping.Wrap },
            new TextBlock { Text = hint, Style = StyleFor("ColumnLabel"), TextWrapping = TextWrapping.Wrap });
        text.VerticalAlignment = VerticalAlignment.Center;
        text.Spacing = 4;
        var arrow = new FontIcon { Glyph = "\uE76C", FontSize = 14, Foreground = Color("TextFillColorSecondaryBrush") };
        Grid.SetColumn(text, 1);
        Grid.SetColumn(arrow, 2);
        grid.Children.Add(icon);
        grid.Children.Add(text);
        grid.Children.Add(arrow);
        button.Content = grid;
        AutomationProperties.SetName(button, route.Title);
        AutomationProperties.SetHelpText(button, hint);
        return button;
    }

    private static Grid Menu(IEnumerable<Route> routes)
    {
        const double minWidth = 280, gap = 15;
        var grid = new Grid { ColumnSpacing = gap, RowSpacing = 14 };
        var links = routes.Select(Link).ToArray();
        foreach (var link in links) grid.Children.Add(link);

        // Reflow the existing controls at column breakpoints, keeping keyboard focus.
        void Reflow(double width)
        {
            int columns = Math.Max(1, (int)((width + gap) / (minWidth + gap)));
            if (grid.ColumnDefinitions.Count == columns) return;
            grid.ColumnDefinitions.Clear();
            grid.RowDefinitions.Clear();
            for (int i = 0; i < columns; i++) grid.ColumnDefinitions.Add(new ColumnDefinition());
            for (int i = 0; i < links.Length; i++)
            {
                if (i % columns == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Grid.SetRow(links[i], i / columns);
                Grid.SetColumn(links[i], i % columns);
            }
        }
        Reflow(0);
        grid.SizeChanged += (_, e) => Reflow(e.NewSize.Width);
        return grid;
    }

    protected override Task LoadAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string[] tools = ["dns", "providers", "local-rules", "local-nodes"];
        var settings = Route.All.Where(r => r.Group == "" && r.Id is not ("more" or "sidebar") && !tools.Contains(r.Id));
        var hidden = Ui.Window.Layout.Where(e => !e.Visible).Select(e => Route.Find(e.Id)).ToArray();
        void Section(string title, IEnumerable<Route> routes) =>
            Body.Children.Add(Stack(new TextBlock { Text = title, Style = StyleFor("SectionHeading") }, Menu(routes)));

        Body.Children.Clear();
        Body.Spacing = 22;
        Body.Children.Add(Menu(settings));
        Section("常用工具", tools.Select(Route.Find));
        if (hidden.Length != 0) Section("已从侧边栏隐藏", hidden);
        Body.Children.Add(Row(ActionButton("退出应用", () => Call("winui:quit"))));
        return Task.CompletedTask;
    }
}
