using Client.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Client;

public interface IRefreshPage
{
    Task RefreshAsync(CancellationToken cancellationToken);
}

public sealed partial class MainWindow : Window
{
    private readonly DispatcherTimer _timer = new();
    private CancellationTokenSource? _request;
    private IRefreshPage? _page;
    private bool _closed;

    public MainWindow()
    {
        InitializeComponent();
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1040, 744));
        Navigation.Loaded += Start;
        Closed += (_, _) =>
        {
            _closed = true;
            _timer.Stop();
            _request?.Cancel();
        };
    }

    private async void Start(object sender, RoutedEventArgs args)
    {
        Navigation.Loaded -= Start;
        var command = Environment.GetCommandLineArgs().ElementAtOrDefault(1);
        if (command is "--smoke-test" or "--smoke-live")
        {
            await SmokeTestAsync(command == "--smoke-live");
            return;
        }

        try
        {
            Navigation.PaneTitle = Core.ProductName();
            Title = $"{Navigation.PaneTitle} · 原生预览";
            _timer.Tick += async (_, _) => await RefreshAsync();
            Navigation.SelectedItem = Navigation.MenuItems[0];
            Navigation.SelectionChanged += async (_, e) =>
            {
                if (e.SelectedItem is NavigationViewItem item)
                    await NavigateAsync(item);
            };
            await NavigateAsync((NavigationViewItem)Navigation.SelectedItem);
        }
        catch (Exception error)
        {
            Report(error);
        }
    }

    private IRefreshPage ShowPage(NavigationViewItem item)
    {
        Page page = item.Tag switch
        {
            "overview" => new OverviewPage(),
            "connections" => new ConnectionsPage(),
            "policies" => new PoliciesPage(),
            "rules" => new RulesPage(),
            _ => throw new InvalidOperationException("找不到此页面。")
        };
        Heading.Text = item.Content.ToString();
        Problem.IsOpen = false;
        Status.Text = "";
        Host.Children.Clear();
        Host.Children.Add(page);
        return (IRefreshPage)page;
    }

    private async Task NavigateAsync(NavigationViewItem item)
    {
        _timer.Stop();
        _request?.Cancel();
        _request = null;
        _page = null;
        try
        {
            _page = ShowPage(item);
            await RefreshAsync();
        }
        catch (Exception error)
        {
            Report(error);
        }
    }

    private async void ReloadClicked(object sender, RoutedEventArgs args) => await RefreshAsync();

    private async Task RefreshAsync()
    {
        if (_closed || _request != null || _page == null) return;
        _timer.Stop();
        using var request = new CancellationTokenSource();
        _request = request;
        Reload.IsEnabled = false;
        Progress.IsActive = true;
        try
        {
            await _page.RefreshAsync(request.Token);
            if (request.IsCancellationRequested) return;
            Problem.IsOpen = false;
            Status.Text = $"更新于 {DateTime.Now:HH:mm:ss}";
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
                // Schedule after completion. A slow controller cannot pile up requests.
                var seconds = Problem.IsOpen ? 10 : _page is RulesPage ? 15 : _page is PoliciesPage ? 5 : 2;
                _timer.Interval = TimeSpan.FromSeconds(seconds);
                _timer.Start();
            }
        }
    }

    private void Report(Exception error)
    {
        Status.Text = "未更新";
        Problem.Title = error is CoreException { Code: "NOT_FOUND" } ? "还没有内核配置" : "无法获取运行状态";
        Problem.Message = error is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException
            ? "原生组件缺失或架构不匹配，请完整解压对应架构的预览包。"
            : error.Message;
        Problem.IsOpen = true;
    }

    private async Task SmokeTestAsync(bool live)
    {
        var result = Environment.GetEnvironmentVariable("DESKTOP_SMOKE_RESULT");
        try
        {
            if (string.IsNullOrWhiteSpace(result) ||
                result != Path.Combine(Environment.GetEnvironmentVariable("APPDATA")!, "smoke-result.txt"))
                throw new InvalidOperationException("Expected an isolated smoke test directory.");
            Title = Core.ProductName();
            foreach (NavigationViewItem item in Navigation.MenuItems)
            {
                Navigation.SelectedItem = item;
                var page = ShowPage(item);
                try
                {
                    await page.RefreshAsync(CancellationToken.None);
                    if (!live) throw new InvalidOperationException("An empty profile must report missing settings.");
                }
                catch (CoreException error) when (!live && error.Code == "NOT_FOUND")
                {
                    Report(error);
                }
                await Task.Yield();
                Host.UpdateLayout();
            }
            if (live && (!(await Core.PoliciesAsync(default)).Any(p => p.Name == "Smoke" && p.Type == "Selector")
                || !(await Core.RulesAsync(default)).Any(r => r.Payload == "example.test")))
                throw new InvalidOperationException("Missing live policy or rule.");
            File.WriteAllText(result, "ok");
        }
        catch (Exception error)
        {
            Environment.ExitCode = 1;
            if (!string.IsNullOrWhiteSpace(result) &&
                result == Path.Combine(Environment.GetEnvironmentVariable("APPDATA") ?? "", "smoke-result.txt"))
                File.WriteAllText(result, error.ToString());
        }
        finally
        {
            Close();
        }
    }
}
