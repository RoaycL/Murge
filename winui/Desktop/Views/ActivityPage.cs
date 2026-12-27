using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Client.Views;

internal sealed partial class ActivityPage : NativePage
{
    private readonly TextBlock network = Label("正在检查内核状态…");
    private readonly StackPanel live = new() { Spacing = 16, Visibility = Visibility.Collapsed };
    private readonly Button change;
    private readonly TextBlock rates = Label("");
    private readonly TextBlock totals = Label("", true);
    private readonly TextBlock connections = Label("");
    private readonly TextBlock top = Label("");
    private readonly TextBlock latency = Label("");
    private readonly TextBlock bandwidth = Label("");
    private readonly TextBlock services = Label("");
    private readonly TextBlock ip = Label("");
    private readonly ComboBox service = new()
    {
        ItemsSource = new[] { "全部服务", "ChatGPT", "Gemini", "Claude", "Grok", "Netflix", "Disney+", "TikTok",
            "YouTube", "GitHub", "Spotify" },
        SelectedIndex = 0, MinWidth = 132
    };
    private readonly ComboBox rank = new()
    {
        ItemsSource = new[] { "按进程", "按目标", "按出口" }, SelectedIndex = 0
    };

    private JsonElement[] active = [];
    private long timestamp, upload, download;
    private string mode = "";
    private bool switching;
    private int generation, ipRequest;
    public override bool AutoRefresh => true;

    public ActivityPage()
    {
        rates.FontSize = 23;
        rank.SelectionChanged += (_, _) => ShowRanking();
        change = ActionButton("切换出站模式", ChangeMode);
        change.Visibility = Visibility.Collapsed;
        Body.Children.Add(Card("当前网络", network, Row(Link("内核与服务", "/overview"), change,
            Link("管理配置", "/profiles"), Link("选择策略", "/policies")),
            Row(ActionButton("流量历史", ShowUsage), ActionButton("网络信息", ShowNetwork), ActionButton("排列卡片", EditCards))));
        Body.Children.Add(report);
        Body.Children.Add(live);
        AddCard("traffic", "实时流量", rates, totals, RateChart(), connections,
            Row(Link("连接详情", "/connections"), Link("进程", "/processes"), Link("设备", "/devices")));
        AddCard("top", "活跃连接流量排行", rank, top);
        var reveal = ActionButton("查询出口 IP", async () =>
        {
            var current = ++ipRequest;
            var result = await Call("runtime:get-external-ip");
            if (!IsLoaded || current != ipRequest) return;
            ip.Text = result.ValueKind == JsonValueKind.String ? result.GetString()! : "无法获取出口 IP，请检查内核与网络。";
        });
        AddCard("tools", "网络检测", Row(ActionButton("测试延迟", TestLatency), ActionButton("带宽测速", TestBandwidth),
                Link("DNS 查询", "/dns")), latency, bandwidth,
            Row(service, ActionButton("检测服务可用性", TestServices)), services, Row(reveal, ActionButton("隐藏", () =>
            {
                ipRequest++;
                ip.Text = "";
                return Task.CompletedTask;
            }), ip));
        InitializeCards();
        Unloaded += (_, _) => ip.Text = "";
    }

    internal static Button Link(string title, string route) => ActionButton(title, () =>
    {
        Navigate(route);
        return Task.CompletedTask;
    });

    internal static string? Unavailable(JsonElement kernel)
    {
        var phase = kernel.Str("phase");
        if (phase == "running") return null;
        var message = phase switch
        {
            "starting" => "正在启动内核，就绪后会自动刷新。",
            "stopping" => "正在停止内核。",
            "stopped" => "内核已停止。请前往概览启动内核。",
            "failed" => "内核启动失败。请前往概览重试或修复服务。",
            _ => "无法获取内核状态，请前往概览检查服务。"
        };
        return kernel.Str("lastError") is { Length: > 0 } error ? $"{message}\n{error}" : message;
    }

