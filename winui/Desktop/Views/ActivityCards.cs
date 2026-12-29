using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.ApplicationModel.DataTransfer;

namespace Client.Views;

internal static class Dashboard
{
    internal static Grid Line(FrameworkElement content, FrameworkElement action, int stackBelow = 0)
    {
        if (action is ButtonRow row) row.Trailing = true;
        else if (action is Button or HyperlinkButton) action.HorizontalAlignment = HorizontalAlignment.Right;
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(action, 1);
        content.VerticalAlignment = action.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(content);
        grid.Children.Add(action);
        if (stackBelow > 0)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.SizeChanged += (_, args) =>
            {
                var narrow = args.NewSize.Width < stackBelow;
                grid.ColumnSpacing = narrow ? 0 : 12;
                grid.RowSpacing = narrow ? 8 : 0;
                Grid.SetColumn(action, narrow ? 0 : 1);
                Grid.SetRow(action, narrow ? 1 : 0);
            };
        }
        return grid;
    }

    internal static Grid Columns(params FrameworkElement[] children)
    {
        var grid = new Grid { ColumnSpacing = 15 };
        foreach (var child in children)
        {
            Grid.SetColumn(child, grid.Children.Count);
            Grid.SetColumnSpan(child, 1);
            Grid.SetRow(child, 0);
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.Children.Add(child);
        }
        return grid;
    }

    internal static Grid Pair(FrameworkElement left, FrameworkElement right, int threshold = 660)
    {
        var grid = Columns(left, right);
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.SizeChanged += (_, args) =>
        {
            var narrow = args.NewSize.Width < threshold;
            grid.RowSpacing = narrow ? 16 : 0;
            Grid.SetColumnSpan(left, narrow ? 2 : 1);
            Grid.SetColumnSpan(right, narrow ? 2 : 1);
            Grid.SetColumn(right, narrow ? 0 : 1);
            Grid.SetRow(right, narrow ? 1 : 0);
        };
        return grid;
    }

    internal static TextBlock Heading(string title, bool section = false) => new()
    {
        Text = title, Style = StyleFor(section ? "SectionHeading" : "BodyStrongTextBlockStyle"), VerticalAlignment = VerticalAlignment.Center,
        TextWrapping = TextWrapping.Wrap
    };

    internal static Button Quiet(string title, Func<Task> action, string? glyph = null)
    {
        var button = ActionButton(title, action);
        button.Style = StyleFor("SubtleButtonStyle");
        button.VerticalAlignment = VerticalAlignment.Center;
        if (glyph != null)
        {
            button.Content = new FontIcon { Glyph = glyph, FontSize = 16 };
            AutomationProperties.SetName(button, title);
            ToolTipService.SetToolTip(button, title);
        }
        return button;
    }
}

internal sealed partial class ActivityPage
{
    private readonly Queue<(long At, double Up, double Down)> samples = new();
    private readonly TextBlock events = Label("");
    private readonly TextBlock delays = Label("");
    private readonly CheckBox warnings = new() { Content = L("仅警告和错误") };
    private readonly Dictionary<string, (string Title, Border View)> cards = [];
    private string[] order = [];
    private JsonElement[] entries = [];
    private long refreshed;

    private static string SizeText(double value, bool rate = false)
    {
        var amount = Math.Max(0, value);
        var parts = amount switch
        {
            < 1024 => $"{amount:0} B",
            < 1024 * 1024 => $"{amount / 1024:0} KB",
            < 1024 * 1024 * 1024 => $"{amount / (1024 * 1024):0.0} MB",
            _ when rate => $"{amount / (1024 * 1024 * 1024):0.0} GB",
            _ => $"{amount / (1024 * 1024 * 1024):0.00} GB"
        };
        return rate ? parts + "/s" : parts;
    }

    private static TextBlock Caption(string text) => new()
    {
        Text = text, Style = StyleFor("ColumnLabel"), FontSize = Ui.Scale(11), TextWrapping = TextWrapping.Wrap
    };

