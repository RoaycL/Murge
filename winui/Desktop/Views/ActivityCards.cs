using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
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
            var compact = args.NewSize.Width < 575;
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
        EnableDrag();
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
        live.Children.Clear();
        live.ColumnDefinitions.Clear();
        live.RowDefinitions.Clear();
        int columns = singleColumn ? 2 : 4;
        for (int c = 0; c < columns; c++) live.ColumnDefinitions.Add(new ColumnDefinition());
        var occupied = new HashSet<int>();
        foreach (var id in order.Where(id => !id.StartsWith('-')))
        {
            int span = DoubleHeight(id) ? 2 : 1;
            int width = HalfWidth(id) ? 1 : 2;
            int slot = 0;
            while (occupied.Contains(slot) || width == 2 && (slot % 2 != 0 || occupied.Contains(slot + 1))) slot++;
            int row = slot / columns;
            for (int i = 0; i < span; i++)
                for (int j = 0; j < width; j++) occupied.Add(slot + i * columns + j);
            while (live.RowDefinitions.Count < row + span)
                live.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var view = cards[id].View;
            Grid.SetRow(view, row);
            Grid.SetRowSpan(view, span);
            Grid.SetColumn(view, slot % columns);
            Grid.SetColumnSpan(view, width);
            if (previewId != id) live.Children.Add(view);
        }
        SizeCards(live.ActualWidth);
        DrawDns();
        refreshed = 0;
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

    private void EnableDrag()
    {
        string? source = null;
        foreach (var (id, entry) in cards)
        {
            var view = entry.View;
            view.CanDrag = view.AllowDrop = true;
            view.DragStarting += (_, e) =>
            {
                if (drawer.IsPaneOpen) { e.Cancel = true; return; }
                source = id;
                e.Data.RequestedOperation = DataPackageOperation.Move;
                e.Data.Properties.Title = entry.Title;
                e.Data.SetData("application/x-murge-activity-card", id);
            };
            view.DragOver += (_, e) =>
            {
                if (source == null || source == id) return;
                e.AcceptedOperation = DataPackageOperation.Move;
                e.Handled = true;
            };
            view.Drop += (_, e) =>
            {
                if (source == null || source == id) return;
                var items = order.ToList();
                var target = items.IndexOf(id);
                if (target < 0 || !items.Remove(source)) return;
                items.Insert(target, source);
                source = null;
                e.Handled = true;
                try
                {
                    SaveLayout(items);
                    ApplyCards(items.ToArray());
                }
                catch (Exception error) { Ui.Window.Report(error, L("排列卡片")); }
            };
            view.DropCompleted += (_, _) => source = null;
        }
    }

    private async Task EditCards()
    {
        var items = order.ToList();
        var list = new ListView { MaxHeight = 240 };
        var add = new Button { Content = L("添加卡片") };
        AutomationProperties.SetName(list, L("活动卡片顺序与显示状态"));
        void Display(int selected)
        {
            add.IsEnabled = items.Any(key => key.StartsWith('-'));
            list.ItemsSource = items.Select(id => $"{(id.StartsWith('-') ? L("隐藏") : L("显示"))}    {cards[id.TrimStart('-')].Title}").ToArray();
            list.SelectedIndex = selected;
        }
        Button Edit(string title, int move)
        {
            var button = new Button { Content = title };
            list.SelectionChanged += (_, _) =>
            {
                var index = list.SelectedIndex;
                button.IsEnabled = index >= 0 && index + move >= 0 && index + move < items.Count;
                if (move == 0 && index >= 0) button.Content = items[index].StartsWith('-') ? L("显示") : L("隐藏");
            };
            button.Click += (_, _) =>
            {
                var index = list.SelectedIndex;
                var to = index + move;
                if (index < 0 || to < 0 || to >= items.Count) return;
                if (move == 0) items[index] = items[index].StartsWith('-') ? items[index][1..] : "-" + items[index];
                else (items[index], items[to]) = (items[to], items[index]);
                Display(to);
            };
            return button;
        }
        add.Click += (_, _) => ShowAddMenu(add, items, id =>
        {
            items.Remove("-" + id);
            items.Add(id);
            Display(items.Count - 1);
            list.ScrollIntoView(list.SelectedItem);
        });
        var controls = ActionRow(add, Edit(L("上移"), -1), Edit(L("下移"), 1), Edit(L("显示或隐藏"), 0), ActionButton(L("重置"), () =>
        {
            items = InitialLayout().ToList();
            Display(0);
            return Task.CompletedTask;
        }));
        Display(0);
        if (!await LocalForms.Edit(this, L("排列活动卡片"), L("保存"), () =>
        {
            SaveLayout(items);
            return Task.CompletedTask;
        }, list, controls)) return;
        ApplyCards(items.ToArray());
        await Ui.Window.RefreshAsync();
    }

    private void ShowAddMenu(Button anchor, IEnumerable<string> items, Action<string> add)
    {
        if (anchor.XamlRoot is not { } root || !IsLoaded) return;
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
        var picker = new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft,
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14,
                Children = { ScrollContent(options, preview.Height + 80), panel } } };
        CancellationTokenSource? pending = null;
        bool closed = false;

        void Release()
        {
            pending?.Cancel();
            pending?.Dispose();
            pending = null;
            if (stage.Child is not Border card || previewId == null) return;
            var id = previewId;
            stage.Child = null;
            previewId = null;
            // A card just hidden in the draft still belongs to the saved layout behind the dialog.
            if (order.Contains(id) && !live.Children.Contains(card))
                live.Children.Insert(order.TakeWhile(key => key != id).Count(key => !key.StartsWith('-')), card);
        }

        void Preview(string id)
        {
            if (closed || previewId == id || !IsLoaded) return;
            Release();
            var (name, card) = cards[id];
            title.Text = name;
            description.Text = CardDescription(id);
            if (id is "externalIp" or "tools") _ = HideIp();
            if (card.Parent == live) live.Children.Remove(card);
            if (card.Parent != null) return;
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

        foreach (var key in items.Where(key => key.StartsWith('-')))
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
                add(id);
            };
            options.Children.Add(option);
        }
        if (options.Children.Count == 0) return;
        picker.Opened += (_, _) =>
        {
            if (previewId == null) ((Button)options.Children[0]).Focus(FocusState.Programmatic);
        };
        picker.Closed += (_, _) => { closed = true; Release(); };
        stage.Unloaded += (_, _) => { closed = true; Release(); };
        picker.ShowAt(anchor);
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
