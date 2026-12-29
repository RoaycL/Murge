using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;
using Windows.UI;
using static Microsoft.UI.Text.FontWeights;

namespace Client;

internal sealed partial class TrayPanel : Grid
{
    internal const double PanelWidth = 288, PanelMaxHeight = 600;
    internal double PreferredWidth => Language.Equals("en-US", StringComparison.OrdinalIgnoreCase) ? 336 : PanelWidth;
    private const double HeaderHeight = 52, RowHeight = 30, SeparatorHeight = 9, Inset = 6;
    internal bool HasBackdrop { get; set; }

    private readonly Action<string> activate;
    private readonly Action dismiss;
    private readonly Action<double> resize;
    private readonly Border header = new() { BorderThickness = new Thickness(0, 0, 0, 0.5) };
    private readonly StackPanel rows = new();
    private readonly ScrollViewer scroll;
    private readonly List<string> path = [];
    private string? pendingModule;
    private JsonElement model;
    private JsonElement[] visible = [];
    private double height;
    private bool dark, contrast, translucent;
    private Brush ink = null!, muted = null!, faint = null!, line = null!, highlight = null!,
        selected = null!, track = null!, segment = null!, off = null!, danger = null!;

    internal TrayPanel(Action<string> activate, Action dismiss, Action<double> resize)
    {
        this.activate = activate;
        this.dismiss = dismiss;
        this.resize = resize;
        CornerRadius = new CornerRadius(8);
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(HeaderHeight) });
        RowDefinitions.Add(new RowDefinition());
        Children.Add(header);
        scroll = new ScrollViewer
        {
            Content = rows, Margin = new Thickness(Inset),
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollMode = ScrollMode.Disabled, IsTabStop = true
        };
        AutomationProperties.SetAutomationId(scroll, "tray-rows");
        SetRow(scroll, 1);
        Children.Add(scroll);
        PreviewKeyDown += OnKey;
        Loaded += (_, _) => scroll.Focus(FocusState.Programmatic);
    }

    private static SolidColorBrush Paint(uint rgb, byte alpha = 255) =>
        new(Color.FromArgb(alpha, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));

    private void ApplyColors()
    {
        RequestedTheme = dark ? ElementTheme.Dark : ElementTheme.Light;
        Brush ColorFor(Brush color, string resource = "TextFillColorPrimaryBrush") =>
            contrast ? (Brush)Application.Current.Resources[resource] : color;
        Background = ColorFor(translucent
            ? dark ? Paint(0x22242C, 143) : Paint(0xFAFAFC, 153)
            : Paint(dark ? 0x26282Fu : 0xF6F7F9u), "SolidBackgroundFillColorBaseBrush");
        ink = ColorFor(Paint(dark ? 0xF5F5F7u : 0x1D1D1Fu));
        muted = ColorFor(Paint(dark ? 0xEBEBF5u : 0x3C3C43u, 153));
        faint = ColorFor(Paint(dark ? 0xEBEBF5u : 0x3C3C43u, 80), "TextFillColorDisabledBrush");
        header.BorderBrush = line = ColorFor(Paint(dark ? 0xFFFFFFu : 0u, 23), "DividerStrokeColorDefaultBrush");
        highlight = ColorFor(Paint(dark ? 0x0A84FFu : 0x1587F8u), "AccentFillColorDefaultBrush");
        selected = ColorFor(Paint(0xFFFFFF), "TextOnAccentFillColorPrimaryBrush");
        segment = ColorFor(Paint(0xFFFFFF, dark ? (byte)51 : (byte)255), "AccentFillColorDefaultBrush");
        track = ColorFor(Paint(0x767680, dark ? (byte)61 : (byte)36), "ControlFillColorDefaultBrush");
        off = ColorFor(Paint(0x787880, dark ? (byte)92 : (byte)66), "TextFillColorSecondaryBrush");
        danger = ColorFor(Paint(0xE5484D), "SystemFillColorCriticalBrush");
    }

    internal void UpdateModel(JsonElement model, bool reset)
    {
        var next = model.ValueKind == JsonValueKind.Object ? model.Clone() : default;
        bool useDark = next.Str("theme") == "dark", highContrast = Ui.Window?.ContrastEnabled == true;
        bool restyle = ink == null || dark != useDark || contrast != highContrast || translucent != HasBackdrop;
        if (!reset && !restyle && pendingModule == null && JsonElement.DeepEquals(this.model, next)) return;
        this.model = next;
        if (restyle)
        {
            (dark, contrast, translucent) = (useDark, highContrast, HasBackdrop);
            ApplyColors();
        }
        if (reset) path.Clear();
        Display(reset, restyle);
        pendingModule = null;
    }

    private void Display(bool reset, bool restyle = false, string? restore = null)
    {
        var page = model.Get("items");
        string? title = null;
        for (int i = 0; i < path.Count; i++)
        {
            var parent = page.Rows().FirstOrDefault(item => item.Str("id") == path[i] &&
                item.Str("kind") == "submenu" && item.Bool("enabled"));
            if (parent.ValueKind != JsonValueKind.Object)
            {
                path.RemoveRange(i, path.Count - i);
                reset = true;
                break;
            }
            title = Split(parent).Text;
            page = parent.Get("children");
        }

        var focus = XamlRoot == null ? null : FocusManager.GetFocusedElement(XamlRoot) as Button;
        if (!reset) restore = focus?.Tag as string;
        if (reset || restyle || header.Child == null || title == null || header.Tag as string != title)
        {
            header.Tag = title;
            header.Child = title == null ? StatusHeader() : BackHeader(title);
        }

        // A changing process count or latency must not replace a pressed button elsewhere.
        var items = page.Rows().ToArray();
        double natural = HeaderHeight + 2 * Inset;
        for (int i = 0; i < items.Length; i++)
        {
            var item = items[i];
            string id = item.Str("id"), kind = item.Str("kind");
            natural += kind == "separator" ? SeparatorHeight : RowHeight;
            if (!reset && !restyle && i < visible.Length && id != pendingModule &&
                JsonElement.DeepEquals(item, visible[i])) continue;
            UIElement row = kind switch
            {
                "separator" => new Grid
                {
                    Height = SeparatorHeight,
                    Children = { new Border { Height = 0.5, Margin = new Thickness(10, 0, 10, 0), Background = line } }
                },
                "submenu" when id == "outbound-mode" => ModeSelector(item),
                _ => MenuRow(item)
            };
            if (i < rows.Children.Count) rows.Children.RemoveAt(i);
            rows.Children.Insert(i, row);
        }
        while (rows.Children.Count > items.Length) rows.Children.RemoveAt(rows.Children.Count - 1);
        visible = items;
        if (reset || natural != height) resize(height = natural);
        if (!IsLoaded) return;
        if (reset) scroll.ChangeView(null, 0, null, true);
        if (restore != null)
        {
            var target = Buttons().FirstOrDefault(b => b.IsEnabled && b.Tag as string == restore);
            if (target != null)
            {
                if (target != focus) target.Focus(FocusState.Keyboard);
                return;
            }
        }
        if (reset || restore != null) scroll.Focus(FocusState.Programmatic);
    }

    private IEnumerable<Button> Buttons()
    {
        if (header.Child is Button back) yield return back;
        foreach (var row in rows.Children)
        {
            if (row is Button button) yield return button;
            if (row is Grid group)
                foreach (var option in group.Children.OfType<Button>()) yield return option;
        }
    }

    private static (string Text, string Detail) Split(JsonElement item)
    {
        var id = item.Str("id");
        var label = item.Str("label");
        if (id.StartsWith("group:", StringComparison.Ordinal))
        {
            // Both group names and member names can themselves contain " · ".
            if (item.Str("kind") != "submenu") return (label, "");
            string name = id["group:".Length..];
            return (name, label.StartsWith(name + " · ", StringComparison.Ordinal) ? label[(name.Length + 3)..] : "");
        }
        int split = label.IndexOf(" · ", StringComparison.Ordinal);
        return split < 0 ? (label, "") : (label[..split], label[(split + 3)..]);
    }

    private static TextBlock Text(string value, Brush brush, double size = 13, bool bold = false) => new()
    {
        Text = value, FontSize = size, Foreground = brush, FontWeight = bold ? SemiBold : Normal,
        TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap,
        VerticalAlignment = VerticalAlignment.Center
    };

    private static void Add(Grid grid, FrameworkElement element, bool stretch = false)
    {
        SetColumn(element, grid.ColumnDefinitions.Count);
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = stretch ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        grid.Children.Add(element);
    }

    private static Button Command(string id, string label, bool enabled = true)
    {
        var button = new Button
        {
            Tag = id, IsEnabled = enabled, Height = RowHeight, MinHeight = 0, MinWidth = 0,
            Padding = new Thickness(0), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = Paint(0, 0)
        };
        // Group-member IDs carry a real NUL separator. Only the UIA representation escapes it.
        AutomationProperties.SetAutomationId(button, id.Replace('\0', '␀'));
        AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, label);
        return button;
    }

    private Grid StatusHeader()
    {
        var layout = new Grid { Padding = new Thickness(13, 6, 10, 0), ColumnSpacing = 7 };
        uint accent = model.Str("accent") switch { "proxy" => 0x34C759, "tun" => 0x0A84FF, _ => 0x8E8E93 };
        Add(layout, new Border
        {
            Width = 15, Height = 15, CornerRadius = new CornerRadius(8), Background = Paint(accent, 56),
            Child = new Border { Width = 9, Height = 9, Background = contrast ? highlight : Paint(accent), CornerRadius = new CornerRadius(5) }
        });
        var status = model.Str("status");
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(Text(model.Str("title"), ink, 13.5, true));
        labels.Children.Add(Text(status, muted, 11.5));
        ToolTipService.SetToolTip(labels, status);
        Add(layout, labels, true);
        return layout;
    }

    private Button BackHeader(string title)
    {
        var back = Command("tray-back", $"{L("返回")} · {title}");
        var layout = new Grid { ColumnSpacing = 4 };
        var icon = TrayGlyph("\uE76B", 13);
        icon.Foreground = ink;
        Add(layout, icon);
        Add(layout, Text(title, ink, 13.5, true), true);
        back.Content = layout;
        back.Margin = new Thickness(8, 6, 10, 0);
        back.Padding = new Thickness(4, 0, 8, 0);
        back.HorizontalAlignment = HorizontalAlignment.Left;
        back.Click += (_, _) => Back();
        return back;
    }

    private Grid ModeSelector(JsonElement item)
    {
        var group = new Grid { Height = RowHeight, Padding = new Thickness(10, 3, 8, 3), ColumnSpacing = 2 };
        AutomationProperties.SetAutomationId(group, item.Str("id"));
        AutomationProperties.SetName(group, Split(item).Text);
        var icon = TrayGlyph("\uE8F9");
        icon.Margin = new Thickness(0, 0, 7, 0);
        icon.Foreground = item.Bool("enabled") ? muted : faint;
        Add(group, icon);
        var rail = new Border { Background = track, CornerRadius = new CornerRadius(7) };
        SetColumn(rail, 1);
        group.Children.Add(rail);
        foreach (var child in item.Get("children").Rows())
        {
            string id = child.Str("id"), label = child.Str("label");
            bool active = child.Bool("checked");
            var choice = Command(id, label, item.Bool("enabled") && child.Bool("enabled"));
            choice.Margin = new Thickness(1, 2, 1, 2);
            choice.Height = 20;
            choice.HorizontalContentAlignment = HorizontalAlignment.Center;
            choice.CornerRadius = new CornerRadius(5);
            choice.Content = Text(label, !choice.IsEnabled ? faint : active && contrast ? selected : ink, 12, active);
            if (active)
            {
                choice.Background = segment;
                AutomationProperties.SetItemStatus(choice, L("已选择"));
            }
            choice.Click += (_, _) => activate(id);
            Add(group, choice, true);
        }
        SetColumnSpan(rail, Math.Max(1, group.ColumnDefinitions.Count - 1));
        return group;
    }

    // The tray appears on demand. URI-backed bitmaps leave empty slots on its first frame.
    private static FontIcon TrayGlyph(string glyph, double size = 15) => new()
    {
        Glyph = glyph, FontSize = size, Width = size, Height = size, IsTextScaleFactorEnabled = false
    };

    private static FontIcon? Glyph(string id)
    {
        string? glyph = id switch
        {
            "show" => "\uE8A7", "network-quality" => "\uE968", "processes" => "\uE71D",
            "system-proxy" => "\uE774", "configuration" => "\uE8C8",
            "tun" => "\uEA18", "copy-terminal-proxy" => "\uE756", "modules" => "\uEA86",
            "open-directory" => "\uE838", "check-update" => "\uE896", "quit" or "force-quit" => "\uE7E8",
            "quit-blocked" or "quitting" => "\uE7BA", _ => null
        };
        return glyph == null ? null : TrayGlyph(glyph);
    }

    // Draw the original Layers outline synchronously, even on the first frame
    // of a freshly created popup. The artwork occupies exactly the same slot.
    private static Grid GroupIcon(string group, string source, out Grid layers)
    {
        layers = new Grid
        {
            Children =
            {
                new Polyline { StrokeThickness = 1, Points = new PointCollection { new(7.5, 1), new(14, 4), new(7.5, 7), new(1, 4), new(7.5, 1) } },
                new Polyline { StrokeThickness = 1, Points = new PointCollection { new(1, 7.5), new(7.5, 10.5), new(14, 7.5) } },
                new Polyline { StrokeThickness = 1, Points = new PointCollection { new(1, 11), new(7.5, 14), new(14, 11) } }
            }
        };
        var slot = new Grid { Width = 15, Height = 15, Children = { layers } };
        if (source.Length == 0) return slot;
        var image = new Image { Visibility = Visibility.Collapsed, Stretch = Stretch.Uniform };
        slot.Children.Add(image);
        var loader = new Views.LocalIcon(image, layers, fetch: Views.IconFetch.IfMissing);
        slot.Loaded += (_, _) => loader.Show(source, group);
        slot.Unloaded += (_, _) => loader.Clear();
        return slot;
    }

    private Button MenuRow(JsonElement item)
    {
        string id = item.Str("id"), kind = item.Str("kind"), label = item.Str("label");
        bool plain = path.Count > 0, enabled = item.Bool("enabled"), on = item.Bool("checked");
        bool module = id.StartsWith("module:", StringComparison.Ordinal);
        bool toggle = kind == "checkbox";
        bool warning = id == "force-quit";
        var button = Command(id, label, enabled);
        var layout = new Grid { ColumnSpacing = plain ? 6 : 9 };
        button.Padding = new Thickness(10, 0, 10, 0);
        button.Content = layout;
        var leading = plain ? null : Glyph(id);
        Grid? layers = null;
        if (!plain && id.StartsWith("group:", StringComparison.Ordinal))
            Add(layout, GroupIcon(id["group:".Length..], item.Str("icon"), out layers));
        else if (leading != null) Add(layout, leading);
        var (text, detail) = Split(item);
        var caption = Text(text, ink, bold: on && kind == "radio");
        Add(layout, caption, true);
        var suffix = detail.Length > 0 ? Text(detail, muted, 12) : null;
        if (suffix != null)
        {
            suffix.MaxWidth = 125;
            // Leave room for the command and chevron when a high-DPI work area
            // is narrower than the preferred menu, even with long group names.
            layout.SizeChanged += (_, e) => suffix.MaxWidth = Math.Min(125, e.NewSize.Width * 0.4);
            Add(layout, suffix);
        }
        var trailing = kind == "submenu" ? TrayGlyph("\uE76C", 10) : null;
        if (trailing != null) Add(layout, trailing);
        Border? rail = null;
        if (toggle)
        {
            rail = new Border
            {
                Width = 30, Height = 18, CornerRadius = new CornerRadius(9), Padding = new Thickness(1),
                BorderThickness = new Thickness(1), Opacity = enabled ? 1 : 0.45,
                Child = new Border { Width = 14, Height = 14, CornerRadius = new CornerRadius(7), Background = selected }
            };
            Add(layout, rail);
        }
        if (!toggle && on) AutomationProperties.SetItemStatus(button, L("已选择"));
        Brush fill = warning && !contrast ? danger : highlight;
        button.Resources["ButtonBackgroundPointerOver"] = fill;
        button.Resources["ButtonBackgroundPressed"] = fill;
        button.Resources["ButtonBackgroundDisabled"] = Paint(0, 0);
        void StyleRow()
        {
            bool active = enabled && button.FocusState is FocusState.Pointer or FocusState.Keyboard;
            button.Background = active ? fill : Paint(0, 0);
            caption.Foreground = !enabled ? faint : active ? selected : warning ? danger : ink;
            var subdued = !enabled ? faint : active ? selected : muted;
            if (suffix != null) suffix.Foreground = subdued;
            if (leading != null) leading.Foreground = warning ? caption.Foreground : subdued;
            if (layers != null)
                foreach (Polyline line in layers.Children) line.Stroke = subdued;
            if (trailing != null) trailing.Foreground = subdued;
            if (rail?.Child is not Border knob) return;
            knob.HorizontalAlignment = on ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            rail.Background = on ? plain || contrast ? highlight : Paint(id == "tun" ? 0x0A84FFu : 0x34C759u)
                : active ? Paint(0xFFFFFF, 90) : off;
            rail.BorderBrush = active && on ? selected : null;
            AutomationProperties.SetItemStatus(button, on ? L("已启用") : L("已停用"));
        }
        button.PointerMoved += (_, _) =>
        {
            if (enabled && button.FocusState != FocusState.Pointer) button.Focus(FocusState.Pointer);
        };
        button.PointerExited += (_, _) =>
        {
            if (button.FocusState == FocusState.Pointer) scroll.Focus(FocusState.Programmatic);
        };
        button.GotFocus += (_, _) => StyleRow();
        button.LostFocus += (_, _) => StyleRow();
        button.Click += (_, _) =>
        {
            if (!enabled || button.Parent != rows) return;
            if (kind == "submenu")
            {
                path.Add(id);
                Display(true);
                return;
            }
            if (module)
            {
                // Keep the page open, but wait for a real snapshot before accepting another toggle.
                if (pendingModule != null) return;
                pendingModule = id;
                on = !on;
                StyleRow();
            }
            activate(id);
        };
        StyleRow();
        return button;
    }

    private void Back()
    {
        if (path.Count == 0) return;
        var parent = path[^1];
        path.RemoveAt(path.Count - 1);
        Display(true, restore: parent);
    }

    private void OnKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            if (path.Count > 0) Back(); else dismiss();
            e.Handled = true;
            return;
        }
        var current = FocusManager.GetFocusedElement(XamlRoot) as Button;
        if (current?.Parent is Grid group && AutomationProperties.GetAutomationId(group) == "outbound-mode"
            && e.Key is VirtualKey.Left or VirtualKey.Right)
        {
            var choices = group.Children.OfType<Button>().Where(b => b.IsEnabled).ToArray();
            if (choices.Length > 0)
            {
                int step = e.Key == VirtualKey.Left ? -1 : 1;
                choices[(Array.IndexOf(choices, current) + choices.Length + step) % choices.Length].Focus(FocusState.Keyboard);
            }
            e.Handled = true;
            return;
        }
        if (e.Key is VirtualKey.Back or VirtualKey.Left)
        {
            Back();
            e.Handled = true;
            return;
        }
        if (e.Key == VirtualKey.Right)
        {
            int index = current == null ? -1 : rows.Children.IndexOf(current);
            if (index >= 0 && visible[index].Str("kind") == "submenu" && visible[index].Bool("enabled"))
            {
                path.Add(visible[index].Str("id"));
                Display(true);
            }
            e.Handled = true;
            return;
        }
        if (e.Key is not (VirtualKey.Up or VirtualKey.Down or VirtualKey.Home or VirtualKey.End)) return;
        e.Handled = true;
        var targets = rows.Children.OfType<Button>().Where(b => b.IsEnabled).ToArray();
        if (targets.Length == 0) return;
        int at = Array.IndexOf(targets, current);
        int next = e.Key switch
        {
            VirtualKey.Home => 0, VirtualKey.End => targets.Length - 1,
            VirtualKey.Up => at <= 0 ? targets.Length - 1 : at - 1,
            _ => (at + 1) % targets.Length
        };
        targets[next].Focus(FocusState.Keyboard);
        targets[next].StartBringIntoView();
    }
}
