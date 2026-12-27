using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Client.Views;

public sealed partial class OverviewPage : Page, IRefreshPage
{
    private int _refresh;
    private readonly RuntimePanel? _runtime;

    public OverviewPage()
    {
        InitializeComponent();
        if (Core.IsStandalone)
        {
            _runtime = new RuntimePanel();
            RuntimeArea.Children.Add(_runtime.View);
            RuntimeArea.Visibility = Visibility.Visible;
        }
        Unloaded += (_, _) => ++_refresh;
    }

    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var request = ++_refresh;
        // The service controls must work before a controller is listening.
        if (_runtime != null && !await _runtime.RefreshAsync(cancellationToken, readMode: false))
        {
            if (request != _refresh || cancellationToken.IsCancellationRequested) return;
            UploadValue.Text = DownloadValue.Text = ConnectionsValue.Text = MemoryValue.Text = "—";
            VersionValue.Text = ModeValue.Text = TunValue.Text = MixedValue.Text = ControllerValue.Text = "—";
            return;
        }
        var data = await Core.OverviewAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (request != _refresh) return;

        _runtime?.ShowMode(data.Mode);
        UploadValue.Text = Format.Bytes(data.Upload);
        DownloadValue.Text = Format.Bytes(data.Download);
        ConnectionsValue.Text = data.Connections.ToString("N0");
        MemoryValue.Text = Format.Bytes(data.Memory);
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

internal sealed class RuntimePanel
{
    public StackPanel View { get; } = new();
    private int _request;
    private bool _busy;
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
        _modes.Children.Add(Label("出站模式"));
        foreach (var (mode, title) in new[] { ("rule", "规则"), ("global", "全局"), ("direct", "直连") })
        {
            _modes.Children.Add(ActionButton(title, () => mode == _mode ? Task.CompletedTask
                : Execute("mihomo:patch-config", null, new { mode }), mode == selected));
        }
    }

    public async Task<bool> RefreshAsync(CancellationToken token, bool readMode = true)
    {
        if (_busy) return false;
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
        body.Children.Add(Row(Label($"内核 · {Phase(phase)}"),
            Command(running ? "停止内核" : "启动内核", running ? "kernel:stop" : "kernel:start", ready,
                running ? "将断开当前连接，关闭 TUN 并还原系统代理。" : null),
            Command("重试启动", "core-recovery:retry", ready && !running),
            Command("修复服务", "core-recovery:repair", ready, "系统将请求管理员权限，重新安装核心服务并尝试启动内核。连接可能短暂中断。")));
        body.Children.Add(Row(Label($"系统代理 · {Phase(proxyPhase)} {proxy.Str("address")}".Trim()),
            Command(proxyOwned ? "还原系统代理" : "开启系统代理", proxyOwned ? "system-proxy:disable" : "system-proxy:enable",
                proxy.Bool("supported") && ready && proxyPhase is not ("enabling" or "restoring"),
                proxyPhase == "conflict" ? "其他程序已更改系统代理，继续将由本应用接管。" : null)));
        body.Children.Add(Row(Label($"TUN · {Phase(tunPhase)}"),
            Command("开启 TUN", "tun:enable", tun.Bool("supported") && ready && tunPhase is "configured" or "failed" or "restore-failed"),
            Command(tunPhase == "active" ? "关闭 TUN" : "还原 TUN", "tun:disable",
                tun.Bool("supported") && tunPhase is "active" or "conflict" or "restore-failed" or "starting" or "restoring")));
        _mode = null;
        _modes = running ? Row() : null;
        if (_modes != null)
        {
            ShowMode(mode);
            body.Children.Add(_modes);
        }
        foreach (var message in new[] { _installStatus, kernel.Str("lastError"), proxy.Str("conflictDetail", proxy.Str("errorMessage")),
                                      tun.Str("conflictDetail", tun.Str("errorMessage")) })
        {
            if (!string.IsNullOrWhiteSpace(message))
                body.Children.Add(Label(message == "TUN_DATA_PLANE_UNCONFIRMED" ? "TUN 已开启，尚未确认网络可用。" : message));
        }
        View.Children.Clear();
        View.Children.Add(Card("运行控制", body));
        _snapshot = snapshot;
        return running;
    }

    private async Task Execute(string channel, string? warning, params object?[] args)
    {
        if (_busy || (warning != null && !await Confirm("确认操作", warning))) return;
        _busy = true;
        ++_request;
        View.IsHitTestVisible = false;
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
            View.IsHitTestVisible = true;
            _busy = false;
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