    protected override async Task LoadAsync(CancellationToken token)
    {
        if (switching) return;
        var version = ++generation;
        var kernel = await Call("kernel:get-status");
        if (token.IsCancellationRequested || version != generation) return;
        if (Unavailable(kernel) is { } message)
        {
            live.Visibility = change.Visibility = Visibility.Collapsed;
            network.Text = message;
            timestamp = 0;
            samples.Clear();
            Plot();
            active = [];
            ipRequest++;
            ip.Text = latency.Text = bandwidth.Text = services.Text = "";
            return;
        }
        if (timestamp == 0) network.Text = "内核正在运行，正在读取网络状态…";
        var summary = await Call("runtime:get-summary");
        var config = await Call("mihomo:get-config");
        var snapshot = await Call("mihomo:get-connections");
        if (token.IsCancellationRequested || version != generation) return;
        live.Visibility = change.Visibility = Visibility.Visible;
        mode = config.Str("mode");
        var label = mode switch { "rule" => "规则", "global" => "全局", "direct" => "直连", _ => "模式未知" };
        network.Text = $"{summary.Str("networkName", "未识别网络")}   ·   {summary.Str("profileName")}   ·   {label}";
        var now = Stopwatch.GetTimestamp();
        var seconds = Stopwatch.GetElapsedTime(timestamp, now).TotalSeconds;
        string Speed(long current, long previous) => timestamp == 0 || seconds <= 0 || current < previous
            ? "—" : Format.Bytes((long)((current - previous) / seconds)) + "/s";
        var up = snapshot.Int("uploadTotal");
        var down = snapshot.Int("downloadTotal");
        if (timestamp != 0 && seconds is > 0 and < 15 && up >= upload && down >= download)
            samples.Enqueue(((up - upload) / seconds, (down - download) / seconds));
        else samples.Clear();
        if (samples.Count > 60) samples.Dequeue();
        Plot();
        rates.Text = $"↑ {Speed(up, upload)}      ↓ {Speed(down, download)}";
        totals.Text = $"累计上传 {Format.Bytes(up)}    下载 {Format.Bytes(down)}    内核内存 {Format.Bytes(snapshot.Int("memory"))}";
        (timestamp, upload, download) = (now, up, down);
        active = snapshot.Get("connections").Rows().ToArray();
        TrafficHistory.Observe(active);
        var direct = active.Count(row => ExitOf(row) == "DIRECT");
        connections.Text = $"{active.Length} 条活跃连接   ·   其中 {direct} 条直连";
        ShowRanking();
        await RefreshCards(token);
    }

    private static string ExitOf(JsonElement row) =>
        row.Get("chains").Rows().FirstOrDefault() is { ValueKind: JsonValueKind.String } first ? first.GetString()! : "未知出口";

    private void ShowRanking()
    {
        var rows = active.GroupBy(row =>
        {
            var m = row.Get("metadata");
            return rank.SelectedIndex switch
            {
                1 => m.Str("host") is { Length: > 0 } host ? host : m.Str("destinationIP", "未知目标"),
                2 => ExitOf(row),
                _ => m.Str("process") is { Length: > 0 } process ? process : "未知进程"
            };
        }).Select(g => (g.Key, Size: g.Sum(item => item.Int("upload") + item.Int("download"))))
            .OrderByDescending(g => g.Size).Take(5);
        top.Text = active.Length == 0 ? "当前没有活跃连接。" :
            string.Join("\n", rows.Select(g => $"{Format.Bytes(g.Size)}     {g.Key}"));
    }

    private async Task ChangeMode()
    {
        string[] modes = ["rule", "global", "direct"];
        var selection = new ComboBox { ItemsSource = new[] { "规则", "全局", "直连" }, SelectedIndex = Array.IndexOf(modes, mode) };
        var form = Stack(selection, Label("只更改当前内核的出站模式。切换时将断开现有连接。", true));
        if (await Dialog("切换出站模式", form, "切换").ShowAsync() != ContentDialogResult.Primary) return;
        if (selection.SelectedIndex < 0) throw new InvalidOperationException("请先选择出站模式。");
        var requested = modes[selection.SelectedIndex];
        if (mode == requested) return;
        switching = true;
        generation++;
        try
        {
            await Call("mihomo:patch-config", new { mode = requested });
            var config = await Call("mihomo:get-config");
            if (config.Str("mode") != requested) throw new InvalidOperationException("内核未应用所选模式，请刷新确认。");
        }
        finally { switching = false; }
        if (IsLoaded) await Ui.Window.RefreshAsync();
    }

    private async Task TestLatency()
    {
        latency.Text = "";
        var result = await Call("mihomo:internet-latency");
        string Ms(string key) => result.Get(key) is { ValueKind: JsonValueKind.Number } value ? $"{value} ms" : "无法测量";
        latency.Text = $"网关 {Ms("gatewayMs")}   DNS {Ms("dnsMs")}   直连 {Ms("directMs")}\n" +
            $"代理 {Ms("proxyMs")}   {result.Str("proxyNode")}";
    }

    private async Task TestBandwidth()
    {
        if (!await Confirm("带宽测速", "将通过当前策略下载最多 50 MB、上传最多 20 MB，确定继续吗？")) return;
        bandwidth.Text = "";
        var result = await Call("network:bandwidth-test");
        string Rate(string key) => result.Get(key) is { ValueKind: JsonValueKind.Number } value ? $"{value} Mbps" : "无法测量";
        bandwidth.Text = $"下载 {Rate("downMbps")}   上传 {Rate("upMbps")}";
    }

    private async Task TestServices()
    {
        var selected = service.SelectedItem as string;
        services.Text = "";
        var result = service.SelectedIndex == 0 ? await Call("network:unlock-test-all")
            : await Call("network:unlock-test-one", selected);
        if (!IsLoaded) return;
        services.Text = string.Join("\n", result.Rows().Select(service =>
        {
            var state = service.Str("status") switch { "supported" => "可用", "unsupported" => "不可用", _ => "未能确认" };
            return $"{service.Str("name")}   {state}   {service.Str("region")}";
        }));
    }
}
