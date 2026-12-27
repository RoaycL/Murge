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
        var grid = new Grid { ColumnSpacing = 16 };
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
    private readonly Polyline upLine = new() { StrokeThickness = 2 };
    private readonly Polyline downLine = new() { StrokeThickness = 2, StrokeDashArray = new DoubleCollection { 4, 2 } };
    private readonly Grid plot = new() { Height = 96 };
    private readonly TextBlock legend = Label("", true);
    private readonly TextBlock events = Label("");
    private readonly TextBlock delays = Label("");
    private readonly CheckBox warnings = new() { Content = "仅警告和错误" };
    private readonly Dictionary<string, (string Title, Border View)> cards = [];
    private string[] order = [];
    private JsonElement[] entries = [];
    private long refreshed;

    private StackPanel RateChart()
    {
        upLine.Style = StyleFor("UploadLine");
        downLine.Style = StyleFor("DownloadLine");
        for (var i = 0; i <= 3; i++)
            plot.Children.Add(new Border { Style = StyleFor("UsageBar"), Height = 1, Opacity = .16,
                Margin = new Thickness(0, 0, 0, 1 + 31 * i) });
        plot.Children.Add(upLine);
        plot.Children.Add(downLine);
        plot.SizeChanged += (_, _) => Plot();
        return Stack(plot, Dashboard.Line(legend, memory));
    }

    private void Plot()
    {
        if (samples.Count < 2)
        {
            upLine.Points = new PointCollection();
            downLine.Points = new PointCollection();
            legend.Text = "正在采样，收集到两个速率数据后显示曲线";
            return;
        }
        plot.Visibility = Visibility.Visible;
        var max = samples.Max(row => Math.Max(row.Up, row.Down));
        var scale = (plot.Height - 4) / Math.Max(1, max);
        var up = new PointCollection();
        var down = new PointCollection();
        int i = 0;
        foreach (var sample in samples)
        {
            var x = i++ * plot.ActualWidth / (samples.Count - 1);
            up.Add(new Point(x, plot.Height - 2 - sample.Up * scale));
            down.Add(new Point(x, plot.Height - 2 - sample.Down * scale));
        }
        upLine.Points = up;
        downLine.Points = down;
        legend.Text = $"上传实线   ·   下载虚线   ·   峰值 {Format.Bytes((long)max)}/s";
    }

    private static string CardFile => System.IO.Path.Combine(Ui.DataDirectory, "activity-layout.txt");

    private void AddCard(string id, string title, FrameworkElement actions, params UIElement[] controls) =>
        cards.Add(id, (title, Card("", Dashboard.Line(Dashboard.Heading(title, true), actions), Stack(controls))));

    private void InitializeCards()
    {
        warnings.Checked += (_, _) => ShowEvents();
        warnings.Unchecked += (_, _) => ShowEvents();
        AddCard("delays", "节点延迟", Link("前往策略", "/policies"),
            Label("按最近一次测速结果排序", true), delays);
        AddCard("events", "应用事件", Link("全部日志", "/logs"), warnings, events);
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
            Ui.Window.Report(ex, "读取卡片布局失败");
        }
        saved.AddRange(cards.Keys.Where(key => !saved.Any(x => x.TrimStart('-') == key)).ToArray());
        ApplyCards(saved.All(x => x.StartsWith('-')) ? cards.Keys.ToArray() : saved.ToArray());
    }

    private void ApplyCards(string[] layout)
    {
        order = layout;
        foreach (var pair in live.Children.OfType<Grid>()) pair.Children.Clear();
        live.Children.Clear();
        var visible = order.Where(x => !x.StartsWith('-')).ToArray();
        for (var i = 0; i < visible.Length; i++)
        {
            var id = visible[i];
            var view = cards[id].View;
            Grid.SetRow(view, 0);
            Grid.SetColumn(view, 0);
            Grid.SetColumnSpan(view, 1);
            if (id == "traffic" || i + 1 == visible.Length || visible[i + 1] == "traffic") live.Children.Add(view);
            else live.Children.Add(Dashboard.Pair(view, cards[visible[++i]].View));
        }
        refreshed = 0;
    }

    private async Task EditCards()
    {
        var items = order.ToList();
        var list = new ListView { MaxHeight = 240 };
        AutomationProperties.SetName(list, "活动卡片顺序与显示状态");
        void Display(int selected)
        {
            list.ItemsSource = items.Select(id => $"{(id.StartsWith('-') ? "隐藏" : "显示")}    {cards[id.TrimStart('-')].Title}").ToArray();
            list.SelectedIndex = selected;
        }
        Button Edit(string title, int move)
        {
            var button = new Button { Content = title };
            list.SelectionChanged += (_, _) =>
            {
                var index = list.SelectedIndex;
                button.IsEnabled = index >= 0 && index + move >= 0 && index + move < items.Count;
                if (move == 0 && index >= 0) button.Content = items[index].StartsWith('-') ? "显示" : "隐藏";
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
        var controls = Row(Edit("上移", -1), Edit("下移", 1), Edit("显示或隐藏", 0), ActionButton("重置", () =>
        {
            items = cards.Keys.ToList();
            Display(0);
            return Task.CompletedTask;
        }));
        Display(0);
        if (!await LocalForms.Edit(this, "排列活动卡片", "保存", () =>
        {
            if (items.All(id => id.StartsWith('-'))) throw new InvalidOperationException("请至少显示一张卡片。");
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
        events.Text = lines.Length == 0 ? "暂无匹配事件。" : string.Join("\n\n", lines);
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
            catch (Exception error) when (!token.IsCancellationRequested) { events.Text = $"读取事件失败。{error.Message}"; }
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
            delays.Text = nodes.Length == 0 ? "暂无有效延迟记录，可在策略页测速。" : string.Join("\n", nodes);
        }
        catch (Exception error) when (!token.IsCancellationRequested) { delays.Text = $"读取延迟失败。{error.Message}"; }
    }
}
