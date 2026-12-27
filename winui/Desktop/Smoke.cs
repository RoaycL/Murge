using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Client;

public sealed partial class MainWindow
{
    private async Task SmokeTestAsync(bool live)
    {
        try
        {
            Smoke.Record("Reading product name");
            Title = Core.ProductName();
            foreach (var id in new[] { "overview", "connections", "policies", "rules" })
            {
                Smoke.Record($"Loading {id}");
                var page = ShowPage(id);
                try
                {
                    await page.RefreshAsync(CancellationToken.None);
                    if (!live) throw new InvalidOperationException("An empty profile must report missing settings.");
                }
                catch (CoreException error) when (!live && error.Code == "NOT_FOUND")
                {
                    Report(error);
                }
                if (live) CheckFixture((Page)page);
                await Task.Yield();
                Surface.UpdateLayout();
                if (live)
                {
                    Smoke.Record($"Rendering {id}");
                    await CaptureAsync(Smoke.ScreenshotPath(id));
                }
            }
            Smoke.Record("ok");
        }
        catch (Exception error)
        {
            Environment.ExitCode = 1;
            Smoke.Record(error.ToString());
        }
        finally
        {
            Close();
        }
    }

    private async Task HostTestAsync()
    {
        string stage = "kernel startup";
        try
        {
            Reload.IsEnabled = true;
            Progress.IsActive = false;
            Smoke.Record(stage);
            var status = await Ui.Call("kernel:get-status");
            for (int i = 0; i < 80 && status.Str("phase") != "running"; ++i)
            {
                await Task.Delay(500);
                status = await Ui.Call("kernel:get-status");
                if (i == 30 && status.Str("phase") is "stopped" or "failed")
                    status = await Ui.Call("kernel:start");
            }
            if (status.Str("phase") != "running")
                throw new InvalidOperationException($"Kernel {status.Str("phase")}: {status.Str("lastError")}");
            stage = "import and activate a local configuration";
            Smoke.Record(stage);
            await Ui.Call("profiles:import", new
            {
                name = "WinUI",
                source = new { type = "manual" }, activate = true,
                document = """
                    mode: rule
                    hosts:
                      app.example.test: 127.0.0.1
                      other.example.test: 127.0.0.1
                    proxy-groups:
                      - name: Smoke
                        type: select
                        proxies: [DIRECT, REJECT]
                    rules:
                      - DOMAIN-SUFFIX,example.test,DIRECT
                      - MATCH,REJECT
                    """
            });
            stage = "persist and verify an exact local rule before the broader suffix";
            Smoke.Record(stage);
            var warning = await Views.LocalRulesPage.SaveLine(default, "DOMAIN,app.example.test,Smoke");
            if (warning != "") throw new InvalidOperationException(warning);
            var rules = await Core.RulesAsync(default);
            int exact = Array.FindIndex(rules, r => r.Payload == "app.example.test" && r.Proxy == "Smoke");
            int suffix = Array.FindIndex(rules, r => r.Payload == "example.test" && r.Proxy == "DIRECT");
            if (exact < 0 || suffix <= exact) throw new InvalidOperationException($"Rule priority mismatch: {exact}, {suffix}");
            stage = "select and confirm a policy";
            Smoke.Record(stage);
            await Core.SelectAsync("Smoke", "REJECT", default);
            await Core.SelectAsync("Smoke", "DIRECT", default);
            stage = "verify both domain routes with live loopback connections";
            Smoke.Record(stage);
            await Ui.Call("mihomo:patch-config", new { mode = "rule" });
            var overview = await Core.OverviewAsync(default);
            if (!overview.Mode.Equals("rule", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Unexpected mode: {overview.Mode}");
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var exactClient = new TcpClient();
            using var exactPeer = await ConnectAsync(listener, exactClient, overview.MixedPort, "app.example.test");
            using var suffixClient = new TcpClient();
            using var suffixPeer = await ConnectAsync(listener, suffixClient, overview.MixedPort, "other.example.test");
            var rows = await Core.ConnectionsAsync(default);
            for (int i = 0; i < 20 && rows.Count(r => r.Host.EndsWith(".example.test")) < 2; ++i)
            {
                await Task.Delay(100);
                rows = await Core.ConnectionsAsync(default);
            }
            if (!rows.Any(r => r.Host == "app.example.test" && r.Rule == "Domain app.example.test" && r.Chain == "Smoke → DIRECT")
                || !rows.Any(r => r.Host == "other.example.test" && r.Rule == "DomainSuffix example.test" && r.Chain == "DIRECT"))
                throw new InvalidOperationException("Unexpected live routes: " + string.Join(", ", rows
                    .Where(r => r.Host.EndsWith(".example.test")).Select(r => $"{r.Host} / {r.Rule} / {r.Chain}")));
            stage = "verify rule badges and inline edit targets";
            Smoke.Record(stage);
            CheckRuleSources();
            stage = "verify native appearance preferences and opaque fallback";
            Smoke.Record(stage);
            CheckAppearance();
            foreach (var compact in new[] { false, true })
            {
                if (compact)
                {
                    stage = "minimum window, large text, long errors and dialog dismissal";
                    Smoke.Record(stage);
                    AppWindow.Resize(new Windows.Graphics.SizeInt32(720, 540));
                    ApplyStyle(await Ui.Call("ui-style:set", new { fontScale = "larger" }));
                    for (int i = 0; i < 40 && Surface.ActualWidth >= 832; i++) await Task.Delay(50);
                    await CheckCompactLayoutAsync();
                }
                foreach (var theme in new[] { "light", "dark" })
                {
                    SetAppearance(Appearance with { Theme = theme });
                    var suffixName = (compact ? "-compact" : "") + (theme == "dark" ? "-dark" : "");
                    foreach (var route in Route.All)
                    {
                        stage = $"render {route.Id} ({theme}, {Surface.ActualWidth} × {Surface.ActualHeight})";
                        Smoke.Record(stage);
                        _history.Clear();
                        if (!_items.ContainsKey(route.Id)) _history.Push(route.Id == "sidebar" ? "appearance" : "more");
                        var page = ShowPage(route.Id);
                        await page.RefreshAsync(default);
                        if (page is Views.ActivityPage)
                        {
                            // Rates require two real counter readings.
                            await Task.Delay(300);
                            await page.RefreshAsync(default);
                        }
                        ShowLastUpdate();
                        if (page is Views.ConnectionsPage connections)
                        {
                            var list = (ListView)connections.FindName("ConnectionList");
                            list.SelectedItem = list.Items.OfType<Views.ConnectionItem>().Single(r => r.Host == "app.example.test");
                            for (int i = 0; i < 50 && connections.SaveRuleButton is not { IsLoaded: true }; i++)
                                await Task.Delay(100);
                        }
                        await Task.Delay(page is Views.ConnectionsPage ? 500 : 150);
                        Surface.UpdateLayout();
                        if (page is Views.ConnectionsPage detail)
                        {
                            if (!detail.ConnectionDrawer.IsPaneOpen || detail.ConnectionDrawer.Pane is not
                                Border { DataContext: Views.ConnectionItem { Host: "app.example.test" } })
                                throw new InvalidOperationException("The native connection drawer is missing or bound to the wrong destination.");
                            if (detail.SaveRuleButton is not { IsLoaded: true, ActualHeight: > 0 } save)
                                throw new InvalidOperationException("Save Rule was not rendered.");
                            if (compact)
                            {
                                save.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
                                await Task.Delay(250);
                            }
                            var position = save.TransformToVisual(Surface).TransformPoint(new(0, 0));
                            if (position.Y < 0 || position.Y + save.ActualHeight > Surface.ActualHeight - 12)
                                throw new InvalidOperationException($"Save Rule at y={position.Y} is unreachable (compact={compact}).");
                            if (compact)
                            {
                                await CaptureAsync(Smoke.ScreenshotPath(route.Id + suffixName + "-drawer"));
                                detail.ConnectionDrawer.IsPaneOpen = false;
                                for (int i = 0; i < 40 && detail.SaveRuleButton != null; i++) await Task.Delay(50);
                                if (detail.SaveRuleButton != null || ((ListView)detail.FindName("ConnectionList")).SelectedIndex != -1)
                                    throw new InvalidOperationException("Dismissing the drawer left a stale selection.");
                            }
                        }
                        else if (page is Views.PoliciesPage policies)
                        {
                            if (policies.MemberDrawer.IsPaneOpen || Overlays.Children.Count != 1 ||
                                Overlays.Children[0] != policies.MemberDrawer)
                                throw new InvalidOperationException("The policy shelf must start with only its own drawer, closed.");
                        }
                        else if (Overlays.Children.Count != 0)
                            throw new InvalidOperationException("A previous page left its drawer attached.");
                        if (page is Views.OverviewPage overviewPage)
                        {
                            var switches = Descendants<ToggleSwitch>(overviewPage).ToArray();
                            if (switches.Length != 6 || switches.Any(t => t.ActualWidth < 40 || t.ActualHeight < 40))
                                throw new InvalidOperationException("An overview switch is missing or clipped by its layout.");
                        }
                        if (page is Views.LogsPage logs)
                        {
                            var list = logs.LogList;
                            if (list.Items.Count == 0 || list.Items[0] is not Views.LogEntry entry ||
                                string.IsNullOrWhiteSpace(entry.Message) ||
                                list.ContainerFromIndex(0) is not ListViewItem first ||
                                !Descendants<TextBlock>(first).Any(t => t.Text == entry.Message &&
                                    t.IsLoaded && t.ActualWidth > 0 && t.ActualHeight > 0))
                                throw new InvalidOperationException($"Log list has {list.Items.Count} items but no visible first message.");
                        }
                        if (page is Views.RulesPage &&
                            ((ListView)((Page)page).FindName("LocalList")).Items.OfType<Views.InlineRule>().FirstOrDefault()
                                is not { Line: "DOMAIN,app.example.test,Smoke", Enabled: true })
                            throw new InvalidOperationException("The enabled exact rule did not reach the local rules panel.");
                        if (page is Views.RulesPage)
                        {
                            if (HeaderAccessory.Child is not TextBox { IsLoaded: true, ActualWidth: >= 160 } filter ||
                                filter.TransformToVisual(Surface).TransformPoint(new(0, 0)).Y >=
                                Host.TransformToVisual(Surface).TransformPoint(new(0, 0)).Y)
                                throw new InvalidOperationException("Rules search is missing from the page header.");
                        }
                        else if (page is Views.ProcessesPage or Views.DevicesPage)
                        {
                            if (HeaderAccessory.Child is not Panel { IsLoaded: true, ActualWidth: > 0 } tools ||
                                !tools.Children.OfType<ComboBox>().Any())
                                throw new InvalidOperationException("The sort controls are missing from the header.");
                        }
                        else if (page is not Views.ProfilesPage && HeaderAccessory.Child != null)
                            throw new InvalidOperationException("Header action remained after navigation.");
                        if (page is Views.MitmStatusPage)
                        {
                            if (TitleSwitch.Child is not ToggleSwitch { IsLoaded: true, ActualWidth: > 0 })
                                throw new InvalidOperationException("The page switch is missing from its title.");
                        }
                        else if (TitleSwitch.Child != null)
                            throw new InvalidOperationException("A previous page left its switch in the title.");
                        if (Surface.ActualTheme.ToString().ToLowerInvariant() != theme || Heading.Text != route.PageTitle)
                            throw new InvalidOperationException("The current theme or page header was not applied.");
                        var expectedBack = _items.ContainsKey(route.Id) ? Visibility.Collapsed : Visibility.Visible;
                        if (Back.Visibility != expectedBack)
                            throw new InvalidOperationException("Back control does not match page history.");
                        if (expectedBack == Visibility.Visible &&
                            Back.TransformToVisual(Surface).TransformPoint(new(0, Back.ActualHeight)).Y >
                            Heading.TransformToVisual(Surface).TransformPoint(new(0, 0)).Y)
                            throw new InvalidOperationException("The back button overlaps the title.");
                        await CaptureAsync(Smoke.ScreenshotPath(route.Id + suffixName));
                        if (page is Views.PoliciesPage policy)
                        {
                            policy.OpenMembers("Smoke");
                            await Task.Delay(400);
                            if (!policy.MemberDrawer.IsPaneOpen ||
                                policy.MemberDrawer.Pane is not Border { IsLoaded: true, ActualWidth: > 0 } ||
                                policy.SelectedMember != "DIRECT")
                                throw new InvalidOperationException("The Smoke drawer failed to show the active DIRECT member.");
                            await CaptureAsync(Smoke.ScreenshotPath(route.Id + suffixName + "-drawer"));
                            policy.MemberDrawer.IsPaneOpen = false;
                            for (int i = 0; i < 40 && policy.MemberDrawer.Visibility != Visibility.Collapsed; i++)
                                await Task.Delay(50);
                            if (policy.MemberDrawer.Visibility != Visibility.Collapsed)
                                throw new InvalidOperationException("The policy drawer did not dismiss.");
                        }
                        if (compact && page is NativePage { Content: ScrollViewer { ScrollableHeight: > 1 } scroll })
                        {
                            scroll.ChangeView(null, scroll.ScrollableHeight, null, disableAnimation: true);
                            await Task.Delay(100);
                            for (int i = 0; i < 20 && scroll.VerticalOffset < scroll.ScrollableHeight - 1; i++)
                                await Task.Delay(50);
                            if (scroll.VerticalOffset < scroll.ScrollableHeight - 1)
                                throw new InvalidOperationException($"Cannot reach the bottom of {route.Id} at {scroll.VerticalOffset}/{scroll.ScrollableHeight}.");
                            Surface.UpdateLayout();
                            await CaptureAsync(Smoke.ScreenshotPath(route.Id + suffixName + "-bottom"));
                        }
                    }
                }
            }
            Smoke.Record("ok");
        }
        catch (Exception error)
        {
            Smoke.Record($"{stage}: {error}");
        }
        finally
        {
            // Use normal shutdown to exercise service teardown and network restoration.
            await Ui.Call("winui:quit");
        }
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; ++i)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    private async Task CheckCompactLayoutAsync()
    {
        if (Surface.ActualWidth >= 832 || !Navigation.IsPaneToggleButtonVisible)
            throw new InvalidOperationException("Compact navigation is missing its pane toggle.");
        var detail = string.Join("\n", Enumerable.Repeat("这是一条用于检查长错误信息的测试消息。", 24));
        Report(new InvalidOperationException(detail), "测试操作失败");
        Surface.UpdateLayout();
        await Task.Delay(150);
        if (Messages.ActualHeight <= 0 || Messages.ActualHeight > 141 || Host.ActualHeight < 120)
            throw new InvalidOperationException($"Error panel {Messages.ActualHeight} obscured page {Host.ActualHeight}.");
        ActionProblem.IsOpen = false;

        var input = Views.LocalForms.Field("保留编辑内容", detail, 12);
        var dialog = Ui.Dialog("检查多行编辑器", ScrollContent(input), "保存");
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dialog.Opened += (_, _) => opened.TrySetResult();
        var operation = dialog.ShowAsync();
        try
        {
            await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (!input.IsLoaded || input.ActualWidth <= 0 || input.ActualHeight <= 0)
                throw new InvalidOperationException("The editor is not accessible in the compact dialog.");
        }
        finally { dialog.Hide(); }
        if (await operation == ContentDialogResult.Primary)
            throw new InvalidOperationException("Dismissing the editor must not commit its content.");
    }

    private static void CheckRuleSources()
    {
        var sources = new Views.LocalRulesPage.RuntimeSources(JsonSerializer.SerializeToElement(new
        {
            profile = new { id = "demo" },
            skippedNodes = new[] { "collision" },
            settings = new
            {
                nodes = new[] { new { id = "collision", enabled = true, tailnetRules = true,
                    config = new { type = "tailscale", name = "Smoke" } } },
                rules = new[]
                {
                    new { id = "ip", enabled = true, rule = "IP-CIDR6,2001:0DB8::/32,DIRECT,no-resolve" },
                    new { id = "a", enabled = true, rule = "DOMAIN,EXAMPLE.test,DIRECT" },
                    new { id = "b", enabled = true, rule = "DOMAIN,example.test,DIRECT" }
                },
                profileEdits = new { demo = new[]
                {
                    new { id = "A", action = "retarget", ruleType = "RuleSet", payload = "Demo", target = "A", newTarget = "DIRECT" },
                    new { id = "B", action = "retarget", ruleType = "RuleSet", payload = "demo", target = "B", newTarget = "DIRECT" }
                } }
            }
        }));
        if (sources.Find(new(1, "RuleSet", "demo", "DIRECT", 0), out var edit) != Views.LocalRulesPage.Origin.Edited ||
            edit.Str("id") != "B" ||
            sources.Find(new(4, "IPCIDR", "2001:db8::/32", "DIRECT", 0), out var ip) != Views.LocalRulesPage.Origin.Local ||
            ip.Str("id") != "ip" ||
            sources.Find(new(2, "DomainSuffix", "ts.net", "Smoke", 0), out _) != Views.LocalRulesPage.Origin.Subscription ||
            sources.Find(new(3, "Domain", "example.test", "DIRECT", 0), out _) != Views.LocalRulesPage.Origin.Ambiguous)
            throw new InvalidOperationException("A runtime row would open the wrong source rule.");
    }

    private void CheckAppearance()
    {
        if (ParseAccent("#abc") != ParseAccent("#aabbcc") || ParseAccent("#aabbcc77") != null ||
            AccentInk(Microsoft.UI.Colors.Red) != Microsoft.UI.Colors.Black ||
            AccentInk(Microsoft.UI.Colors.MidnightBlue) != Microsoft.UI.Colors.White)
            throw new InvalidOperationException("Accent input or foreground contrast changed.");
        var original = Appearance;
        var reduced = new DesktopAppearance("dark", HighContrast: true, ReduceMotion: true);
        reduced.Save();
        SetAppearance(DesktopAppearance.Read());
        var popup = (AcrylicBrush)Microsoft.UI.Xaml.Application.Current.Resources["DesktopPopoverBrush"];
        if (Appearance != reduced || MotionEnabled || SystemBackdrop != null || !popup.AlwaysUseFallback ||
            Surface.Background is not SolidColorBrush { Color.A: 255 })
            throw new InvalidOperationException("High contrast must keep content opaque and reduced motion must disable transitions.");
        SetAppearance(original with { Translucent = false });
        if (SystemBackdrop != null || !popup.AlwaysUseFallback)
            throw new InvalidOperationException("Disabling transparency left a window or popup material active.");
        original.Save();
        SetAppearance(DesktopAppearance.Read());
        if (Appearance != original) throw new InvalidOperationException("Failed to restore original appearance.");
    }

    private static async Task<TcpClient> ConnectAsync(TcpListener listener, TcpClient client, int port, string host)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        string target = $"{host}:{((IPEndPoint)listener.LocalEndpoint).Port}";
        await client.ConnectAsync(IPAddress.Loopback, port, limit.Token);
        await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
            $"CONNECT {target} HTTP/1.1\r\nHost: {target}\r\n\r\nprobe"), limit.Token);
        return await listener.AcceptTcpClientAsync(limit.Token);
    }

    private static void CheckFixture(Page page)
    {
        // Verify what actually reached the controls, including selector and detail binding.
        switch (page)
        {
            case Views.OverviewPage:
                if (((TextBlock)page.FindName("ConnectionsValue")).Text != "1")
                    throw new InvalidOperationException("Expected one active loopback connection.");
                break;
            case Views.ConnectionsPage connections:
                var list = (ListView)page.FindName("ConnectionList");
                list.SelectedIndex = 0;
                if (list.SelectedItem is not Views.ConnectionItem row ||
                    ((Border)connections.ConnectionDrawer.Pane).DataContext != row)
                    throw new InvalidOperationException("Selecting the test connection did not open its details.");
                if (row.Host != "127.0.0.1" || !row.Rule.Contains("127.0.0.1") || row.Chain != "Smoke → DIRECT")
                    throw new InvalidOperationException($"Unexpected test route: {row.Host} / {row.Rule} / {row.Chain}.");
                break;
            case Views.PoliciesPage policy:
                var groups = (ListView)page.FindName("GroupList");
                groups.SelectedItem = "Smoke";
                if (groups.SelectedItem as string != "Smoke" ||
                    policy.SelectedMember != "DIRECT")
                    throw new InvalidOperationException("Missing live selector or current member.");
                break;
            case Views.RulesPage:
                var rules = (ListView)page.FindName("RuleList");
                if (rules.Items.Count != 3 || rules.Items[0] is not RuleRow { Payload: "example.test", Proxy: "Smoke" })
                    throw new InvalidOperationException("Expected the domain rule first.");
                break;
        }
    }

    private async Task CaptureAsync(string path)
    {
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(Surface);
        if (bitmap.PixelWidth < 1 || bitmap.PixelHeight < 1)
            throw new InvalidOperationException("Empty WinUI render.");
        var buffer = await bitmap.GetPixelsAsync();
        using var reader = DataReader.FromBuffer(buffer);
        var pixels = new byte[buffer.Length];
        reader.ReadBytes(pixels);
        using var file = File.Create(path);
        using var stream = file.AsRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels);
        await encoder.FlushAsync();
    }
}

