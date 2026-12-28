using Client.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Client;

internal static class AppIcons
{
    // Use the original renderer's monochrome shapes. BitmapIcon follows its native foreground.
    internal static BitmapIcon Create(string name, double size = 18) => new()
    {
        UriSource = new Uri($"ms-appx:///Assets/Icons/{name}.png"),
        Width = size, Height = size, ShowAsMonochrome = true
    };
}

internal sealed record Route(string Id, string TitleKey, string Icon, Func<Page> Create, string Group = "", bool Hidden = false)
{
    // Keep stable keys in the sidebar layout and resolve them when rendering.
    internal string Title => L(TitleKey);
    internal string PageTitle => Id switch
    {
        "devices" => L("已发现设备"), "mitm" => L("HTTPS 解密"), "rewrite" => L("重写 & 映射"),
        "dns" => "DNS", "dns-sniffer" => L("DNS 与嗅探"), "kernel-settings" => L("内核"), _ => Title
    };

    internal static readonly Route[] All =
    [
        new("activity", "活动", "Activity", () => new ActivityPage(), "客户端"),
        new("overview", "概览", "LayoutDashboard", () => new OverviewPage(), "客户端"),
        new("connections", "连接", "Network", () => new ConnectionsPage(), "客户端"),
        new("processes", "进程", "AppWindow", () => new ProcessesPage(), "客户端"),
        new("devices", "设备", "Laptop", () => new DevicesPage(), "客户端", true),
        new("policies", "策略", "Route", () => new PoliciesPage(), "代理"),
        new("rules", "规则", "ListTree", () => new RulesPage(), "代理"),
        new("mitm", "解密", "LockKeyhole", () => new MitmPage(), "HTTP"),
        new("rewrite", "重写", "Replace", () => new RewritePage(), "HTTP"),
        new("profiles", "配置", "Files", () => new ProfilesPage(), "配置"),
        new("overrides", "覆写", "Braces", () => new OverridesPage(), "配置"),
        new("resources", "外部资源", "Layers", () => new ResourcesPage(), "配置"),
        new("substore", "Sub-Store", "SubStore", () => new SubStorePage(), "配置", true),
        new("more", "更多", "Settings2", () => new MorePage()),
        new("general", "通用", "SlidersHorizontal", () => new GeneralPage()),
        new("appearance", "外观", "Palette", () => new AppearancePage()),
        new("network", "网络", "Wifi", () => new NetworkPage()),
        new("dns-sniffer", "DNS 与域名嗅探", "Globe2", () => new DnsSnifferPage()),
        new("kernel-settings", "内核设置", "Cpu", () => new KernelSettingsPage()),
        new("logs", "日志", "Logs", () => new LogsPage()),
        new("about", "关于", "Info", () => new AboutPage()),
        new("dns", "DNS 查询", "Search", () => new DnsPage()),
        new("providers", "资源提供方", "Layers", () => new ProvidersPage()),
        new("profile-proxy", "代理设置", "Route", () => new ProfileProxyPage()),
        new("local-rules", "本地规则", "ListTree", () => new LocalRulesPage()),
        new("local-nodes", "本地节点与策略组", "Route", () => new LocalNodesPage()),
        new("sidebar", "侧边栏布局", "PanelLeft", () => new SidebarPage())
    ];

    internal static Route Find(string id) => All.FirstOrDefault(r => r.Id == id)
        ?? throw new ArgumentException(LF($"找不到页面 {id}。"));
}

