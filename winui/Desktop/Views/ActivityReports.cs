using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Client.Views;

internal sealed partial class ActivityPage
{
    // The live timer never rebuilds open reports or changes their scroll position.
    private readonly StackPanel report = new() { Visibility = Visibility.Collapsed };
    private int reportId;
    private Panel? countersPanel;

    // The recorder integrates rates over fractional seconds. Even large totals can have fractional bytes.
    private static long RecordedBytes(JsonElement row, string key)
    {
        var value = row.Get(key);
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out var bytes)
            || bytes < 0 || bytes > long.MaxValue)
            throw new InvalidOperationException(LF($"流量记录的 {key} 字段无效，请检查本地用量记录。"));
        return (long)decimal.Round(bytes, MidpointRounding.AwayFromZero);
    }

    private readonly SplitView drawer = new()
    {
        DisplayMode = SplitViewDisplayMode.Overlay, PanePlacement = SplitViewPanePlacement.Right,
        OpenPaneLength = 384, PaneBackground = new SolidColorBrush(Microsoft.UI.Colors.Transparent)
    };
    private readonly ScrollViewer details = new() { HorizontalScrollMode = ScrollMode.Disabled,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

    private void SetupReports()
    {
        drawer.Content = new Grid
        {
            IsHitTestVisible = false, Children = {
                new Border { Background = Color("DrawerBackdrop"), Opacity = 0.55 },
                new Border { Background = Ink(10, 13, 19, 107) } }
        };
        if (!Ui.Window.MotionEnabled || Smoke.Enabled)
        {
            drawer.Resources["SplitViewPaneAnimationOpenDuration"] = "00:00:00";
            drawer.Resources["SplitViewPaneAnimationOpenPreDuration"] = "00:00:00";
            drawer.Resources["SplitViewPaneAnimationCloseDuration"] = "00:00:00";
        }
        details.Content = report;
        drawer.Pane = new Border { Style = StyleFor("PanelCard"), CornerRadius = new CornerRadius(19),
            Background = Color("DesktopPopoverBrush"), Padding = new Thickness(18, 20, 10, 20),
            Margin = new Thickness(0, 12, 12, 12), Child = details };
        drawer.SizeChanged += (_, args) => drawer.OpenPaneLength = Math.Clamp(args.NewSize.Width - 28, 0, 404);
        drawer.PaneClosed += (_, _) => { if (!drawer.IsPaneOpen) DismissReport(); };
        drawer.KeyDown += (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Escape) return;
            e.Handled = true;
            drawer.IsPaneOpen = false;
        };
        Unloaded += (_, _) => DismissReport();
    }

    private void DismissReport()
    {
        ++reportId;
        drawer.IsPaneOpen = false;
        if (Ui.Window.Overlays.Children.Contains(drawer)) Ui.Window.Overlays.Children.Remove(drawer);
        report.Children.Clear();
    }

    private void OpenReport(string title, params UIElement[] controls)
    {
        var close = Dashboard.Quiet(L("收起"), () =>
        {
            drawer.IsPaneOpen = false;
            return Task.CompletedTask;
        }, "\uE711");
        var heading = Dashboard.Heading(title, true);
        heading.FontSize = Ui.Scale(18);
        report.Children.Clear();
        report.Visibility = Visibility.Visible;
        report.Spacing = 14;
        report.Padding = new Thickness(0, 0, 8, 0);
        close.Loaded += (_, _) => close.Focus(FocusState.Programmatic);
        report.Children.Add(Dashboard.Line(heading, close));
        foreach (var control in controls) report.Children.Add(control);
        if (!Ui.Window.Overlays.Children.Contains(drawer)) Ui.Window.Overlays.Children.Add(drawer);
        drawer.IsPaneOpen = true;
        details.ChangeView(null, 0, null, true);
    }

    private Task ShowTools()
    {
        var tools = cards["tools"].View;
        if (order.Contains("tools"))
            tools.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = Ui.Window.MotionEnabled });
        else
        {
            ++reportId;
            OpenReport(L("网络检测"), tools);
        }
        return Task.CompletedTask;
    }

    private async Task ShowUsage()
    {
        var current = ++reportId;
        string[] periods = ["1h", "24h", "7d", "30d"];
        string[] metrics = ["total", "down", "up", "count"];
        var window = LocalForms.Choice(L("统计周期"), new[] { L("当前小时"), L("24 小时"), L("7 天"), L("30 天") }, L("24 小时"));
        var metric = LocalForms.Choice(L("时段排行依据"), new[] { L("总流量"), L("下载"), L("上传"), L("连接数") });
        var output = Stack();
        var busy = false;

        async Task Load(bool clear)
        {
            if (busy) throw new InvalidOperationException(L("正在处理流量记录，请稍候。"));
            if (clear && !await Confirm(L("清空全部流量历史"), L("将永久清除所有时段的流量、连接数和进程统计，不影响当前连接。确定继续吗？"))) return;
            busy = true;
            window.IsEnabled = metric.IsEnabled = false;
            output.Children.Clear();
            output.Children.Add(Label(L("正在读取本机记录…"), true));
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
                if (clear) output.Children.Add(Label(L("历史记录已清空。新流量将继续计入统计。")));
                var totals = snapshot.Get("totals");
                StackPanel Stat(string title, string value) => Stack(Label(title, true),
                    new TextBlock { Text = value, Style = StyleFor("SubtitleTextBlockStyle"), TextWrapping = TextWrapping.Wrap });
                output.Children.Add(Dashboard.Pair(
                    Dashboard.Columns(Stat(LF($"{window.SelectedItem}流量"), Format.Bytes(RecordedBytes(totals, "total"))),
                        Stat(L("上传"), Format.Bytes(RecordedBytes(totals, "up")))),
                    Dashboard.Columns(Stat(L("下载"), Format.Bytes(RecordedBytes(totals, "down"))),
                        Stat(L("连接数"), totals.Int("count").ToString("N0"))), 580));
                if (range is "7d" or "30d")
                    output.Children.Add(Label(L("总量和时段排行按 UTC 自然日统计，进程排行按最近的小时滚动统计。"), true));
                output.Children.Add(CalendarUsage(hourly, today, month));
                var rows = ranking.Rows().Select(row =>
                {
                    var value = by == "count" ? LF($"{row.Int("value")} 条") : Format.Bytes(RecordedBytes(row, "value"));
                    return Dashboard.Line(Label($"{row.Int("rank")}.    {LocalForms.Time(row.Int("bucketStart"))}"), Dashboard.Heading(value));
                }).ToArray();
                var periodsPanel = Stack(Dashboard.Heading(L("时段排行"), true),
                    Label(LF($"按{metric.SelectedItem}排序，显示当地起始时间"), true));
                foreach (var row in rows) periodsPanel.Children.Add(row);
                if (rows.Length == 0) periodsPanel.Children.Add(Label(L("暂无记录"), true));
                var entries = processes.Get("entries").Rows().Select((row, index) =>
                    $"{index + 1}.   {row.Str("name")}    {Format.Bytes(RecordedBytes(row, "total"))}\n" +
                    $"↑ {Format.Bytes(RecordedBytes(row, "up"))}    ↓ {Format.Bytes(RecordedBytes(row, "down"))}").ToArray();
                var processesPanel = Stack(Dashboard.Heading(L("进程排行"), true),
                    Label(LF($"已采集 {Format.Bytes(RecordedBytes(processes, "observedBytes"))}"), true));
                if (entries.Length == 0) processesPanel.Children.Add(Label(L("尚未采集到进程用量。"), true));
                else
                {
                    var list = new ListView { ItemsSource = entries, MaxHeight = 240, SelectionMode = ListViewSelectionMode.None };
                    AutomationProperties.SetName(list, L("进程流量排行"));
                    list.ContainerContentChanging += (_, args) =>
                    {
                        if (!args.InRecycleQueue) ToolTipService.SetToolTip(args.ItemContainer, args.Item);
                    };
                    processesPanel.Children.Add(list);
                }
                output.Children.Add(Dashboard.Pair(periodsPanel, processesPanel));
                output.Children.Add(Label(LF($"本机最多保留 {capacity.Int("maxBuckets")} 条记录，覆盖 {capacity.Int("retentionHours")} 小时。"), true));
            }
            catch
            {
                output.Children.Clear();
                output.Children.Add(Label(clear ? L("请重新读取历史记录，确认清理结果。") : L("读取失败，请重试。")));
                throw;
            }
            finally { busy = false; window.IsEnabled = metric.IsEnabled = true; }
        }

        OpenReport(L("流量历史"), Row(window, metric, ActionButton(L("查询"), () => Load(false), true)),
            output, Dashboard.Quiet(L("清空全部历史"), () => Load(true)));
        await Load(false);
    }

    private static StackPanel CalendarUsage(JsonElement hourly, DateTime today, DateTime month, int selected = 0, Action<int>? changed = null)
    {
        const long hour = 3_600_000;
        var period = LocalForms.Choice(L("用量分布"), new[] { L("最近 24 小时"), L("今天"), L("本月"), L("上月") });
        period.SelectedIndex = selected;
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
                (known && hasSplit ? LF($"代理 {Format.Bytes(Bytes(proxy))}   直连 {Format.Bytes(Bytes(direct))}") : L("暂无完整的代理与直连拆分"));
            chart.Content = UsageChart(slots.Select(Bytes).ToArray(), bounds, days);
        }
        period.SelectionChanged += (_, _) =>
        {
            try { changed?.Invoke(period.SelectedIndex); Render(); }
            catch (Exception error)
            {
                split.Text = "";
                chart.Content = Label(L("无法显示此时段，请检查流量记录。"));
                Ui.Window.Report(error, L("流量分布读取失败"));
            }
        };
        Render();
        return Stack(period, split, chart);
    }

    private static StackPanel UsageChart(long[] samples, long[] bounds, bool days)
    {
        var peak = samples.Max();
        var heading = Label(LF($"{(days ? L("每日") : L("每小时"))}总流量   ·   峰值 {Format.Bytes(peak)}"), true);
        if (peak == 0) return Stack(heading, Label(L("暂无流量记录。")));
        var grid = new Grid { Height = 92, ColumnSpacing = 3 };
        var style = StyleFor("UsageBar");
        string Time(int i) => DateTimeOffset.FromUnixTimeMilliseconds(bounds[i]).ToLocalTime().ToString(days ? "MM-dd" : "MM-dd HH:mm");
        for (int i = 0; i < samples.Length; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            var bar = new Border
            {
                Style = style,
                Height = samples[i] == 0 ? 0 : Math.Max(1, 92d * samples[i] / peak)
            };
            string summary = $"{Time(i)}   ·   {Format.Bytes(samples[i])}";
            ToolTipService.SetToolTip(bar, summary);
            AutomationProperties.SetName(bar, summary);
            Grid.SetColumn(bar, i);
            grid.Children.Add(bar);
        }
        return Stack(heading, grid, Label(LF($"{Time(0)}  至  {Time(samples.Length - 1)}"), true));
    }

    private async Task ShowNetwork()
    {
        var current = ++reportId;
        var providers = (await Call("network-metadata:get-providers")).Rows().ToArray();
        var state = await Call("network-metadata:get-state");
        if (!IsLoaded || current != reportId) return;
        if (providers.Length == 0) throw new InvalidOperationException(L("当前没有可用的网络信息服务。"));
        var picker = new ComboBox { Header = L("信息服务"), ItemsSource = providers.Select(row => row.Str("label")).ToArray(),
            SelectedIndex = Math.Max(0, Array.FindIndex(providers, p => p.Str("id") == state.Str("provider"))), MinWidth = 148 };
        var reveal = new CheckBox { Content = L("显示完整 IP") };
        var output = Label("");
        var summary = Label("", true);
        JsonElement[] results = [state];

        void Display()
        {
            output.Text = string.Join("\n", results.Select(item =>
            {
                var name = providers.FirstOrDefault(p => p.Str("id") == item.Str("provider")).Str("label", item.Str("provider"));
                var meta = item.Get("metadata");
                if (item.Str("phase") == "error") return $"{name}   ·   {item.Str("error", L("查询失败"))}";
                if (meta.Str("ip").Length == 0) return LF($"{name}   ·   尚无查询结果");
                var address = reveal.IsChecked == true ? meta.Str("ip") : L("IP 已隐藏");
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
            if (!picker.IsEnabled) throw new InvalidOperationException(L("正在查询网络信息，请稍候。"));
            int request = ipRequest;
            picker.IsEnabled = reveal.IsEnabled = false;
            reveal.IsChecked = false;
            results = [];
            output.Text = L("正在处理…");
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
                    if (selected.Str("provider") != provider) throw new InvalidOperationException(L("信息服务切换未生效。"));
                    if (!IsLoaded || current != reportId) return;
                    results = [fetch ? await Call("network-metadata:resolve", true) : selected];
                }
                if (IsLoaded && current == reportId)
                {
                    if (request != ipRequest)
                    {
                        results = [];
                        output.Text = L("网络状态已变化，请重新查询。");
                        return;
                    }
                    Display();
                    if (!all && fetch) RememberIp(results[0]);
                }
            }
            catch { output.Text = L("操作失败，请重试。"); throw; }
            finally { picker.IsEnabled = reveal.IsEnabled = true; }
        }
        picker.SelectionChanged += (_, _) => Describe();
        reveal.Checked += (_, _) => Display();
        reveal.Unchecked += (_, _) => Display();
        Describe();
        Display();
        var delay = Label("", true);
        void UpdateLatency()
        {
            delay.Text = $"{L("路由")} {gateway.Text}   ·   DNS {dnsDelay.Text}\n{node.Text} {proxyDelay.Text}   ·   {L("直连延迟")} {directLatency.Text}";
        }
        async Task Measure()
        {
            await RefreshLatency();
            if (latencyInFlight != null) await latencyInFlight;
            if (IsLoaded && current == reportId) UpdateLatency();
        }
        UpdateLatency();
        OpenReport(L("网络信息"), Dashboard.Line(Dashboard.Heading(L("网络延迟")), Outline(L("重新测速"), Measure)), delay,
            Label(L("仅在手动查询时访问服务商。结果对应查询时的网络和出口。"), true),
            Row(picker, Dashboard.Quiet(L("选择服务"), () => Resolve(false, false)),
                ActionButton(L("选择并查询"), () => Resolve(false, true), true), ActionButton(L("查询全部"), () => Resolve(true, true))),
            summary, output, reveal, countersPanel ??= Row(directCount, memory, upRate.Total, downRate.Total));
        if (latencyInFlight != null)
        {
            try { await latencyInFlight; }
            catch { /* The latency control already reports probe failures. */ }
            if (IsLoaded && current == reportId) UpdateLatency();
        }
    }
}
