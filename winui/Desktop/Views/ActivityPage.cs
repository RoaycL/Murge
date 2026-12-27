using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Client.Views;

internal sealed partial class ActivityPage : NativePage
{
    private readonly TextBlock network = Label(L("正在检查内核状态…"));
    private readonly Grid live = new() { ColumnSpacing = 15, RowSpacing = 15, Visibility = Visibility.Collapsed };
    private readonly Grid context;
    private readonly StackPanel offline;
    private readonly TextBlock networkName = Dashboard.Heading("");
    private readonly TextBlock profile = Dashboard.Heading("");
    private readonly TextBlock modeName = Dashboard.Heading("");
    private readonly SpeedCard upRate = new(L("上传"), "UploadLine");
    private readonly SpeedCard downRate = new(L("下载"), "DownloadLine");
    private readonly TextBlock connections = Label("—");
    private readonly TextBlock directCount = Label("", true);
    private readonly TextBlock memory = Label("", true);
    private readonly StackPanel top = new() { Spacing = 12 };
    private readonly TextBlock latency = Dashboard.Heading("—");
    private readonly TextBlock proxyDelay = Dashboard.Heading("—");
    private readonly TextBlock dnsDelay = Dashboard.Heading("—");
    private readonly TextBlock directLatency = Label("—");
    private readonly Button diagnose;
    private readonly TextBlock node = Caption(L("当前策略"));
    private readonly TextBlock gateway = Dashboard.Heading("—");
    private readonly TextBlock bandwidth = Label("");
    private readonly TextBlock services = Label("");
    private readonly TextBlock ip = Label("");
    private readonly ComboBox service = new()
    {
        ItemsSource = new[] { L("全部服务"), "ChatGPT", "Gemini", "Claude", "Grok", "Netflix", "Disney+", "TikTok",
            "YouTube", "GitHub", "Spotify" },
        SelectedIndex = 0, MinWidth = 132
    };
    private int rank;
    private bool proxyOnly;

    private JsonElement[] active = [];
    private long timestamp, upload, download;
    private string mode = "";
    private bool switching;
    private int generation, ipRequest, probeVersion;
    public override bool AutoRefresh => true;

    public ActivityPage()
    {
        AutomationProperties.SetName(service, L("检测服务"));
        service.SelectionChanged += (_, _) => services.Text = "";
        var external = Dashboard.Heading("—");
        ip.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => external.Text = ip.Text.Length == 0 ? "—" : ip.Text);
        context = Dashboard.Columns(ContextAction(L("网络"), networkName, ShowNetwork, showArrow: false),
            ContextAction(L("配置"), profile, () => { Navigate("/profiles"); return Task.CompletedTask; }),
            ContextAction(L("出站模式"), modeName, ChangeMode),
            ContextAction(L("外部 IP"), external, () => ip.Text.Length > 0 ? HideIp() : RevealIp(), emptyHint: L("点击查询出口 IP")));
        context.Visibility = Visibility.Collapsed;
        offline = Stack(network, Row(Link(L("前往概览"), "/overview"), Link(L("管理配置"), "/profiles"),
            Dashboard.Quiet(L("网络信息"), ShowNetwork)));
        Body.Spacing = 15;
        Body.Children.Add(offline);
        Body.Children.Add(context);
        Body.Children.Add(report);
        Body.Children.Add(live);
        BuildDashboard();
        upRate.Plot.SizeChanged += (_, _) => Plot();
        downRate.Plot.SizeChanged += (_, _) => Plot();

