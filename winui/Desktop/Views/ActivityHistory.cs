using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;

namespace Client.Views;

internal sealed partial class ActivitySession
{
    internal int HistoryRange { get; set; } = 1;
    internal int HistoryMetric { get; set; }
}

internal sealed partial class ActivityPage
{
    private Task ShowUsage() => OpenHistoryAsync(range => Call("usage-history:analysis", range));

    internal async Task OpenHistoryAsync(Func<string, Task<JsonElement>> read)
    {
        int current = ++reportId, revision = 0, calendarPeriod = 0;
        // A range change is allowed while the old read is in flight. Only the
        // most recent read of this drawer may publish results or unlock actions.
        bool Active() => IsLoaded && drawer.IsPaneOpen && current == reportId;
        var session = Ui.Window.Activity;
        string[] periods = ["1h", "24h", "7d", "30d"];
        string[] names = [L("1 小时"), L("24 小时"), L("7 天"), L("30 天")];
        string[] metrics = [L("总计"), L("下载"), L("上传"), L("连接数")];
        var status = Caption("");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var summary = Stack();
        var rankings = Stack();
        var breakdown = Stack();
        breakdown.Visibility = Visibility.Collapsed;
        var profiles = Stack();
        long? selected = null;
        var apps = Stack();
        var calendar = new Expander
        {
            Header = L("用量分布"), HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = false,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        JsonElement snapshot = default;
        var tabs = Segments(metrics, index =>
        {
            session.HistoryMetric = index;
            RenderMetric();
        }, session.HistoryMetric);
        var body = Stack(summary, tabs, breakdown, rankings, profiles, apps);
        body.Visibility = Visibility.Collapsed;
        var actions = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, IsTabStop = false };
        var ranges = Segments(names, index =>
        {
            if (session.HistoryRange == index) return;
            session.HistoryRange = index;
            _ = Load();
        }, session.HistoryRange);
        var title = Caption(L("使用历史"));
        var heading = new Grid
        {
            ColumnSpacing = 10, ColumnDefinitions = { new() { Width = GridLength.Auto }, new() },
            Children = { title, ranges }
        };
        Grid.SetColumn(ranges, 1);
        title.VerticalAlignment = VerticalAlignment.Center;
        heading.SizeChanged += (_, e) => title.Visibility = e.NewSize.Width < Ui.Scale(275) ? Visibility.Collapsed : Visibility.Visible;
        void Configure(Grid group, string label, string id)
        {
            AutomationProperties.SetName(group, label);
            for (int i = 0; i < group.Children.Count; ++i)
            {
                var button = (Button)group.Children[i];
                button.MinHeight = 24;
                AutomationProperties.SetAutomationId(button, id + i);
            }
        }
        Configure(ranges, L("统计周期"), "HistoryRange");
        Configure(tabs, L("时段排行依据"), "HistoryMetric");
        var refresh = Dashboard.Quiet(L("刷新"), () => Load(), "\uE72C");
        refresh.Content = AppIcons.Create("RotateCw", 14);
        AutomationProperties.SetAutomationId(refresh, "HistoryRefresh");
        var clear = Outline(L("清空记录"), Clear);
        clear.Foreground = Color("SystemFillColorCriticalBrush");
        clear.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 5,
            Children = { new FontIcon { Glyph = "\uE74D", FontSize = 14 }, new TextBlock { Text = L("清空记录") } }
        };
        AutomationProperties.SetName(clear, L("清空记录"));
        AutomationProperties.SetAutomationId(clear, "HistoryClear");
        actions.Content = ActionRow(refresh, clear);
        var card = Card("", heading, status, body, actions);

        void Message(string text, bool error = false)
        {
            status.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            status.Foreground = Color(error ? "SystemFillColorCriticalBrush" : "TextFillColorSecondaryBrush");
            status.Text = text;
        }

