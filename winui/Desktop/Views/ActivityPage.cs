using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Client.Views;

internal sealed partial class ActivityPage : NativePage
{
    private readonly TextBlock network = Label("正在检查内核状态…");
    private readonly StackPanel live = new() { Spacing = 15, Visibility = Visibility.Collapsed };
    private readonly Grid context;
    private readonly StackPanel offline;
    private readonly TextBlock networkName = Dashboard.Heading("");
    private readonly TextBlock profile = Dashboard.Heading("");
    private readonly TextBlock modeName = Dashboard.Heading("");
    private readonly SpeedCard upRate = new("上传", "UploadLine");
    private readonly SpeedCard downRate = new("下载", "DownloadLine");
    private readonly TextBlock connections = Label("—");
    private readonly TextBlock directCount = Label("", true);
    private readonly TextBlock memory = Label("", true);
    private readonly StackPanel top = new() { Spacing = 12 };
    private readonly TextBlock latency = Label("—");
    private readonly TextBlock directLatency = Label("—");
    private readonly TextBlock node = Label("当前策略", true);
    private readonly TextBlock gateway = Label("网关与 DNS", true);
    private readonly TextBlock bandwidth = Label("");
    private readonly TextBlock services = Label("");
    private readonly TextBlock ip = Label("");
    private readonly ComboBox service = new()
    {
        ItemsSource = new[] { "全部服务", "ChatGPT", "Gemini", "Claude", "Grok", "Netflix", "Disney+", "TikTok",
            "YouTube", "GitHub", "Spotify" },
        SelectedIndex = 0, MinWidth = 132
    };
    private readonly ComboBox rank = new()
    {
        ItemsSource = new[] { "按进程", "按目标", "按出口" }, SelectedIndex = 0
    };

    private JsonElement[] active = [];
    private long timestamp, upload, download;
    private string mode = "";
    private bool switching;
    private int generation, ipRequest, probeVersion;
    public override bool AutoRefresh => true;

    public ActivityPage()
    {
        rank.SelectionChanged += (_, _) => ShowRanking();
        AutomationProperties.SetName(rank, "流量排行分组");
        AutomationProperties.SetName(service, "检测服务");
        service.SelectionChanged += (_, _) => services.Text = "";
        var external = Dashboard.Heading("点击显示");
        ip.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => external.Text = ip.Text.Length == 0 ? "点击显示" : ip.Text);
        context = Dashboard.Columns(ContextAction("网络", networkName, ShowNetwork),
            ContextAction("配置", profile, () => { Navigate("/profiles"); return Task.CompletedTask; }),
            ContextAction("出站模式", modeName, ChangeMode), ContextAction("外部 IP", external, () => ip.Text.Length > 0 ? HideIp() : RevealIp()));
        context.Visibility = Visibility.Collapsed;
        offline = Stack(network, Row(Link("前往概览", "/overview"), Link("管理配置", "/profiles"),
            Dashboard.Quiet("网络信息", ShowNetwork)));
        Button Tool(string title, string icon, Func<Task> action)
        {
            var button = Dashboard.Quiet(title, action);
            button.Padding = new Thickness(7);
            button.Content = AppIcons.Create(icon, 16);
            AutomationProperties.SetName(button, title);
            ToolTipService.SetToolTip(button, title);
            return button;
        }
        Body.Children.Add(Dashboard.Line(Stack(offline, context), Row(
            Tool("内核与服务", "Cpu", () => { Navigate("/overview"); return Task.CompletedTask; }),
            Tool("选择策略", "Route", () => { Navigate("/policies"); return Task.CompletedTask; }),
            Tool("流量历史", "History", ShowUsage),
            Tool("排列卡片", "Settings2", EditCards)), stackBelow: 604));
        Body.Children.Add(report);
        Body.Children.Add(live);

