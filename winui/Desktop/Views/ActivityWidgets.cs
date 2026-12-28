using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Client.Views;

// Optional cards share the dashboard samples. A hidden card must not trigger its own IPC or network requests.
internal sealed partial class ActivityPage
{
    private readonly TextBlock downMbps = Dashboard.Heading("↓ —"), upMbps = Dashboard.Heading("↑ —");
    private readonly TextBlock gatewayIp = Caption("—"), localIp = Caption("—"), geography = Caption("");
    private readonly TextBlock dnsAverage = Dashboard.Heading("—"), dnsPeak = Caption("—");
    private readonly Queue<double> dnsSamples = new();
    private readonly Grid dnsGraph = new() { Height = 30, ColumnSpacing = 1 };
    private readonly TextBlock widgetDown = Dashboard.Heading("—"), widgetUp = Dashboard.Heading("—");
    private readonly Grid mirror = new() { Height = 120, ColumnSpacing = 2, RowSpacing = 2 };
    private readonly TextBlock mirrorPeak = Caption("");
    private readonly ContentControl usageWidget = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly RankDisplay rankWidget = new();
    private int usagePeriod, widgetRank = 1;
    private bool descendingDelay;
    private (string Name, long Delay)[] nodeDelays = [];

    private static TextBlock CopyValue(TextBlock source)
    {
        var value = Dashboard.Heading(source.Text);
        value.TextWrapping = TextWrapping.NoWrap;
        value.TextTrimming = TextTrimming.CharacterEllipsis;
        source.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => value.Text = source.Text);
        return value;
    }

    private void BuildWidgets()
    {
        static Button Small(string title, Func<Task> action, string? glyph = null)
        {
            var button = Dashboard.Quiet(title, action, glyph);
            button.MinWidth = 0;
            button.MinHeight = 24;
            button.Padding = new Thickness(3, 0, 3, 0);
            return button;
        }

        mirror.RowDefinitions.Add(new RowDefinition());
        mirror.RowDefinitions.Add(new RowDefinition());
        widgetDown.Foreground = Color("DownloadBrush");
        widgetUp.Foreground = Color("UploadBrush");
        AddCard("activity", L("活动"), Small(L("查看连接"), () => Go("/connections"), "\uE76C"),
            Dashboard.Columns(Stack(Caption("↓ " + L("下载")), widgetDown), Stack(Caption("↑ " + L("上传")), widgetUp)),
            mirror, Dashboard.Line(Caption("−60 s"), mirrorPeak), Breakdown(
                Stack(Caption(L("进程")), CopyValue(processes)),
                Stack(Caption(L("流量")), Dashboard.Line(CopyValue(totalBytes), CopyValue(unit))),
                Stack(Caption(L("连接")), CopyValue(connections))));

        AddCard("network", L("网络"), Small(L("重新测速"), RefreshLatency, "\uE72C"),
            Breakdown(Stack(Caption(L("设备")), CopyValue(networkName)),
                Stack(Caption(L("网关")), CopyValue(gateway)), Stack(Caption(L("直连延迟")), CopyValue(directLatency))),
            Dashboard.Line(localIp, gatewayIp));

        AddCard("dns", "DNS", Row(Small(L("DNS 查询"), () => Go("/dns"), "\uE76C"),
            Small(L("清除 DNS 缓存"), async () =>
            {
                await Call("mihomo:flush-dns-cache");
                dnsSamples.Clear();
                DrawDns();
                await Notice(L("清除完成"), L("内核 DNS 缓存已清除。"));
            }, "\uE74D")),
            Caption(L("平均延迟")), dnsAverage, dnsGraph, dnsPeak);

        AddCard("bandwidth", L("带宽"), Small(L("带宽测速"), TestBandwidth, "\uE72C"), downMbps, upMbps);
        downMbps.Foreground = Color("DownloadBrush");
        upMbps.Foreground = Color("UploadBrush");

        var showIp = Small(L("外部 IP"), ToggleIp);
        showIp.Content = CopyValue(external);
        showIp.HorizontalAlignment = HorizontalAlignment.Left;
        AutomationProperties.SetName(showIp, L("外部 IP"));
        AddCard("externalIp", L("外部 IP"), Row(Small(L("网络信息"), ShowNetwork, "\uE76C"),
            Small(L("查询出口 IP"), async () =>
            {
                ClearIp();
                var current = ipRequest;
                var result = await Call("network-metadata:resolve", true);
                if (current != ipRequest || !IsLoaded) return;
                RememberIp(result);
            }, "\uE72C")), showIp, geography);

        AddCard("usage", L("流量用量"), Small(L("查看历史"), ShowUsage), usageWidget);
        var by = Segments([L("域名"), L("策略")], i => { widgetRank = i + 1; ShowRanking(); });
        by.Width = Ui.Scale(112);
        AddCard("ranking", L("流量排名"), by, rankWidget.Panel, Small(L("查看连接"), () => Go("/connections")));

        var sort = Small(L("优先显示较高延迟"), () =>
        {
            descendingDelay = !descendingDelay;
            ShowNodeDelays();
            return Task.CompletedTask;
        }, "\uE8CB");
        sort.Click += (_, _) =>
        {
            var hint = descendingDelay ? L("优先显示较低延迟") : L("优先显示较高延迟");
            AutomationProperties.SetName(sort, hint);
            ToolTipService.SetToolTip(sort, hint);
        };
        AddCard("delays", L("节点延迟"), Row(Small(L("前往策略"), () => Go("/policies"), "\uE76C"), sort),
            Caption(L("按最近一次测速结果排序")), delays);
    }

    private void ShowNodeDelays()
    {
        var visible = descendingDelay ? nodeDelays.Reverse() : nodeDelays.AsEnumerable();
        delays.Text = nodeDelays.Length == 0 ? L("暂无有效延迟记录，可在策略页测速。")
            : string.Join("\n", visible.Take(8).Select(row => $"{row.Delay} ms    {row.Name}"));
    }

    private void RememberIp(JsonElement result)
    {
        ClearIp();
        if (result.Str("phase") == "error") throw new InvalidOperationException(result.Str("error", L("查询失败")));
        var metadata = result.Get("metadata");
        if (metadata.Str("ip") is not { Length: > 0 } address) return;
        externalIp = address;
        external.Text = Mask(address);
        geography.Text = string.Join("  ", new[] { address.Contains(':') ? "IPv6" : "IPv4", metadata.Str("country"),
            metadata.Str("city"), metadata.Str("asn") }.Where(value => value.Length > 0));
    }

    private void ResetWidgetSamples()
    {
        policyIcons.Clear();
        nextIconRead = 0;
        networkReset?.Invoke();
        dnsSamples.Clear();
        DrawDns();
        gatewayIp.Text = localIp.Text = "—";
        downMbps.Text = "↓ —";
        upMbps.Text = "↑ —";
        bandwidth.Text = services.Text = "";
        refreshed = 0;
    }

    private void DrawDns()
    {
        if (!order.Contains("dns") && previewId != "dns") return;
        dnsAverage.Text = dnsSamples.Count == 0 ? "—" : $"{dnsSamples.Average():0} ms";
        dnsPeak.Text = dnsSamples.Count == 0 ? "—" : $"{L("最大")} {dnsSamples.Max():0} ms";
        DrawBars(dnsGraph, dnsSamples.ToArray(), []);
    }

    // Reuse the visual elements on each timer tick. Download grows up from the centre line and upload grows down.
    private static void DrawBars(Grid graph, double[] down, double[] up)
    {
        var peak = Math.Max(1, Math.Max(down.DefaultIfEmpty().Max(), up.DefaultIfEmpty().Max()));
        var two = graph.RowDefinitions.Count == 2;
        var height = two ? (graph.Height - graph.RowSpacing) / 2 : graph.Height;
        int count = 30;
        for (int i = 0; i < count; ++i)
        {
            if (graph.ColumnDefinitions.Count <= i) graph.ColumnDefinitions.Add(new ColumnDefinition());
            for (int row = 0; row < (two ? 2 : 1); ++row)
            {
                var index = i * (two ? 2 : 1) + row;
                if (index == graph.Children.Count)
                {
                    var bar = new Border { Background = Color(row == 0 ? "DownloadBrush" : "UploadBrush"),
                        VerticalAlignment = row == 0 ? VerticalAlignment.Bottom : VerticalAlignment.Top, CornerRadius = new CornerRadius(2) };
                    Grid.SetRow(bar, row);
                    Grid.SetColumn(bar, i);
                    graph.Children.Add(bar);
                }
                var series = row == 0 ? down : up;
                var from = i - count + series.Length;
                ((Border)graph.Children[index]).Height = from < 0 ? 0 : Math.Max(1, series[from] / peak * height);
            }
        }
    }

    private void UpdateWidgets(string up, string down)
    {
        if (previewId == "top") ShowRanking(top, rank, proxyOnly, 5);
        if (previewId == "ranking") ShowRanking(rankWidget, widgetRank, false, 8);
        if (order.Contains("activity") || previewId == "activity")
        {
            widgetDown.Text = down;
            widgetUp.Text = up;
            var recent = RecentSpeeds(30);
            DrawBars(mirror, recent.Select(row => row.Down).ToArray(), recent.Select(row => row.Up).ToArray());
            var peak = recent.Select(row => Math.Max(row.Up, row.Down)).DefaultIfEmpty().Max();
            mirrorPeak.Text = LF($"峰值 {Format.Bytes((long)peak)}/s");
        }
    }

    private async Task ReadWidgets(CancellationToken token, Func<string, bool> visible)
    {
        if (visible("network"))
        {
            try
            {
                var addresses = await Call("app:list-local-addresses");
                token.ThrowIfCancellationRequested();
                string prefix = gatewayIp.Text[..(gatewayIp.Text.LastIndexOf('.') + 1)];
                localIp.Text = addresses.Rows().OrderByDescending(a => prefix.Length != 0 && a.Str("address").StartsWith(prefix, StringComparison.Ordinal))
                    .ThenByDescending(a => a.Bool("lan")).FirstOrDefault().Str("address", "—");
            }
            catch (CoreException) when (!token.IsCancellationRequested) { localIp.Text = "—"; }
        }
        if (visible("usage"))
        {
            try
            {
                var today = DateTime.Today;
                var month = today.AddDays(1 - today.Day);
                var since = new DateTimeOffset(month.AddMonths(-1)).ToUnixTimeMilliseconds() - 3_600_000;
                var hourly = await Call("usage-history:hourly", since);
                token.ThrowIfCancellationRequested();
                if (usageWidget.Content is not StackPanel prior || prior.Children[0] is not ComboBox { IsDropDownOpen: true })
                    usageWidget.Content = CalendarUsage(hourly, today, month, usagePeriod, i => usagePeriod = i);
            }
            catch (Exception error) when (!token.IsCancellationRequested) { usageWidget.Content = Label(error.Message); }
        }
    }

    private static string CardDescription(string id) => id switch
    {
        "activity" => L("实时上下行速度与一分钟曲线、峰值，以及进程、流量和连接数。"),
        "bandwidth" => L("点刷新时经当前策略测一次下载和上传带宽。"),
        "connections" => L("当前连接数，以及进程、设备和域名的数量。"),
        "dns" => L("DNS 查询的平均耗时，可一键清空 DNS 缓存。"),
        "download" => L("实时下载速度和最近的曲线。"),
        "events" => L("最近的应用事件（启动、TUN、配置、更新等），可只看警告和错误。"),
        "externalIp" => L("出口 IP 地址、所在城市和网络运营商。"),
        "latency" => L("路由器、DNS 和当前策略的延迟，一分钟测一次。"),
        "network" => L("当前网络，本机 → 路由器 → 互联网的延迟，以及本机和路由器地址。"),
        "delays" => L("各节点最近一次测得的延迟，按快慢排序。"),
        "ranking" => L("打开活动页以来流量最多的域名或策略。"),
        "total" => L("打开活动页以来观测到的总流量，以及直连和代理的占比。"),
        "top" => L("最近一分钟的流量柱状图，按进程、域名或策略排行。"),
        "upload" => L("实时上传速度和最近的曲线。"),
        "usage" => L("今天、本月、上月的流量用量，区分代理和直连，带图表。"),
        "tools" => L("检测带宽、服务可用性和出口 IP。"),
        _ => ""
    };
}
