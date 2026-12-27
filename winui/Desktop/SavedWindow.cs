using Microsoft.UI.Windowing;
using Windows.Graphics;

namespace Client;

// The original roaming document uses logical pixels and never stores a monitor
// or position. Read it before activation and keep its shape for downgrades.
internal sealed record SavedWindow(double Width = 1100, double Height = 800, bool Maximized = false)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    internal static SavedWindow Read(string root)
    {
        if (root.Length == 0) return new();
        try
        {
            var path = Path.Combine(root, "window-state.json");
            if (!File.Exists(path) || new FileInfo(path).Length > 4096) return new();
            var saved = JsonSerializer.Deserialize<SavedWindow>(File.ReadAllText(path), Json);
            return saved is { Width: >= 720 and <= 16384, Height: >= 540 and <= 16384 } ? saved : new();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    internal SavedWindow Capture(SizeInt32 size, uint dpi, OverlappedPresenterState state)
    {
        if (state == OverlappedPresenterState.Maximized) return this with { Maximized = true };
        if (state != OverlappedPresenterState.Restored || size.Width < 1 || size.Height < 1 || dpi == 0) return this;
        return new(Math.Clamp(size.Width * 96d / dpi, 720, 16384), Math.Clamp(size.Height * 96d / dpi, 540, 16384));
    }

    internal void Write(string root)
    {
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "window-state.json");
        var pending = path + ".tmp";
        try
        {
            File.WriteAllText(pending, JsonSerializer.Serialize(this, Json));
            File.Move(pending, path, true);
        }
        finally { File.Delete(pending); }
    }
}
