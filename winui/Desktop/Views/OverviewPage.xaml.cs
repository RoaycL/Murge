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
            _runtime = new RuntimePanel(showSettings: true);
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
            VersionValue.Text = ModeValue.Text = TunValue.Text = MixedValue.Text = ControllerValue.Text = "—";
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
            "rule" => "规则",
            "global" => "全局",
            "direct" => "直连",
            "" => "—",
            _ => data.Mode
        };
        TunValue.Text = data.Tun ? "已启用" : "未启用";
        MixedValue.Text = data.MixedPort > 0 ? data.MixedPort.ToString() : "未启用";
        ControllerValue.Text = data.ControllerPort > 0 ? data.ControllerPort.ToString() : "—";
    }
}

internal sealed class RuntimePanel(bool showSettings = false)
{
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
        foreach (var (mode, title) in new[] { ("rule", "规则"), ("global", "全局"), ("direct", "直连") })
        {
            var choice = new RadioButton { Content = title, IsChecked = mode == selected, MinWidth = 0 };
            choice.Click += async (_, _) =>
            {
                if (mode == _mode) return;
                try { await Execute("mihomo:patch-config", null, new { mode }); }
                catch (Exception error) { Ui.Window.Report(error, "出站模式切换失败"); }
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

    private Border SwitchCard(string title, string hint, string status, bool on, bool enabled,
        string enable, string disable, string? warning = null, Button? restore = null, bool restoreFailed = false)
    {
        var toggle = new ToggleSwitch
        {
            IsOn = on, IsEnabled = enabled, OnContent = "", OffContent = "", Width = 50, MinWidth = 0,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        AutomationProperties.SetName(toggle, title);
        bool changing = false;
        toggle.Toggled += async (_, _) =>
        {
            if (changing || toggle.IsOn == on) return;
            changing = true;
            try { await Execute(on ? disable : enable, warning); }
            catch (Exception error) { Ui.Window.Report(error, $"{title}切换失败"); }
            finally
            {
                // A successful transition replaces the card. Roll back a declined or failed request.
                if (toggle.IsLoaded) toggle.IsOn = on;
                changing = false;
            }
        };
        var action = restore ?? Dashboard.Quiet("打开网络设置", () => { Navigate("/network"); return Task.CompletedTask; });
        if (restore == null)
        {
            action.Content = AppIcons.Create("ChevronRight", 14);
            AutomationProperties.SetName(action, $"打开网络设置 · {title}");
            ToolTipService.SetToolTip(action, "打开网络设置");
            if (!showSettings) action.Visibility = Visibility.Collapsed;
        }
        var description = new StackPanel { Spacing = 4, Children =
        {
            new TextBlock { Text = title, Style = StyleFor("BodyStrongTextBlockStyle"), FontSize = Ui.Scale(13), TextWrapping = TextWrapping.Wrap },
            new TextBlock { Text = hint, Style = StyleFor("ColumnLabel"), FontSize = Ui.Scale(11), TextWrapping = TextWrapping.Wrap }
        }};
        var header = Dashboard.Line(description, toggle);
        toggle.VerticalAlignment = VerticalAlignment.Top;
        var active = on && !restoreFailed;
        var dot = new Border
        {
            Width = 7, Height = 7, CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Center,
            Background = (Brush)Application.Current.Resources[active ? "AccentFillColorDefaultBrush" : "TextFillColorSecondaryBrush"],
            Opacity = active ? 1 : .58
        };
        var details = new Grid { ColumnSpacing = 7 };
        details.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        details.ColumnDefinitions.Add(new ColumnDefinition());
        details.Children.Add(dot);
        var text = Label(status);
        text.FontSize = Ui.Scale(12);
        Grid.SetColumn(text, 1);
        details.Children.Add(text);
        var card = Card("", header, Dashboard.Line(details, action));
        card.MinHeight = 118;
        card.Padding = new Thickness(16, 13, 16, 12);
        return card;
    }

    public async Task<bool> RefreshAsync(CancellationToken token, bool readMode = true)
    {
        if (Busy) return false;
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
                _installStatus = failure.ValueKind == JsonValueKind.String ? $"上次服务安装未完成 · {failure.GetString()}" : "";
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
        string snapshot = $"{kernel}|{proxy}|{tun}";
        if (request != _request) return running;
        if (snapshot == _snapshot)
        {
            if (readMode && running) ShowMode(mode);
            return running;
        }
        var body = Stack();
        var phase = kernel.Str("phase");
        var ready = phase is "running" or "stopped" or "failed";
        var proxyPhase = proxy.Str("phase");
        var tunPhase = tun.Str("phase");
        var proxyOwned = proxyPhase is "enabled" or "restore-failed";
        Button Command(string text, string channel, bool enabled, string? warning = null)
        {
            var button = ActionButton(text, () => Execute(channel, warning));
            button.IsEnabled = enabled;
            return button;
        }
        var proxyCard = SwitchCard("系统代理", "让支持系统代理的应用通过内核联网。",
            $"{Phase(proxyPhase)}    {proxy.Str("address")}".Trim(), proxyOwned,
            proxy.Bool("supported") && ready && proxyPhase is not ("enabling" or "restoring"),
            "system-proxy:enable", "system-proxy:disable",
            proxyPhase == "conflict" ? "其他程序已更改系统代理，继续将由本应用接管。" : null,
            restoreFailed: proxyPhase == "restore-failed");
        var tunCard = SwitchCard("TUN 模式", "通过虚拟网卡接管系统网络流量。", Phase(tunPhase), tunPhase == "active",
            tun.Bool("supported") && (tunPhase == "active" || ready && tunPhase is "configured" or "failed" or "restore-failed"),
            "tun:enable", "tun:disable", restore: tunPhase is "conflict" or "restore-failed" or "starting" or "restoring"
                ? Command("还原 TUN", "tun:disable", tun.Bool("supported")) : null);
        var commands = Row();
        if (!running) commands.Children.Add(Command("重试启动", "core-recovery:retry", ready));
        var repair = Command("修复服务", "core-recovery:repair", ready,
            "系统将请求管理员权限，重新安装核心服务并尝试启动内核。连接可能短暂中断。");
        repair.Style = StyleFor("SubtleButtonStyle");
        commands.Children.Add(repair);
        commands.Children.Add(Command(running ? "停止内核" : "启动内核", running ? "kernel:stop" : "kernel:start", ready,
            running ? "将断开当前连接，关闭 TUN 并还原系统代理。" : null));
        body.Children.Add(Dashboard.Line(Row(Dashboard.Heading("内核服务"), Label(Phase(phase), true)), commands, stackBelow: 440));
        _mode = null;
        _modes = running ? Row() : null;
        if (_modes != null)
        {
            ShowMode(mode);
            body.Children.Add(Dashboard.Line(Dashboard.Heading("出站模式"), _modes));
        }
        foreach (var message in new[] { _installStatus, kernel.Str("lastError"), proxy.Str("conflictDetail", proxy.Str("errorMessage")),
                                      tun.Str("conflictDetail", tun.Str("errorMessage")) })
        {
            if (!string.IsNullOrWhiteSpace(message))
                body.Children.Add(Label(message == "TUN_DATA_PLANE_UNCONFIRMED" ? "TUN 已开启，尚未确认网络可用。" : message));
        }
        View.Children.Clear();
        var management = new StackPanel { Spacing = 12 };
        if (showSettings) management.Children.Add(Dashboard.Heading("网络管理", true));
        management.Children.Add(Dashboard.Pair(proxyCard, tunCard, 540));
        management.Children.Add(Card("", body));
        _controls.Content = management;
        View.Children.Add(_controls);
        _snapshot = snapshot;
        return running;
    }

    private async Task Execute(string channel, string? warning, params object?[] args)
    {
        if (Busy || (warning != null && !await Confirm("确认操作", warning))) return;
        Busy = true;
        ++_request;
        _controls.IsEnabled = false;
        var waiting = Label("正在处理，请稍候…", true);
        View.Children.Add(waiting);
        try
        {
            var result = await Call(channel, args);
            if (channel is "core-recovery:retry" or "core-recovery:repair")
            {
                var service = result.Get("service");
                var kernel = result.Get("kernel");
                var outcome = service.Str("state") switch
                {
                    "installed" => "服务已安装", "skipped" => "未重新安装服务", "previousRunning" => "已保留旧版服务",
                    "failed" => "服务安装失败", "busy" => "服务正在更新", "cancelled" => "已取消修复", _ => "未能确认服务状态"
                };
                await Notice("恢复结果", string.Join("\n", new[] { outcome, service.Str("message"),
                    $"内核 · {Phase(kernel.Str("phase"))}", kernel.Str("lastError") }.Where(s => s.Length > 0)));
            }
        }
        finally
        {
            if (channel == "core-recovery:repair") _installStatus = _snapshot = null;
            View.Children.Remove(waiting);
            _controls.IsEnabled = true;
            Busy = false;
            if (View.IsLoaded) await RefreshAsync(CancellationToken.None);
        }
    }

    private static string Phase(string value) => value switch
    {
        "running" => "运行中", "stopped" => "已停止", "starting" => "启动中", "stopping" => "停止中",
        "enabling" => "开启中", "enabled" or "active" => "已开启", "configured" or "disabled" => "未开启",
        "failed" => "启动失败", "conflict" => "状态冲突", "restoring" => "还原中", "restore-failed" => "还原失败",
        "unsupported" => "当前不可用", _ => "状态未知"
    };
}
