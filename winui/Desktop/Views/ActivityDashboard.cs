using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Client.Views;

internal sealed partial class ActivityPage
{
    private readonly TextBlock processes = Dashboard.Heading("—"), devices = Dashboard.Heading("—"), domains = Dashboard.Heading("—");
    private readonly TextBlock totalBytes = Dashboard.Heading("—"), unit = Dashboard.Heading("");
    private readonly TextBlock directBytes = Dashboard.Heading("—"), proxyBytes = Dashboard.Heading("—");
    private readonly TextBlock period = Caption("");
    private readonly Border[] bars = new Border[23];
    private readonly ColumnDefinition directShare = new(), proxyShare = new();

    private static Brush Color(string key) => (Brush)Application.Current.Resources[key];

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
            MinHeight = 184, Child = grid
        };
    }

    private static Button Outline(string text, Func<Task> task)
    {
        var button = Dashboard.Quiet(text, task);
        button.MinWidth = 99;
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
        var panel = new Grid { CornerRadius = new CornerRadius(7), Background = Color("ButtonBackground"), Padding = new Thickness(2) };
        void Select(int index)
        {
            for (int i = 0; i < names.Length; i++)
            {
                var item = (Button)panel.Children[i];
                if (i == index) item.Background = Color("NavigationViewItemBackgroundSelected");
                else item.ClearValue(Control.BackgroundProperty);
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
            button.FontSize = Ui.Scale(11);
            button.MinHeight = 24;
            button.Padding = new Thickness(4, 2, 4, 2);
            panel.ColumnDefinitions.Add(new ColumnDefinition());
            Grid.SetColumn(button, index);
            panel.Children.Add(button);
        }
        Select(0);
        return panel;
    }

    private void BuildDashboard()
    {
        StackPanel Number(TextBlock value, TextBlock suffix)
        {
            value.FontSize = Ui.Scale(34);
            suffix.FontSize = Ui.Scale(13);
            suffix.VerticalAlignment = VerticalAlignment.Bottom;
            suffix.Margin = new Thickness(0, 0, 0, 6);
            return new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Children = { value, suffix } };
        }

        StackPanel Detail(TextBlock label, TextBlock value)
        {
            value.FontSize = Ui.Scale(15);
            label.TextWrapping = TextWrapping.NoWrap;
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            return new StackPanel { Spacing = 3, Children = { label, value } };
        }

        cards.Add("latency", (L("网络延迟"), Summary(
            Dashboard.Line(Caption(L("网络延迟")), Outline(L("网络诊断"), TestLatency)),
            Number(latency, Dashboard.Heading("ms")),
            Breakdown(Detail(Caption(L("路由")), gateway), Detail(Caption("DNS"), dnsDelay), Detail(node, proxyDelay)))));
        cards.Add("traffic", (L("上传与下载"), new Border { Child = Dashboard.Columns(upRate.View, downRate.View) }));

        Button LinkCount(string title, string route, TextBlock count)
        {
            var button = Link(title, route);
            button.Padding = new Thickness(0);
            button.HorizontalContentAlignment = HorizontalAlignment.Left;
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            count.FontSize = Ui.Scale(23);
            count.IsTextSelectionEnabled = false;
            button.Content = new StackPanel { Children = { count, Caption(title) } };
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
        open.Content = Dashboard.Line(Row(connections, Caption(L("查看连接"))), AppIcons.Create("ChevronRight", 14));
        connections.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
            AutomationProperties.SetName(open, LF($"查看连接，共 {connections.Text} 条")));
        cards.Add("connections", (L("活动连接"), Summary(Caption(L("活动连接")), open, Breakdown(
            LinkCount(L("进程"), "/processes", processes), LinkCount(L("设备"), "/devices", devices), LinkCount(L("域名"), "/connections", domains)))));

        var scope = Segments([L("全部"), L("仅代理")], i => { proxyOnly = i != 0; ShowRanking(); });
        scope.Width = 132;
        var graph = new Grid { Height = 66 };
        AutomationProperties.SetName(graph, L("最近下载速率"));
        for (int i = 0; i < bars.Length; ++i)
        {
            var bar = new Border { Style = StyleFor("UsageBar"), Background = Color("DownloadBrush"), Height = 0, Width = 5 };
            graph.ColumnDefinitions.Add(new ColumnDefinition());
            Grid.SetColumn(bar, i);
            graph.Children.Add(bars[i] = bar);
        }
        period.HorizontalAlignment = HorizontalAlignment.Right;
        var history = new StackPanel { Spacing = 3, Children = { graph, Dashboard.Line(Caption(L("最近")), period) } };
        var tabs = Segments([L("进程与设备"), L("域名"), L("策略")], i => { rank = i; ShowRanking(); });
        top.Spacing = 6;
        top.MinHeight = 155;
        cards.Add("top", (L("流量排行"), Card("", Dashboard.Line(Caption(L("流量")), scope), history, tabs, top)));

        var split = new Grid { Height = 22, CornerRadius = new CornerRadius(6), Background = Color("ButtonBackground") };
        split.ColumnDefinitions.Add(directShare);
        split.ColumnDefinitions.Add(proxyShare);
        split.Children.Add(new Border { Background = Color("UploadBrush") });
        var proxy = new Border { Background = Color("DownloadBrush") };
        Grid.SetColumn(proxy, 1);
        split.Children.Add(proxy);
        var summary = new StackPanel { Spacing = 3, Children =
        {
            Dashboard.Line(Caption("DIRECT"), Caption(L("代理"))),
            Dashboard.Line(directBytes, proxyBytes), split
        }};
        var total = Summary(Dashboard.Line(Caption(L("总计")), Outline(L("查看历史"), ShowUsage)), Number(totalBytes, unit), summary);
        ToolTipService.SetToolTip(total, L("本次打开活动页以来观测到的直连和代理流量。"));
        cards.Add("total", (L("总计"), total));
    }

    // Keep only active counters. Closed connections stay in the observed totals, not in memory.
    private Dictionary<(string Id, string Start), (long Up, long Down)> counters = [];
    private readonly Dictionary<string, (long All, long Proxy, bool Proxied)>[] rankings = [new(), new(), new()];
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
                group[name] = (before.All + delta, before.Proxy + (direct ? 0 : delta), before.Proxied || !direct);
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
        var parts = Format.Bytes(observedDirect + observedProxy).Split(' ');
        totalBytes.Text = parts[0];
        unit.Text = parts.ElementAtOrDefault(1) ?? "";
        directBytes.Text = Format.Bytes(observedDirect);
        proxyBytes.Text = Format.Bytes(observedProxy);
        var observed = Math.Max(1, observedDirect + (double)observedProxy);
        directShare.Width = new GridLength(observedDirect / observed, GridUnitType.Star);
        proxyShare.Width = new GridLength(observedProxy / observed, GridUnitType.Star);
    }

    private void ShowRanking()
    {
        var ranked = rankings[rank].Where(row => !proxyOnly || row.Value.Proxied)
            .Select(row => (row.Key, Size: proxyOnly ? row.Value.Proxy : row.Value.All))
            .OrderByDescending(row => row.Size).Take(5).ToArray();
        top.Children.Clear();
        if (ranked.Length == 0) top.Children.Add(Caption(proxyOnly ? L("尚未观测到代理流量。") : L("尚未观测到连接。")));
        foreach (var row in ranked)
        {
            var name = new TextBlock { Text = row.Key, FontSize = Ui.Scale(12), TextTrimming = TextTrimming.CharacterEllipsis };
            ToolTipService.SetToolTip(name, row.Key);
            var bar = new ProgressBar { Minimum = 0, Maximum = Math.Max(1, ranked[0].Size), Value = row.Size };
            AutomationProperties.SetName(bar, row.Key);
            top.Children.Add(new StackPanel { Spacing = 2, Children =
            {
                Dashboard.Line(name, Caption(Format.Bytes(row.Size))), bar
            } });
        }
    }
}
