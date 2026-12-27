using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace Client.Views;

internal sealed partial class ActivityPage
{
    private readonly Queue<(double Up, double Down)> samples = new();
    private readonly Polyline upLine = new() { StrokeThickness = 2 };
    private readonly Polyline downLine = new() { StrokeThickness = 2, StrokeDashArray = new DoubleCollection { 4, 2 } };
    private readonly Grid plot = new() { Height = 76 };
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
        upLine.Stroke = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"];
        downLine.Stroke = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];
        plot.Children.Add(upLine);
        plot.Children.Add(downLine);
        plot.SizeChanged += (_, _) => Plot();
        return Stack(plot, legend);
    }

    private void Plot()
    {
        if (samples.Count < 2)
        {
            plot.Visibility = Visibility.Collapsed;
            legend.Text = "等待连续流量采样…";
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
        legend.Text = $"上传实线   ·   下载虚线   ·   最近 {samples.Count} 次采样峰值 {Format.Bytes((long)max)}/s";
    }

    private static string CardFile => System.IO.Path.Combine(Ui.DataDirectory, "activity-layout.txt");

    private void AddCard(string id, string title, params UIElement[] controls) =>
        cards.Add(id, (title, Card(title, controls)));

    private void InitializeCards()
    {
        warnings.Checked += (_, _) => ShowEvents();
        warnings.Unchecked += (_, _) => ShowEvents();
        AddCard("delays", "节点延迟排行", Label("按内核已记录的最近一次延迟排序，不会主动测速。", true),
            delays, Link("前往策略", "/policies"));
        AddCard("events", "最近应用事件", Row(warnings, Link("全部日志", "/logs")), events);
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
        live.Children.Clear();
        foreach (var id in order.Where(x => !x.StartsWith('-'))) live.Children.Add(cards[id].View);
        refreshed = 0;
    }

    private async Task EditCards()
    {
        var items = order.ToList();
        var list = new ListView { Height = 240 };
        void Display(int selected)
        {
            list.ItemsSource = items.Select(id => $"{(id.StartsWith('-') ? "隐藏" : "显示")}    {cards[id.TrimStart('-')].Title}").ToArray();
            list.SelectedIndex = selected;
        }
        Button Edit(string title, int move) => ActionButton(title, () =>
        {
            var index = list.SelectedIndex;
            if (index < 0) return Task.CompletedTask;
            var to = Math.Clamp(index + move, 0, items.Count - 1);
            if (move == 0) items[index] = items[index].StartsWith('-') ? items[index][1..] : "-" + items[index];
            else (items[index], items[to]) = (items[to], items[index]);
            Display(to);
            return Task.CompletedTask;
        });
        Display(0);
        var controls = Row(Edit("上移", -1), Edit("下移", 1), Edit("显示或隐藏", 0), ActionButton("重置", () =>
        {
            items = cards.Keys.ToList();
            Display(0);
            return Task.CompletedTask;
        }));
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
