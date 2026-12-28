using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Client.Views;

internal sealed partial class SubStorePage : NativePage
{
    private readonly Panel toolbar = Row();
    private bool _working;
    private bool _transitioning;
    public override bool AutoRefresh => _transitioning;

    public SubStorePage()
    {
        toolbar.MaxWidth = Ui.Scale(366);
        Loaded += (_, _) => Ui.Window.SetHeaderAccessory(toolbar);
        Body.Spacing = 22;
    }

    private static Button Tool(string title, Func<Task> action)
    {
        var button = Dashboard.Quiet(title, action);
        button.BorderThickness = new Thickness(1);
        button.BorderBrush = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"];
        button.Padding = new Thickness(9, 3, 9, 3);
        button.MinHeight = 27;
        button.FontSize = Ui.Scale(11);
        return button;
    }

    private static async Task OpenBrowser()
    {
        var live = await Call("substore:get-state");
        long port = live.Int("port");
        if (live.Str("phase") != "running" || port is < 1 or > 65535)
            throw new InvalidOperationException(L("Sub-Store 已停止，请刷新后重试。"));
        string origin = $"http://127.0.0.1:{port}";
        await Call("substore:open-external", $"{origin}/?api={origin}");
    }

    protected override async Task LoadAsync(CancellationToken token)
    {
        if (_working) return;
        var state = await Call("substore:get-state");
        token.ThrowIfCancellationRequested();
        if (_working) return;
        _transitioning = state.Str("phase") is "starting" or "downloading";
        bool enabled = state.Bool("enabled"), proxy = state.Bool("useProxy");
        bool running = state.Str("phase") == "running" && state.Int("port") is > 0 and <= 65535;
        var versions = state.Get("version");
        string phase = state.Str("phase") switch
        {
            "running" => running ? L("运行中") : L("未获取到有效端口"),
            "starting" => L("正在启动"),
            "downloading" => L("正在下载组件"),
            "error" => L("启动失败"),
            _ => enabled ? L("已停止") : L("已停用")
        };
        var progress = new ProgressBar { IsIndeterminate = true, Visibility = _transitioning ? Visibility.Visible : Visibility.Collapsed };
        var actions = Row();
        var open = Tool(L("在浏览器中打开"), OpenBrowser);
        async Task Run(Func<Task> work)
        {
            if (_working) return;
            _working = true;
            SetBusy(true);
            try { await work(); }
            finally
            {
                _working = false;
                SetBusy(false);
                if (IsLoaded) await Ui.Window.RefreshAsync();
            }
        }

        var mode = Tool($"{L("订阅更新")} · {(proxy ? L("代理") : L("直连"))}",
            () => Run(() => Call("app-settings:set", new { subStoreUseProxy = !proxy })));
        var change = proxy ? L("改用直连") : L("改用代理");
        ToolTipService.SetToolTip(mode, change);
        AutomationProperties.SetName(mode, $"{mode.Content} · {change}");
        ToolTipService.SetToolTip(open, L("在浏览器中管理订阅"));
        var update = Tool(L("检查更新"), () => Run(() => Call("substore:check-update")));
        ToolTipService.SetToolTip(update, L("检查并安装更新"));
        toolbar.Children.Clear();
        toolbar.Children.Add(mode);
        toolbar.Children.Add(open);
        toolbar.Children.Add(update);

        if (!running)
            actions.Children.Add(ActionButton(L("启动"), () => Run(async () =>
            {
                if (!enabled) await Call("app-settings:set", new { subStoreEnabled = true });
                await Call("substore:ensure-running");
            }), true));
        else actions.Children.Add(ActionButton(L("停止本次运行"), () => Run(() => Call("substore:stop"))));
        if (enabled)
            actions.Children.Add(Dashboard.Quiet(L("停用服务"), () => Run(() => Call("app-settings:set", new { subStoreEnabled = false }))));
        void SetBusy(bool busy)
        {
            foreach (var button in actions.Children.Concat(toolbar.Children).OfType<Button>())
                button.IsEnabled = !busy && (button != open || running);
            progress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        }
        SetBusy(_transitioning);

        Body.Children.Clear();
        Body.Children.Add(SettingsLayout.Hint(L("订阅转换、合并与配置链接管理。")));
        if (state.Str("error").Length > 0)
            Body.Children.Add(new InfoBar { Severity = InfoBarSeverity.Error, Message = state.Str("error"), IsOpen = true });
        var status = Dashboard.Heading(phase);
        status.FontSize = Ui.Scale(14);
        if (running) status.Foreground = (Brush)Application.Current.Resources["SystemFillColorSuccessBrush"];
        var summary = Stack(status, SettingsLayout.Hint(L("首次启动会下载并校验组件。订阅管理界面由本机服务提供，使用默认浏览器打开。")));
        summary.Spacing = 4;
        var port = Label(running ? state.Int("port").ToString() : "—");
        Body.Children.Add(Card(L("本地服务"), Dashboard.Line(summary, actions, 480), progress,
            SettingsLayout.Divider(), Dashboard.Line(SettingsLayout.Hint(L("本地端口")), port)));
        if (state.Bool("assetsReady"))
            Body.Children.Add(Card(L("组件版本"),
                Dashboard.Line(SettingsLayout.Hint(L("前端")), Label(versions.Str("frontend", "—"))),
                SettingsLayout.Divider(),
                Dashboard.Line(SettingsLayout.Hint(L("后端")), Label(versions.Str("backend", "—")))));
        else Body.Children.Add(Card(L("组件版本"), SettingsLayout.Hint(L("组件尚未安装完成。"))));
    }
}