    // A Canvas keeps the measured width independent of the previous plot when resizing.
    private sealed class SpeedCard
    {
        internal Canvas Plot { get; } = new() { Height = 72, VerticalAlignment = VerticalAlignment.Bottom };
        internal Border View { get; }
        private readonly Polyline line;
        private readonly Polygon area = new() { Opacity = .10 };
        private readonly TextBlock value = Dashboard.Heading("—");
        private readonly TextBlock unit = Caption("");
        internal readonly TextBlock Total = Caption("");
        private readonly TextBlock middle = Caption("");
        private readonly string caption;
        private readonly TextBlock peak = Caption("");

        internal SpeedCard(string title, string style)
        {
            line = new Polyline { Style = StyleFor(style), StrokeThickness = 2 };
            Plot.Children.Add(area);
            Plot.Children.Add(line);
            caption = title;
            value.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
            value.FontSize = Ui.Scale(34);
            unit.FontSize = Ui.Scale(13);
            unit.Foreground = Color("TextFillColorPrimaryBrush");
            unit.VerticalAlignment = VerticalAlignment.Bottom;
            unit.Margin = new Thickness(0, 0, 0, 5);
            middle.HorizontalAlignment = HorizontalAlignment.Right;
            middle.FontSize = peak.FontSize = Ui.Scale(10);
            middle.Opacity = peak.Opacity = .72;
            var number = new Viewbox { StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Left,
                Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, Children = { value, unit } } };
            var labels = new StackPanel { Spacing = 5, Margin = new Thickness(14, 16, 8, 0),
                VerticalAlignment = VerticalAlignment.Top, Children = { Dashboard.Line(Caption(title), peak), number } };
            middle.Margin = new Thickness(0, 83, 8, 0);
            middle.VerticalAlignment = VerticalAlignment.Top;
            var content = new Grid { Children = { Plot, labels, middle } };
            View = new Border
            {
                Style = StyleFor("PanelCard"), Padding = new Thickness(0), MinHeight = 154, CornerRadius = new CornerRadius(19),
                Child = content
            };
            AutomationProperties.SetName(Plot, LF($"{title}速率趋势"));
        }

        internal void Update(string rate, long bytes)
        {
            var parts = rate.Split(' ', 2);
            value.Text = parts[0];

            unit.Text = parts.Length == 2 ? parts[1] : "";
            unit.Visibility = parts.Length == 2 ? Visibility.Visible : Visibility.Collapsed;
            Total.Text = LF($"累计{caption} {Format.Bytes(bytes)}");
        }

