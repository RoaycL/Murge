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
    private readonly RankDisplay top = new();
    private readonly TextBlock latency = Dashboard.Heading("—");
    private readonly TextBlock proxyDelay = Dashboard.Heading("—");
    private readonly TextBlock dnsDelay = Dashboard.Heading("—");
    private readonly TextBlock directLatency = Label("—");
    private readonly TextBlock external = Dashboard.Heading("—");
    private string? externalIp;
    private long nextLatency;
    private Task? latencyInFlight;
    private readonly Button retest = new() { Style = StyleFor("SubtleButtonStyle"), MinWidth = 0, MinHeight = 0,
        Width = 22, Height = 22, Padding = new Thickness(0), Content = AppIcons.Create("RotateCw", 12) };
    private readonly TextBlock node = Caption(L("当前策略"));
    private readonly TextBlock gateway = Dashboard.Heading("—");
    private readonly TextBlock bandwidth = Label("");
    private readonly TextBlock services = Label("");
    private readonly TextBlock ip = Label("");
    private static readonly string[] ServiceNames = ["ChatGPT", "Gemini", "Claude", "Grok", "Netflix", "Disney+", "TikTok",
        "YouTube", "GitHub", "Spotify"];
    private readonly ComboBox service = new()
    {
        ItemsSource = ServiceNames.Prepend(L("全部服务")).ToArray(),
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
        var (profileCell, profiles) = ContextAction(L("配置"), profile);
        var (modeCell, modes) = ContextAction(L("出站模式"), modeName);
        profiles.Click += async (_, _) =>
        {
            try
            {
                var rows = (await Call("profiles:list")).Rows().ToArray();
                if (!profiles.IsLoaded || switching) return;
                var menu = new MenuFlyout();
                foreach (var row in rows.OrderBy(p => p.Int("createdAt")))
                {
                    var id = row.Str("id");
                    if (id.Length == 0) continue;
                    menu.Items.Add(Option(row.Str("name"), () => SelectProfile(id), row.Bool("active")));
                }
                if (menu.Items.Count != 0) menu.Items.Add(new MenuFlyoutSeparator());
                menu.Items.Add(Option(L("管理配置"), () => Go("/profiles")));
                menu.ShowAt(profiles);
            }
            catch (Exception e) { if (IsLoaded) Ui.Window.Report(e); }
        };
        modes.Click += (_, _) =>
        {
            var picker = new MenuFlyout();
            foreach (var key in new[] { "rule", "global", "direct" })
                picker.Items.Add(Option(ModeLabel(key), () => ChangeMode(key), mode == key));
            picker.ShowAt(modes);
        };
        var manage = new Button { Style = StyleFor("SubtleButtonStyle"), Content = AppIcons.Create("Ellipsis", 15),
            MinWidth = 0, Width = 26, MinHeight = 0, Height = 22, Margin = new Thickness(0, -4, 0, -4),
            Padding = new Thickness(0), Flyout = ActivityMenu() };
        ToolTipService.SetToolTip(manage, L("排列卡片"));
        AutomationProperties.SetName(manage, L("活动选项"));
        var (ipCell, address) = ContextAction(L("外部 IP"), external, manage);
        address.Click += async (_, _) =>
        {
            try { await ToggleIp(); }
            catch (Exception error) { if (IsLoaded) Ui.Window.Report(error); }
        };
        var (networkCell, adapter) = ContextAction(L("网络"), networkName, arrow: false);
        adapter.Click += async (_, _) =>
        {
            try { await ShowNetwork(); }
            catch (Exception error) { if (IsLoaded) Ui.Window.Report(error); }
        };
        context = Dashboard.Columns(networkCell, profileCell, modeCell, ipCell);
        context.MinHeight = 57;
        context.Visibility = Visibility.Collapsed;
        context.SizeChanged += (_, e) => WrapContext(e.NewSize.Width);
        offline = Stack(network, Row(Link(L("前往概览"), "/overview"), Link(L("管理配置"), "/profiles"),
            Dashboard.Quiet(L("网络信息"), ShowNetwork)));
        Body.Spacing = 6;
        Body.Children.Add(offline);
        Body.Children.Add(context);
        Body.Children.Add(live);
        BuildDashboard();
        Body.ContextFlyout = ActivityMenu();
        SetupReports();
        upRate.Plot.SizeChanged += (_, _) => Plot();
        downRate.Plot.SizeChanged += (_, _) => Plot();
        retest.Click += async (_, _) => await RefreshLatency();
        AutomationProperties.SetName(retest, L("重新测速"));
        ToolTipService.SetToolTip(retest, L("重新测速"));

        AddCard("tools", L("网络检测"), Link(L("DNS 查询"), "/dns"),
            Dashboard.Line(Caption(L("直连延迟")), Row(directLatency, Dashboard.Quiet(L("网络诊断"), OpenDiagnostics))),
            Dashboard.Line(Caption(L("带宽")), Dashboard.Quiet(L("带宽测速"), TestBandwidth)), bandwidth,
            Row(service, ActionButton(L("检测可用性"), TestServices)), services,
            Row(Dashboard.Quiet(L("查询出口 IP"), QueryIp), Dashboard.Quiet(L("隐藏出口 IP"), HideIp)), ip);
        foreach (var text in new[] { services, ip, bandwidth })
        {
            text.Visibility = Visibility.Collapsed;
            text.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
                text.Visibility = text.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible);
        }
        InitializeCards();
        Unloaded += (_, _) =>
        {
            generation++;
            probeVersion++;
            ClearIp();
        };
    }

    private static Task Go(string route) { Navigate(route); return Task.CompletedTask; }

    private MenuFlyoutItem Option(string title, Func<Task> task, bool selected = false)
    {
        var choice = new MenuFlyoutItem { Text = title };
        if (selected) choice.Icon = new FontIcon { Glyph = "\uE73E", FontSize = 12 };
        choice.Click += async (_, _) =>
        {
            if (!IsLoaded || switching || selected) return;
            try { await task(); }
            catch (Exception e) { if (IsLoaded) Ui.Window.Report(e, LF($"{title}失败")); }
        };
        return choice;
    }

    private MenuFlyout ActivityMenu()
    {
        var menu = new MenuFlyout();
        menu.Items.Add(Option(L("排列卡片"), EditCards));
        menu.Items.Add(Option(L("网络检测"), ShowTools));
        menu.Items.Add(Option(L("网络信息"), ShowNetwork));
        menu.Items.Add(Option(L("流量历史"), ShowUsage));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Option(L("内核与服务"), () => Go("/overview")));
        menu.Items.Add(Option(L("选择策略"), () => Go("/policies")));
        return menu;
    }

    private void WrapContext(double width)
    {
        bool narrow = width < Ui.Scale(470);
        if (narrow == (context.RowDefinitions.Count == 2)) return;
        context.RowDefinitions.Clear();
        context.RowSpacing = narrow ? 10 : 0;
        if (narrow)
            for (int i = 0; i < 2; i++) context.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int i = 0; i < 4; ++i)
        {
            var cell = (FrameworkElement)context.Children[i];
            Grid.SetColumnSpan(cell, narrow ? 2 : 1);
            Grid.SetColumn(cell, narrow ? i % 2 * 2 : i);
            Grid.SetRow(cell, narrow ? i / 2 : 0);
        }
    }

    private (FrameworkElement, Button) ContextAction(string label, TextBlock value, Button? manage = null, bool arrow = true)
    {
        var button = new Button { Style = StyleFor("SubtleButtonStyle"), HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Top,
            MinHeight = 0, MinWidth = 0, Padding = new Thickness(0), BorderThickness = new Thickness(0) };
        value.TextTrimming = TextTrimming.CharacterEllipsis;
        value.TextWrapping = TextWrapping.NoWrap;
        value.FontSize = Ui.Scale(16);
        value.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { Caption(label) } };
        if (arrow) title.Children.Add(new FontIcon { Glyph = "\uE70D", FontSize = 8, Foreground = Color("TextFillColorSecondaryBrush") });
        var content = new StackPanel { Spacing = 3 };
        if (manage == null) content.Children.Add(title);
        else
        {
            // The label opens network information. Only the value reveals the address.
            var open = Dashboard.Quiet(label, ShowNetwork);
            open.Content = title;
            open.MinHeight = 0;
            open.Padding = new Thickness(0);
            open.BorderThickness = new Thickness(0);
            AutomationProperties.SetName(open, L("网络信息"));
            content.Children.Add(Dashboard.Line(open, manage));
        }
        value.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
        {
            var hint = value == external && value.Text == "—" ? L("点击查询出口 IP") : value.Text;
            ToolTipService.SetToolTip(button, hint);
            AutomationProperties.SetName(button, $"{label} · {hint}");
        });
        AutomationProperties.SetName(button, label);
        if (manage == null)
        {
            content.Children.Add(value);
            button.Content = content;
            return (button, button);
        }
        button.Content = value;
        content.Children.Add(button);
        ToolTipService.SetToolTip(button, L("点击查询出口 IP"));
        return (content, button);
    }

    private static string Mask(string address)
    {
        if (address.Contains(':'))
        {
            var v6 = address.Split(':', StringSplitOptions.RemoveEmptyEntries);
            return v6.Length >= 2 ? $"{v6[0]}:•••:{v6[^1]}" : "•••";
        }
        var parts = address.Split('.');
        return parts.Length == 4 ? $"{parts[0]}.•••.•••.{parts[^1]}" : "•••";
    }

    private Task ToggleIp()
    {
        if (ip.Text.Length != 0) return HideIp();
        if (externalIp == null) return QueryIp();
        RevealIp(externalIp, ++ipRequest);
        return Task.CompletedTask;
    }

    // A tray selection can change the exit without changing the network, profile or mode.
    // Only the eye toggle may reuse a masked address. Explicit queries always contact the core.
    private async Task QueryIp()
    {
        ClearIp();
        int current = ipRequest;
        ip.Text = external.Text = L("正在查询出口 IP…");
        JsonElement result;
        try { result = await Call("runtime:get-external-ip"); }
        catch { if (current == ipRequest) ClearIp(); throw; }
        if (!IsLoaded || current != ipRequest) return;
        if (result.ValueKind != JsonValueKind.String || result.GetString() is not { Length: > 0 } found)
        {
            ClearIp();
            throw new InvalidOperationException(L("无法获取出口 IP，请检查内核与网络。"));
        }
        RevealIp(found, current);
    }

    private void RevealIp(string address, int current)
    {
        ip.Text = external.Text = externalIp = address;
        _ = MaskAfterDelay(current);
    }

    private async Task MaskAfterDelay(int current)
    {
        await Task.Delay(10_000);
        if (current == ipRequest) await HideIp();
    }

    private Task HideIp()
    {
        ++ipRequest;
        ip.Text = "";
        external.Text = externalIp == null ? "—" : Mask(externalIp);
        return Task.CompletedTask;
    }

    private void ClearIp()
    {
        geography.Text = "";
        externalIp = null;
        _ = HideIp();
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
            UpdatePulse();
            offline.Visibility = Visibility.Visible;
            network.Text = message;
            timestamp = 0;
            samples.Clear();
            ResetWidgetSamples();
            probeVersion++;
            Plot();
            active = [];
            ClearIp();
            nextLatency = 0;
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
        UpdatePulse();
        var previous = (networkName.Text, profile.Text, mode);
        mode = config.Str("mode");
        offline.Visibility = Visibility.Collapsed;
        context.Visibility = Visibility.Visible;
        networkName.Text = summary.Str("networkName", L("未识别网络"));
        profile.Text = summary.Str("profileName", L("管理配置"));
        modeName.Text = ModeLabel(mode);
        if (previous != (networkName.Text, profile.Text, mode) && timestamp != 0)
        {
            ++probeVersion;
            ResetWidgetSamples();
            ClearIp();
            nextLatency = 0;
        }
        if ((order.Contains("latency") || order.Contains("dns") || order.Contains("network")) && Environment.TickCount64 >= nextLatency && !Smoke.Enabled)
            _ = RefreshLatency();
        var now = Stopwatch.GetTimestamp();
        var seconds = Stopwatch.GetElapsedTime(timestamp, now).TotalSeconds;
        string Speed(long current, long previous) => timestamp == 0 || seconds is <= 0 or >= 15 || current < previous
            ? "—" : SizeText((current - previous) / seconds, true);
        var up = snapshot.Int("uploadTotal");
        var down = snapshot.Int("downloadTotal");
        if (timestamp != 0 && seconds is > 0 and < 15 && up >= upload && down >= download)
            samples.Enqueue((now, (up - upload) / seconds, (down - download) / seconds));
        else samples.Clear();
        while (samples.Count > 120 || samples.Count > 0 && Stopwatch.GetElapsedTime(samples.Peek().At, now).TotalSeconds > 60) samples.Dequeue();
        Plot();
        var upSpeed = Speed(up, upload);
        var downSpeed = Speed(down, download);
        upRate.Update(upSpeed, up);
        downRate.Update(downSpeed, down);
        memory.Text = LF($"内存 {Format.Bytes(snapshot.Int("memory"))}");
        (timestamp, upload, download) = (now, up, down);
        active = snapshot.Get("connections").Rows().ToArray();
        TrafficHistory.Observe(active);
        ObserveTraffic();
        ShowRanking();
        UpdateWidgets(upSpeed, downSpeed);
        await RefreshCards(token);
    }

    private static string ModeLabel(string key) => key switch
    {
        "rule" => L("规则判定"), "global" => L("全局代理"), "direct" => L("直接连接"), _ => L("模式未知")
    };

    private async Task SelectProfile(string id)
    {
        switching = true;
        generation++;
        try
        {
            await Call("profiles:activate", id);
            if (!(await Call("profiles:list")).Rows().Any(p => p.Str("id") == id && p.Bool("active")))
                throw new InvalidOperationException(L("未能确认设置已保存，请刷新后检查。"));
            ClearIp();
            nextLatency = 0;
            ++probeVersion;
        }
        finally { switching = false; }
        if (IsLoaded) await Ui.Window.RefreshAsync();
    }

    private async Task ChangeMode(string requested)
    {
        if (switching || requested == mode || !IsLoaded) return;
        switching = true;
        generation++;
        try
        {
            // A tray switch can precede the next dashboard refresh. Even a redundant
            // mode patch would tell the core to close existing connections.
            var config = await Call("mihomo:get-config");
            if (!IsLoaded) return;
            if (config.Str("mode") != requested)
            {
                await Call("mihomo:patch-config", new { mode = requested });
                config = await Call("mihomo:get-config");
            }
            if (config.Str("mode") != requested) throw new InvalidOperationException(L("内核未应用所选模式，请刷新确认。"));
        }
        finally { switching = false; }
        if (IsLoaded) await Ui.Window.RefreshAsync();
    }

    private async Task OpenDiagnostics()
    {
        _ = RefreshLatency();
        await ShowNetwork();
    }

    private async Task RefreshLatency()
    {
        if (latencyInFlight != null) return;
        nextLatency = Environment.TickCount64 + 60_000;
        retest.IsEnabled = false;
        try { await (latencyInFlight = TestLatency()); }
        catch (Exception error)
        {
            if (IsLoaded) ToolTipService.SetToolTip(retest, error.Message);
        }
        finally
        {
            retest.IsEnabled = true;
            latencyInFlight = null;
        }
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
        ToolTipService.SetToolTip(retest, L("重新测速"));
        string Ms(string key, string unit = " ms") => result.Get(key) is { ValueKind: JsonValueKind.Number } value
            ? $"{value.GetDouble():0}{unit}" : "—";
        latency.Text = Ms("proxyMs", "");
        proxyDelay.Text = Ms("proxyMs");
        directLatency.Text = Ms("directMs");
        node.Text = result.Str("proxyNode", L("当前策略"));
        gateway.Text = Ms("gatewayMs");
        dnsDelay.Text = Ms("dnsMs");
        gatewayIp.Text = result.Str("gatewayIp", "—");
        if (result.Get("dnsMs") is { ValueKind: JsonValueKind.Number } dns)
        {
            dnsSamples.Enqueue(dns.GetDouble());
            if (dnsSamples.Count > 30) dnsSamples.Dequeue();
            DrawDns();
        }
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
        downMbps.Text = "↓ " + Rate("downMbps");
        upMbps.Text = "↑ " + Rate("upMbps");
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
