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
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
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

    internal static FontFamily DisplayFont(string value)
    {
        var names = value.Split(',').Select(name => name.Trim().Trim('"', '\''))
            .Where(name => name.Length > 0 && name.All(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '.' or '_'))
            .Select(name => name.ToLowerInvariant() switch
            {
                "sans-serif" or "system-ui" => "Segoe UI Variable",
                "serif" => "Times New Roman",
                "monospace" => "Consolas",
                _ => name
            });
        return new FontFamily(string.Join(", ", names.DefaultIfEmpty("Segoe UI Variable")));
    }

    private static double _fontSize = 14;
    internal static double Scale(double size) => Math.Round(size * _fontSize / 14);

    internal static void ApplyStyle(JsonElement style)
    {
        var font = DisplayFont(style.Str("fontFamily"));
        var size = style.Str("fontScale") switch { "small" => 13d, "large" => 15d, "larger" => 16d, _ => 14d };
        _fontSize = size;
        Window.SetTextStyle(font, size, ParseAccent(style.Str("accent")));
    }

    internal static Windows.UI.Color? ParseAccent(string value)
    {
        var hex = value.Trim();
        if (hex.Length is not (4 or 7) || hex[0] != '#' || !hex.Skip(1).All(char.IsAsciiHexDigit)) return null;
        if (hex.Length == 4) hex = $"#{hex[1]}{hex[1]}{hex[2]}{hex[2]}{hex[3]}{hex[3]}";
        int rgb = Convert.ToInt32(hex[1..], 16);
        return Windows.UI.Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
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

    // A system shadow follows the card's corner radius and respects Windows effects settings.
    internal static void Elevate(UIElement surface)
    {
        if (Window.ContrastEnabled) return;
        surface.Shadow = new ThemeShadow();
        surface.Translation = new System.Numerics.Vector3(0, 0, 12);
    }

    public static Border Card(string title, params UIElement[] children)
    {
        var panel = new Border { Child = Stack(children), Style = StyleFor("PanelCard") };
        if (title.Length == 0) return panel;
        var heading = new TextBlock { Text = title, Style = StyleFor("SectionHeading") };
        return new Border { Child = Stack(heading, panel) };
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

    public static ButtonRow Row(params UIElement[] children)
    {
        var row = new ButtonRow();
        foreach (var child in children) row.Children.Add(child);
        return row;
    }

    public static ButtonRow ActionRow(params UIElement[] children)
    {
        var actions = Row(children);
        actions.Trailing = true;
        return actions;
    }

    internal static Grid TileGrid(IEnumerable<FrameworkElement> tiles, double minWidth, double gap = 15)
    {
        var grid = new Grid { ColumnSpacing = gap, RowSpacing = 14 };
        var links = tiles.ToArray();
        foreach (var link in links) grid.Children.Add(link);

        // Reflow the existing controls at column breakpoints, keeping keyboard focus.
        void Reflow(double width)
        {
            int columns = Math.Max(1, (int)((width + gap) / (minWidth + gap)));
            if (grid.ColumnDefinitions.Count == columns) return;
            grid.ColumnDefinitions.Clear();
            grid.RowDefinitions.Clear();
            for (int i = 0; i < columns; i++) grid.ColumnDefinitions.Add(new ColumnDefinition());
            for (int i = 0; i < links.Length; i++)
            {
                if (i % columns == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Grid.SetRow(links[i], i / columns);
                Grid.SetColumn(links[i], i % columns);
            }
        }
        Reflow(0);
        grid.SizeChanged += (_, e) => Reflow(e.NewSize.Width);
        return grid;
    }

    internal static void EnableSearch(FrameworkElement owner, TextBox field, string name, MenuFlyout? menu = null)
    {
        field.Visibility = string.IsNullOrEmpty(field.Text) ? Visibility.Collapsed : Visibility.Visible;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(field, name);
        bool Reveal()
        {
            var open = Window.Overlays.Children.OfType<SplitView>().FirstOrDefault(view => view.IsPaneOpen);
            // A drawer and its host page share Ctrl+F. Only the foreground search may consume it.
            if (Window.ActiveDialog != null || open != (owner as SplitView) || !field.IsEnabled) return false;
            field.Visibility = Visibility.Visible;
            field.Focus(FocusState.Keyboard);
            field.SelectAll();
            field.StartBringIntoView();
            return true;
        }
        var shortcut = new Microsoft.UI.Xaml.Input.KeyboardAccelerator
        {
            Key = Windows.System.VirtualKey.F, Modifiers = Windows.System.VirtualKeyModifiers.Control
        };
        if (owner is SplitView) shortcut.ScopeOwner = owner;
        shortcut.Invoked += (_, args) => args.Handled = Reveal();
        owner.KeyboardAccelerators.Add(shortcut);
        var find = new MenuFlyoutItem { Text = name, KeyboardAcceleratorTextOverride = "Ctrl+F" };
        find.Click += (_, _) => Reveal();
        if (menu != null) menu.Items.Insert(0, find);
        else owner.ContextFlyout = new MenuFlyout { Items = { find } };
        field.KeyDown += (_, args) =>
        {
            if (args.Key != Windows.System.VirtualKey.Escape) return;
            args.Handled = true;
            field.Text = "";
            field.Visibility = Visibility.Collapsed;
        };
        field.LostFocus += (_, _) =>
        {
            if (field.Text.Length == 0) field.Visibility = Visibility.Collapsed;
        };
    }

    public static Button ActionButton(string text, Func<Task> action, bool primary = false)
    {
        var button = new Button
        {
            Content = text, VerticalAlignment = VerticalAlignment.Bottom,
            CornerRadius = new CornerRadius(7), Padding = new Thickness(12, 3, 12, 3), MinHeight = 30
        };
        button.Style = StyleFor(primary ? "AccentButtonStyle" : "SecondaryAction");
        var busy = false;
        button.Click += async (_, _) =>
        {
            if (busy || !button.IsEnabled) return;
            busy = true;
            bool pending = false;
            try
            {
                var task = action();
                // Synchronous actions such as sorting and moving a row must keep keyboard focus.
                pending = !task.IsCompleted && button.IsEnabled;
                if (pending) button.IsEnabled = false;
                await task;
            }
            catch (OperationCanceledException) when (!button.IsLoaded) { }
            catch (Exception error) { Window.Report(error, LF($"{text}失败")); }
            finally
            {
                busy = false;
                if (pending) button.IsEnabled = true;
            }
        };
        return button;
    }

    // Dialog and drawer dismiss buttons share one size, fill and position.
    internal static void StyleDismiss(Button button)
    {
        button.Style = StyleFor("SecondaryAction");
        button.ClearValue(Control.BackgroundProperty);
        button.ClearValue(Control.BorderThicknessProperty);
        button.Width = button.Height = 30;
        button.MinWidth = button.MinHeight = 0;
        button.Padding = new Thickness(0);
        button.CornerRadius = new CornerRadius(7);
        button.Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        button.VerticalAlignment = VerticalAlignment.Top;
    }

    // Chinese typography separates embedded Latin names such as "TUN" with a space.
    internal static string Spaced(string name, bool after = false) =>
        Locale.LanguageTag != "zh-CN" || name.Length == 0 ? name
            : (char.IsAscii(name[0]) ? " " : "") + name + (after && char.IsAscii(name[^1]) ? " " : "");

    // Detail panes cover the navigation rail and share a single scrim.
    internal static void PrepareDrawer(Page owner, Grid? root, SplitView drawer, Button dismiss)
    {
        root?.Children.Remove(drawer);
        owner.Loaded += (_, _) => Window.Overlays.Children.Add(drawer);
        owner.Unloaded += (_, _) =>
        {
            Window.Overlays.Children.Remove(drawer);
            drawer.IsPaneOpen = false;
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(dismiss, "DrawerDismiss");
        StyleDismiss(dismiss);
        ConfigureDrawer(drawer);
        drawer.PaneOpened += (_, _) =>
        {
            if (drawer.IsPaneOpen && owner.IsLoaded) dismiss.Focus(FocusState.Programmatic);
        };
    }

    // Reserve the full final pane width, including gutters, from the first tap.
    internal static bool OutsideDrawer(SplitView drawer, double x) =>
        x < drawer.ActualWidth - drawer.OpenPaneLength;

    internal static void ConfigureDrawer(SplitView drawer)
    {
        var panel = (Border)drawer.Pane;
        panel.Background = new DrawerBrush();
        panel.BorderBrush = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"];
        // The window already hosts a full-size overlay. A second native
        // light-dismiss layer can intercept the first press inside the pane.
        drawer.DisplayMode = SplitViewDisplayMode.Inline;
        drawer.PanePlacement = SplitViewPanePlacement.Right;
        drawer.OpenPaneLength = 384;
        drawer.Background = drawer.PaneBackground = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        drawer.Tapped += (_, e) =>
        {
            if (!drawer.IsPaneOpen || !OutsideDrawer(drawer, e.GetPosition(drawer).X)) return;
            e.Handled = true;
            drawer.IsPaneOpen = false;
        };
        var shade = new DrawerShade();
        drawer.Content = shade;
        if (!Window.MotionEnabled || Smoke.Enabled)
        {
            drawer.Resources["SplitViewPaneAnimationOpenDuration"] = "00:00:00";
            drawer.Resources["SplitViewPaneAnimationOpenPreDuration"] = "00:00:00";
            drawer.Resources["SplitViewPaneAnimationCloseDuration"] = "00:00:00";
        }
        drawer.SizeChanged += (_, e) =>
        {
            drawer.OpenPaneLength = Math.Clamp(e.NewSize.Width - 28, 0, 384);
            // Only the non-interactive backdrop extends underneath the pane.
            shade.Margin = new Thickness(0, 0, -drawer.OpenPaneLength, 0);
        };
        drawer.KeyDown += (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Escape || !drawer.IsPaneOpen) return;
            drawer.IsPaneOpen = false;
            e.Handled = true;
        };
    }

    internal static AppDialog Dialog(string title, FrameworkElement content, string accept = "", double width = 560) =>
        new(title, content, accept, width);

    internal static ScrollViewer ScrollContent(UIElement body, double maxHeight = 360) => new()
    {
        Content = body, MaxHeight = maxHeight,
        HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };

    public static Task<bool> Confirm(string title, string message) =>
        Dialog(title, ScrollContent(Label(message, true)), L("确认"), 420).ShowAsync();

    public static async Task Notice(string title, string message) =>
        await Dialog(title, ScrollContent(Label(message, true)), width: 420).ShowAsync();

    public static async Task<string?> Prompt(string title, string label, string value = "")
    {
        var box = new TextBox
        {
            PlaceholderText = label, Text = value, MinHeight = 36,
            IsSpellCheckEnabled = false, IsTextPredictionEnabled = false, MaxLength = 0,
            CornerRadius = new CornerRadius(7)
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(box, label);
        var dialog = Dialog(title, box, L("保存"), 380);
        dialog.InitialFocus = box;
        dialog.Accept.IsEnabled = !string.IsNullOrWhiteSpace(value);
        box.TextChanged += (_, _) => dialog.Accept.IsEnabled = !string.IsNullOrWhiteSpace(box.Text);
        box.GotFocus += (_, _) => box.SelectAll();
        box.KeyDown += async (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Enter) return;
            e.Handled = true;
            await dialog.SubmitAsync();
        };
        return await dialog.ShowAsync() ? box.Text.Trim() : null;
    }
}

// Toolbar controls keep their natural widths, wrapping as the user narrows the window.
internal sealed partial class ButtonRow : Panel
{
    private const double Gap = 8;
    private readonly List<(int Start, int End, double Width, double Height)> lines = [];
    internal bool Trailing { get; set; }
    internal double NaturalWidth { get; private set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        // Auto columns and fractional display scales can round the arranged width
        // down. Only measurement may add lines, since it reserves their height.
        lines.Clear();
        NaturalWidth = 0;
        // Pack action rows from the right so Preview and Save stay together.
        int count = Children.Count;
        int start = -1;
        double width = 0, height = 0, widest = 0, total = 0;
        void Finish(int end)
        {
            lines.Add(Trailing ? (count - end, count - start, width, height) : (start, end, width, height));
            widest = Math.Max(widest, width);
            total += height + (lines.Count == 1 ? 0 : Gap);
        }
        for (int i = 0; i < count; ++i)
        {
            var child = Children[Trailing ? count - 1 - i : i];
            child.Measure(new Size(availableSize.Width, double.PositiveInfinity));
            if (child.Visibility == Visibility.Collapsed) continue;
            var size = child.DesiredSize;
            NaturalWidth += size.Width + (start < 0 ? 0 : Gap);
            if (start >= 0 && width + Gap + size.Width > availableSize.Width)
            {
                Finish(i);
                start = -1;
                width = height = 0;
            }
            if (start < 0) start = i;
            else width += Gap;
            width += size.Width;
            height = Math.Max(height, size.Height);
        }
        if (start >= 0) Finish(count);
        if (Trailing) lines.Reverse();
        return new Size(widest, total);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double y = 0;
        foreach (var line in lines)
        {
            double x = Trailing ? Math.Max(0, finalSize.Width - line.Width) : 0;
            for (int i = line.Start; i < line.End; ++i)
            {
                var child = Children[i];
                if (child.Visibility == Visibility.Collapsed) continue;
                var size = child.DesiredSize;
                child.Arrange(new Rect(x, y, size.Width, line.Height));
                x += size.Width + Gap;
            }
            y += line.Height + Gap;
        }
        return finalSize;
    }
}