        void SelectBucket(JsonElement source, JsonElement bucket)
        {
            if (!Active() || !source.Equals(snapshot)) return;
            var at = bucket.Get("bucketStart").GetInt64();
            selected = selected == at ? null : at;
            breakdown.Children.Clear();
            breakdown.Visibility = selected.HasValue ? Visibility.Visible : Visibility.Collapsed;
            rankings.Visibility = profiles.Visibility = apps.Visibility =
                selected.HasValue ? Visibility.Collapsed : Visibility.Visible;
            if (!selected.HasValue) return;
            var period = PeriodLabel(at, session.HistoryRange >= 2);
            var close = Dashboard.Quiet(L("返回整个时段"), () =>
            {
                SelectBucket(source, bucket);
                return Task.CompletedTask;
            }, "\uE711");
            AutomationProperties.SetAutomationId(close, "HistoryReturn");
            var label = Dashboard.Heading(period);
            label.FontSize = Ui.Scale(13);
            breakdown.Children.Add(Dashboard.Line(label, close));
            breakdown.Children.Add(Caption($"↑ {SizeText(RecordedBytes(bucket, "up"))}    ↓ {SizeText(RecordedBytes(bucket, "down"))}    {L("连接数")} {bucket.Int("count"):N0}"));
            var top = Stack();
            var split = Stack();
            RenderHistoryApps(bucket.Get("apps"), top, true);
            RenderProfileUsage(bucket, snapshot.Get("profileNames"), split);
            breakdown.Children.Add(top);
            breakdown.Children.Add(split);
            breakdown.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = Ui.Window.MotionEnabled });
        }

        void RenderMetric()
        {
            if (snapshot.ValueKind != JsonValueKind.Object) return;
            var metric = session.HistoryMetric;
            var range = session.HistoryRange;
            RenderHistoryChart(snapshot, names[range], range >= 2, metric, metric == 0 ? L("总流量") : metrics[metric],
                summary, rankings, SelectBucket);
        }

        async Task UpdateCalendar()
        {
            if (snapshot.ValueKind != JsonValueKind.Object) return;
            var ticket = revision;
            try
            {
                var today = DateTime.Today;
                var month = today.AddDays(1 - today.Day);
                var since = new DateTimeOffset(month.AddMonths(-1)).ToUnixTimeMilliseconds() - 3_600_000;
                var hourly = await Call("usage-history:hourly", since);
                if (!Active() || ticket != revision || !calendar.IsExpanded) return;
                var totals = snapshot.Get("totals");
                var info = Stack(Caption($"{names[session.HistoryRange]} · ↑ {SizeText(RecordedBytes(totals, "up"))}    ↓ {SizeText(RecordedBytes(totals, "down"))}    {L("连接数")} {totals.Int("count"):N0}"),
                    CalendarUsage(hourly, today, month, calendarPeriod, i => calendarPeriod = i));
                if (session.HistoryRange >= 2) info.Children.Add(Caption(L("总量、时段排行和进程排行均按 UTC 自然日统计。")));
                info.Children.Add(Caption(LF($"本机最多保留 {snapshot.Int("maxBuckets")} 条记录，覆盖 {snapshot.Int("retentionHours")} 小时。")));
                calendar.Content = info;
            }
            catch (Exception error)
            {
                if (Active() && ticket == revision) calendar.Content = Caption($"{L("流量分布读取失败")} · {error.Message}");
            }
        }
        calendar.Expanding += async (_, _) => await UpdateCalendar();

        async Task Load(bool clearing = false, bool silent = false)
        {
            var ticket = ++revision;
            var range = periods[session.HistoryRange];
            actions.IsEnabled = false;
            if (!silent)
            {
                calendar.IsEnabled = false;
                snapshot = default;
                body.Visibility = Visibility.Collapsed;
                calendar.Content = null;
                Message(L("正在读取本机记录…"));
            }
            try
            {
                if (clearing)
                {
                    await Call("usage-history:clear");
                    ++generation;
                    session.Traffic.Reset();
                    if (!Active()) return;
                }
                var result = await read(range);
                if (!Active() || ticket != revision || silent && selected.HasValue) return;
                snapshot = result;
                selected = null;
                rankings.Visibility = profiles.Visibility = apps.Visibility = Visibility.Visible;
                breakdown.Children.Clear();
                breakdown.Visibility = Visibility.Collapsed;
                var totals = snapshot.Get("totals");
                var processes = snapshot.Get("apps");
                bool empty = RecordedBytes(totals, "total") == 0 && totals.Int("count") == 0 && !processes.Get("entries").Rows().Any();
                if (!empty)
                {
                    RenderMetric();
                    RenderProfileUsage(snapshot, snapshot.Get("profileNames"), profiles);
                    RenderHistoryApps(processes, apps);
                }
                body.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
                Message(clearing ? L("历史记录已清空。新流量将继续计入统计。") : empty ? L("暂无流量记录。") : "");
                calendar.IsEnabled = true;
                if (calendar.IsExpanded) await UpdateCalendar();
            }
            catch (Exception error)
            {
                if (!Active() || ticket != revision || silent && selected.HasValue) return;
                snapshot = default;
                body.Visibility = Visibility.Collapsed;
                calendar.IsEnabled = false;
                calendar.Content = null;
                Message($"{(clearing ? L("请重新读取历史记录，确认清理结果。") : L("读取失败，请重试。"))} {error.Message}", true);
            }
            finally
            {
                if (Active() && ticket == revision) actions.IsEnabled = true;
            }
        }

        async Task Clear()
        {
            if (!await Confirm(L("清空全部流量历史"), L("将永久清除所有时段的流量、连接数和进程统计，不影响当前连接。确定继续吗？")) || !Active()) return;
            foreach (Button button in ranges.Children) button.IsEnabled = false;
            try { await Load(clearing: true); }
            finally { foreach (Button button in ranges.Children) button.IsEnabled = true; }
        }

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        async void Tick(object? sender, object args)
        {
            if (!Active() || !actions.IsEnabled || Ui.Window.ActiveDialog != null) return;
            // Leave an open dropdown and the scroll position in the full list alone.
            if (selected.HasValue || calendar.IsExpanded || apps.Children.OfType<Expander>().Any(item => item.IsExpanded)) return;
            await Load(silent: true);
        }
        void SyncTimer()
        {
            if (Ui.Window.IsPresenting) timer.Start();
            else timer.Stop();
        }
        card.Loaded += (_, _) =>
        {
            timer.Tick += Tick;
            Ui.Window.PresentationChanged += SyncTimer;
            SyncTimer();
        };
        card.Unloaded += (_, _) =>
        {
            timer.Stop();
            timer.Tick -= Tick;
            Ui.Window.PresentationChanged -= SyncTimer;
        };
        OpenReport(L("流量历史"), card, calendar);
        await Load();
    }

    private static string PeriodLabel(long at, bool daily) => daily
        ? DateTimeOffset.FromUnixTimeMilliseconds(at).ToString("yyyy-MM-dd 'UTC'") : LocalForms.Time(at);

    // Rank the exact buckets being plotted. A second request could cross an
    // hourly boundary or include traffic not yet present in this snapshot.
    private static void RenderHistoryChart(JsonElement snapshot, string range, bool daily, int metric, string label,
        StackPanel summary, StackPanel rankings, Action<JsonElement, JsonElement> select)
    {
        long Value(JsonElement row) => metric switch
        {
            1 => RecordedBytes(row, "down"),
            2 => RecordedBytes(row, "up"),
            3 => row.Get("count").GetInt64(),
            _ => checked(RecordedBytes(row, "up") + RecordedBytes(row, "down"))
        };
        string FormatValue(long value) => metric == 3 ? LF($"{value:N0} 个") : SizeText(value);
        var totals = snapshot.Get("totals");
        var parts = SizeText(RecordedBytes(totals, "total")).Split(' ');
        var amount = Dashboard.Heading("");
        amount.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
        amount.FontSize = Ui.Scale(22);
        amount.Inlines.Add(new Run { Text = parts[0] });
        amount.Inlines.Add(new Run { Text = " " + parts[1], FontSize = Ui.Scale(12), Foreground = Color("TextFillColorSecondaryBrush") });
        var description = Caption($"{range} · {label} {FormatValue(Value(totals))}");
        AutomationProperties.SetAutomationId(description, "HistorySummary");
        var line = new Grid
        {
            ColumnSpacing = 10, ColumnDefinitions = { new() { Width = GridLength.Auto }, new() },
            Children = { amount, description }
        };
        Grid.SetColumn(description, 1);
        description.VerticalAlignment = VerticalAlignment.Center;

        var buckets = snapshot.Get("buckets").Rows().Select(row =>
            (At: row.Get("bucketStart").GetInt64(), Value: Value(row), Row: row)).ToArray();
        Button Target(FrameworkElement view, JsonElement row, string hint)
        {
            var button = new Button
            {
                Style = StyleFor("SubtleButtonStyle"), Content = view, BorderThickness = new Thickness(0),
                Padding = new Thickness(0), MinWidth = 0, MinHeight = 0,
                HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Bottom
            };
            ToolTipService.SetToolTip(button, hint);
            AutomationProperties.SetName(button, hint);
            button.Click += (_, _) => select(snapshot, row);
            return button;
        }
        var peak = Math.Max(1, buckets.Max(row => row.Value));
        var chart = new Grid { Height = 88, ColumnSpacing = 3 };
        AutomationProperties.SetName(chart, $"{range} · {label}");
        AutomationProperties.SetAutomationId(chart, "HistoryChart");
        foreach (var bucket in buckets)
        {
            var ratio = bucket.Value / (double)peak;
            var bar = new Border
            {
                Style = StyleFor("UsageBar"), Height = Math.Max(2, 88 * ratio),
                Opacity = ratio >= .75 ? 1 : .55, CornerRadius = new CornerRadius(2, 2, 0, 0)
            };
            var target = Target(bar, bucket.Row, $"{PeriodLabel(bucket.At, daily)} · {FormatValue(bucket.Value)}");
            Grid.SetColumn(target, chart.Children.Count);
            AutomationProperties.SetAutomationId(target, $"HistorySlot{chart.Children.Count}");
            chart.ColumnDefinitions.Add(new ColumnDefinition());
            chart.Children.Add(target);
        }
        summary.Children.Clear();
        summary.Children.Add(line);
        summary.Children.Add(chart);
        summary.Children.Add(Caption(L("选择柱状图或排行中的时段，查看主要应用和配置流量。")));
        rankings.Children.Clear();
        rankings.Spacing = 7;
        foreach (var bucket in buckets.Where(row => row.Value > 0).OrderByDescending(row => row.Value).ThenBy(row => row.At))
        {
            var when = DateTimeOffset.FromUnixTimeMilliseconds(bucket.At);
            var time = Caption(daily ? when.ToString("M'/'d 'UTC'") : when.ToLocalTime().ToString("HH:mm"));
            var value = Dashboard.Heading(FormatValue(bucket.Value));
            value.FontSize = Ui.Scale(12);
            var bar = new Grid { Height = 7, CornerRadius = new CornerRadius(4), Background = Color("ButtonBackground") };
            bar.ColumnDefinitions.Add(new() { Width = new GridLength(bucket.Value / (double)peak, GridUnitType.Star) });
            bar.ColumnDefinitions.Add(new() { Width = new GridLength(1 - bucket.Value / (double)peak, GridUnitType.Star) });
            bar.Children.Add(new Border { Background = Color("AccentFillColorDefaultBrush"), CornerRadius = new CornerRadius(4) });
            var row = new Grid { ColumnSpacing = 8, Tag = "history-rank" };
            var rank = Caption($"#{rankings.Children.Count + 1}");
            rank.Width = Ui.Scale(28);
            foreach (var cell in new FrameworkElement[] { rank, bar, time, value })
            {
                Grid.SetColumn(cell, row.Children.Count);
                cell.VerticalAlignment = VerticalAlignment.Center;
                row.ColumnDefinitions.Add(new() { Width = cell == bar ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
                row.Children.Add(cell);
            }
            var target = Target(row, bucket.Row, $"{PeriodLabel(bucket.At, daily)} · {FormatValue(bucket.Value)}");
            target.MinHeight = 24;
            target.VerticalContentAlignment = VerticalAlignment.Center;
            AutomationProperties.SetAutomationId(target, $"HistoryRank{rankings.Children.Count}");
            rankings.Children.Add(target);
        }
        if (rankings.Children.Count == 0) rankings.Children.Add(Caption(L("该时间范围内没有排名数据。")));
    }

    private static void RenderProfileUsage(JsonElement source, JsonElement names, StackPanel panel)
    {
        panel.Children.Clear();
        panel.Spacing = 8;
        var totals = source.Get("totals");
        if (totals.ValueKind != JsonValueKind.Object) totals = source;
        long remaining = checked(RecordedBytes(totals, "up") + RecordedBytes(totals, "down"));
        var heading = Dashboard.Heading(L("配置流量"));
        heading.FontSize = Ui.Scale(14);
        panel.Children.Add(heading);
        void Add(string name, long bytes)
        {
            var text = new TextBlock { Text = name, FontSize = Ui.Scale(11), TextTrimming = TextTrimming.CharacterEllipsis };
            ToolTipService.SetToolTip(text, name);
            panel.Children.Add(Dashboard.Line(text, Caption(SizeText(bytes))));
        }
        var profiles = source.Get("profiles");
        if (profiles.ValueKind == JsonValueKind.Object)
        {
            var rows = profiles.EnumerateObject().OrderByDescending(p => p.Value.GetInt64()).ToArray();
            foreach (var row in rows.Take(8))
            {
                var value = row.Value.GetInt64();
                var name = names.Str(row.Name);
                Add(name.Length == 0 ? LF($"未知配置 · {row.Name}") : name, value);
                remaining -= value;
            }
            if (rows.Length > 8)
            {
                var rest = rows.Skip(8).Sum(p => p.Value.GetInt64());
                Add(L("其他配置"), rest);
                remaining -= rest;
            }
        }
        if (remaining > 0) Add(L("未归因"), remaining);
        if (panel.Children.Count == 1) panel.Children.Add(Caption(L("暂无流量记录。")));
        if (remaining > 0) panel.Children.Add(Caption(L("按采样时的活动配置统计，早期记录和跨配置样本计为未归因。")));
    }

    private static void RenderHistoryApps(JsonElement processes, StackPanel apps, bool top = false)
    {
        apps.Children.Clear();
        apps.Spacing = 9;
        apps.BorderThickness = new Thickness(0, 1, 0, 0);
        apps.BorderBrush = Color("DividerStrokeColorDefaultBrush");
        apps.Padding = new Thickness(0, 12, 0, 0);
        var entries = processes.Get("entries").Rows().ToArray();
        var heading = Dashboard.Heading(top ? L("主要应用") : L("应用流量"));
        heading.FontSize = Ui.Scale(14);
        apps.Children.Add(Dashboard.Line(heading, Caption(LF($"已采集 {SizeText(RecordedBytes(processes, "observedBytes"))}"))));
        if (entries.Length == 0) apps.Children.Add(Caption(L("该时间范围内暂无应用流量记录。")));
        string Name(JsonElement row) => row.Str("name") switch
        {
            "未知进程" or "" => L("未知进程"),
            "其他进程" => L("其他进程"),
            var name => name
        };
        string Details(JsonElement row) => $"{Name(row)}   {SizeText(RecordedBytes(row, "total"))}\n" +
            $"↑ {SizeText(RecordedBytes(row, "up"))}    ↓ {SizeText(RecordedBytes(row, "down"))}";
        foreach (var item in entries.Take(20))
        {
            var name = new TextBlock { Text = Name(item), FontSize = Ui.Scale(11), TextTrimming = TextTrimming.CharacterEllipsis };
            var total = Dashboard.Heading(SizeText(RecordedBytes(item, "total")));
            total.FontSize = Ui.Scale(11);
            var row = Dashboard.Line(name, total);
            var detail = Details(item);
            ToolTipService.SetToolTip(row, detail);
            AutomationProperties.SetName(row, detail);
            apps.Children.Add(row);
        }
        if (entries.Length > 20)
        {
            var list = new ListView { MaxHeight = 240, SelectionMode = ListViewSelectionMode.None };
            AutomationProperties.SetName(list, L("进程流量排行"));
            var more = new Expander { Header = L("进程流量排行"), Content = list, HorizontalAlignment = HorizontalAlignment.Stretch };
            more.Expanding += (_, _) => list.ItemsSource ??= entries.Select(Details).ToArray();
            apps.Children.Add(more);
        }
    }
}
