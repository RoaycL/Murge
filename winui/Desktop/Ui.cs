global using System.Text.Json;
global using static Client.Ui;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace Client;

internal abstract partial class NativePage : Page, IRefreshPage
{
    protected StackPanel Body { get; } = new() { Spacing = 16, Padding = new Thickness(0, 0, 12, 20) };
    public virtual bool AutoRefresh => false;

    protected NativePage()
    {
        Content = new ScrollViewer
        {
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = Body
        };
    }

    public Task RefreshAsync(CancellationToken cancellationToken) => LoadAsync(cancellationToken);
    protected abstract Task LoadAsync(CancellationToken token);
}

internal static class Ui
{
    internal static MainWindow Window { get; set; } = null!;
    internal static string DataDirectory { get; set; } = "";
    public static void Navigate(string route) => Window.Navigate(route);

    public static void ApplyAppearance(string theme)
    {
        ((FrameworkElement)Window.Content).RequestedTheme = theme switch
        {
            "light" => ElementTheme.Light,
            "dark" => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
        if (!Microsoft.UI.Windowing.AppWindowTitleBar.IsCustomizationSupported()) return;
        Window.AppWindow.TitleBar.PreferredTheme = theme switch
        {
            "light" => Microsoft.UI.Windowing.TitleBarTheme.Light,
            "dark" => Microsoft.UI.Windowing.TitleBarTheme.Dark,
            _ => Microsoft.UI.Windowing.TitleBarTheme.UseDefaultAppMode
        };
    }

    internal static FontFamily DisplayFont(string value)
    {
        var name = value.Split(',')[0].Trim().Trim('"', '\'');
        return new FontFamily(name.Length > 0 && name.All(c => char.IsLetterOrDigit(c) || c is ' ' or '-')
            ? name : "Segoe UI Variable");
    }

    internal static void ApplyStyle(JsonElement style)
    {
        var root = (FrameworkElement)Window.Content;
        var resources = root.Resources;
        var font = DisplayFont(style.Str("fontFamily"));
        var size = style.Str("fontScale") switch { "small" => 13d, "large" => 15d, "larger" => 16d, _ => 14d };
        resources["ContentControlThemeFontFamily"] = font;
        resources["ControlContentThemeFontSize"] = size;
        Window.SetTypography(font, size);
        var accent = style.Str("accent");
        string[] keys = ["AccentFillColorDefaultBrush", "AccentFillColorSecondaryBrush",
            "AccentFillColorTertiaryBrush", "NavigationViewSelectionIndicatorForeground",
            "TextOnAccentFillColorPrimaryBrush"];
        foreach (var key in keys)
            if (resources.ContainsKey(key)) resources.Remove(key);
        if (accent.Length != 7 || accent[0] != '#' || !int.TryParse(accent.AsSpan(1),
            System.Globalization.NumberStyles.HexNumber, null, out var rgb)) return;
        byte red = (byte)(rgb >> 16), green = (byte)(rgb >> 8), blue = (byte)rgb;
        var highlight = new SolidColorBrush(Windows.UI.Color.FromArgb(255, red, green, blue));
        foreach (var key in keys.Take(4)) resources[key] = highlight;
        resources[keys[^1]] = new SolidColorBrush(red * 299 + green * 587 + blue * 114 > 145000
            ? Microsoft.UI.Colors.Black : Microsoft.UI.Colors.White);
    }

    public static Task<JsonElement> Call(string channel, params object?[] args) => Core.InvokeAsync(channel, args);

    public static JsonElement Get(this JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) ? value : default;

    public static string Str(this JsonElement obj, string key, string fallback = "") =>
        obj.Get(key) is { ValueKind: JsonValueKind.String } field ? field.GetString()! : fallback;

    public static bool Bool(this JsonElement obj, string key, bool fallback = false) =>
        obj.Get(key).ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => fallback };

    public static long Int(this JsonElement obj, string key, long fallback = 0) =>
        obj.Get(key) is { ValueKind: JsonValueKind.Number } field && field.TryGetInt64(out var number) ? number : fallback;

    public static IEnumerable<JsonElement> Rows(this JsonElement array) =>
        array.ValueKind == JsonValueKind.Array ? array.EnumerateArray() : Enumerable.Empty<JsonElement>();

