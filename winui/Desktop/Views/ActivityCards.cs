using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace Client.Views;

internal static class Dashboard
{
    internal static Grid Line(FrameworkElement content, FrameworkElement action, int stackBelow = 0)
    {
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
    private readonly Queue<(double Up, double Down)> samples = new();
    private readonly TextBlock events = Label("");
    private readonly TextBlock delays = Label("");
    private readonly CheckBox warnings = new() { Content = L("仅警告和错误") };
    private readonly Dictionary<string, (string Title, Border View)> cards = [];
    private string[] order = [];
    private JsonElement[] entries = [];
    private long refreshed;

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
        private readonly Polygon area = new() { Opacity = .12 };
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
            value.FontSize = Ui.Scale(32);
            unit.VerticalAlignment = VerticalAlignment.Bottom;
            unit.Margin = new Thickness(0, 0, 0, 5);
            middle.HorizontalAlignment = HorizontalAlignment.Right;
            middle.FontSize = peak.FontSize = Ui.Scale(10);
            var labels = Stack(Dashboard.Line(Caption(title), peak), Row(value, unit), middle);
            labels.Spacing = 3;
            labels.Margin = new Thickness(13, 14, 10, 0);
            labels.VerticalAlignment = VerticalAlignment.Top;
            var content = new Grid();
            content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            content.RowDefinitions.Add(new RowDefinition());
            content.Children.Add(labels);
            Grid.SetRow(Plot, 1);
            content.Children.Add(Plot);
            View = new Border
            {
                Style = StyleFor("PanelCard"), Padding = new Thickness(0), MinHeight = 184,
                Child = content
            };
            AutomationProperties.SetName(Plot, LF($"{title}速率趋势"));
        }

        internal void Update(string rate, long bytes)
        {
            var parts = rate.Split(' ', 2);
            value.Text = parts[0];
            value.FontSize = Ui.Scale(parts[0].Length > 5 ? 23 : 32);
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
            peak.Text = Format.Bytes((long)scale) + "/s";
            middle.Text = Format.Bytes((long)(scale / 2)) + "/s";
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

    private void Plot()
    {
        upRate.Draw(samples.Select(row => row.Up).ToArray());
        downRate.Draw(samples.Select(row => row.Down).ToArray());
        var recent = samples.TakeLast(bars.Length).ToArray();
        var max = Math.Max(1, recent.Select(row => row.Down).DefaultIfEmpty().Max());
        for (int i = 0; i < bars.Length; ++i)
            bars[i].Height = i < recent.Length ? Math.Max(3, 66 * recent[i].Down / max) : 0;
        period.Text = recent.Length == 0 ? L("正在采样…") : LF($"{recent.Length} 次采样");
    }

    private static string CardFile => System.IO.Path.Combine(Ui.DataDirectory, "activity-layout.txt");

    private void AddCard(string id, string title, FrameworkElement actions, params UIElement[] controls) =>
        cards.Add(id, (title, Card("", Dashboard.Line(Caption(title), actions), Stack(controls))));

    private void InitializeCards()
    {
        live.SizeChanged += (_, args) =>
        {
            if (args.NewSize.Width <= 0 || singleColumn == (args.NewSize.Width < 560)) return;
            singleColumn = args.NewSize.Width < 560;
            ApplyCards(order);
        };
        warnings.Checked += (_, _) => ShowEvents();
        warnings.Unchecked += (_, _) => ShowEvents();
        AddCard("delays", L("节点延迟"), Link(L("前往策略"), "/policies"),
            Label(L("按最近一次测速结果排序"), true), delays);
        AddCard("events", L("应用事件"), Link(L("全部日志"), "/logs"), warnings, events);
        var saved = new List<string>();
        try
        {
            if (File.Exists(CardFile))
                foreach (var line in File.ReadLines(CardFile))
                {
                    var key = line.TrimStart('-');
                    if (cards.ContainsKey(key) && !saved.Any(x => x.TrimStart('-') == key))
                        saved.Add(line.StartsWith('-') ? "-" + key : key);
                }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Ui.Window.Report(ex, L("读取卡片布局失败"));
        }
        saved.AddRange(cards.Keys.Where(key => !saved.Any(x => x.TrimStart('-') == key)).ToArray());
        ApplyCards(saved.All(x => x.StartsWith('-')) ? cards.Keys.ToArray() : saved.ToArray());
    }

    private bool singleColumn;

    private void ApplyCards(string[] layout)
    {
        order = layout;
        live.Children.Clear();
        live.ColumnDefinitions.Clear();
        live.RowDefinitions.Clear();
        int columns = singleColumn ? 1 : 2;
        for (int c = 0; c < columns; c++) live.ColumnDefinitions.Add(new ColumnDefinition());
        var occupied = new HashSet<int>();
        int slot = 0;
        var visible = order.Where(id => !id.StartsWith('-')).ToArray();
        diagnose.Visibility = visible.Contains("latency") ? Visibility.Collapsed : Visibility.Visible;
        foreach (var id in visible)
        {
            while (occupied.Contains(slot)) slot++;
            int span = id == "top" && columns > 1 ? 2 : 1;
            int row = slot / columns;
            if (span == 2) occupied.Add(slot + columns);
            while (live.RowDefinitions.Count < row + span)
                live.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var view = cards[id].View;
            Grid.SetRow(view, row);
            Grid.SetRowSpan(view, span);
            Grid.SetColumn(view, slot % columns);
            Grid.SetColumnSpan(view, 1);
            live.Children.Add(view);
            slot++;
        }
        refreshed = 0;
    }

    private async Task EditCards()
    {
        var items = order.ToList();
        var list = new ListView { MaxHeight = 240 };
        AutomationProperties.SetName(list, L("活动卡片顺序与显示状态"));
        void Display(int selected)
        {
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
        var controls = Row(Edit(L("上移"), -1), Edit(L("下移"), 1), Edit(L("显示或隐藏"), 0), ActionButton(L("重置"), () =>
        {
            items = cards.Keys.ToList();
            Display(0);
            return Task.CompletedTask;
        }));
        Display(0);
        if (!await LocalForms.Edit(this, L("排列活动卡片"), L("保存"), () =>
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
            return Task.CompletedTask;
        }, list, controls)) return;
        ApplyCards(items.ToArray());
        await Ui.Window.RefreshAsync();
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
        if (order.Contains("events"))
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
        if (!order.Contains("delays")) return;
        try
        {
            var proxies = (await Call("mihomo:get-proxies")).Get("proxies");
            token.ThrowIfCancellationRequested();
            var nodes = proxies.EnumerateObject()
                .Where(p => !p.Value.Bool("hidden") && p.Value.Get("all").ValueKind != JsonValueKind.Array)
                .Select(p => (p.Name, Delay: p.Value.Get("history").Rows().LastOrDefault().Int("delay")))
                .Where(row => row.Delay > 0).OrderBy(row => row.Delay).Take(8)
                .Select(row => $"{row.Delay} ms    {row.Name}").ToArray();
            delays.Text = nodes.Length == 0 ? L("暂无有效延迟记录，可在策略页测速。") : string.Join("\n", nodes);
        }
        catch (Exception error) when (!token.IsCancellationRequested) { delays.Text = LF($"读取延迟失败。{error.Message}"); }
    }
}
