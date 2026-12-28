using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace Client.Views;

internal sealed partial class ActivityPage
{
    private readonly TextBlock processes = Dashboard.Heading("—"), devices = Dashboard.Heading("—"), domains = Dashboard.Heading("—");
    private readonly TextBlock totalBytes = Dashboard.Heading("—"), unit = Dashboard.Heading("");
    private readonly TextBlock directBytes = Dashboard.Heading("—"), proxyBytes = Dashboard.Heading("—");
    private readonly TextBlock period = Caption("");
    private readonly Border[] bars = new Border[23];
    private readonly Border runtimeDot = new() { Width = 11, Height = 11, CornerRadius = new CornerRadius(6),
        Background = Color("TextFillColorSecondaryBrush") };
    private readonly Border runtimeHalo = new() { Width = 23, Height = 23, CornerRadius = new CornerRadius(12),
        IsHitTestVisible = false, Opacity = 0 };
    private readonly Storyboard pulse = new();
    internal bool IsBreathing { get; private set; }

    private Grid RuntimeSignal()
    {
        // One half-cycle takes 1.1 s. Only transform and opacity change, never the card layout.
        void Animate(DependencyObject target, string property, double from, double to)
        {
            var step = new DoubleAnimation { From = from, To = to, AutoReverse = true,
                Duration = new Duration(TimeSpan.FromMilliseconds(1100)), RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } };
            Storyboard.SetTarget(step, target);
            Storyboard.SetTargetProperty(step, property);
            pulse.Children.Add(step);
        }
        void Breathe(Border element, double scale, double low, double high)
        {
            var transform = new ScaleTransform();
            element.RenderTransform = transform;
            element.RenderTransformOrigin = new Windows.Foundation.Point(.5, .5);
            Animate(transform, "ScaleX", scale, 1);
            Animate(transform, "ScaleY", scale, 1);
            Animate(element, "Opacity", low, high);
        }
        Breathe(runtimeDot, .88, .68, 1);
        Breathe(runtimeHalo, 15d / 23, .09, .17);
        runtimeDot.Loaded += (_, _) =>
        {
            Ui.Window.AppearanceChanged += UpdatePulse;
            UpdatePulse();
        };
        runtimeDot.Unloaded += (_, _) =>
        {
            Ui.Window.AppearanceChanged -= UpdatePulse;
            if (IsBreathing) pulse.Stop();
            IsBreathing = false;
        };
        return new Grid { Margin = new Thickness(-6), Children = { runtimeHalo, runtimeDot } };
    }

    private void UpdatePulse()
    {
        bool enabled = runtimeDot.IsLoaded && live.Visibility == Visibility.Visible && Ui.Window.MotionEnabled;
        if (enabled == IsBreathing) return;
        if (enabled) pulse.Begin();
        else pulse.Stop();
        IsBreathing = enabled;
    }

    private readonly ColumnDefinition directShare = new(), proxyShare = new();

    private static Brush Color(string key) => (Brush)Application.Current.Resources[key];

    private static Brush Ink(byte r, byte g, byte b, byte alpha = 255) =>
        new SolidColorBrush(Windows.UI.Color.FromArgb(alpha, r, g, b));

    private static Border Summary(FrameworkElement heading, FrameworkElement value, FrameworkElement footer)
    {
        var grid = new Grid { RowSpacing = 4 };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition());
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.Children.Add(heading);
        Grid.SetRow(value, 1);
        value.VerticalAlignment = VerticalAlignment.Top;
        grid.Children.Add(value);
        Grid.SetRow(footer, 2);
        grid.Children.Add(footer);
        return new Border
        {
            Style = StyleFor("PanelCard"), Padding = new Thickness(16, 11, 16, 14),
            MinHeight = 154, Child = grid, CornerRadius = new CornerRadius(19)
        };
    }

    private static Button Outline(string text, Func<Task> task)
    {
        var button = Dashboard.Quiet(text, task);
        button.MinWidth = 100;
        button.MinHeight = 28;
        button.FontSize = Ui.Scale(12);
        button.BorderBrush = Color("DividerStrokeColorDefaultBrush");
        button.BorderThickness = new Thickness(1);
        button.Padding = new Thickness(10, 3, 10, 3);
        return button;
    }

    private static Grid Breakdown(params FrameworkElement[] cells)
    {
        var grid = Dashboard.Columns(cells);
        grid.ColumnSpacing = 0;
        for (int i = 1; i < cells.Length; ++i)
        {
            cells[i].Margin = new Thickness(13, 0, 0, 0);
            var divider = new Border { Background = Color("DividerStrokeColorDefaultBrush"), Width = 1, HorizontalAlignment = HorizontalAlignment.Left };
            Grid.SetColumn(divider, i);
            grid.Children.Add(divider);
        }
        return grid;
    }

    private static Grid Segments(string[] names, Action<int> changed)
    {
        var panel = new Grid { CornerRadius = new CornerRadius(7),
            Background = Ui.Window.ContrastEnabled ? Color("ButtonBackground") : Ink(127, 127, 127, (byte)(names.Length == 2 ? 33 : 20)),
            Padding = new Thickness(2) };
        void Select(int index)
        {
            for (int i = 0; i < names.Length; i++)
            {
                var item = (Button)panel.Children[i];
                if (i == index)
                {
                    item.Background = Ui.Window.ContrastEnabled ? Color("NavigationViewItemBackgroundSelected") : Ink(142, 142, 148);
                    if (!Ui.Window.ContrastEnabled) item.Foreground = Ink(255, 255, 255);
                }
                else
                {
                    item.ClearValue(Control.BackgroundProperty);
                    item.ClearValue(Control.ForegroundProperty);
                }
                AutomationProperties.SetName(item, names[i] + (i == index ? L("，已选中") : ""));
            }
        }
        foreach (var name in names)
        {
            var index = panel.Children.Count;
            var button = Dashboard.Quiet(name, () =>
            {
                Select(index);
                changed(index);
                return Task.CompletedTask;
            });
            button.CornerRadius = new CornerRadius(6);
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.FontSize = Ui.Scale(names.Length == 2 ? 11 : 10);
            button.MinHeight = names.Length == 2 ? 20 : 19;
            button.MinWidth = 0;
            button.Padding = new Thickness(3, 0, 3, 0);
            button.BorderThickness = new Thickness(0);
            button.Content = new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis };
            ToolTipService.SetToolTip(button, name);
            panel.ColumnDefinitions.Add(new ColumnDefinition());
            Grid.SetColumn(button, index);
            panel.Children.Add(button);
        }
        Select(0);
        return panel;
    }

    private void BuildDashboard()
    {
        Viewbox Number(TextBlock value, TextBlock suffix)
        {
            value.FontSize = Ui.Scale(34);
            value.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
            suffix.FontSize = Ui.Scale(13);
            suffix.VerticalAlignment = VerticalAlignment.Bottom;
            suffix.Margin = new Thickness(0, 0, 0, 6);
            return new Viewbox { StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Left,
                Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Children = { value, suffix } } };
        }

        StackPanel Detail(TextBlock label, TextBlock value)
        {
            value.FontSize = Ui.Scale(15);
            label.TextWrapping = TextWrapping.NoWrap;
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            label.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => ToolTipService.SetToolTip(label, label.Text));
            return new StackPanel { Spacing = 3, Children = { label, value } };
        }

        cards.Add("latency", (L("网络延迟"), Summary(
            Dashboard.Line(new StackPanel { Orientation = Orientation.Horizontal, Children =
                { Caption(L("网络延迟")), retest } }, Outline(L("网络诊断"), OpenDiagnostics)),
            Number(latency, Dashboard.Heading("ms")),
            Breakdown(Detail(Caption(L("路由")), gateway), Detail(Caption("DNS"), dnsDelay), Detail(node, proxyDelay)))));
        cards.Add("upload", (L("上传"), upRate.View));
        cards.Add("download", (L("下载"), downRate.View));

        Button LinkCount(string title, string route, TextBlock count)
        {
            var button = Link(title, route);
            button.Padding = new Thickness(0);
            button.HorizontalContentAlignment = HorizontalAlignment.Left;
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            count.FontSize = Ui.Scale(24);
            count.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
            count.IsTextSelectionEnabled = false;
            var label = Caption(title);
            label.FontSize = Ui.Scale(10);
            button.Content = new StackPanel { Children = { count, label } };
            count.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
                AutomationProperties.SetName(button, LF($"查看{title}，共 {count.Text} 项")));
            return button;
        }
        var open = Link(L("查看连接"), "/connections");
        open.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        open.HorizontalAlignment = HorizontalAlignment.Stretch;
        open.Padding = new Thickness(0);
        connections.IsTextSelectionEnabled = false;
        connections.FontSize = Ui.Scale(34);
        connections.Style = StyleFor("BodyStrongTextBlockStyle");
        connections.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
        var linkLabel = Caption(L("查看连接"));
        linkLabel.FontSize = Ui.Scale(10);
        linkLabel.VerticalAlignment = VerticalAlignment.Bottom;
        linkLabel.Margin = new Thickness(0, 0, 0, 6);
        var arrow = AppIcons.Create("ChevronRight", 15);
        arrow.Foreground = Color("TextFillColorSecondaryBrush");
        open.Content = Dashboard.Line(Row(connections, linkLabel), arrow);
        connections.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
            AutomationProperties.SetName(open, LF($"查看连接，共 {connections.Text} 条")));
        cards.Add("connections", (L("活动连接"), Summary(Dashboard.Line(Caption(L("活动连接")), RuntimeSignal()), open, Breakdown(
            LinkCount(L("进程"), "/processes", processes), LinkCount(L("设备"), "/devices", devices), LinkCount(L("域名"), "/connections", domains)))));

        var scope = Segments([L("全部"), L("仅代理")], i => { proxyOnly = i != 0; ShowRanking(); });
        scope.Width = Ui.Scale(132);
        var graph = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Height = 62,
            Margin = new Thickness(4, 9, 4, 0) };
        graph.SizeChanged += (_, args) => graph.Spacing = Math.Clamp((args.NewSize.Width - bars.Length * 5) / (bars.Length - 1), 0, 8);
        AutomationProperties.SetName(graph, L("最近下载速率"));
        for (int i = 0; i < bars.Length; ++i)
        {
            var bar = new Border { Style = StyleFor("UsageBar"), Background = Color("DownloadBrush"), Height = 0, Width = 5 };
            bar.CornerRadius = new CornerRadius(2, 2, 0, 0);
            graph.Children.Add(bars[i] = bar);
        }
        period.HorizontalAlignment = HorizontalAlignment.Right;
        var recent = Caption(L("最近"));
        recent.FontSize = period.FontSize = Ui.Scale(10);
        recent.Opacity = period.Opacity = .72;
        var history = new StackPanel { Spacing = 1, Children = { graph, Dashboard.Line(recent, period),
            new Border { Height = 1, Background = Color("DividerStrokeColorDefaultBrush") } } };
        var tabs = Segments([L("进程与设备"), L("域名"), L("策略")], i => { rank = i; ShowRanking(); });
        var chart = new Border { Style = StyleFor("PanelCard"), CornerRadius = new CornerRadius(19),
            Padding = new Thickness(16, 15, 16, 15), Child = new StackPanel { Spacing = 8,
                Children = { Dashboard.Line(Caption(L("流量")), scope), history, tabs, top.Panel } } };
        cards.Add("top", (L("流量排行"), chart));

        var split = new Grid { Height = 22, CornerRadius = new CornerRadius(6), Background = Color("ButtonBackground") };
        split.ColumnDefinitions.Add(directShare);
        split.ColumnDefinitions.Add(proxyShare);
        split.Children.Add(new Border { Background = Color("UploadBrush") });
        var proxy = new Border { Background = Color("DownloadBrush") };
        Grid.SetColumn(proxy, 1);
        split.Children.Add(proxy);
        var historyLink = Dashboard.Quiet(L("查看历史"), ShowUsage);
        historyLink.MinHeight = 23;
        historyLink.HorizontalAlignment = historyLink.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        historyLink.Padding = new Thickness(0);
        historyLink.Content = split;
        AutomationProperties.SetName(historyLink, L("查看历史"));
        directBytes.FontSize = proxyBytes.FontSize = Ui.Scale(16);
        var summary = new StackPanel { Spacing = 3, Children =
        {
            Dashboard.Line(Caption("DIRECT"), Caption(L("代理"))),
            Dashboard.Line(directBytes, proxyBytes), historyLink
        }};
        var total = Summary(Dashboard.Line(Caption(L("总计")), Outline(L("查看历史"), ShowUsage)), Number(totalBytes, unit), summary);
        ToolTipService.SetToolTip(total, L("本次打开活动页以来观测到的直连和代理流量。"));
        cards.Add("total", (L("总计"), total));
    }

    // Keep only active counters. Closed connections stay in the observed totals, not in memory.
    private Dictionary<(string Id, string Start), (long Up, long Down)> counters = [];
    private readonly Dictionary<string, (long All, long Proxy, bool Proxied, string Icon)>[] rankings = [new(), new(), new()];
    private long observedDirect, observedProxy;

    private void ResetTraffic()
    {
        counters.Clear();
        foreach (var dimension in rankings) dimension.Clear();
        observedDirect = observedProxy = 0;
    }

    private void ObserveTraffic()
    {
        var next = new Dictionary<(string Id, string Start), (long Up, long Down)>();
        HashSet<string> sources = [], hosts = [], apps = [];
        int directCountNow = 0;
        foreach (var row in active)
        {
            var meta = row.Get("metadata");
            var source = meta.Str("sourceIP");
            var app = meta.Str("process").Trim();
            var host = meta.Str("host") is { Length: > 0 } domain ? domain : meta.Str("destinationIP");
            apps.Add(app);
            if (source.Length > 0) sources.Add(source);
            if (host.Length > 0) hosts.Add(host);
            var chain = row.Get("chains").Rows().Select(hop => hop.GetString()).ToArray();
            var direct = chain.Contains("DIRECT");
            if (direct) ++directCountNow;
            var key = (Id: row.Str("id"), Start: row.Str("start"));
            if (key.Id.Length == 0) continue;
            if (!next.TryGetValue(key, out var previous)) counters.TryGetValue(key, out previous);
            var up = Math.Max(previous.Up, row.Int("upload"));
            var down = Math.Max(previous.Down, row.Int("download"));
            next[key] = (up, down);
            var delta = up - previous.Up + (down - previous.Down);
            if (direct) observedDirect += delta;
            else observedProxy += delta;
            void Add(int index, string name)
            {
                var group = rankings[index];
                var before = group.GetValueOrDefault(name);
                string path = index == 0 ? meta.Str("processPath") : "";
                group[name] = (before.All + delta, before.Proxy + (direct ? 0 : delta), before.Proxied || !direct,
                    path.Length > 0 ? path : before.Icon ?? "");
            }
            Add(0, app.Length > 0 ? app : source.Length > 0 ? source : L("未知进程"));
            Add(1, host.Length > 0 ? host : L("未知目标"));
            Add(2, chain.LastOrDefault() ?? row.Str("rule", L("未知策略")));
        }
        counters = next;
        foreach (var group in rankings)
            if (group.Count > 2000)
                foreach (var pair in group.OrderBy(item => item.Value.All).Take(group.Count - 1800).ToArray())
                    group.Remove(pair.Key);
        connections.Text = active.Length.ToString("N0");
        processes.Text = apps.Count.ToString("N0");
        devices.Text = sources.Count.ToString("N0");
        domains.Text = hosts.Count.ToString("N0");
        directCount.Text = LF($"直连 {directCountNow:N0} 条");
        var parts = SizeText(observedDirect + observedProxy).Split(' ');
        totalBytes.Text = parts[0];
        unit.Text = parts.ElementAtOrDefault(1) ?? "";
        directBytes.Text = SizeText(observedDirect);
        proxyBytes.Text = SizeText(observedProxy);
        var observed = Math.Max(1, observedDirect + (double)observedProxy);
        directShare.Width = new GridLength(observedDirect / observed, GridUnitType.Star);
        proxyShare.Width = new GridLength(observedProxy / observed, GridUnitType.Star);
    }

    private readonly Dictionary<string, string> policyIcons = new(StringComparer.Ordinal);
    private long nextIconRead;
    private bool readingIcons;

    // Read policy definitions from the local controller only while a policy ranking is visible.
    private async Task ReadPolicyIcons()
    {
        if (readingIcons || Environment.TickCount64 < nextIconRead) return;
        readingIcons = true;
        nextIconRead = Environment.TickCount64 + 30_000;
        int version = probeVersion;
        try
        {
            var groups = await Core.PoliciesAsync(CancellationToken.None);
            if (version != probeVersion || !IsLoaded) return;
            policyIcons.Clear();
            foreach (var group in groups)
                if (group.Icon.Length > 0) policyIcons[group.Name] = group.Icon;
            ShowRanking();
        }
        catch (CoreException) { /* The built-in route glyph is available offline. */ }
        finally { readingIcons = false; }
    }

    private sealed class RankBadge
    {
        private readonly Border fallback = new();
        private readonly LocalIcon icon;
        internal Grid View { get; }

        internal RankBadge()
        {
            var image = new Image { Visibility = Visibility.Collapsed };
            View = new Grid { Width = 18, Height = 18, CornerRadius = new CornerRadius(5),
                Background = Ink(127, 127, 127, 33), Children = { fallback, image } };
            icon = new LocalIcon(image, fallback, cacheOnly: true);
        }

        internal void Show(int dimension, string name, string path, string policyIcon)
        {
            var (kind, glyph) = dimension switch
            {
                1 => ("rank-host", "Globe2"),
                2 => ("rank-policy", "Route"),
                _ when path.Length == 0 && System.Net.IPAddress.TryParse(name, out _) => ("rank-device", "Laptop"),
                _ => ("rank-process", "AppWindow")
            };
            if (View.Tag as string != kind)
            {
                View.Tag = kind;
                fallback.Child = AppIcons.Create(glyph, 13);
            }
            if (dimension == 2) icon.Show(policyIcon, name);
            else icon.Show(dimension == 0 ? path : "");
        }
    }

    private sealed class RankDisplay
    {
        internal readonly StackPanel Panel = new() { Spacing = 0 };
        internal readonly List<(Grid Row, TextBlock Name, TextBlock Count, Border Fill, RankBadge Badge)> Rows = [];
        internal readonly TextBlock Empty = Caption("");
    }

    private void ShowRanking()
    {
        if (order.Contains("top")) ShowRanking(top, rank, proxyOnly, 5);
        if (order.Contains("ranking")) ShowRanking(rankWidget, widgetRank, false, 8);
    }

    private void ShowRanking(RankDisplay display, int rank, bool proxyOnly, int limit)
    {
        if (rank == 2) _ = ReadPolicyIcons();
        var top = display.Panel;
        var rows = display.Rows;
        var noRank = display.Empty;
        var ranked = rankings[rank].Where(row => !proxyOnly || row.Value.Proxied)
            .Select(row => (row.Key, Size: proxyOnly ? row.Value.Proxy : row.Value.All, row.Value.Icon))
            .OrderByDescending(row => row.Size).Take(limit).ToArray();
        if (top.Children.Count == 0) top.Children.Add(noRank);
        noRank.Visibility = ranked.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        noRank.Text = proxyOnly ? L("尚未观测到代理流量。") : L("尚未观测到连接。");
        while (rows.Count < ranked.Length)
        {
            var name = new TextBlock { FontSize = Ui.Scale(12), TextTrimming = TextTrimming.CharacterEllipsis };
            var count = new TextBlock { FontSize = Ui.Scale(12) };
            var badge = new RankBadge();
            var fill = new Border { HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(2),
                Background = Ui.Window.ContrastEnabled ? Color("TextFillColorPrimaryBrush") : Ink(174, 179, 188) };
            var bar = new Border { Height = 3, Width = 44, CornerRadius = new CornerRadius(2),
                Background = Ink(127, 127, 127, 38), HorizontalAlignment = HorizontalAlignment.Left, Child = fill };
            var info = Dashboard.Line(new StackPanel { Spacing = 4, Children = { name, bar } }, count);
            var row = new Grid { ColumnSpacing = 6, MinHeight = 31 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            Grid.SetColumn(info, 1);
            row.Children.Add(badge.View);
            row.Children.Add(info);
            rows.Add((row, name, count, fill, badge));
            top.Children.Add(row);
        }
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            row.Row.Visibility = i < ranked.Length ? Visibility.Visible : Visibility.Collapsed;
            if (i >= ranked.Length) continue;
            var entry = ranked[i];
            if (row.Name.Text != entry.Key)
            {
                row.Name.Text = entry.Key;
                ToolTipService.SetToolTip(row.Name, entry.Key);
            }
            row.Badge.Show(rank, entry.Key, entry.Icon, policyIcons.GetValueOrDefault(entry.Key, ""));
            row.Count.Text = SizeText(entry.Size);
            row.Fill.Width = 44d * entry.Size / Math.Max(1, ranked[0].Size);
        }
    }
}
