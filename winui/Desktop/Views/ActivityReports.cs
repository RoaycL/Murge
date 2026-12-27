using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Client.Views;

internal sealed partial class ActivityPage
{
    // Reports have their own refresh buttons. The live traffic timer never runs a probe or reloads history.
    private readonly StackPanel report = new() { Visibility = Visibility.Collapsed };
    private int reportId;

    // The recorder integrates rates over fractional seconds. Even large totals can have fractional bytes.
    private static long RecordedBytes(JsonElement row, string key)
    {
        var value = row.Get(key);
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out var bytes)
            || bytes < 0 || bytes > long.MaxValue)
            throw new InvalidOperationException($"流量记录的 {key} 字段无效，请检查本地用量记录。");
        return (long)decimal.Round(bytes, MidpointRounding.AwayFromZero);
    }

    private Button CollapseReport() => ActionButton("收起", () =>
    {
        reportId++;
        report.Visibility = Visibility.Collapsed;
        report.Children.Clear();
        return Task.CompletedTask;
    });

    private async Task ShowUsage()
    {
        var current = ++reportId;
        string[] periods = ["1h", "24h", "7d", "30d"];
        string[] metrics = ["total", "down", "up", "count"];
        var window = LocalForms.Choice("统计周期", ["当前小时", "24 小时", "7 天", "30 天"], "24 小时");
        var metric = LocalForms.Choice("时段排行依据", ["总流量", "下载", "上传", "连接数"]);
        var output = Stack();
        var busy = false;

        async Task Load(bool clear)
        {
            if (busy) throw new InvalidOperationException("正在处理流量记录，请稍候。");
            if (clear && !await Confirm("清空全部流量历史", "将永久清除所有时段的流量、连接数和进程统计，不影响当前连接。确定继续吗？")) return;
            busy = true;
            window.IsEnabled = metric.IsEnabled = false;
            output.Children.Clear();
            output.Children.Add(Label("正在读取本机记录…", true));
            try
            {
                if (clear)
                {
                    await Call("usage-history:clear");
                    TrafficHistory.Reset();
                }
                var today = DateTime.Today;
                var month = today.AddDays(1 - today.Day);
                var since = new DateTimeOffset(month.AddMonths(-1)).ToUnixTimeMilliseconds() - 3_600_000;
                var hourly = await Call("usage-history:hourly", since);
                var range = periods[window.SelectedIndex];
                var by = metrics[metric.SelectedIndex];
                var snapshot = await Call("usage-history:get-window", range);
                var ranking = await Call("usage-history:rank", range, by, 8);
                var processes = await Call("usage-history:process-ranking", range);
                var capacity = await Call("usage-history:get-capacity");
                if (!IsLoaded || current != reportId) return;
                output.Children.Clear();
                if (clear) output.Children.Add(Label("历史记录已清空。新流量将继续计入统计。"));
                var totals = snapshot.Get("totals");
                output.Children.Add(Label($"{window.SelectedItem}   ·   总计 {Format.Bytes(RecordedBytes(totals, "total"))}    " +
                    $"↑ {Format.Bytes(RecordedBytes(totals, "up"))}    ↓ {Format.Bytes(RecordedBytes(totals, "down"))}    {totals.Int("count")} 条连接"));
                if (range is "7d" or "30d")
                    output.Children.Add(Label("总量和时段排行按 UTC 自然日统计，进程排行按最近的小时滚动统计。", true));
                output.Children.Add(CalendarUsage(hourly, today, month));
                var rows = ranking.Rows().Select(row =>
                {
                    var value = by == "count" ? $"{row.Int("value")} 条" : Format.Bytes(RecordedBytes(row, "value"));
                    return $"{row.Int("rank")}.   {LocalForms.Time(row.Int("bucketStart"))}   ·   {value}";
                }).ToArray();
                output.Children.Add(Label($"时段排行   ·   {metric.SelectedItem}   ·   按本地起始时间显示", true));
                output.Children.Add(Label(rows.Length == 0 ? "暂无记录" : string.Join("\n", rows)));
                var entries = processes.Get("entries").Rows().Select((row, index) =>
                    $"{index + 1}.   {row.Str("name")}    {Format.Bytes(RecordedBytes(row, "total"))}    " +
                    $"↑ {Format.Bytes(RecordedBytes(row, "up"))}    ↓ {Format.Bytes(RecordedBytes(row, "down"))}").ToArray();
                output.Children.Add(Label($"进程排行   ·   已采集 {Format.Bytes(RecordedBytes(processes, "observedBytes"))}", true));
                if (entries.Length == 0) output.Children.Add(Label("尚未采集到进程用量。"));
                else output.Children.Add(new ListView { ItemsSource = entries, MaxHeight = 220, SelectionMode = ListViewSelectionMode.None });
                output.Children.Add(Label($"本机最多保留 {capacity.Int("maxBuckets")} 条记录，覆盖 {capacity.Int("retentionHours")} 小时。", true));
            }
            catch
            {
                output.Children.Clear();
                output.Children.Add(Label(clear ? "请重新读取历史记录，确认清理结果。" : "读取失败，请重试。"));
                throw;
            }
            finally { busy = false; window.IsEnabled = metric.IsEnabled = true; }
        }

        report.Children.Clear();
        report.Children.Add(Card("流量历史", Row(window, metric, ActionButton("查询", () => Load(false), true), CollapseReport()),
            output, ActionButton("清空全部历史", () => Load(true))));
        report.Visibility = Visibility.Visible;
        await Load(false);
    }

    private static StackPanel CalendarUsage(JsonElement hourly, DateTime today, DateTime month)
    {
        const long hour = 3_600_000;
        var period = LocalForms.Choice("用量分布", ["最近 24 小时", "今天", "本月", "上月"]);
        var chart = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var split = Label("", true);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        static long Millis(DateTime date) => new DateTimeOffset(date).ToUnixTimeMilliseconds();
        void Render()
        {
            var days = period.SelectedIndex >= 2;
            var first = period.SelectedIndex == 3 ? month.AddMonths(-1) : month;
            var end = Millis(today.AddDays(1));
            var bounds = days
                ? Enumerable.Range(0, DateTime.DaysInMonth(first.Year, first.Month) + 1).Select(i => Millis(first.AddDays(i))).ToArray()
                : period.SelectedIndex == 1
                    ? Enumerable.Range(0, (int)Math.Ceiling((end - Millis(today)) / (double)hour) + 1)
                        .Select(i => Math.Min(end, Millis(today) + i * hour)).ToArray()
                    : Enumerable.Range(0, 25).Select(i => now - now % hour + (i - 23) * hour).ToArray();
            decimal up = 0, down = 0, proxy = 0, direct = 0;
            var known = true;
            var hasSplit = false;
            var slots = new decimal[bounds.Length - 1];
            foreach (var row in hourly.Rows())
            {
                var from = row.Int("bucketStart");
                if (from + hour <= bounds[0] || from >= bounds[^1]) continue;
                var sent = row.Get("up").GetDecimal();
                var received = row.Get("down").GetDecimal();
                // A UTC hour can overlap two local dates in fractional-offset time zones.
                for (int i = 0; i < slots.Length; i++)
                {
                    var overlap = Math.Min(from + hour, bounds[i + 1]) - Math.Max(from, bounds[i]);
                    if (overlap <= 0) continue;
                    var weight = (decimal)overlap / hour;
                    slots[i] += (sent + received) * weight;
                    up += sent * weight;
                    down += received * weight;
                    if (row.Get("proxy").ValueKind == JsonValueKind.Number && row.Get("direct").ValueKind == JsonValueKind.Number)
                    {
                        hasSplit = true;
                        proxy += row.Get("proxy").GetDecimal() * weight;
                        direct += row.Get("direct").GetDecimal() * weight;
                    }
                    else if (sent + received > 0) known = false;
                }
            }
            static long Bytes(decimal value) => (long)decimal.Round(value, MidpointRounding.AwayFromZero);
            split.Text = $"↑ {Format.Bytes(Bytes(up))}   ↓ {Format.Bytes(Bytes(down))}    " +
                (known && hasSplit ? $"代理 {Format.Bytes(Bytes(proxy))}   直连 {Format.Bytes(Bytes(direct))}" : "暂无完整的代理与直连拆分");
            chart.Content = UsageChart(slots.Select(Bytes).ToArray(), bounds, days);
        }
        period.SelectionChanged += (_, _) =>
        {
            try { Render(); }
            catch (Exception error)
            {
                split.Text = "";
                chart.Content = Label("无法显示此时段，请检查流量记录。");
                Ui.Window.Report(error, "流量分布读取失败");
            }
        };
        Render();
        return Stack(period, split, chart);
    }

    private static StackPanel UsageChart(long[] samples, long[] bounds, bool days)
    {
        var peak = samples.Max();
        var heading = Label($"{(days ? "每日" : "每小时")}总流量   ·   峰值 {Format.Bytes(peak)}", true);
        if (peak == 0) return Stack(heading, Label("暂无流量记录。"));
        var grid = new Grid { Height = 92, ColumnSpacing = 3 };
        var brush = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"];
        string Time(int i) => DateTimeOffset.FromUnixTimeMilliseconds(bounds[i]).ToLocalTime().ToString(days ? "MM-dd" : "MM-dd HH:mm");
        for (int i = 0; i < samples.Length; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            var bar = new Border
            {
                Background = brush, VerticalAlignment = VerticalAlignment.Bottom, CornerRadius = new CornerRadius(2),
                Height = samples[i] == 0 ? 0 : Math.Max(1, 92d * samples[i] / peak)
            };
            string summary = $"{Time(i)}   ·   {Format.Bytes(samples[i])}";
            ToolTipService.SetToolTip(bar, summary);
            AutomationProperties.SetName(bar, summary);
            Grid.SetColumn(bar, i);
            grid.Children.Add(bar);
        }
        return Stack(heading, grid, Label($"{Time(0)}  至  {Time(samples.Length - 1)}", true));
    }

    private async Task ShowNetwork()
    {
        var current = ++reportId;
        report.Children.Clear();
        report.Visibility = Visibility.Collapsed;
        var providers = (await Call("network-metadata:get-providers")).Rows().ToArray();
        var state = await Call("network-metadata:get-state");
        if (!IsLoaded || current != reportId) return;
        if (providers.Length == 0) throw new InvalidOperationException("当前没有可用的网络信息服务。");
        var picker = new ComboBox { Header = "信息服务", ItemsSource = providers.Select(row => row.Str("label")).ToArray(),
            SelectedIndex = Math.Max(0, Array.FindIndex(providers, p => p.Str("id") == state.Str("provider"))), MinWidth = 148 };
        var reveal = new CheckBox { Content = "显示完整 IP" };
        var output = Label("");
        var summary = Label("", true);
        JsonElement[] results = [state];

        void Display()
        {
            output.Text = string.Join("\n", results.Select(item =>
            {
                var name = providers.FirstOrDefault(p => p.Str("id") == item.Str("provider")).Str("label", item.Str("provider"));
                var meta = item.Get("metadata");
                if (item.Str("phase") == "error") return $"{name}   ·   {item.Str("error", "查询失败")}";
                if (meta.Str("ip").Length == 0) return $"{name}   ·   尚无查询结果";
                var address = reveal.IsChecked == true ? meta.Str("ip") : "IP 已隐藏";
                var location = string.Join("   ", new[] { meta.Str("country"), meta.Str("city"), meta.Str("asn") }.Where(x => x.Length > 0));
                return $"{name}   ·   {address}   {location}\n{LocalForms.Time(meta.Int("fetchedAt"))}";
            }));
        }
        void Describe()
        {
            if (picker.SelectedIndex < 0) return;
            var selected = providers[picker.SelectedIndex];
            summary.Text = $"{selected.Str("description")}   {selected.Str("endpoint")}";
        }
        async Task Resolve(bool all, bool fetch)
        {
            if (!picker.IsEnabled) throw new InvalidOperationException("正在查询网络信息，请稍候。");
            picker.IsEnabled = false;
            reveal.IsChecked = false;
            results = [];
            output.Text = "正在处理…";
            try
            {
                if (all)
                {
                    var snapshot = await Call("network-metadata:resolve-all", true);
                    results = snapshot.Get("results").Rows().Select(row => row.Get("state")).ToArray();
                }
                else
                {
                    var provider = providers[picker.SelectedIndex].Str("id");
                    var selected = await Call("network-metadata:select-provider", provider);
                    if (selected.Str("provider") != provider) throw new InvalidOperationException("信息服务切换未生效。");
                    if (!IsLoaded || current != reportId) return;
                    results = [fetch ? await Call("network-metadata:resolve", true) : selected];
                }
                if (IsLoaded && current == reportId) Display();
            }
            catch { output.Text = "操作失败，请重试。"; throw; }
            finally { picker.IsEnabled = true; }
        }
        picker.SelectionChanged += (_, _) => Describe();
        reveal.Checked += (_, _) => Display();
        reveal.Unchecked += (_, _) => Display();
        Describe();
        Display();
        report.Children.Add(Card("网络信息", Label("仅在手动查询时访问服务商。结果对应查询时的网络和出口。", true),
            Row(picker, ActionButton("选择服务", () => Resolve(false, false)),
                ActionButton("选择并查询", () => Resolve(false, true), true), ActionButton("查询全部", () => Resolve(true, true))),
            summary, output, Row(reveal, CollapseReport())));
        report.Visibility = Visibility.Visible;
    }
}