    internal static Style StyleFor(string key) => (Style)Application.Current.Resources[key];

    public static Border Card(string title, params UIElement[] children)
    {
        var content = Stack();
        if (title.Length != 0)
            content.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap, Style = StyleFor("BodyStrongTextBlockStyle") });
        foreach (var child in children) content.Children.Add(child);
        return new Border { Child = content, Style = StyleFor("PanelCard") };
    }

    public static TextBlock Label(string text, bool muted = false) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
        Style = StyleFor(muted ? "SecondaryLabel" : "BodyTextBlockStyle"),
        VerticalAlignment = VerticalAlignment.Center
    };

    public static StackPanel Stack(params UIElement[] children)
    {
        var stack = new StackPanel { Spacing = 10 };
        foreach (var child in children) stack.Children.Add(child);
        return stack;
    }

    public static Panel Row(params UIElement[] children)
    {
        var row = new ButtonRow();
        foreach (var child in children) row.Children.Add(child);
        return row;
    }

    public static Button ActionButton(string text, Func<Task> action, bool primary = false)
    {
        var button = new Button { Content = text, VerticalAlignment = VerticalAlignment.Bottom };
        if (primary) button.Style = StyleFor("AccentButtonStyle");
        button.Click += async (_, _) =>
        {
            if (!button.IsEnabled) return;
            button.IsEnabled = false;
            try { await action(); }
            catch (OperationCanceledException) when (!button.IsLoaded) { }
            catch (Exception error) { Window.Report(error, $"{text}失败"); }
            finally { button.IsEnabled = true; }
        };
        return button;
    }

    internal static ContentDialog Dialog(string title, object content, string accept = "") => new()
    {
        XamlRoot = Window.Content.XamlRoot,
        RequestedTheme = ((FrameworkElement)Window.Content).ActualTheme,
        Title = title, Content = content, PrimaryButtonText = accept,
        CloseButtonText = accept.Length > 0 ? "取消" : "关闭",
        DefaultButton = ContentDialogButton.Close
    };

    public static async Task<bool> Confirm(string title, string message) =>
        await Dialog(title, Label(message), "确认").ShowAsync() == ContentDialogResult.Primary;

    public static async Task Notice(string title, string message) =>
        await Dialog(title, new ScrollViewer { Content = Label(message), MaxHeight = 340 }).ShowAsync();

    public static async Task<string?> Prompt(string title, string label, string value = "", bool multiline = false)
    {
        var box = new TextBox
        {
            Header = label, Text = value, AcceptsReturn = multiline, IsSpellCheckEnabled = false,
            TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap, MaxHeight = 320,
            MinHeight = multiline ? 132 : 32, MaxLength = 0
        };
        var dialog = Dialog(title, box, "确定");
        return await dialog.ShowAsync() == ContentDialogResult.Primary ? box.Text : null;
    }
}

// Toolbar controls keep their natural widths, wrapping as the user narrows the window.
internal sealed partial class ButtonRow : Panel
{
    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var child in Children)
            child.Measure(new Size(availableSize.Width, double.PositiveInfinity));
        return Layout(availableSize.Width, false);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Layout(finalSize.Width, true);
        return finalSize;
    }

    private Size Layout(double width, bool arrange)
    {
        const int gap = 8;
        double x = 0, y = 0, height = 0, used = 0;
        int start = 0;
        for (int i = 0; i <= Children.Count; ++i)
        {
            var size = i < Children.Count ? Children[i].DesiredSize : default;
            if (i == Children.Count || (i > start && x + gap + size.Width > width))
            {
                if (arrange)
                {
                    double offset = 0;
                    for (int j = start; j < i; ++j)
                    {
                        var child = Children[j];
                        child.Arrange(new Rect(offset, y, child.DesiredSize.Width, height));
                        offset += child.DesiredSize.Width + gap;
                    }
                }
                used = Math.Max(used, x);
                y += height;
                if (i == Children.Count) break;
                y += gap;
                start = i;
                height = x = 0;
            }
            x += (i > start ? gap : 0) + size.Width;
            height = Math.Max(height, size.Height);
        }
        return new Size(used, y);
    }
}
