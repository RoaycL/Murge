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
    private readonly DispatcherTimer _timer = new();
    private readonly Dictionary<string, NavigationViewItem> _items = [];
    private readonly Stack<string> _history = new();
    private CancellationTokenSource? _request;
    private IRefreshPage? _page;
    private string? _current;
    private bool _closed;
    private bool _starting;
    private bool _closing;
    internal Panel Overlays => OverlayLayer;
    internal List<SidebarEntry> Layout { get; private set; } = [];

    public MainWindow()
    {
        Smoke.Record("Loading MainWindow.xaml");
        InitializeComponent();
        Ui.Window = this;
        ApplyLanguage(Smoke.Enabled ? "zh-CN" : "system");
        InitializeAppearance();
        var refresh = new KeyboardAccelerator { Key = Windows.System.VirtualKey.F5 };
        refresh.Invoked += async (_, args) =>
        {
            args.Handled = true;
            if (Reload.IsEnabled) await RefreshAsync(manual: true);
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
            if (_starting || _closing) return;
            _closing = true;
            try { await Ui.Call("winui:close"); }
            catch (Exception error) { Report(error, L("无法关闭应用")); }
            finally { _closing = false; }
        };
        Closed += (_, _) =>
        {
            _closed = true;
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
        int width = Math.Min(area.Width, (int)Math.Round(1100 * scale));
        int height = Math.Min(area.Height, (int)Math.Round(800 * scale));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = Math.Min(width, (int)Math.Round(720 * scale));
            presenter.PreferredMinimumHeight = Math.Min(height, (int)Math.Round(540 * scale));
        }
        AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(
            area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height));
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
                await HostTestAsync();
                return;
            }
            if (!initial.Bool("show", true)) AppWindow.Hide();
            else if (!AppWindow.IsVisible) Activate();
            Navigate(_items.ContainsKey("activity") ? "activity" : _items.Keys.First());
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
        AutomationProperties.SetName(Reload, L("刷新当前页面"));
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
            if (group.Key != "客户端") Navigation.MenuItems.Add(new NavigationViewItemHeader { Content = L(group.Key) });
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
        if (message == "hide")
        {
            _timer.Stop();
            AppWindow.Hide();
            return;
        }
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        AppWindow.Show();
        Activate();
        if (message == "restore-failed")
            Report(new InvalidOperationException(L("系统网络设置未能恢复，应用已保持运行。请检查系统代理和 TUN 后重试。")), L("退出已取消"));
        else if (message.StartsWith('/')) Navigate(message);
        else if (_page is not NativePage { AutoRefresh: false }) _ = RefreshAsync();
    }

    internal async void Navigate(string route)
    {
        var id = route.TrimStart('/').Split('?', '#')[0];
        if (id == "config") id = "profiles";
        if (id == _current || _starting || _closed) return;
        if (!_items.ContainsKey(id) && _current != null) _history.Push(_current);
        else _history.Clear();
        await NavigateAsync(id);
    }

    private async void BackClicked(object sender, RoutedEventArgs args)
    {
        if (OverlayLayer.Children.OfType<SplitView>().FirstOrDefault(view => view.IsPaneOpen) is { } drawer)
        {
            drawer.IsPaneOpen = false;
            return;
        }
        if (_history.TryPop(out var id)) await NavigateAsync(id);
    }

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
        SetHeaderAccessory(null);
        UpdateRefreshHint("");
        bool framed = ContentPanel.Visibility == Visibility.Visible;
        PageHeader.Margin = new Thickness(0, framed ? 6 : 0, id == "rules" ? 0 : 12, id switch
        {
            "activity" => 12, "more" => 24, "profiles" => 31, _ => 18
        });
        Host.Children.Clear();
        Host.Children.Add(page);
        return (IRefreshPage)page;
    }

    private async Task NavigateAsync(string id)
    {
        _timer.Stop();
        _request?.Cancel();
        _request = null;
        _page = null;
        try
        {
            _page = ShowPage(id);
            await RefreshAsync();
        }
        catch (Exception error) { Report(error); }
    }

    private async void ReloadClicked(object sender, RoutedEventArgs args)
    {
        ActionProblem.IsOpen = false;
        await RefreshAsync(manual: true);
    }

    internal async Task RefreshAsync(bool manual = false)
    {
        if (_closed || _request != null || _page == null) return;
        if (manual && _page is RulesPage rules) rules.InvalidateSources();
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
                if (AppWindow.IsVisible && _page is not NativePage { AutoRefresh: false })
                {
                    var seconds = Problem.IsOpen ? 10 : _page is RulesPage ? 15 : _page is PoliciesPage ? 5 : 2;
                    _timer.Interval = TimeSpan.FromSeconds(seconds);
                    _timer.Start();
                }
            }
        }
    }

    internal void SetHeaderAccessory(FrameworkElement? element, bool keepRefresh = false)
    {
        bool nextToTitle = element is ToggleSwitch;
        TitleSwitch.Child = nextToTitle ? element : null;
        TitleSwitch.Visibility = nextToTitle ? Visibility.Visible : Visibility.Collapsed;
        HeaderAccessory.Child = nextToTitle ? null : element;
        Reload.Visibility = element == null || keepRefresh ? Visibility.Visible : Visibility.Collapsed;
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
