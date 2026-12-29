using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace Client.Views;

// Realized cards and the detail pane share process lookups on the UI thread.
internal enum IconFetch { Refresh, IfMissing, CacheOnly }

internal sealed class LocalIcon(Image view, UIElement? fallback = null, IconFetch fetch = IconFetch.Refresh)
{
    private static readonly Dictionary<string, Task<ImageSource?>> Processes = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim Slots = new(4, 4);
    private static async Task<ImageSource?> LoadProcess(string path)
    {
        await Slots.WaitAsync();
        try { return await Decode((await Call("app:get-process-icon", path)).GetString()); }
        catch (Exception) { return null; }
        finally { Slots.Release(); }
    }

    private readonly Dictionary<(string, string), ImageSource?> _icons = [];
    private (string, string) _current = ("", "");
    private int _revision;

    public void Clear() => Show("");

    public async void Show(string source, string group = "")
    {
        var key = (group, source);
        if (_current == key) return;
        _current = key;
        var revision = ++_revision;
        view.Visibility = Visibility.Collapsed;
        view.Source = null;
        if (fallback != null) fallback.Visibility = Visibility.Visible;
        bool inline = group.Length > 0 && source.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase);
        if (source.Length == 0 || !inline && !Core.IsStandalone) return;
        void Display(ImageSource? icon)
        {
            if (revision != _revision || icon == null) return;
            view.Source = icon;
            view.Visibility = Visibility.Visible;
            if (fallback != null) fallback.Visibility = Visibility.Collapsed;
        }
        if (_icons.TryGetValue(key, out var previous))
        {
            Display(previous);
            return;
        }
        ImageSource? result = null;
        try
        {
            if (group.Length == 0)
            {
                if (!source.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return;
                if (!Processes.TryGetValue(source, out var request))
                {
                    await Task.Delay(100);
                    if (revision != _revision) return;
                    if (!Processes.TryGetValue(source, out request))
                    {
                        if (Processes.Count >= 64) Processes.Remove(Processes.Keys.First());
                        Processes[source] = request = LoadProcess(source);
                    }
                }
                Display(await request);
                return;
            }
            if (inline)
            {
                result = await Decode(source);
            }
            else
            {
                if (source.Length > 2048 || !source.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return;
                // Two subscriptions can name different groups "GLOBAL". Only reuse
                // artwork from the same URL, including when the user edits an icon.
                var name = "policy-url:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(source)));
                var cached = (await Call("app:get-cached-icon", name, null, false)).GetString();
                result = await Decode(cached);
                Display(result);
                if (revision != _revision) return;
                if (fetch == IconFetch.Refresh || fetch == IconFetch.IfMissing && result == null)
                {
                    await Task.Delay(180);
                    if (revision != _revision) return;
                    var fresh = (await Call("app:get-cached-icon", name, source, true)).GetString();
                    if (fresh != cached) result = await Decode(fresh) ?? result;
                }
            }
        }
        catch (Exception) { /* Icons are optional. Retain the cached image if available. */ }
        if (_icons.Count >= 32) _icons.Remove(_icons.Keys.First());
        _icons[key] = result;
        Display(result);
    }

    private static async Task<ImageSource?> Decode(string? data)
    {
        if (data is not { Length: > 0 and <= 700000 } || !data.StartsWith("data:image/")) return null;
        var comma = data.IndexOf(',');
        if (comma < 0 || !data[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase)) return null;
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream))
        {
            writer.WriteBytes(Convert.FromBase64String(data[(comma + 1)..]));
            await writer.StoreAsync();
            writer.DetachStream();
        }
        stream.Seek(0);
        if (data.StartsWith("data:image/svg+xml", StringComparison.OrdinalIgnoreCase))
        {
            var svg = new SvgImageSource { RasterizePixelWidth = 48, RasterizePixelHeight = 48 };
            return await svg.SetSourceAsync(stream) == SvgImageSourceLoadStatus.Success ? svg : null;
        }
        var image = new BitmapImage { DecodePixelWidth = 48 };
        await image.SetSourceAsync(stream);
        return image;
    }
}
