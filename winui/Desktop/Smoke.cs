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
            stage = "verify native appearance preferences and opaque fallback";
            Smoke.Record(stage);
            CheckAppearance();
            foreach (var theme in new[] { "light", "dark" })
            {
                SetAppearance(Appearance with { Theme = theme });
                var suffixName = theme == "dark" ? "-dark" : "";
                foreach (var route in Route.All)
                {
                    stage = $"render {route.Id} ({theme})";
                    Smoke.Record(stage);
                    var page = ShowPage(route.Id);
                    await page.RefreshAsync(default);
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
                        if (detail.SaveRuleButton is not { IsLoaded: true, ActualHeight: > 0 } save ||
                            save.TransformToVisual(Surface).TransformPoint(new(0, save.ActualHeight)).Y > Surface.ActualHeight - 16)
                            throw new InvalidOperationException("The default window must show Save Rule without scrolling.");
                    }
                    else if (Overlays.Children.Count != 0)
                        throw new InvalidOperationException("A previous page left its drawer attached.");
                    if (page is Views.RulesPage &&
                        ((ListView)((Page)page).FindName("LocalList")).Items.OfType<Views.InlineRule>().FirstOrDefault()
                            is not { Line: "DOMAIN,app.example.test,Smoke", Enabled: true })
                        throw new InvalidOperationException("The enabled exact rule did not reach the local rules panel.");
                    if (Surface.ActualTheme.ToString().ToLowerInvariant() != theme || Heading.Text != route.Title)
                        throw new InvalidOperationException("The current theme or page header was not applied.");
                    await CaptureAsync(Smoke.ScreenshotPath(route.Id + suffixName));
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

    private void CheckAppearance()
    {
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
            case Views.PoliciesPage:
                var groups = (ListView)page.FindName("GroupList");
                groups.SelectedItem = "Smoke";
                if (groups.SelectedItem as string != "Smoke" ||
                    ((ListView)page.FindName("MemberList")).SelectedItem as string != "DIRECT")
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
