using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Client.Views;

public sealed partial class OverviewPage : Page, IRefreshPage
{
    private int _refresh;
    private readonly RuntimePanel? _runtime;

    public OverviewPage()
    {
        InitializeComponent();
        Metrics.SizeChanged += (_, args) =>
        {
            int columns = args.NewSize.Width < 560 ? 2 : 4;
            Metrics.RowSpacing = columns == 2 ? 16 : 0;
            for (int i = 0; i < Metrics.Children.Count; ++i)
            {
                var item = (FrameworkElement)Metrics.Children[i];
                Grid.SetColumnSpan(item, 4 / columns);
                Grid.SetColumn(item, i % columns * (4 / columns));
                Grid.SetRow(item, i / columns);
            }
        };
        if (Core.IsStandalone)
        {
            Monitor.Visibility = Visibility.Collapsed;
            _runtime = new RuntimePanel(Monitor, RuntimeCommands);
            RuntimeArea.Children.Add(_runtime.View);
            RuntimeArea.Visibility = Visibility.Visible;
        }
        Unloaded += (_, _) => ++_refresh;
    }

    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var request = ++_refresh;
        if (_runtime?.Busy == true) return;
        // The service controls must work before a controller is listening.
        if (_runtime != null && !await _runtime.RefreshAsync(cancellationToken, readMode: false))
        {
            if (request != _refresh || cancellationToken.IsCancellationRequested) return;
            UploadValue.Text = DownloadValue.Text = ConnectionsValue.Text = MemoryValue.Text = "—";
            VersionValue.Text = ModeValue.Text = TunValue.Text = MixedValue.Text = HttpValue.Text = SocksValue.Text = ControllerValue.Text = "—";
            TrafficSplit.Visibility = Visibility.Collapsed;
            return;
        }
        var data = await Core.OverviewAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (request != _refresh || _runtime?.Busy == true) return;

        _runtime?.ShowMode(data.Mode);
        UploadValue.Text = Format.Bytes(data.Upload);
        DownloadValue.Text = Format.Bytes(data.Download);
        ConnectionsValue.Text = data.Connections.ToString("N0");
        MemoryValue.Text = Format.Bytes(data.Memory);
        var total = (double)data.Upload + data.Download;
        TrafficSplit.Visibility = total > 0 ? Visibility.Visible : Visibility.Collapsed;
        UploadShare.Width = new GridLength(total > 0 ? data.Upload / total : 0, GridUnitType.Star);
        DownloadShare.Width = new GridLength(total > 0 ? data.Download / total : 0, GridUnitType.Star);
        VersionValue.Text = string.IsNullOrWhiteSpace(data.Version) ? "—" : data.Version;
        ModeValue.Text = data.Mode.ToLowerInvariant() switch
        {
            "rule" => L("规则"),
            "global" => L("全局"),
            "direct" => L("直连"),
            "" => "—",
            _ => data.Mode
        };
        TunValue.Text = data.Tun ? L("已启用") : L("未启用");
        MixedValue.Text = NetworkHealth.Port(data.MixedPort);
        HttpValue.Text = NetworkHealth.Port(data.HttpPort);
        SocksValue.Text = NetworkHealth.Port(data.SocksPort);
        ControllerValue.Text = data.ControllerPort > 0 ? data.ControllerPort.ToString() : "—";
    }
}

internal sealed class RuntimePanel(StackPanel? monitor = null, ContentControl? host = null)
{
    private readonly ContentControl commandsHost = host ?? new();
    public StackPanel View { get; } = new() { Spacing = 16 };
    private int _request;
    public bool Busy { get; private set; }
    private readonly ContentControl _controls = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private string? _snapshot;
    private string? _installStatus;

    private string? _mode;
    private Panel? _modes;

    public void ShowMode(string value)
    {
        var selected = value.ToLowerInvariant();
        if (_modes == null || selected == _mode) return;
        _mode = selected;
        _modes.Children.Clear();
        foreach (var (mode, title) in new[] { ("rule", L("规则")), ("global", L("全局")), ("direct", L("直连")) })
        {
            var choice = new RadioButton { Content = title, IsChecked = mode == selected, MinWidth = 0 };
            choice.Click += async (_, _) =>
            {
                if (mode == _mode) return;
                try { await Execute("mihomo:patch-config", null, new { mode }); }
                catch (Exception error) { Ui.Window.Report(error, L("出站模式切换失败")); }
                finally
                {
                    if (choice.IsLoaded && _mode is { } current)
                    {
                        _mode = null;
                        ShowMode(current);
                    }
                }
            };
            _modes.Children.Add(choice);
        }
    }

