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
                await Task.Yield();
                Host.UpdateLayout();
                if (live)
                {
                    Smoke.Record($"Rendering {item.Tag}");
                    await CaptureAsync(Smoke.ScreenshotPath(item.Tag.ToString()!));
                }
            }
            if (live && (!(await Core.PoliciesAsync(default)).Any(p => p.Name == "Smoke" && p.Type == "Selector")
                || !(await Core.RulesAsync(default)).Any(r => r.Payload == "example.test")))
                throw new InvalidOperationException("Missing live policy or rule.");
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

    private async Task CaptureAsync(string path)
    {
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(Navigation);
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