        internal void Draw(double[] series)
        {
            var width = Plot.ActualWidth;
            var height = Plot.Height;
            var max = series.Length == 0 ? 0 : series.Max();
            var scale = Math.Pow(2, Math.Ceiling(Math.Log2(Math.Max(1024, max * 1.15))));
            peak.Text = SizeText(scale, true);
            middle.Text = SizeText(scale / 2, true);
            ToolTipService.SetToolTip(View, series.Length == 0 ? L("正在采样…") : LF($"峰值 {Format.Bytes((long)max)}/s"));
            area.Visibility = line.Visibility = series.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            var path = new PointCollection();
            var fill = new PointCollection { new Point(0, height) };
            int count = Math.Max(2, series.Length);
            for (int i = 0; i < count; ++i)
            {
                var sample = series.Length == 0 ? 0 : series[Math.Min(i, series.Length - 1)];
                var point = new Point(width * i / (count - 1), height - 6 - (height - 12) * sample / scale);
                path.Add(point);
                fill.Add(point);
            }
            fill.Add(new Point(width, height));
            area.Fill = line.Stroke;
            area.Points = fill;
            line.Points = path;
        }
    }

    private (double Up, double Down)[] RecentSpeeds(int count)
    {
        // The stream timestamps are milliseconds, independent of the UI refresh interval.
        if (samples.Count == 0) return [];
        var end = samples.Last().At;
        return samples.GroupBy(row => Math.Min(count - 1,
                (int)((end - row.At) * count / 60_000)))
            .Select(group => (group.Average(row => row.Up), group.Average(row => row.Down))).ToArray();
    }

    private void Plot()
    {
        upRate.Draw(samples.Select(row => row.Up).ToArray());
        downRate.Draw(samples.Select(row => row.Down).ToArray());
        var recent = RecentSpeeds(bars.Length);
        var max = Math.Max(1, recent.Select(row => row.Down).DefaultIfEmpty().Max());
        for (int i = 0; i < bars.Length; ++i)
            bars[i].Height = i < recent.Length ? Math.Max(4, 62 * recent[i].Down / max) : 0;
        period.Text = L("1 分钟");
    }

    private static string CardFile => System.IO.Path.Combine(Ui.DataDirectory, "activity-layout.txt");

    private void AddCard(string id, string title, FrameworkElement actions, params UIElement[] controls) =>
        cards.Add(id, (title, Card("", Dashboard.Line(Caption(title), actions), Stack(controls))));

    private void InitializeCards()
    {
        live.SizeChanged += (_, args) =>
        {
            if (args.NewSize.Width <= 0) return;
            var compact = args.NewSize.Width + live.Margin.Left + live.Margin.Right < 575;
            if (compact != singleColumn)
            {
                singleColumn = compact;
                ApplyCards(order);
            }
            SizeCards(args.NewSize.Width);
        };
        BuildWidgets();
        warnings.Checked += (_, _) => ShowEvents();
        warnings.Unchecked += (_, _) => ShowEvents();
        AddCard("events", L("应用事件"), Link(L("全部日志"), "/logs"), warnings, events);
        foreach (var card in cards.Values) Elevate(card.View);
        SetupCardEditor();
        var saved = new List<string>();
        try
        {
            if (File.Exists(CardFile))
                foreach (var line in File.ReadLines(CardFile))
                {
                    var key = line.TrimStart('-');
                    if (key == "traffic")
                    {
                        // Preserve the former combined speed card's visibility.
                        foreach (var id in new[] { "upload", "download" })
                            if (!saved.Any(x => x.TrimStart('-') == id)) saved.Add(line.StartsWith('-') ? "-" + id : id);
                        continue;
                    }
                    if (cards.ContainsKey(key) && !saved.Any(x => x.TrimStart('-') == key))
                        saved.Add(line.StartsWith('-') ? "-" + key : key);
                }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Ui.Window.Report(ex, L("读取卡片布局失败"));
        }
        foreach (var key in InitialLayout())
            if (!saved.Any(x => x.TrimStart('-') == key.TrimStart('-'))) saved.Add(key);
        ApplyCards(saved.All(x => x.StartsWith('-')) ? InitialLayout() : saved.ToArray());
    }

    private bool singleColumn;
    private string? previewId;

    private static bool HalfWidth(string id) => id is "upload" or "download" or "dns" or "bandwidth";
    private static bool DoubleHeight(string id) => id is "top" or "activity" or "usage" or "ranking" or "delays";

    private string[] InitialLayout() => cards.Keys.Select(id => id is "latency" or "upload" or "download" or "connections" or "top" or "total" ? id : "-" + id).ToArray();

    private void SizeCards(double width)
    {
        // The speed cards are square. Two consecutive rows plus their gutter
        // form a square for the traffic chart.
        int columns = singleColumn ? 2 : 4;
        double size = Math.Max(154, Math.Floor((width - 15 * (columns - 1)) / columns));
        foreach (var row in live.RowDefinitions) if (row.MinHeight != size) row.MinHeight = size;
    }

    private void ApplyCards(string[] layout)
    {
        order = layout;
        foreach (var preview in previews) preview.Children.Clear();
        previews.Clear();
        live.Children.Clear();
        live.ColumnDefinitions.Clear();
        live.RowDefinitions.Clear();
        int columns = singleColumn ? 2 : 4;
        for (int c = 0; c < columns; c++) live.ColumnDefinitions.Add(new ColumnDefinition());
        var occupied = new HashSet<int>();
        var visible = order.Where(id => !id.StartsWith('-')).ToArray();
        if (EditingCards)
        {
            addCard.IsEnabled = visible.Length < order.Length;
            resetCards.IsEnabled = !SameCards(order, InitialLayout());
            cardHint.Text = LF($"已显示 {visible.Length} 张卡片。拖动排序，点击减号隐藏，右键可前移或后移。");
        }
        // A later half-width card must not fill a gap before an earlier
        // full-width card. Otherwise moving Download after Connections is a no-op.
        int slot = 0;
        foreach (var id in visible)
        {
            int span = DoubleHeight(id) ? 2 : 1;
            int width = HalfWidth(id) ? 1 : 2;
            while (occupied.Contains(slot) || width == 2 && (slot % 2 != 0 || occupied.Contains(slot + 1))) slot++;
            int row = slot / columns;
            for (int i = 0; i < span; i++)
                for (int j = 0; j < width; j++) occupied.Add(slot + i * columns + j);
            while (live.RowDefinitions.Count < row + span)
                live.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            FrameworkElement view = EditingCards ? EditTile(id, visible) : cards[id].View;
            Grid.SetRow(view, row);
            Grid.SetRowSpan(view, span);
            Grid.SetColumn(view, slot % columns);
            Grid.SetColumnSpan(view, width);
            live.Children.Add(view);
            slot += width;
        }
        SizeCards(live.ActualWidth);
        DrawDns();
        if (!EditingCards) refreshed = 0;
    }

    private static void SaveLayout(IEnumerable<string> items)
    {
        if (items.All(id => id.StartsWith('-'))) throw new InvalidOperationException(L("请至少显示一张卡片。"));
        Directory.CreateDirectory(Ui.DataDirectory);
        var temp = CardFile + ".tmp";
        try
        {
            File.WriteAllLines(temp, items);
            File.Move(temp, CardFile, true);
        }
        finally { File.Delete(temp); }
    }

    private string[]? savedCards;
    private string? draggedCard;
    private readonly Grid cardCommands = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 12, 0),
        Padding = new Thickness(0, 12, 0, 0), BorderThickness = new Thickness(0, 1, 0, 0),
        BorderBrush = Color("DividerStrokeColorDefaultBrush") };
    private readonly TextBlock cardHint = Caption("");
    private readonly Button addCard = new() { Style = StyleFor("SecondaryAction"), MinHeight = 30 };
    private Button resetCards = null!;
    private readonly List<Grid> previews = [];
    private bool EditingCards => savedCards != null;
    internal bool HasCardEdits => savedCards != null && !SameCards(order, savedCards);

    private static bool SameCards(string[] a, string[] b) =>
        a.Where(id => !id.StartsWith('-')).SequenceEqual(b.Where(id => !id.StartsWith('-')));

    private void SetupCardEditor()
    {
        // Keep the toolbar outside the scrolling document, even for tall or narrow dashboards.
        var document = (ScrollViewer)Content;
        Content = null;
        Grid.SetRow(cardCommands, 1);
        Content = new Grid
        {
            RowDefinitions = { new(), new() { Height = GridLength.Auto } },
            Children = { document, cardCommands }
        };
        cardHint.Visibility = Visibility.Collapsed;
        cardHint.Margin = new Thickness(0, 0, 0, 5);
        AutomationProperties.SetLiveSetting(cardHint, AutomationLiveSetting.Polite);
        Body.Children.Insert(Body.Children.IndexOf(live), cardHint);
        addCard.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6,
            Children = { new FontIcon { Glyph = "\uE710", FontSize = 12 }, new TextBlock { Text = L("添加卡片") } }
        };
        AutomationProperties.SetName(addCard, L("添加卡片"));
        addCard.Click += (_, _) => ShowAddMenu();
        resetCards = Dashboard.Quiet(L("恢复默认"), () =>
        {
            ApplyCards(InitialLayout());
            document.ChangeView(null, 0, null, true);
            return Task.CompletedTask;
        });
        var cancel = ActionButton(L("取消"), () => FinishCards(false));
        var save = ActionButton(L("保存"), () => FinishCards(true), true);
        cardCommands.Children.Add(Dashboard.Line(Row(addCard, resetCards), ActionRow(cancel, save), 420));
        KeyDown += async (_, e) =>
        {
            if (!EditingCards || e.Key != Windows.System.VirtualKey.Escape || previewId != null || Ui.Window.ActiveDialog != null) return;
            e.Handled = true;
            await FinishCards(false);
        };
        foreach (var (id, entry) in cards) EnableDrag(entry.View, id);
    }

    private Task EditCards()
    {
        if (EditingCards || drawer.IsPaneOpen || live.Visibility != Visibility.Visible) return Task.CompletedTask;
        savedCards = order;
        routeLine.Visibility = context.Visibility = Visibility.Collapsed;
        cardCommands.Visibility = cardHint.Visibility = Visibility.Visible;
        Body.ContextFlyout = null;
        live.Margin = new Thickness(9, 9, 4, 0);
        ApplyCards(order);
        FocusCard(order.First(id => !id.StartsWith('-')));
        return Task.CompletedTask;
    }

    private async Task FinishCards(bool save)
    {
        if (savedCards == null || previewId != null) return;
        // A failed write must leave both the draft and the cancel action intact.
        if (save && HasCardEdits) SaveLayout(order);
        var next = save ? order : savedCards;
        savedCards = null;
        draggedCard = null;
        cardCommands.Visibility = cardHint.Visibility = Visibility.Collapsed;
        live.Margin = new Thickness(0);
        routeLine.Visibility = mode == "global" && offline.Visibility != Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
        live.Visibility = context.Visibility = offline.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        Body.ContextFlyout = ActivityMenu();
        ApplyCards(next);
        Ui.Window.ResumePendingActions();
        if (live.Visibility == Visibility.Visible) await Ui.Window.RefreshAsync();
    }

    private void FocusCard(string id)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsLoaded || !EditingCards) return;
            var tile = live.Children.OfType<Grid>().FirstOrDefault(g => g.Tag as string == id);
            if (tile == null) return;
            tile.Focus(FocusState.Programmatic);
            tile.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        });
    }

    private void HideCard(string id)
    {
        var visible = order.Where(k => !k.StartsWith('-')).ToList();
        int index = visible.IndexOf(id);
        if (!EditingCards || index < 0 || visible.Count <= 1) return;
        visible.RemoveAt(index);
        ApplyCards(order.Select(k => k == id ? "-" + id : k).ToArray());
        FocusCard(visible[Math.Min(index, visible.Count - 1)]);
    }

    private void RestoreCard(string id)
    {
        if (!EditingCards || !order.Contains("-" + id)) return;
        ApplyCards(order.Where(k => k != "-" + id).Append(id).ToArray());
        FocusCard(id);
    }

    private void MoveCard(string id, string target)
    {
        if (id == target || !EditingCards) return;
        var items = order.ToList();
        int at = items.IndexOf(target);
        if (at < 0 || !items.Remove(id)) return;
        items.Insert(at, id);
        ApplyCards(items.ToArray());
        FocusCard(id);
    }

    private void EnableDrag(FrameworkElement view, string id)
    {
        view.CanDrag = view.AllowDrop = true;
        view.DragStarting += (_, e) =>
        {
            if (drawer.IsPaneOpen || previewId != null || !order.Contains(id)) { e.Cancel = true; return; }
            draggedCard = id;
            e.Data.RequestedOperation = DataPackageOperation.Move;
            e.Data.Properties.Title = cards[id].Title;
            e.Data.SetData("application/x-murge-activity-card", id);
        };
        view.DragOver += (_, e) =>
        {
            if (draggedCard == null || draggedCard == id) return;
            e.AcceptedOperation = DataPackageOperation.Move;
            e.Handled = true;
        };
        view.Drop += (_, e) =>
        {
            if (draggedCard is not { } source || source == id) return;
            draggedCard = null;
            e.Handled = true;
            // A drag from the normal dashboard opens a draft too.
            if (!EditingCards) _ = EditCards();
            MoveCard(source, id);
        };
        view.DropCompleted += (_, _) => draggedCard = null;
    }

    private Grid EditTile(string id, string[] visible)
    {
        // Disable the preview's commands, including tab stops, without replacing
        // the actual graph, metrics or traffic history with placeholder data.
        var host = new Grid { Children = { cards[id].View } };
        previews.Add(host);
        var content = new ContentControl
        {
            Content = host, IsEnabled = false, IsHitTestVisible = false,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch
        };
        var outline = new Rectangle
        {
            Stroke = Color("AccentFillColorDefaultBrush"), StrokeDashArray = new DoubleCollection { 4, 3 },
            Opacity = .55, RadiusX = 21, RadiusY = 21, Margin = new Thickness(-3), IsHitTestVisible = false
        };
        var title = cards[id].Title;
        var hide = new Button
        {
            MinHeight = 0, MinWidth = 0, Width = 22, Height = 22, Padding = new Thickness(0), BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(11), Margin = new Thickness(-8, -8, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Background = Color("TextFillColorSecondaryBrush"), IsEnabled = visible.Length > 1,
            Content = new Border { Width = 10, Height = 2, CornerRadius = new CornerRadius(1), Background = Color("ContentPanelBrush") }
        };
        hide.Resources["ButtonBackgroundPointerOver"] = Color("TextFillColorPrimaryBrush");
        hide.Resources["ButtonBackgroundPressed"] = Color("TextFillColorPrimaryBrush");
        var hideTitle = LF($"隐藏「{title}」");
        AutomationProperties.SetName(hide, hideTitle);
        ToolTipService.SetToolTip(hide, hide.IsEnabled ? hideTitle : L("请至少显示一张卡片。"));
        hide.Click += (_, _) => HideCard(id);
        var tile = new Grid
        {
            Tag = id, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Children = { content, outline, hide }, IsTabStop = true, UseSystemFocusVisuals = true
        };
        int index = Array.IndexOf(visible, id);
        void Move(int offset)
        {
            if (index + offset >= 0 && index + offset < visible.Length) MoveCard(id, visible[index + offset]);
        }
        var menu = new MenuFlyout();
        void Command(string name, Action action, bool enabled)
        {
            var item = new MenuFlyoutItem { Text = name, IsEnabled = enabled };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        Command(L("前移"), () => Move(-1), index > 0);
        Command(L("后移"), () => Move(1), index < visible.Length - 1);
        Command(hideTitle, () => HideCard(id), hide.IsEnabled);
        tile.ContextFlyout = menu;
        AutomationProperties.SetName(tile, title);
        AutomationProperties.SetHelpText(tile, LF($"拖动调整「{title}」的位置，或用上下方向键移动"));
        tile.KeyDown += (_, e) =>
        {
            switch (e.Key)
            {
                case Windows.System.VirtualKey.Up or Windows.System.VirtualKey.Left: Move(-1); break;
                case Windows.System.VirtualKey.Down or Windows.System.VirtualKey.Right: Move(1); break;
                case Windows.System.VirtualKey.Delete: HideCard(id); break;
                default: return;
            }
            e.Handled = true;
        };
        tile.DragEnter += (_, _) => { if (draggedCard != null && draggedCard != id) outline.Opacity = 1; };
        tile.DragLeave += (_, _) => outline.Opacity = .55;
        EnableDrag(tile, id);
        return tile;
    }

    private void ShowAddMenu()
    {
        if (!EditingCards || addCard.XamlRoot is not { } root || !IsLoaded) return;
        var options = new StackPanel { Spacing = 2, Width = 146 };
        var stage = new Border();
        var scale = new Viewbox { Child = stage, StretchDirection = StretchDirection.DownOnly };
        // The actual card is displayed read-only. Its buttons must not be keyboard targets in the menu.
        var preview = new ContentControl { IsEnabled = false, IsHitTestVisible = false, Content = scale,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            Height = Math.Clamp(root.Size.Height - 280, 150, 260) };
        scale.MaxHeight = preview.Height;
        var title = Dashboard.Heading("");
        var description = Caption("");
        var panel = new StackPanel { Spacing = 6, Width = Math.Clamp(root.Size.Width - 260, 176, 272),
            Children = { preview, title, description } };
        var picker = new Flyout { Placement = FlyoutPlacementMode.TopEdgeAlignedLeft,
            FlyoutPresenterStyle = new Style(typeof(FlyoutPresenter))
            {
                Setters = { new Setter(FrameworkElement.MaxWidthProperty, root.Size.Width - 24) }
            },
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14,
                Children = { ScrollContent(options, preview.Height + 80), panel } } };
        CancellationTokenSource? pending = null;
        bool closed = false;

        void Release()
        {
            pending?.Cancel();
            pending?.Dispose();
            pending = null;
            if (stage.Child == null) return;
            stage.Child = null;
            previewId = null;
        }

        void Preview(string id)
        {
            if (closed || previewId == id || !IsLoaded) return;
            Release();
            var (name, card) = cards[id];
            title.Text = name;
            description.Text = CardDescription(id);
            if (id is "externalIp" or "tools") _ = HideIp();
            if (card.Parent != null || order.Contains(id)) return;
            var column = singleColumn ? live.ActualWidth : (live.ActualWidth - 15) / 2;
            stage.Width = Math.Max(120, HalfWidth(id) ? (column - 15) / 2 : column);
            stage.MinHeight = Math.Max(154, DoubleHeight(id) ? column : (column - 15) / 2);
            scale.MaxWidth = HalfWidth(id) ? panel.Width / 2 : panel.Width;
            stage.Child = card;
            previewId = id;
            if (id == "dns") DrawDns();
            if (id is "activity" or "ranking" or "top")
            {
                var last = samples.LastOrDefault();
                UpdateWidgets(samples.Count == 0 ? "—" : SizeText(last.Up, true), samples.Count == 0 ? "—" : SizeText(last.Down, true));
            }
            // Load local records only after the pointer settles. Never start probes or resolve an IP here.
            if (id is not ("network" or "usage" or "events" or "delays")) return;
            pending = new CancellationTokenSource();
            _ = ReadPreview(id, pending.Token);
        }

        async Task ReadPreview(string id, CancellationToken token)
        {
            try
            {
                await Task.Delay(150, token);
                await ReadCards(token, id);
            }
            catch (Exception error) { if (!token.IsCancellationRequested) description.Text = error.Message; }
        }

        foreach (var key in order.Where(key => key.StartsWith('-')))
        {
            var id = key[1..];
            int index = options.Children.Count;
            var option = new Button { Content = new TextBlock { Text = cards[id].Title, TextWrapping = TextWrapping.Wrap },
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                Style = StyleFor("SubtleButtonStyle") };
            AutomationProperties.SetName(option, cards[id].Title);
            AutomationProperties.SetHelpText(option, CardDescription(id));
            option.PointerEntered += (_, _) =>
            {
                option.Focus(FocusState.Pointer);
                Preview(id);
            };
            option.GotFocus += (_, _) => Preview(id);
            option.KeyDown += (_, e) =>
            {
                if (e.Key is not (Windows.System.VirtualKey.Up or Windows.System.VirtualKey.Down)) return;
                int count = options.Children.Count;
                int next = (index + (e.Key == Windows.System.VirtualKey.Up ? -1 : 1) + count) % count;
                ((Button)options.Children[next]).Focus(FocusState.Keyboard);
                e.Handled = true;
            };
            option.Click += (_, _) =>
            {
                if (closed) return;
                closed = true;
                Release();
                picker.Hide();
                RestoreCard(id);
            };
            options.Children.Add(option);
        }
        if (options.Children.Count == 0) return;
        picker.Opened += (_, _) =>
        {
            if (previewId == null) ((Button)options.Children[0]).Focus(FocusState.Programmatic);
        };
        picker.Closed += (_, _) =>
        {
            closed = true;
            Release();
            if (FlyoutBase.GetAttachedFlyout(addCard) == picker) FlyoutBase.SetAttachedFlyout(addCard, null);
        };
        stage.Unloaded += (_, _) => { closed = true; Release(); };
        FlyoutBase.SetAttachedFlyout(addCard, picker);
        FlyoutBase.ShowAttachedFlyout(addCard);
    }

    private void ShowEvents()
    {
        var lines = entries.Where(row => warnings.IsChecked == true
            ? row.Str("level") is "warning" or "error" : row.Str("level") != "debug")
            .TakeLast(3).Reverse().Select(row =>
                $"{row.Str("time")}   ·   {row.Str("module")}   ·   {row.Str("level")}\n{row.Str("message")}").ToArray();
        events.Text = lines.Length == 0 ? L("暂无匹配事件。") : string.Join("\n\n", lines);
    }

    private async Task RefreshCards(CancellationToken token)
    {
        if (Environment.TickCount64 - refreshed < 30_000 && refreshed != 0) return;
        refreshed = Environment.TickCount64;
        try
        {
            var status = await Task.WhenAll(Call("system-proxy:get-status"), Call("tun:get-status"));
            token.ThrowIfCancellationRequested();
            bool tun = status[1].Str("phase") == "active";
            bool proxy = status[0].Str("phase") == "enabled";
            runtimeHalo.Background = runtimeDot.Background = Ui.Window.ContrastEnabled ? Color("TextFillColorPrimaryBrush")
                : tun ? Ink(10, 132, 255) : proxy ? Ink(52, 199, 89) : Ink(142, 142, 147);
            ToolTipService.SetToolTip(runtimeDot, tun ? L("TUN 模式") : proxy ? L("系统代理") : L("未启用"));
        }
        catch (CoreException) { runtimeHalo.Background = runtimeDot.Background = Color("TextFillColorSecondaryBrush"); }
        await ReadCards(token);
    }

    private async Task ReadCards(CancellationToken token, string? previewOnly = null)
    {
        token.ThrowIfCancellationRequested();
        bool Visible(string id) => previewOnly != null ? previewOnly == id : order.Contains(id);
        await ReadWidgets(token, Visible);
        if (Visible("events"))
        {
            try
            {
                var logs = await Call("logs:read-app");
                token.ThrowIfCancellationRequested();
                entries = logs.Get("entries").Rows().TakeLast(300).ToArray();
                ShowEvents();
            }
            catch (Exception error) when (!token.IsCancellationRequested) { events.Text = LF($"读取事件失败。{error.Message}"); }
        }
        if (!Visible("delays")) return;
        try
        {
            var proxies = (await Call("mihomo:get-proxies")).Get("proxies");
            token.ThrowIfCancellationRequested();
            nodeDelays = proxies.EnumerateObject()
                .Where(p => !p.Value.Bool("hidden") && p.Value.Get("all").ValueKind != JsonValueKind.Array)
                .Select(p => (p.Name, Delay: p.Value.Get("history").Rows().LastOrDefault().Int("delay")))
                .Where(row => row.Delay > 0).OrderBy(row => row.Delay).ToArray();
            ShowNodeDelays();
        }
        catch (Exception error) when (!token.IsCancellationRequested) { delays.Text = LF($"读取延迟失败。{error.Message}"); }
    }
}