        connections.Style = StyleFor("TitleTextBlockStyle");
        var overview = Card("", Dashboard.Line(Caption("活动连接"), Link("连接详情", "/connections")),
            Dashboard.Line(connections, memory), Dashboard.Line(directCount, Row(Link("进程", "/processes"), Link("设备", "/devices"))));
        cards.Add("traffic", ("实时流量", new Border { Child = Dashboard.Pair(overview, Dashboard.Columns(upRate.View, downRate.View), 600) }));
        upRate.Plot.SizeChanged += (_, _) => Plot();
        downRate.Plot.SizeChanged += (_, _) => Plot();
        AddCard("top", "流量排行", rank, top);

        async Task RevealIp()
        {
            var current = ++ipRequest;
            ip.Text = "正在查询出口 IP…";
            JsonElement result;
            try { result = await Call("runtime:get-external-ip"); }
            catch { if (current == ipRequest) ip.Text = ""; throw; }
            if (!IsLoaded || current != ipRequest) return;
            ip.Text = result.ValueKind == JsonValueKind.String ? result.GetString()! : "无法获取出口 IP，请检查内核与网络。";
        }
        Task HideIp()
        {
            ipRequest++;
            ip.Text = "";
            return Task.CompletedTask;
        }
        var reveal = Dashboard.Quiet("查询出口 IP", RevealIp);
        var hide = Dashboard.Quiet("隐藏出口 IP", HideIp, "\uED1A");
        hide.IsEnabled = false;
        ip.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => hide.IsEnabled = ip.Text.Length > 0);
        AddCard("tools", "网络检测", ActionButton("测试延迟", TestLatency),
            Dashboard.Columns(Metric("\uE128", "代理", latency, node), Metric("\uE774", "直连", directLatency, gateway)),
            Row(Dashboard.Quiet("带宽测速", TestBandwidth), Link("DNS 查询", "/dns")), bandwidth,
            Row(service, ActionButton("检测可用性", TestServices)), services,
            Row(reveal, hide), ip);
        foreach (var text in new[] { services, ip, bandwidth })
        {
            text.Visibility = Visibility.Collapsed;
            text.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
                text.Visibility = text.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible);
        }
        InitializeCards();
        Unloaded += (_, _) => ip.Text = "";
    }

    private static Button ContextAction(string label, TextBlock value, Func<Task> action)
    {
        var button = Dashboard.Quiet(label, action);
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Left;
        button.Padding = new Thickness(5, 3, 5, 3);
        value.TextTrimming = TextTrimming.CharacterEllipsis;
        value.TextWrapping = TextWrapping.NoWrap;
        value.FontSize = Ui.Scale(16);
        button.Content = new StackPanel { Spacing = 3, IsHitTestVisible = false,
            Children = { Caption(label + "  ▾"), value } };
        AutomationProperties.SetName(button, label);
        value.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
        {
            ToolTipService.SetToolTip(button, value.Text);
            AutomationProperties.SetHelpText(button, value.Text);
        });
        return button;
    }

    private static StackPanel Metric(string glyph, string title, TextBlock value, TextBlock detail)
    {
        value.Style = StyleFor("SubtitleTextBlockStyle");
        var caption = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6,
            Children = { new FontIcon { Glyph = glyph, FontSize = 14 }, Label(title, true) } };
        return new StackPanel { Spacing = 5, Children = { caption, value, detail } };
    }

    internal static Button Link(string title, string route) => Dashboard.Quiet(title, () =>
    {
        Navigate(route);
        return Task.CompletedTask;
    });

    internal static string? Unavailable(JsonElement kernel)
    {
        var phase = kernel.Str("phase");
        if (phase == "running") return null;
        var message = phase switch
        {
            "starting" => "正在启动内核，就绪后会自动刷新。",
            "stopping" => "正在停止内核。",
            "stopped" => "内核已停止。请前往概览启动内核。",
            "failed" => "内核启动失败。请前往概览重试或修复服务。",
            _ => "无法获取内核状态，请前往概览检查服务。"
        };
        return kernel.Str("lastError") is { Length: > 0 } error ? $"{message}\n{error}" : message;
    }

    protected override async Task LoadAsync(CancellationToken token)
    {
        if (switching) return;
        var version = ++generation;
        var kernel = await Call("kernel:get-status");
        if (token.IsCancellationRequested || version != generation) return;
        if (Unavailable(kernel) is { } message)
        {
            live.Visibility = context.Visibility = Visibility.Collapsed;
            offline.Visibility = Visibility.Visible;
            network.Text = message;
            timestamp = 0;
            samples.Clear();
            refreshed = 0;
            probeVersion++;
            Plot();
            active = [];
            ipRequest++;
            ip.Text = bandwidth.Text = services.Text = "";
            latency.Text = directLatency.Text = "—";
            node.Text = "当前策略";
            gateway.Text = "网关与 DNS";
            return;
        }
        if (timestamp == 0) network.Text = "内核正在运行，正在读取网络状态…";
        var summary = await Call("runtime:get-summary");
        var config = await Call("mihomo:get-config");
        var snapshot = await Call("mihomo:get-connections");
        if (token.IsCancellationRequested || version != generation) return;
        live.Visibility = Visibility.Visible;
        mode = config.Str("mode");
        var label = mode switch { "rule" => "规则", "global" => "全局", "direct" => "直连", _ => "模式未知" };
        offline.Visibility = Visibility.Collapsed;
        context.Visibility = Visibility.Visible;
        networkName.Text = summary.Str("networkName", "未识别网络");
        profile.Text = summary.Str("profileName", "管理配置");
        modeName.Text = label;
        var now = Stopwatch.GetTimestamp();
        var seconds = Stopwatch.GetElapsedTime(timestamp, now).TotalSeconds;
        string Speed(long current, long previous) => timestamp == 0 || seconds is <= 0 or >= 15 || current < previous
            ? "—" : Format.Bytes((long)((current - previous) / seconds)) + "/s";
        var up = snapshot.Int("uploadTotal");
        var down = snapshot.Int("downloadTotal");
        if (timestamp != 0 && seconds is > 0 and < 15 && up >= upload && down >= download)
            samples.Enqueue(((up - upload) / seconds, (down - download) / seconds));
        else samples.Clear();
        if (samples.Count > 60) samples.Dequeue();
        Plot();
        upRate.Update(Speed(up, upload), up);
        downRate.Update(Speed(down, download), down);
        memory.Text = $"内存 {Format.Bytes(snapshot.Int("memory"))}";
        (timestamp, upload, download) = (now, up, down);
        active = snapshot.Get("connections").Rows().ToArray();
        TrafficHistory.Observe(active);
        var direct = active.Count(row => ExitOf(row) == "DIRECT");
        connections.Text = active.Length.ToString("N0");
        directCount.Text = $"直连 {direct:N0} 条";
        ShowRanking();
        await RefreshCards(token);
    }

    private static string ExitOf(JsonElement row) =>
        row.Get("chains").Rows().FirstOrDefault() is { ValueKind: JsonValueKind.String } first ? first.GetString()! : "未知出口";

    private void ShowRanking()
    {
        var rows = active.GroupBy(row =>
        {
            var m = row.Get("metadata");
            return rank.SelectedIndex switch
            {
                1 => m.Str("host") is { Length: > 0 } host ? host : m.Str("destinationIP", "未知目标"),
                2 => ExitOf(row),
                _ => m.Str("process") is { Length: > 0 } process ? process : "未知进程"
            };
        }).Select(g => (g.Key, Size: g.Sum(item => item.Int("upload") + item.Int("download"))))
            .OrderByDescending(g => g.Size).Take(5);
        var ranked = rows.ToArray();
        top.Children.Clear();
        if (ranked.Length == 0) top.Children.Add(Label("当前没有活跃连接。", true));
        foreach (var row in ranked)
        {
            var name = Label(row.Key);
            name.TextWrapping = TextWrapping.NoWrap;
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            ToolTipService.SetToolTip(name, row.Key);
            top.Children.Add(new StackPanel { Spacing = 4, Children =
            {
                Dashboard.Line(name, Label(Format.Bytes(row.Size), true)),
                new ProgressBar { Minimum = 0, Maximum = Math.Max(1, ranked[0].Size), Value = row.Size }
            } });
        }
    }

    private async Task ChangeMode()
    {
        string[] modes = ["rule", "global", "direct"];
        var selection = new ComboBox { Header = "出站模式", ItemsSource = new[] { "规则", "全局", "直连" }, SelectedIndex = Array.IndexOf(modes, mode) };
        var form = Stack(selection, Label("只更改当前内核的出站模式。切换时将断开现有连接。", true));
        if (await Dialog("切换出站模式", form, "切换").ShowAsync() != ContentDialogResult.Primary) return;
        if (selection.SelectedIndex < 0) throw new InvalidOperationException("请先选择出站模式。");
        var requested = modes[selection.SelectedIndex];
        if (mode == requested) return;
        switching = true;
        generation++;
        try
        {
            await Call("mihomo:patch-config", new { mode = requested });
            var config = await Call("mihomo:get-config");
            if (config.Str("mode") != requested) throw new InvalidOperationException("内核未应用所选模式，请刷新确认。");
        }
        finally { switching = false; }
        if (IsLoaded) await Ui.Window.RefreshAsync();
    }

    private async Task TestLatency()
    {
        var current = probeVersion;
        latency.Text = directLatency.Text = "—";
        node.Text = "当前策略";
        gateway.Text = "网关与 DNS";
        var result = await Call("mihomo:internet-latency");
        if (!IsLoaded || current != probeVersion) return;
        string Ms(string key) => result.Get(key) is { ValueKind: JsonValueKind.Number } value ? $"{value} ms" : "无法测量";
        latency.Text = Ms("proxyMs");
        directLatency.Text = Ms("directMs");
        node.Text = result.Str("proxyNode", "当前策略");
        gateway.Text = $"网关 {Ms("gatewayMs")}  ·  DNS {Ms("dnsMs")}";
    }

    private async Task TestBandwidth()
    {
        var current = probeVersion;
        if (!await Confirm("带宽测速", "将通过当前策略下载最多 50 MB、上传最多 20 MB，确定继续吗？")) return;
        if (!IsLoaded || current != probeVersion) return;
        bandwidth.Text = "";
        var result = await Call("network:bandwidth-test");
        if (!IsLoaded || current != probeVersion) return;
        string Rate(string key) => result.Get(key) is { ValueKind: JsonValueKind.Number } value ? $"{value} Mbps" : "无法测量";
        bandwidth.Text = $"下载 {Rate("downMbps")}   上传 {Rate("upMbps")}";
    }

    private async Task TestServices()
    {
        if (service.SelectedItem is not string selected) throw new InvalidOperationException("请选择要检测的服务。");
        var current = probeVersion;
        services.Text = "";
        service.IsEnabled = false;
        JsonElement result;
        try
        {
            result = service.SelectedIndex == 0 ? await Call("network:unlock-test-all")
                : await Call("network:unlock-test-one", selected);
        }
        finally { service.IsEnabled = true; }
        if (!IsLoaded || current != probeVersion) return;
        if (!result.Rows().Any()) throw new InvalidOperationException("未收到服务检测结果，请稍后重试。");
        services.Text = string.Join("\n", result.Rows().Select(service =>
        {
            var state = service.Str("status") switch { "supported" => "可用", "unsupported" => "不可用", _ => "未能确认" };
            return $"{service.Str("name")}   {state}   {service.Str("region")}";
        }));
    }
}
