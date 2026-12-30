using Client.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Windowing;
using WinSize = Windows.Graphics.SizeInt32;

namespace Client;

public interface IRefreshPage
{
    Task RefreshAsync(CancellationToken cancellationToken);
}

public sealed partial class MainWindow : Microsoft.UI.Xaml.Window
{
    internal ActivitySession Activity { get; } = new();
    private readonly DispatcherTimer _timer = new();
    private readonly Dictionary<string, NavigationViewItem> _items = [];
    private readonly Stack<string> _history = new();
    private CancellationTokenSource? _request;
    private IRefreshPage? _page;
    private string? _current;
    private bool _closed;
    private bool _starting;
    private bool _closing;
    private bool _presenting;
    private bool _refreshOnReturn;
    internal event Action? PresentationChanged;
    internal bool IsPresenting => !_closed && AppWindow.IsVisible &&
        AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized };
    private AppDialog? _discardPrompt;
    internal AppDialog? ActiveDialog => OverlayLayer.Children.OfType<AppDialog>().FirstOrDefault();
    internal Panel Overlays => OverlayLayer;
    internal List<SidebarEntry> Layout { get; private set; } = [];

    public MainWindow()
    {
        Smoke.Record("Loading MainWindow.xaml");
        InitializeComponent();
        Reload.Click += ReloadClicked;
        Heading.ContextFlyout = new MenuFlyout { Items = { Reload } };
        Ui.Window = this;
        AppWindow.Changed += (_, change) =>
        {
            if (change.DidVisibilityChange || change.DidPresenterChange || change.DidSizeChange)
                SyncPresentation();
        };
        ApplyLanguage(Smoke.Enabled ? "zh-CN" : "system");
        InitializeAppearance();
        var refresh = new KeyboardAccelerator { Key = Windows.System.VirtualKey.F5 };
        refresh.Invoked += async (_, args) =>
        {
            args.Handled = true;
            if (ActiveDialog == null && Reload.IsEnabled) await RefreshAsync(manual: true);
        };
        Surface.KeyboardAccelerators.Add(refresh);
        SizeToDisplay();
        foreach (var bar in new[] { Problem, ActionProblem })
            bar.RegisterPropertyChangedCallback(InfoBar.IsOpenProperty, (_, _) =>
                Messages.Visibility = Problem.IsOpen || ActionProblem.IsOpen ? Visibility.Visible : Visibility.Collapsed);
        Navigation.Loaded += Start;
        Navigation.ItemInvoked += (_, e) =>
        {
            if (e.InvokedItemContainer is NavigationViewItem { Tag: string id }) Navigate(id);
        };
        AppWindow.Closing += async (_, e) =>
        {
            if (Smoke.Enabled || (!Core.IsStandalone && !_starting)) return;
            e.Cancel = true;
            await RequestCloseAsync(quit: false);
        };
        Closed += (_, _) =>
        {
            _closed = true;
            StopShortcuts();
            Activity.Reset();
            trayPopup?.DisposeWindow();
            _timer.Stop();
            _request?.Cancel();
        };
    }

    private void SizeToDisplay()
    {
        if (Smoke.Enabled)
        {
            AppWindow.Resize(new WinSize(1100, 800));
            return;
        }
        var monitor = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        if (monitor == null) return;
        var area = monitor.WorkArea;
        var dpi = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
        var scale = dpi == 0 ? 1d : dpi / 96d;
        var root = Core.AppData();
        var previous = SavedWindow.Read(root);
        int width = Math.Min(area.Width, (int)Math.Round(previous.Width * scale));
        int height = Math.Min(area.Height, (int)Math.Round(previous.Height * scale));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = Math.Min(width, (int)Math.Round(720 * scale));
            presenter.PreferredMinimumHeight = Math.Min(height, (int)Math.Round(540 * scale));
        }
        AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(
            area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height));
        if (root.Length > 0) TrackWindow(root, previous);
    }

    // A hidden login launch must not become visible just because the user
    // maximized the window before signing out.
    private void TrackWindow(string root, SavedWindow saved)
    {
        var debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        bool pending = false;
        void Flush()
        {
            debounce.Stop();
            if (!pending) return;
            try { saved.Write(root); pending = false; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (!_closed) Report(error, L("无法保存窗口大小"));
            }
        }

        debounce.Tick += (_, _) => Flush();
        Closed += (_, _) => Flush();
        Activated += FirstActivation;
        void FirstActivation(object sender, WindowActivatedEventArgs args)
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated) return;
            Activated -= FirstActivation;
            if (saved.Maximized && AppWindow.Presenter is OverlappedPresenter presenter) presenter.Maximize();
            AppWindow.Changed += (window, change) =>
            {
                if (!window.IsVisible) { Flush(); return; }
                if ((!change.DidSizeChange && !change.DidPresenterChange) ||
                    window.Presenter is not OverlappedPresenter current) return;
                var dpi = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
                var next = saved.Capture(window.Size, dpi, current.State);
                if (next == saved) return;
                saved = next;
                pending = true;
                debounce.Stop();
                debounce.Start();
            };
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    private static extern uint GetDpiForWindow(IntPtr window);

    internal async void StartHidden() => await StartAsync();

    private async void Start(object sender, RoutedEventArgs args) => await StartAsync();

    private async Task StartAsync()
    {
        Navigation.Loaded -= Start;
        if (Smoke.Enabled && Smoke.Command != "--smoke-host")
        {
            UpdateSidebar(SidebarEntry.Defaults());
            await SmokeTestAsync(Smoke.Command == "--smoke-live");
            return;
        }
        _starting = true;
        Reload.IsEnabled = false;
        Progress.IsActive = true;
        Heading.Text = L("正在启动");
        try
        {
            Title = Core.ProductName();
            Smoke.Record("Starting desktop backend");
            var initial = await Core.StartAsync(this);
            if (!Smoke.Enabled) ApplyLanguage((await Ui.Call("app-settings:get")).Str("language", "system"));
            Ui.DataDirectory = Path.Combine(Smoke.Enabled ? Environment.GetEnvironmentVariable("APPDATA")! :
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                (await Ui.Call("app:get-brand")).GetProperty("appId").GetString()!);
            SetAppearance(Smoke.Enabled ? new DesktopAppearance("light") : DesktopAppearance.Read());
            ApplyStyle(await Ui.Call("ui-style:get"));
            UpdateSidebar(Smoke.Enabled ? SidebarEntry.Defaults() : SidebarEntry.Read());
            _timer.Tick += async (_, _) => await RefreshAsync();
            _starting = false;
            if (Smoke.Enabled)
            {
                if (initial.Bool("tray")) await CheckTrayBridgeAsync();
                await HostTestAsync();
                return;
            }
            if (initial.Bool("tray")) await EnableTrayAsync();
            if (!initial.Bool("show", true)) HideToTray();
            else if (!AppWindow.IsVisible) Activate();
            SyncPresentation();
            Navigate(_items.ContainsKey("activity") ? "activity" : _items.Keys.First());
            StartActions();
            StartUpdateNotifications();
        }
        catch (Exception error)
        {
            _starting = false;
            Smoke.Record(error.ToString());
            if (Smoke.Enabled)
            {
                Environment.ExitCode = 1;
                if (Core.IsStandalone) await Ui.Call("winui:quit");
                else Close();
                return;
            }
            if (!AppWindow.IsVisible) Activate();
            Progress.IsActive = false;
            Heading.Text = L("启动失败");
            Report(error, L("无法启动桌面服务"));
        }
        finally { SingleInstance.Listen(this); }
    }

    private void ApplyLanguage(string preference)
    {
        SelectLanguage(preference);
        Surface.Language = LanguageTag;
        AutomationProperties.SetName(Back, L("返回"));
        ToolTipService.SetToolTip(Back, L("返回 (Alt+←)"));
        Reload.Text = L("刷新当前页面");
    }

    internal async Task ChangeLanguageAsync(string preference)
    {
        var previous = LanguageTag;
        ApplyLanguage(preference);
        if (previous == LanguageTag) return;
        UpdateSidebar(Layout);
        if (_current is { } id) await NavigateAsync(id);
    }

    internal void UpdateSidebar(List<SidebarEntry> entries)
    {
        Layout = entries;
        Navigation.MenuItems.Clear();
        Navigation.FooterMenuItems.Clear();
        _items.Clear();
        NavigationViewItem Make(string id)
        {
            var route = Route.Find(id);
            var item = new NavigationViewItem
            {
                Content = route.Title, Tag = route.Id, CornerRadius = new CornerRadius(10),
                Icon = AppIcons.Create(route.Icon)
            };
            item.Icon.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
            _items.Add(id, item);
            return item;
        }
        foreach (var group in entries.Where(i => i.Visible).GroupBy(i => i.Group))
        {
            if (group.Key != "客户端") Navigation.MenuItems.Add(new NavigationViewItemHeader { Content = L(group.Key), Style = Ui.StyleFor("SidebarSection") });
            foreach (var entry in group) Navigation.MenuItems.Add(Make(entry.Id));
        }
        Navigation.FooterMenuItems.Add(new NavigationViewItemSeparator());
        Navigation.FooterMenuItems.Add(Make("more"));
        UpdateNavigationMargins();
        Navigation.SelectedItem = _items.GetValueOrDefault(_current ?? "overview") ?? _items["more"];
    }

    private void UpdateNavigationMargins()
    {
        // The compact rail already uses the full width of a native navigation item.
        var margin = Navigation.DisplayMode == NavigationViewDisplayMode.Expanded ? new Thickness(6, 0, 6, 0) : default;
        foreach (var item in Navigation.MenuItems.Concat(Navigation.FooterMenuItems).OfType<FrameworkElement>())
            item.Margin = margin;
    }

    internal void Receive(string message)
    {
        if (message == "restart") SingleInstance.Restart();
        if (_closed) return;
        if (message is "updates-changed" or "tray-update-check")
        {
            // Do not fall through to Reveal for background downloads.
            if (!Smoke.Enabled) UpdateNotification(message == "tray-update-check");
            return;
        }
        if (message.StartsWith("tray-open:", StringComparison.Ordinal))
        {
            _ = OpenTrayAsync(message["tray-open:".Length..]);
            return;
        }
        if (message.StartsWith("tray-error:", StringComparison.Ordinal))
        {
            OnTrayError(new InvalidOperationException(message["tray-error:".Length..]));
            return;
        }
        if (message is "cleanup-warning:node" or "cleanup-warning:profile")
        {
            if (!IsPresenting) Reveal();
            Report(new InvalidOperationException(L("未能确认旧连接已全部关闭。可在连接页核对，详情见应用日志。")),
                message == "cleanup-warning:node" ? L("节点已切换，连接清理未完成") : L("配置已切换，连接清理未完成"));
            return;
        }
        if (message == "scene-changed") { ScheduleScene(); return; }
        if (message is "tray-mode-changed" or "network-changed" or "route-changed")
        {
            Activity.Reset();
            if (message == "network-changed") ScheduleScene();
            if ((message == "tray-mode-changed" || _page is ActivityPage) &&
                IsPresenting && ActiveDialog == null && _page is not NativePage { AutoRefresh: false })
                _ = RefreshAsync();
            return;
        }
        if (message == "request-quit")
        {
            _ = RequestCloseAsync(quit: true);
            return;
        }
        if (message == "hide")
        {
            HideToTray();
            return;
        }
        bool resuming = _refreshOnReturn;
        Reveal();
        if (message == "restore-failed")
            Report(new InvalidOperationException(L("系统网络设置未能恢复，应用已保持运行。请检查系统代理和 TUN 后重试。")), L("退出已取消"));
        else if (message.StartsWith('/')) Navigate(message);
        else if (!resuming && _page is not NativePage { AutoRefresh: false }) _ = RefreshAsync();
    }

    private void HideToTray()
    {
        AppWindow.Hide();
        ResetCaptionButtons();
        SyncPresentation();
    }

    // Losing keyboard focus does not mean the dashboard is invisible. Only
    // suspend the view for a hidden or minimized window. The backend keeps
    // accounting for traffic and recording closed connections independently.
    private void SyncPresentation()
    {
        var visible = IsPresenting;
        if (_closed || _presenting == visible) return;
        _presenting = visible;
        if (!_presenting)
        {
            _timer.Stop();
            if (_page is not null and not NativePage { AutoRefresh: false })
            {
                _refreshOnReturn = true;
                _request?.Cancel();
            }
        }
        PresentationChanged?.Invoke();
        if (visible) ResumePendingActions();
        if (_presenting && _refreshOnReturn && _request == null) _ = RefreshAsync();
    }

    private void Reveal()
    {
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        AppWindow.Show();
        Activate();
        ResetCaptionButtons();
        SyncPresentation();
    }

    private bool HasEdits => LocalForms.ExitReminder != null || _page is EditorPage { HasUnsavedChanges: true } or ActivityPage { HasCardEdits: true };

    private async Task RequestCloseAsync(bool quit)
    {
        if (_starting || _closing || _closed || _discardPrompt != null) return;
        _closing = true;
        try
        {
            // The backend knows whether the tray is available. Hiding keeps the editor alive.
            if (!quit && !(await Ui.Call("winui:close", HasEdits)).Bool("confirmQuit")) return;
            if (HasEdits) Reveal();
            if (LocalForms.ExitReminder is { } remind) { remind(); return; }
            // An informational update prompt must not consume Quit from the tray.
            if (ActiveDialog is { } dialog)
            {
                if (dialog == updatePopup?.Dialog && !HasEdits) await Ui.Call("winui:quit");
                else dialog.Hide();
                return;
            }
            if (await MayDiscardAsync(L("退出应用将丢失本页未保存的修改。")))
                await Ui.Call("winui:quit");
        }
        catch (Exception error) { Report(error, L("无法关闭应用")); }
        finally { _closing = false; }
    }

    private async Task<bool> MayDiscardAsync(string message)
    {
        // A modal editor owns its own cancellation prompt. Never replace its backing page.
        if (ActiveDialog != null || _discardPrompt != null || LocalForms.ExitReminder != null) return false;
        if (!HasEdits) return true;
        try
        {
            var dialog = _discardPrompt = Ui.Dialog(L("有未保存的修改"), ScrollContent(Label(message)), L("放弃修改"));
            dialog.CloseButtonText = L("继续编辑");
            return await dialog.ShowAsync();
        }
        catch (Exception error) { Report(error, L("操作已取消")); return false; }
        finally { _discardPrompt = null; }
    }

    internal async void Navigate(string route, string? filter = null)
    {
        var id = route.TrimStart('/').Split('?', '#')[0];
        if (id == "config") id = "profiles";
        if (id == _current || _starting || _closed) return;
        if (!await MayDiscardAsync(L("离开本页将丢失未保存的修改。")))
        {
            Navigation.SelectedItem = _items.GetValueOrDefault(_current ?? "") ?? _items["more"];
            return;
        }
        if (!_items.ContainsKey(id) && _current != null) _history.Push(_current);
        else _history.Clear();
        await NavigateAsync(id, filter);
    }

    private async void BackClicked(object sender, RoutedEventArgs args)
    {
        if (ActiveDialog is { } dialog) { dialog.Hide(); return; }
        if (OverlayLayer.Children.OfType<SplitView>().FirstOrDefault(view => view.IsPaneOpen) is { } drawer)
        {
            drawer.IsPaneOpen = false;
            return;
        }
        if (_history.Count > 0 && await MayDiscardAsync(L("离开本页将丢失未保存的修改。")) &&
            _history.TryPop(out var id)) await NavigateAsync(id);
    }

    internal static ScrollViewer? DocumentScroll(Page page) =>
        page is PoliciesPage or ActivityPage && page.Content is Grid root
            ? root.Children.OfType<ScrollViewer>().FirstOrDefault()
            : page.Content as ScrollViewer;

    private IRefreshPage ShowPage(string id)
    {
        var route = Route.Find(id);
        var page = route.Create();
        _current = id;
        ContentPanel.Visibility = id is "activity" or "overview" or "profiles"
            ? Visibility.Collapsed : Visibility.Visible;
        Navigation.SelectedItem = _items.GetValueOrDefault(id) ?? _items["more"];
        Heading.Text = route.PageTitle;
        ToolTipService.SetToolTip(Heading, route.PageTitle);
        Back.Visibility = _history.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ArrangeNavigation();
        Problem.IsOpen = ActionProblem.IsOpen = false;
        if (id is "overrides" or "network" or "kernel-settings" or "dns-sniffer")
        {
            var icon = AppIcons.Create(route.Icon, 22);
            icon.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["UploadBrush"];
            icon.Margin = new Thickness(0, 0, 3, 0);
            SetHeaderAccessory(icon);
        }
        else SetHeaderAccessory(null);
        UpdateRefreshHint("");
        bool framed = ContentPanel.Visibility == Visibility.Visible;
        PageHeader.Margin = new Thickness(0, framed ? 8 : 0, 12, id switch
        {
            "activity" or "policies" => 12, "more" => 24, "profiles" => 34,
            "mitm" => 8, "logs" or "substore" => 2,
            "overrides" or "resources" or "network" or "kernel-settings" or "dns-sniffer" => 3, _ => 18
        });
        // The original title travels with its document. Keep virtualized tables bounded.
        if (PageHeader.Parent is Panel parent) parent.Children.Remove(PageHeader);
        Host.Children.Clear();
        if (DocumentScroll(page) is { Content: UIElement document } scroll)
        {
            scroll.Content = null;
            scroll.Content = new StackPanel { Children = { PageHeader, document } };
        }
        else PageLayout.Children.Insert(0, PageHeader);
        Host.Children.Add(page);
        return (IRefreshPage)page;
    }

    private async Task NavigateAsync(string id, string? filter = null)
    {
        _timer.Stop();
        _request?.Cancel();
        _request = null;
        Views.NetworkHealth.Close();
        _page = null;
        _refreshOnReturn = false;
        try
        {
            _page = ShowPage(id);
            ResumePendingActions();
            if (filter != null)
            {
                if (_page is RulesPage rules) rules.SetFilter(filter);
                if (_page is ConnectionsPage connections) connections.SetFilter(filter);
            }
            await RefreshAsync();
        }
        catch (Exception error) { Report(error); }
    }

    private readonly MenuFlyoutItem Reload = new() { KeyboardAcceleratorTextOverride = "F5" };

    private async void ReloadClicked(object sender, RoutedEventArgs args)
    {
        ActionProblem.IsOpen = false;
        await RefreshAsync(manual: true);
    }

    internal async Task RefreshAsync(bool manual = false)
    {
        if (_closed || _request != null || _page == null) return;
        if (!IsPresenting)
        {
            _timer.Stop();
            _refreshOnReturn = true;
            return;
        }
        _refreshOnReturn = false;
        if (manual && _page is not ActivityPage && !await MayDiscardAsync(L("刷新本页将丢失未保存的修改。"))) return;
        if (manual && _page is RulesPage rules) rules.InvalidateSources();
        if (manual && _page is ActivityPage activity) activity.RequestRetest();
        _timer.Stop();
        using var request = new CancellationTokenSource();
        _request = request;
        try
        {
            // Avoid flashing the spinner and dropping keyboard focus on every live poll.
            var update = _page.RefreshAsync(request.Token);
            if (!update.IsCompleted && await Task.WhenAny(update, Task.Delay(300, request.Token)) != update
                && !request.IsCancellationRequested)
                Progress.IsActive = true;
            await update;
            if (request.IsCancellationRequested) return;
            Problem.IsOpen = false;
            ShowLastUpdate();
        }
        catch (Exception error)
        {
            if (!request.IsCancellationRequested) Report(error);
        }
        finally
        {
            if (_request == request && !_closed)
            {
                _request = null;
                Reload.IsEnabled = true;
                Progress.IsActive = false;
                if (_refreshOnReturn && IsPresenting)
                    _ = RefreshAsync();
                else if (IsPresenting && _page is not NativePage { AutoRefresh: false })
                {
                    var seconds = Problem.IsOpen ? 10 : _page is RulesPage ? 15 : _page is PoliciesPage ? 5 : 2;
                    _timer.Interval = TimeSpan.FromSeconds(seconds);
                    _timer.Start();
                }
            }
        }
    }

    internal void SetHeaderAccessory(FrameworkElement? element)
    {
        bool nextToTitle = element is ToggleSwitch;
        TitleSwitch.Child = nextToTitle ? element : null;
        TitleSwitch.Visibility = nextToTitle ? Visibility.Visible : Visibility.Collapsed;
        HeaderAccessory.Child = nextToTitle ? null : element;
        if (element is ToggleSwitch toggle)
        {
            toggle.Width = 37;
            toggle.Margin = new Thickness(8, 0, 8, 0);
            toggle.RenderTransformOrigin = new(0.5, 0.5);
            toggle.RenderTransform = new Microsoft.UI.Xaml.Media.ScaleTransform { ScaleX = 52d / 37, ScaleY = 1.4 };
        }
    }

    private void ShowLastUpdate() => UpdateRefreshHint(LF($"更新于 {DateTime.Now:HH:mm:ss}"));

    private void UpdateRefreshHint(string status)
    {
        AutomationProperties.SetItemStatus(Reload, status);
        ToolTipService.SetToolTip(Reload, status.Length == 0 ? L("刷新当前页面 (F5)") : LF($"刷新当前页面 (F5) · {status}"));
    }

    internal void Report(Exception error, string? title = null)
    {
        var bar = title == null ? Problem : ActionProblem;
        if (title == null) UpdateRefreshHint(L("未更新"));
        bar.Title = title ?? (error is CoreException { Code: "NOT_FOUND" } ? L("还没有内核配置") : L("无法获取运行状态"));
        var message = error is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException
            ? L("原生组件缺失或架构不匹配，请重新安装对应架构的版本。")
            : error.Message;
        if (bar.IsOpen && bar.Content is TextBlock text && text.Text == message) return;
        bar.Content = Label(message);
        bar.IsOpen = true;
        if (bar == ActionProblem || !ActionProblem.IsOpen) Messages.ChangeView(null, 0, null, true);
    }
}
