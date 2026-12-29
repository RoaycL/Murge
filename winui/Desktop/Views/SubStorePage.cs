using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;

namespace Client.Views;

internal sealed partial class SubStorePage : NativePage
{
    private readonly Panel toolbar = ActionRow();
    private readonly ScrollViewer service;
    private readonly Border frame = new()
    {
        CornerRadius = new CornerRadius(16), BorderThickness = new Thickness(1),
        BorderBrush = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"],
        Margin = new Thickness(0, 0, 12, 0), Visibility = Visibility.Collapsed
    };
    private readonly InfoBar loadError = new() { Severity = InfoBarSeverity.Warning, IsClosable = false };
    private readonly Button switchView;
    private bool _working;
    private bool _transitioning;
    public override bool AutoRefresh => _transitioning;

    public SubStorePage()
    {
        service = (ScrollViewer)Content;
        Content = null;
        switchView = Tool(L("本地服务"), () =>
        {
            ShowService(service.Visibility != Visibility.Visible);
            return Task.CompletedTask;
        });
        var intro = SettingsLayout.Hint(L("订阅转换、合并与配置链接管理。"));
        var grid = new Grid
        {
            RowSpacing = 12,
            RowDefinitions = { new() { Height = GridLength.Auto }, new() },
            Children = { intro, service, frame }
        };
        Grid.SetRow(service, 1);
        Grid.SetRow(frame, 1);
        Content = grid;
        SizeChanged += (_, e) => toolbar.MaxWidth = Math.Max(200, e.NewSize.Width - Ui.Scale(200));
        ActualThemeChanged += (_, _) =>
        {
            if (frame.Child is WebView2 { CoreWebView2: { } core }) ApplyTheme(core);
        };
        Loaded += (_, _) =>
        {
            Ui.Window.SetHeaderAccessory(toolbar);
            Ui.Window.PresentationChanged += UpdateBrowser;
            UpdateBrowser();
        };
        Unloaded += (_, _) =>
        {
            Ui.Window.PresentationChanged -= UpdateBrowser;
            CloseLocalPage();
        };
        Body.Spacing = 22;
    }

    private void ShowService(bool details)
    {
        service.Visibility = details ? Visibility.Visible : Visibility.Collapsed;
        frame.Visibility = details ? Visibility.Collapsed : Visibility.Visible;
        switchView.Content = details ? L("订阅管理") : L("本地服务");
        UpdateBrowser();
    }

    private bool BrowserVisible => Ui.Window.IsPresenting && frame.Visibility == Visibility.Visible;

    // Keep the same document and draft when switching to service details or
    // the tray. WebView2 accepts suspension only once its controller is hidden.
    private async void UpdateBrowser()
    {
        if (frame.Child is not WebView2 view) return;
        view.Visibility = BrowserVisible ? Visibility.Visible : Visibility.Collapsed;
        if (view.CoreWebView2 is not { } core) return;
        try
        {
            if (!BrowserVisible)
            {
                await Task.Yield();
                if (frame.Child != view || BrowserVisible || core.IsSuspended) return;
                await core.TrySuspendAsync();
            }
            // A rapid hide/show can complete before TrySuspendAsync returns.
            if (frame.Child == view && BrowserVisible && core.IsSuspended) core.Resume();
        }
        catch (Exception error)
        {
            if (frame.Child != view) return;
            // Suspension is optional. A controller that cannot resume must
            // give the user a way back without discarding the document.
            System.Diagnostics.Trace.WriteLine($"Sub-Store presentation: 0x{error.HResult:X8}");
            if (BrowserVisible)
                PageFailed($"WebView2 0x{error.HResult:X8}");
        }
    }

    private void CloseLocalPage()
    {
        if (frame.Child is not WebView2 view) return;
        frame.Child = null;
        view.Close();
    }

    private static Uri? LocalPage(JsonElement state)
    {
        var port = state.Int("port");
        if (state.Str("phase") != "running" || port is < 1 or > 65535) return null;
        var origin = $"http://127.0.0.1:{port}";
        return new Uri($"{origin}/?api={origin}");
    }

    private void ApplyTheme(CoreWebView2 core) => core.Profile.PreferredColorScheme = ActualTheme == ElementTheme.Dark
        ? CoreWebView2PreferredColorScheme.Dark : CoreWebView2PreferredColorScheme.Light;