        async Task RevealIp()
        {
            var current = ++ipRequest;
            ip.Text = L("正在查询出口 IP…");
            JsonElement result;
            try { result = await Call("runtime:get-external-ip"); }
            catch { if (current == ipRequest) ip.Text = ""; throw; }
            if (!IsLoaded || current != ipRequest) return;
            ip.Text = result.ValueKind == JsonValueKind.String ? result.GetString()! : L("无法获取出口 IP，请检查内核与网络。");
        }
        Task HideIp()
        {
            ipRequest++;
            ip.Text = "";
            return Task.CompletedTask;
        }
        var reveal = Dashboard.Quiet(L("查询出口 IP"), RevealIp);
        var hide = Dashboard.Quiet(L("隐藏出口 IP"), HideIp, "\uED1A");
        hide.IsEnabled = false;
        ip.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => hide.IsEnabled = ip.Text.Length > 0);
        diagnose = Dashboard.Quiet(L("网络诊断"), TestLatency);
        AddCard("tools", L("网络检测"), Link(L("DNS 查询"), "/dns"),
            Dashboard.Line(Caption(L("直连延迟")), Row(directLatency, diagnose)),
            Dashboard.Line(Caption(L("带宽")), Dashboard.Quiet(L("带宽测速"), TestBandwidth)), bandwidth,
            Row(service, ActionButton(L("检测可用性"), TestServices)), services,
            Row(reveal, hide), ip);
        foreach (var text in new[] { services, ip, bandwidth })
        {
            text.Visibility = Visibility.Collapsed;
            text.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
                text.Visibility = text.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible);
        }
        InitializeCards();
        Body.Children.Add(Row(Link(L("内核与服务"), "/overview"), Link(L("选择策略"), "/policies"),
            Dashboard.Quiet(L("流量历史"), ShowUsage), Dashboard.Quiet(L("排列卡片"), EditCards)));
        var details = Row(directCount, memory, upRate.Total, downRate.Total);
        details.Visibility = live.Visibility;
        live.RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => details.Visibility = live.Visibility);
        Body.Children.Add(details);
        Unloaded += (_, _) => ip.Text = "";
    }

    private static Button ContextAction(string label, TextBlock value, Func<Task> action, bool showArrow = true, string? emptyHint = null)
    {
        var button = Dashboard.Quiet(label, action);
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Left;
        button.Padding = new Thickness(0, 2, 0, 2);
        value.TextTrimming = TextTrimming.CharacterEllipsis;
        value.TextWrapping = TextWrapping.NoWrap;
        value.FontSize = Ui.Scale(16);
        button.Content = new StackPanel { Spacing = 3, IsHitTestVisible = false,
            Children = { Caption(showArrow ? label + "  ▾" : label), value } };
        AutomationProperties.SetName(button, label);
        if (emptyHint != null)
        {
            ToolTipService.SetToolTip(button, emptyHint);
            AutomationProperties.SetHelpText(button, emptyHint);
        }
        value.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
        {
            var hint = emptyHint != null && value.Text == "—" ? emptyHint : value.Text;
            ToolTipService.SetToolTip(button, hint);
            AutomationProperties.SetHelpText(button, hint);
        });
        return button;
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
            "starting" => L("正在启动内核，就绪后会自动刷新。"),
            "stopping" => L("正在停止内核。"),
            "stopped" => L("内核已停止。请前往概览启动内核。"),
            "failed" => L("内核启动失败。请前往概览重试或修复服务。"),
            _ => L("无法获取内核状态，请前往概览检查服务。")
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
            latency.Text = directLatency.Text = proxyDelay.Text = dnsDelay.Text = gateway.Text = "—";
            node.Text = L("当前策略");
            ResetTraffic();
            return;
        }
        if (timestamp == 0) network.Text = L("内核正在运行，正在读取网络状态…");
        var summary = await Call("runtime:get-summary");
        var config = await Call("mihomo:get-config");
        var snapshot = await Call("mihomo:get-connections");
        if (token.IsCancellationRequested || version != generation) return;
        live.Visibility = Visibility.Visible;
        mode = config.Str("mode");
        var label = mode switch { "rule" => L("规则判定"), "global" => L("全局代理"), "direct" => L("直接连接"), _ => L("模式未知") };
        offline.Visibility = Visibility.Collapsed;
        context.Visibility = Visibility.Visible;
        networkName.Text = summary.Str("networkName", L("未识别网络"));
        profile.Text = summary.Str("profileName", L("管理配置"));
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
        memory.Text = LF($"内存 {Format.Bytes(snapshot.Int("memory"))}");
        (timestamp, upload, download) = (now, up, down);
        active = snapshot.Get("connections").Rows().ToArray();
        TrafficHistory.Observe(active);
        ObserveTraffic();
        ShowRanking();
        await RefreshCards(token);
    }

    private async Task ChangeMode()
    {
        string[] modes = ["rule", "global", "direct"];
        var selection = new ComboBox { Header = L("出站模式"), ItemsSource = new[] { L("规则"), L("全局"), L("直连") }, SelectedIndex = Array.IndexOf(modes, mode) };
        var form = Stack(selection, Label(L("只更改当前内核的出站模式。切换时将断开现有连接。"), true));
        if (await Dialog(L("切换出站模式"), form, L("切换")).ShowAsync() != ContentDialogResult.Primary) return;
        if (selection.SelectedIndex < 0) throw new InvalidOperationException(L("请先选择出站模式。"));
        var requested = modes[selection.SelectedIndex];
        if (mode == requested) return;
        switching = true;
        generation++;
        try
        {
            await Call("mihomo:patch-config", new { mode = requested });
            var config = await Call("mihomo:get-config");
            if (config.Str("mode") != requested) throw new InvalidOperationException(L("内核未应用所选模式，请刷新确认。"));
        }
        finally { switching = false; }
        if (IsLoaded) await Ui.Window.RefreshAsync();
    }

    private async Task TestLatency()
    {
        var current = probeVersion;
        latency.Text = directLatency.Text = proxyDelay.Text = dnsDelay.Text = gateway.Text = "—";
        node.Text = L("当前策略");
        latency.Text = "···";
        JsonElement result;
        try { result = await Call("mihomo:internet-latency"); }
        catch { if (current == probeVersion) latency.Text = "—"; throw; }
        if (!IsLoaded || current != probeVersion) return;
        string Ms(string key) => result.Get(key) is { ValueKind: JsonValueKind.Number } value ? $"{value} ms" : L("无法测量");
        latency.Text = result.Get("proxyMs").ValueKind == JsonValueKind.Number ? result.Get("proxyMs").ToString() : "—";
        proxyDelay.Text = Ms("proxyMs");
        directLatency.Text = Ms("directMs");
        node.Text = result.Str("proxyNode", L("当前策略"));
        gateway.Text = Ms("gatewayMs");
        dnsDelay.Text = Ms("dnsMs");
    }

    private async Task TestBandwidth()
    {
        var current = probeVersion;
        if (!await Confirm(L("带宽测速"), L("将通过当前策略下载最多 50 MB、上传最多 20 MB，确定继续吗？"))) return;
        if (!IsLoaded || current != probeVersion) return;
        bandwidth.Text = "";
        var result = await Call("network:bandwidth-test");
        if (!IsLoaded || current != probeVersion) return;
        string Rate(string key) => result.Get(key) is { ValueKind: JsonValueKind.Number } value ? $"{value} Mbps" : L("无法测量");
        bandwidth.Text = LF($"下载 {Rate("downMbps")}   上传 {Rate("upMbps")}");
    }

    private async Task TestServices()
    {
        if (service.SelectedItem is not string selected) throw new InvalidOperationException(L("请选择要检测的服务。"));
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
        if (!result.Rows().Any()) throw new InvalidOperationException(L("未收到服务检测结果，请稍后重试。"));
        services.Text = string.Join("\n", result.Rows().Select(service =>
        {
            var state = service.Str("status") switch { "supported" => L("可用"), "unsupported" => L("不可用"), _ => L("未能确认") };
            return $"{service.Str("name")}   {state}   {service.Str("region")}";
        }));
    }
}