    private sealed record SwitchState(bool On, bool Enabled, string Status, bool Active, string? Detail = null);
    private sealed record Extras(SwitchState Lan, SwitchState Gateway, SwitchState Sniffer, SwitchState Dns);
    private Extras? _extras;
    private long _nextRead;

    private Border SwitchCard(string title, string hint, SwitchState state, string route, Func<Task> change, Button? restore = null)
    {
        var toggle = new ToggleSwitch
        {
            IsOn = state.On, IsEnabled = state.Enabled, OnContent = "", OffContent = "",
            Width = 40, MinWidth = 0, Height = 40, MinHeight = 40,
            // The 20px track aligns with the title; the full 40px target remains clickable.
            Margin = new Thickness(0, -10, 0, -10), HorizontalAlignment = HorizontalAlignment.Right
        };
        AutomationProperties.SetName(toggle, title);
        AutomationProperties.SetHelpText(toggle, $"{hint} {state.Status}");
        bool changing = false;
        toggle.Toggled += async (_, _) =>
        {
            if (changing || toggle.IsOn == state.On) return;
            changing = true;
            try { await change(); }
            catch (Exception error) { if (View.IsLoaded) Ui.Window.Report(error, LF($"{title}切换失败")); }
            finally
            {
                if (toggle.IsLoaded) toggle.IsOn = state.On;
                changing = false;
            }
        };
        var description = new StackPanel { Spacing = 4, Children =
        {
            new TextBlock { Text = title, Style = StyleFor("BodyStrongTextBlockStyle"), FontSize = Ui.Scale(13), LineHeight = Ui.Scale(20), TextWrapping = TextWrapping.Wrap },
            new TextBlock { Text = hint, Style = StyleFor("ColumnLabel"), FontSize = Ui.Scale(11), LineHeight = Ui.Scale(16), TextWrapping = TextWrapping.Wrap }
        }};
        FrameworkElement control = restore is null || state.Enabled ? toggle : restore;
        var header = Dashboard.Line(description, control);
        control.VerticalAlignment = description.VerticalAlignment = VerticalAlignment.Top;
        var action = Dashboard.Quiet(LF($"打开{title}设置"), () => { Navigate(route); return Task.CompletedTask; });
        action.Content = AppIcons.Create("ChevronRight", 14);
        action.Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        action.MinWidth = action.MinHeight = 0;
        action.Width = 26;
        action.Height = 22;
        action.Padding = new Thickness(0);
        action.Margin = new Thickness(0, 0, -7, -5);
        AutomationProperties.SetName(action, LF($"打开{title}设置"));
        ToolTipService.SetToolTip(action, LF($"打开{title}设置"));

        var dot = new Border
        {
            Width = 7, Height = 7, CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Center,
            Background = state.Active && !Ui.Window.ContrastEnabled
                ? new SolidColorBrush(Windows.UI.Color.FromArgb(255, 49, 201, 90))
                : (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        };
        var details = new Grid { ColumnSpacing = 8 };
        details.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        details.ColumnDefinitions.Add(new ColumnDefinition());
        details.Children.Add(dot);
        var text = new TextBlock { Text = state.Status, FontSize = Ui.Scale(11),
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        ToolTipService.SetToolTip(text, string.IsNullOrWhiteSpace(state.Detail) ? state.Status : $"{state.Status}\n{state.Detail}");
        Grid.SetColumn(text, 1);
        details.Children.Add(text);
        // After a failed restore the coordinator accepts both a fresh enable
        // and another restore. Keep both recovery paths available.
        var footer = Dashboard.Line(details, restore != null && state.Enabled ? Row(restore, action) : action);
        footer.MinHeight = 22;
        var layout = new Grid { RowSpacing = 6 };
        layout.RowDefinitions.Add(new RowDefinition());
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(footer, 1);
        layout.Children.Add(header);
        layout.Children.Add(footer);
        return new Border
        {
            Child = layout, Style = StyleFor("PanelCard"), MinHeight = 118, CornerRadius = new CornerRadius(16),
            Padding = new Thickness(16, 13, 16, 12)
        };
    }

    private StackPanel Section(string title, string brush, Border left, Border right, bool management = false)
    {
        var heading = Dashboard.Heading(title, true);
        heading.Foreground = (Brush)Application.Current.Resources[brush];
        heading.FontSize = Ui.Scale(13);
        var group = new StackPanel { Spacing = 12 };
        if (management && monitor != null)
        {
            var button = new Button { Style = StyleFor("SubtleButtonStyle"), Content = AppIcons.Create("Ellipsis", 16),
                MinHeight = 0, MinWidth = 0, Height = 26, Width = 32, Padding = new Thickness(0), Margin = new Thickness(0, -5, 0, -5) };
            var name = L("内核服务与运行信息");
            AutomationProperties.SetName(button, name);
            ToolTipService.SetToolTip(button, name);
            button.Click += (_, _) =>
            {
                monitor.Visibility = monitor.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
                if (monitor.Visibility == Visibility.Visible)
                    monitor.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = Ui.Window.MotionEnabled });
            };
            group.Children.Add(Dashboard.Line(heading, button));
        }
        else group.Children.Add(heading);
        Elevate(left);
        Elevate(right);
        group.Children.Add(TileGrid(new FrameworkElement[] { left, right }, 280));
        return group;
    }

