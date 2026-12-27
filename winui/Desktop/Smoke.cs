using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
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
            Title = Navigation.PaneTitle = Core.ProductName();
            foreach (NavigationViewItem item in Navigation.MenuItems)
            {
                Smoke.Record($"Loading {item.Tag}");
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
                if (live) CheckFixture((Page)page);
                await Task.Yield();
                Surface.UpdateLayout();
                if (live)
                {
                    Smoke.Record($"Rendering {item.Tag}");
                    await CaptureAsync(Smoke.ScreenshotPath(item.Tag.ToString()!));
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

    private static void CheckFixture(Page page)
    {
        // Verify what actually reached the controls, including selector and detail binding.
        switch (page)
        {
            case Views.OverviewPage:
                if (((TextBlock)page.FindName("ConnectionsValue")).Text != "1")
                    throw new InvalidOperationException("Expected one active loopback connection.");
                break;
            case Views.ConnectionsPage:
                var list = (ListView)page.FindName("ConnectionList");
                list.SelectedIndex = 0;
                if (list.SelectedItem is not Views.ConnectionItem row ||
                    ((Border)page.FindName("Details")).DataContext != row)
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
        if (Command is not ("--smoke-test" or "--smoke-live")) return null;
        var data = Environment.GetEnvironmentVariable("APPDATA");
        var path = Environment.GetEnvironmentVariable("DESKTOP_SMOKE_RESULT");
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