internal sealed partial class MorePage : NativePage
{
    private static string Hint(string id) => id switch
    {
        "general" => L("启动、窗口、代理守护与延迟测试"),
        "appearance" => L("主题、对比度、动态效果与侧边栏布局"),
        "network" => L("TUN、系统代理例外与局域网网关"),
        "dns-sniffer" => L("解析模式、服务器与域名嗅探"),
        "kernel-settings" => L("端口、控制器与内核版本"),
        "logs" => L("筛选并导出运行日志"),
        "about" => L("应用版本、更新与诊断信息"),
        "dns" => L("测试域名解析，管理 DNS 缓存"),
        "providers" => L("查看和更新代理集合与规则集合"),
        "profile-proxy" => L("模式与端口"),
        "local-rules" => L("管理本地分流规则与订阅修改"),
        "local-nodes" => L("导入节点，创建和编辑策略组"),
        "devices" => L("局域网设备与流量"),
        "substore" => L("订阅管理与转换"),
        _ => L("可在“外观”中恢复侧边栏入口")
    };

    private static Button Link(Route route)
    {
        static Brush Color(string key) => (Brush)Application.Current.Resources[key];
        var title = route.Id is "dns-sniffer" or "kernel-settings" ? route.PageTitle : route.Title;
        var button = ActionButton(title, () => { Navigate(route.Id); return Task.CompletedTask; });
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.VerticalAlignment = VerticalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.MinHeight = 72;
        button.Padding = new Thickness(14, 10, 14, 10);
        button.CornerRadius = new CornerRadius(16);
        button.Background = Color("CardBackgroundFillColorDefaultBrush");
        button.BorderBrush = Color("DividerStrokeColorDefaultBrush");
        button.Foreground = Color("TextFillColorPrimaryBrush");
        if (!Ui.Window.ContrastEnabled)
        {
            button.Shadow = new ThemeShadow();
            button.Translation = new System.Numerics.Vector3(0, 0, 5);
        }
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = new Border
        {
            Width = 32, Height = 32, CornerRadius = new CornerRadius(10),
            Background = Color("ButtonBackground"), BorderBrush = Color("DividerStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1), Child = AppIcons.Create(route.Icon, 22)
        };
        var hint = Hint(route.Id);
        var text = Stack(
            new TextBlock { Text = title, Style = StyleFor("BodyStrongTextBlockStyle"), FontSize = Ui.Scale(13), TextWrapping = TextWrapping.Wrap },
            new TextBlock { Text = hint, Style = StyleFor("ColumnLabel"), FontSize = Ui.Scale(11), LineHeight = Ui.Scale(16), TextWrapping = TextWrapping.Wrap });
        text.VerticalAlignment = VerticalAlignment.Center;
        text.Spacing = 4;
        var arrow = AppIcons.Create("ChevronRight", 16);
        arrow.Foreground = Color("TextFillColorSecondaryBrush");
        Grid.SetColumn(text, 1);
        Grid.SetColumn(arrow, 2);
        grid.Children.Add(icon);
        grid.Children.Add(text);
        grid.Children.Add(arrow);
        button.Content = grid;
        AutomationProperties.SetName(button, title);
        AutomationProperties.SetHelpText(button, hint);
        return button;
    }

    private static Grid Menu(IEnumerable<Route> routes) => TileGrid(routes.Select(Link), 280);

    protected override Task LoadAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string[] tools = ["dns", "providers", "local-rules", "local-nodes", "profile-proxy"];
        var settings = Route.All.Where(r => r.Group == "" && r.Id is not ("more" or "sidebar") && !tools.Contains(r.Id));
        var hidden = Ui.Window.Layout.Where(e => !e.Visible).Select(e => Route.Find(e.Id)).ToArray();
        void Section(string title, IEnumerable<Route> routes) =>
            Body.Children.Add(new StackPanel
            {
                Spacing = 12, Margin = new Thickness(0, 4, 0, 0),
                Children = { Dashboard.Heading(title, true), Menu(routes) }
            });

        Body.Children.Clear();
        Body.Spacing = 24;
        Body.Children.Add(new Border
        {
            Height = 1, Background = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"]
        });
        Body.Children.Add(Menu(settings));
        if (hidden.Length != 0) Section(L("已从侧边栏隐藏"), hidden);
        Section(L("常用工具"), tools.Select(Route.Find));
        Body.Children.Add(Row(ActionButton(L("退出应用"), () => Call("winui:quit"))));
        return Task.CompletedTask;
    }
}