    private static async Task<Extras> ReadExtras(bool running, bool tunActive, bool tunSupported, bool unverified)
    {
        // A failure on one optional service should not disable the other controls.
        static async Task<JsonElement> Read(string channel)
        {
            try { return await Call(channel); }
            catch (CoreException e) { return JsonSerializer.SerializeToElement(new { error = e.Message }); }
        }
        var data = await Task.WhenAll(Read("core-settings:get"), Read("lan-gateway:get-state"),
            Read("app:list-local-addresses"), Read("sniffer:get"), Read("dns:get"));
        var core = data[0];
        var gateway = data[1];
        var addresses = data[2].Rows().Where(r => r.Bool("lan")).ToArray();
        string host = addresses.FirstOrDefault().Str("address");
        string addressList = string.Join(Environment.NewLine, addresses.Select(r => $"{r.Str("name")} · {r.Str("address")}"));
        bool lanOn = core.Bool("allowLan");
        // The configured port can differ from the live port until the next restart.
        var live = running && lanOn ? await Read("mihomo:get-config") : default;
        long port = live.Int("mixed-port");
        bool listening = live.Bool("allow-lan") && port > 0;
        var lan = core.Get("allowLan").ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            ? Unavailable(core)
            : new SwitchState(lanOn, true, !lanOn ? L("未启用") : !running ? L("已允许局域网连接 · 内核未运行") :
                host.Length == 0 ? L("已允许局域网连接 · 未检测到局域网地址") :
                !listening ? L("已允许局域网连接 · 尚未确认监听端口") :
                LF($"代理监听在 {host}:{port}"), listening && host.Length > 0, addressList);

        bool forwarding = gateway.Bool("enabled");
        bool hasTun = tunActive && gateway.Get("tunPresent").ValueKind != JsonValueKind.False;
        bool supported = gateway.Str("mode") != "unsupported";
        string error = gateway.Str("error");
        // The service forwards on physical LAN adapters with a gateway, not
        // necessarily the first private address (which may belong to a VM).
        var interfaces = gateway.Get("interfaces").Rows().ToArray();
        bool service = gateway.Str("mode") == "service";
        var forwarded = interfaces.Where(i => i.Str("role") == "lan" && i.Bool("forwarding"))
            .Select(i => i.Str("name")).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string gatewayHost = service
            ? addresses.FirstOrDefault(a => forwarded.Contains(a.Str("name"))).Str("address") : host;
        string status = !supported ? L("当前平台不支持网关模式") :
            !tunSupported ? L("当前平台不支持 TUN") :
            forwarding && error.Length > 0 ? LF($"网关状态异常 · {error}") :
            !forwarding ? L("未启用") :
            !hasTun ? L("已启用 · 等待 TUN 模式开启") :
            unverified ? L("TUN 已启用 · 连通性未确认") :
            service && forwarded.Count == 0 ? L("已启用 · 尚未检测到转发中的局域网网卡") :
            gatewayHost.Length == 0 ? L("TUN 已启用 · 未确认网关地址") : LF($"网关地址 {gatewayHost}");
        var adapters = interfaces.Select(i =>
            $"{i.Str("name")} · {(i.Bool("forwarding") ? L("已开启转发") : L("未开启转发"))}");
        var route = gateway.Get("enabled").ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            ? Unavailable(gateway)
            : new SwitchState(forwarding, supported && (tunSupported || forwarding), status,
                supported && tunSupported && forwarding && hasTun && !unverified && gatewayHost.Length > 0 && error.Length == 0,
                string.Join(Environment.NewLine, adapters.Prepend(error)
                    .Prepend(!tunActive && !forwarding ? L("未启用 · 需同时开启 TUN 模式") : "")).Trim());
        return new Extras(lan, route, Enhancement(data[3]), Enhancement(data[4]));

        static SwitchState Unavailable(JsonElement result) =>
            new(false, false, L("无法读取设置"), false, result.Str("error"));

        static SwitchState Enhancement(JsonElement result)
        {
            var model = result.Get("enhancement");
            if (model.Get("enabled").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return Unavailable(result);
            bool on = model.Bool("enabled");
            return new(on, true, on ? L("已启用") : L("未启用"), on);
        }
    }

    private static async Task<JsonElement> SetFlag(string channel, bool on)
    {
        // Re-read the full model at click time. Dashboard snapshots only store
        // presentation data and must never replace newer settings.
        bool core = channel == "core-settings:set";
        string key = core ? "allowLan" : "enabled";
        var current = await Call(channel.Replace(":set", ":get"));
        var model = (core ? current : current.Get("enhancement")).Deserialize<JsonObject>();
        if (model?[key] == null) throw new InvalidOperationException(L("无法读取当前设置。"));
        model[key] = on;
        var saved = await Call(channel, model);
        if ((core ? saved : saved.Get("enhancement")).Bool(key, !on) != on)
            throw new InvalidOperationException(L("未能确认设置已保存，请刷新后检查。"));
        return saved;
    }

    private static async Task<JsonElement> SetGateway(bool on)
    {
        var device = (await Call("tun-config:get")).Get("config").Str("device");
        if (device == "Mihomo") device = $"{(await Call("app:get-brand")).Str("shortName")} TUN";
        var result = await Call("lan-gateway:set-enabled", on, device);
        if (result.Str("error").Length > 0 || result.Bool("enabled", !on) != on)
            throw new InvalidOperationException(result.Str("error", L("未能确认网关状态，请刷新后检查。")));
        return result;
    }

    public async Task<bool> RefreshAsync(CancellationToken token, bool readMode = true, bool afterAction = false)
    {
        if (Busy && !afterAction) return false;
        int request = ++_request;
        var kernel = await Call("kernel:get-status");
        var proxy = await Call("system-proxy:get-status");
        var tun = await Call("tun:get-status");
        if (_installStatus == null)
        {
            // A failed update may leave a working older service. Report both outcomes.
            try
            {
                var failure = await Call("core-recovery:get-install-failure");
                _installStatus = failure.ValueKind == JsonValueKind.String ? LF($"上次服务安装未完成 · {failure.GetString()}") : "";
            }
            catch (CoreException error) { _installStatus = error.Message; }
        }
        token.ThrowIfCancellationRequested();
        var running = kernel.Str("phase") == "running";
        // Overview already receives the current mode with its traffic snapshot.
        string mode = "";
        if (readMode && running)
        {
            try { mode = (await Call("mihomo:get-config")).Str("mode"); }
            catch (CoreException) { /* Keep service controls available during controller startup. */ }
            token.ThrowIfCancellationRequested();
        }
        string snapshot = $"{kernel}|{proxy}|{tun}|{Ui.Window.ContrastEnabled}";
        if (request != _request) return running;
        string tunPhase = tun.Str("phase");
        bool tunSupported = tun.Bool("supported") && tunPhase != "unsupported";
        bool tunOn = tunPhase == "active";
        bool unverified = tunOn && tun.Str("errorMessage") == "TUN_DATA_PLANE_UNCONFIRMED";
        var extra = _extras;
        // The forwarding service and network adapters change much less often
        // than traffic counters. A switch or kernel transition forces a re-read.
        if (extra == null || snapshot != _snapshot || Environment.TickCount64 >= _nextRead)
        {
            extra = await ReadExtras(running, tunOn, tunSupported, unverified);
            token.ThrowIfCancellationRequested();
            if (request != _request) return running;
            _nextRead = Environment.TickCount64 + 10_000;
        }
        if (snapshot == _snapshot && _extras == extra)
        {
            if (readMode && running) ShowMode(mode);
            return running;
        }
        var body = Stack();
        var phase = kernel.Str("phase");
        var ready = phase is "running" or "stopped" or "failed";
        var proxyPhase = proxy.Str("phase");
        var proxyOwned = proxyPhase is "enabled" or "restore-failed";
        Button Command(string text, string channel, bool enabled, string? warning = null)
        {
            var button = ActionButton(text, () => Execute(channel, warning));
            button.IsEnabled = enabled;
            return button;
        }
        bool proxySupported = proxy.Bool("supported") && proxyPhase != "unsupported";
        string proxyStatus = !proxySupported ? proxy.Str("errorMessage", L("当前平台不支持系统代理")) : proxyPhase switch
        {
            "enabled" when proxy.Str("address").Length > 0 => LF($"已启用 · {proxy.Str("address")}"),
            "conflict" => L("已被其他程序接管，打开开关可重新接管"),
            "restore-failed" => L("系统代理还原失败"),
            _ => Phase(proxyPhase)
        };
        var proxyCard = SwitchCard(L("系统代理"), L("将系统 HTTP 代理指向内核 mixed-port。"),
            new SwitchState(proxyOwned, proxySupported && ready && proxyPhase is not ("enabling" or "restoring"),
                proxyStatus, proxyPhase == "enabled", proxy.Str("conflictDetail")),
            "/network", () => Execute(proxyOwned ? "system-proxy:disable" : "system-proxy:enable",
                proxyPhase == "conflict" ? L("其他程序已更改系统代理，继续将由本应用接管。") : null));
        string tunStatus = !tunSupported ? L("当前平台不支持 TUN（需打包后的 Windows 版本）")
            : tunPhase == "configured" && tun.Str("errorMessage").Length > 0 ? L("TUN 未启用 · 网络设置已还原")
            : unverified ? L("TUN 已启用（连通性未确认）") : Phase(tunPhase);
        var tunCard = SwitchCard(L("TUN 模式"), L("虚拟网卡接管全部流量，由系统服务负责运行。"),
            new SwitchState(tunOn, tunSupported && (tunOn || ready && tunPhase is ("configured" or "failed" or "restore-failed")),
                tunStatus, tunOn && !unverified, tun.Str("conflictDetail", tun.Str("errorMessage"))),
            "/network", () => Execute(tunOn ? "tun:disable" : "tun:enable", null),
            tunSupported && tunPhase is ("conflict" or "restore-failed" or "starting" or "restoring")
                ? Command(L("还原 TUN"), "tun:disable", true) : null);
        var commands = Row(ActionButton(L("网络诊断"), NetworkHealth.ShowAsync));
        if (!running) commands.Children.Add(Command(L("重试启动"), "core-recovery:retry", ready));
        var repair = Command(L("修复服务"), "core-recovery:repair", ready,
            L("系统将请求管理员权限，重新安装核心服务并尝试启动内核。连接可能短暂中断。"));
        repair.Style = StyleFor("SubtleButtonStyle");
        commands.Children.Add(repair);
        commands.Children.Add(Command(running ? L("停止内核") : L("启动内核"), running ? "kernel:stop" : "kernel:start", ready,
            running ? L("将断开当前连接，关闭 TUN 并还原系统代理。") : null));
        body.Children.Add(Dashboard.Line(Row(Dashboard.Heading(L("内核服务")), Label(Phase(phase), true)), commands, stackBelow: 440));
        _mode = null;
        _modes = running ? Row() : null;
        if (_modes != null)
        {
            ShowMode(mode);
            body.Children.Add(Dashboard.Line(Dashboard.Heading(L("出站模式")), _modes));
        }
        bool showRecovery = !running || monitor == null;
        foreach (var message in new[] { _installStatus, kernel.Str("lastError"), proxy.Str("conflictDetail", proxy.Str("errorMessage")),
                                      tun.Str("conflictDetail", tun.Str("errorMessage")) })
        {
            if (string.IsNullOrWhiteSpace(message)) continue;
            showRecovery = true;
            body.Children.Add(Label(message == "TUN_DATA_PLANE_UNCONFIRMED" ? L("TUN 已开启，尚未确认网络可用。") : message));
        }
        View.Children.Clear();
        var management = new StackPanel { Spacing = 24 };
        // Keep recovery immediately accessible on failure. During normal operation the
        // three switch groups stand alone, with diagnostics available from the header.
        commandsHost.Content = null;
        commandsHost.Visibility = showRecovery ? Visibility.Collapsed : Visibility.Visible;
        if (showRecovery) management.Children.Add(Card("", body));
        else commandsHost.Content = Card("", body);
        management.Children.Add(Section(L("网络管理"), "SectionBrush", proxyCard, tunCard, management: true));
        management.Children.Add(Section(L("局域网设备接管"), "UploadBrush",
            SwitchCard(L("HTTP 与 SOCKS5 代理"), L("允许局域网内的其他设备把本机用作标准的 HTTP 与 SOCKS5 代理服务器。"),
                extra.Lan, "/kernel-settings", () => Execute("core-settings:set",
                    extra.Lan.On ? null : L("将向局域网内的其他设备开放代理端口，请仅在可信网络中启用。"), !extra.Lan.On)),
            SwitchCard(L("网关模式"), L("把其他设备的网关指向本机，由 TUN 接管它们的全部流量。"),
                extra.Gateway, "/network", () => Execute("lan-gateway:set-enabled",
                    extra.Gateway.On ? null : L("将为本机局域网和 TUN 网卡启用 IPv4 转发，可能需要管理员权限。请确认你有权管理此网络。"),
                    !extra.Gateway.On))));
        management.Children.Add(Section(L("覆写"), "AccentFillColorDefaultBrush",
            SwitchCard(L("嗅探覆写"), L("域名嗅探、端口与跳过/强制域名规则。"), extra.Sniffer, "/dns-sniffer",
                () => Execute("sniffer:set", null, !extra.Sniffer.On)),
            SwitchCard(L("DNS 覆写"), L("Fake-IP、解析服务器与分流策略。"), extra.Dns, "/dns-sniffer",
                () => Execute("dns:set", null, !extra.Dns.On))));
        _extras = extra;
        _controls.Content = management;
        View.Children.Add(_controls);
        _snapshot = snapshot;
        return running;
    }

    private async Task Execute(string channel, string? warning, params object?[] args)
    {
        if (Busy || !View.IsLoaded) return;
        Busy = true;
        ++_request;
        _controls.IsEnabled = commandsHost.IsEnabled = false;
        var waiting = Label(L("正在处理，请稍候…"), true);
        View.Children.Add(waiting);
        try
        {
            if (warning != null && (!await Confirm(L("确认操作"), warning) || !View.IsLoaded)) return;
            var result = channel switch
            {
                "core-settings:set" or "sniffer:set" or "dns:set" => await SetFlag(channel, (bool)args[0]!),
                "lan-gateway:set-enabled" => await SetGateway((bool)args[0]!),
                _ => await Call(channel, args)
            };
            if (channel is "tun:enable" or "tun:disable" or "system-proxy:enable" or "system-proxy:disable")
            {
                // A successful IPC call can return a rollback or conflict.
                string phase = result.Str("phase");
                if (phase is "failed" or "restore-failed" or "conflict" ||
                    channel == "tun:enable" && phase == "configured" && result.Str("errorMessage").Length > 0)
                    throw new InvalidOperationException(result.Str("conflictDetail", result.Str("errorMessage", Phase(phase))));
            }
            if (channel is "core-recovery:retry" or "core-recovery:repair")
            {
                var service = result.Get("service");
                var kernel = result.Get("kernel");
                var outcome = service.Str("state") switch
                {
                    "installed" => L("服务已安装"), "skipped" => L("未重新安装服务"), "previousRunning" => L("已保留旧版服务"),
                    "failed" => L("服务安装失败"), "busy" => L("服务正在更新"), "cancelled" => L("已取消修复"), _ => L("未能确认服务状态")
                };
                await Notice(L("恢复结果"), string.Join("\n", new[] { outcome, service.Str("message"),
                    LF($"内核 · {Phase(kernel.Str("phase"))}"), kernel.Str("lastError") }.Where(s => s.Length > 0)));
            }
        }
        finally
        {
            _nextRead = 0;
            if (channel == "core-recovery:repair") _installStatus = _snapshot = null;
            View.Children.Remove(waiting);
            // Keep controls disabled through the read-back. A read failure is
            // distinct from a failed write and must not mask an earlier error.
            try
            {
                if (View.IsLoaded) await RefreshAsync(CancellationToken.None, afterAction: true);
            }
            catch (Exception error) { if (View.IsLoaded) Ui.Window.Report(error); }
            finally
            {
                _controls.IsEnabled = commandsHost.IsEnabled = true;
                Busy = false;
            }
        }
    }

    internal static string Phase(string value) => value switch
    {
        "running" => L("运行中"), "stopped" => L("已停止"), "starting" => L("启动中"), "stopping" => L("停止中"),
        "enabling" => L("开启中"), "enabled" or "active" => L("已启用"), "configured" or "disabled" => L("未启用"),
        "failed" => L("启动失败"), "conflict" => L("状态冲突"), "restoring" => L("还原中"), "restore-failed" => L("还原失败"),
        "unsupported" => L("当前不可用"), _ => L("状态未知")
    };
}