    internal static bool SameService(Uri origin, string target) =>
        Uri.TryCreate(target, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttp &&
        uri.Host == "127.0.0.1" && uri.Port == origin.Port && uri.UserInfo.Length == 0;

    private void PageFailed(string reason)
    {
        ShowService(true);
        switchView.Visibility = Visibility.Collapsed;
        loadError.Message = LF($"本地页面加载失败（{reason}）。请刷新重试，或在浏览器中打开。");
        if (!Body.Children.Contains(loadError)) Body.Children.Insert(0, loadError);
        loadError.IsOpen = true;
    }

    private async Task OpenLocalPageAsync(Uri url)
    {
        WebView2? view = null;
        try
        {
            view = new WebView2 { DefaultBackgroundColor = Microsoft.UI.Colors.Transparent };
            AutomationProperties.SetName(view, "Sub-Store");
            frame.Child = view;
            ShowService(false);
            // The installed executable lives in Program Files. Use a writable,
            // per-user profile for the local frontend instead of the EXE folder.
            var environment = await CoreWebView2Environment.CreateWithOptionsAsync(null,
                Path.Combine(Ui.DataDirectory, "SubStore.WebView2"), null);
            if (frame.Child != view) return;
            await view.EnsureCoreWebView2Async(environment);
            if (frame.Child != view) return;
            var core = view.CoreWebView2;
            ApplyTheme(core);
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.IsWebMessageEnabled = false;
            core.NavigationStarting += (_, e) => e.Cancel = !SameService(url, e.Uri);
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.NavigationCompleted += (_, e) =>
            {
                if (frame.Child != view) return;
                if (!e.IsSuccess && e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                    PageFailed(e.WebErrorStatus.ToString());
                else if (e.HttpStatusCode >= 400) PageFailed($"HTTP {e.HttpStatusCode}");
                else if (!BrowserVisible) UpdateBrowser();
            };
            // The same style hook is used by the bundled frontend in an iframe.
            await core.AddScriptToExecuteOnDocumentCreatedAsync(
                "document.addEventListener('DOMContentLoaded',()=>document.documentElement.classList.add('murge-embed'),{once:true})");
            if (frame.Child == view) core.Navigate(url.AbsoluteUri);
        }
        catch (Exception error)
        {
            if (frame.Child != view) return;
            CloseLocalPage();
            PageFailed($"WebView2 0x{error.HResult:X8}");
        }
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
        var url = LocalPage(await Call("substore:get-state")) ??
            throw new InvalidOperationException(L("Sub-Store 已停止，请刷新后重试。"));
        await Call("substore:open-external", url.AbsoluteUri);
    }

    protected override async Task LoadAsync(CancellationToken token)
    {
        if (_working) return;
        var state = await Call("substore:get-state");
        token.ThrowIfCancellationRequested();
        if (_working) return;
        await RenderAsync(state);
    }

    private async Task RenderAsync(JsonElement state)
    {
        _transitioning = state.Str("phase") is "starting" or "downloading";
        bool enabled = state.Bool("enabled"), proxy = state.Bool("useProxy");
        var url = LocalPage(state);
        bool running = url != null;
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
        var actions = ActionRow();
        var open = Tool(L("在浏览器中打开"), OpenBrowser);
        async Task Run(Func<Task> work)
        {
            if (_working) return;
            _working = true;
            SetBusy(true);
            CloseLocalPage();
            ShowService(true);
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
        switchView.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        toolbar.Children.Add(switchView);
        toolbar.Children.Add(mode);
        toolbar.Children.Add(open);
        toolbar.Children.Add(update);

        if (enabled)
            actions.Children.Add(Dashboard.Quiet(L("停用服务"), () => Run(() => Call("app-settings:set", new { subStoreEnabled = false }))));
        if (!running)
            actions.Children.Add(ActionButton(L("启动"), () => Run(async () =>
            {
                if (!enabled) await Call("app-settings:set", new { subStoreEnabled = true });
                await Call("substore:ensure-running");
            }), true));
        else actions.Children.Add(ActionButton(L("停止本次运行"), () => Run(() => Call("substore:stop"))));
        void SetBusy(bool busy)
        {
            foreach (var button in actions.Children.Concat(toolbar.Children).OfType<Button>())
                button.IsEnabled = !busy && (button != open || running);
            progress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        }
        SetBusy(_transitioning);

        Body.Children.Clear();
        loadError.IsOpen = false;
        if (state.Str("error").Length > 0)
            Body.Children.Add(new InfoBar { Severity = InfoBarSeverity.Error, Message = state.Str("error"), IsOpen = true });
        var status = Dashboard.Heading(phase);
        status.FontSize = Ui.Scale(14);
        if (running) status.Foreground = (Brush)Application.Current.Resources["SystemFillColorSuccessBrush"];
        var summary = Stack(status, SettingsLayout.Hint(L("首次启动会下载并校验组件。服务运行后，可在此管理订阅，也可在浏览器中打开。")));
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
        CloseLocalPage();
        ShowService(true);
        if (url != null) await OpenLocalPageAsync(url);
    }
}