internal static class Smoke
{
    public static readonly string? Command = Environment.GetCommandLineArgs().ElementAtOrDefault(1);
    private static readonly string? Result = GetResultFile();
    public static bool Enabled => Result != null;

    private static string? GetResultFile()
    {
        if (Command is not ("--smoke-test" or "--smoke-live" or "--smoke-host")) return null;
        if (Command == "--smoke-host" && (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")) return null;
        var data = Environment.GetEnvironmentVariable("APPDATA");
        var path = Environment.GetEnvironmentVariable("DESKTOP_SMOKE_RESULT");
        if (Command == "--smoke-host" && (data == null || !Directory.Exists(data) ||
            Directory.EnumerateFileSystemEntries(data).Any() ||
            !Path.GetFullPath(data).StartsWith(Path.Combine(Path.GetTempPath(), "winui smoke "), StringComparison.OrdinalIgnoreCase))) return null;
        return data != null && Path.IsPathFullyQualified(data) && path == Path.Combine(data, "smoke-result.txt")
            ? path : null;
    }

    public static string ScreenshotPath(string page) =>
        Path.Combine(Path.GetDirectoryName(Result!)!, $"{page}.png");

    public static void Record(string text)
    {
        if (Result != null) File.WriteAllText(Result, text);
    }
}
