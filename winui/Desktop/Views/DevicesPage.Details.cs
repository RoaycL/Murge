using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Client.Views;

// Update existing cells so a live refresh preserves the scrolled position and focus.
internal sealed class GroupDetails
{
    private readonly bool byProcess;
    private readonly TextBlock up = Metric(), down = Metric(), active = Metric(), total = Metric();
    private readonly TextBlock identity = Value(), description = Value(), inbound = Value(), peers = Value();
    private readonly TextBlock? network, historyId;
    private readonly TextBlock top = Value(), first = Value();
    private readonly StackPanel windows = new() { Spacing = 6 };
    private readonly List<TextBlock> byteValues = [];
    private readonly TextBlock connections = Label("");
    internal StackPanel View { get; }

    internal GroupDetails(bool byProcess)
    {
        this.byProcess = byProcess;
        var note = SettingsLayout.Hint(L("\n仅包含本次运行中打开活动、进程或设备页时观测到的流量。").Trim());
        connections.FontSize = Ui.Scale(12);
        AutomationProperties.SetAutomationId(connections, "GroupConnections");
        var fields = Section(L("详情"), "AccentTextFillColorPrimaryBrush",
            Field(byProcess ? L("进程名称") : L("IP 地址"), identity),
            Field(byProcess ? L("路径") : L("类型"), description));
        if (byProcess) fields.Children.Add(Field(L("网络"), network = Value()));
        else fields.Children.Add(Field(L("流量历史标识"), historyId = Value()));
        fields.Children.Add(Field(L("入站"), inbound));
        fields.Children.Add(Field(byProcess ? L("来源地址") : L("进程"), peers));
        fields.Children.Add(Field(L("最高流量主机名"), top));
        fields.Children.Add(Field(L("首次出现"), first));
        View = Stack(
            Section(L("带宽"), "UploadBrush", Dashboard.Columns(
                MetricCell(L("上传"), up), MetricCell(L("下载"), down))),
            Section(L("连接"), "SectionBrush", Dashboard.Columns(
                MetricCell(L("活动"), active), MetricCell(L("总计"), total))),
            fields,
            Section(L("流量"), "SystemFillColorCautionBrush", windows, note),
            Section(L("活动连接"), "TextFillColorPrimaryBrush", connections));
        View.Spacing = 18;
        AutomationProperties.SetAutomationId(View, byProcess ? "ProcessDetails" : "DeviceDetails");
    }

    private static StackPanel Section(string title, string color, params UIElement[] elements)
    {
        var heading = Dashboard.Heading(title);
        heading.FontSize = Ui.Scale(12);
        heading.Foreground = (Brush)Application.Current.Resources[color];
        var group = Stack(heading, SettingsLayout.Divider());
        group.Spacing = 6;
        foreach (var element in elements) group.Children.Add(element);
        return group;
    }

    private static TextBlock Metric() => new()
    {
        FontWeight = Microsoft.UI.Text.FontWeights.Bold, FontSize = Ui.Scale(19),
        TextWrapping = TextWrapping.Wrap
    };

    private static StackPanel MetricCell(string title, TextBlock value) =>
        new() { Spacing = 2, Children = { SettingsLayout.Hint(title), value } };

    private static TextBlock Value() => new()
    {
        TextAlignment = TextAlignment.Right, TextWrapping = TextWrapping.Wrap,
        FontSize = Ui.Scale(12), IsTextSelectionEnabled = true
    };

    private static Grid Field(string title, TextBlock value)
    {
        // Only the caption has an intrinsic width. Let long IPv6 addresses and hostnames wrap.
        var line = new Grid { ColumnSpacing = 12 };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.ColumnDefinitions.Add(new ColumnDefinition());
        line.Children.Add(SettingsLayout.Hint(title));
        Grid.SetColumn(value, 1);
        line.Children.Add(value);
        return line;
    }

    private static string Counts(IEnumerable<string> names) => string.Join(" · ", names
        .Where(n => n.Length > 0).GroupBy(n => n).OrderByDescending(g => g.Count())
        .Select(g => $"{g.Key} {g.Count()}").DefaultIfEmpty("—"));

    // Matches usage::device_key. Only a short digest, never the source IP,
    // is persisted with connection totals.
    internal static string HistoryId(string address)
    {
        if (!System.Net.IPAddress.TryParse(address, out var ip)) return "—";
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (System.Net.IPAddress.IsLoopback(ip)) return L("本机 · 回环地址");
        var bytes = ip.GetAddressBytes();
        if (ip.IsIPv6Multicast || bytes is [>= 224 and <= 239, _, _, _] || bytes.All(b => b == 0)) return "—";
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes), 0, 8);
    }

    internal void Update(ActiveConnections.Group group, TrafficHistory.GroupStats? stats)
    {
        up.Text = stats?.Up ?? "—";
        down.Text = stats?.Down ?? "—";
        active.Text = group.Items.Length.ToString("N0");
        total.Text = stats == null ? "—" : Math.Max(group.Items.Length, stats.Connections).ToString("N0");
        if (historyId != null && identity.Text != group.Name) historyId.Text = HistoryId(group.Name);
        identity.Text = group.Name.Length > 0 ? group.Name : "—";
        description.Text = byProcess ? (group.Path.Length > 0 ? group.Path : "—")
            : group.Items.Length > 0 ? group.Subtitle : "—";
        first.Text = LocalForms.Time(stats?.FirstSeen ?? 0);
        top.Text = stats?.TopHost ?? "—";
        var metadata = group.Items.Select(c => c.Get("metadata")).ToArray();
        inbound.Text = Counts(metadata.Select(m => m.Str("type")));
        if (network != null) network.Text = Counts(metadata.Select(m => m.Str("network").ToUpperInvariant()));
        var names = metadata.Select(m => m.Str(byProcess ? "sourceIP" : "process").Trim())
            .Where(n => n.Length > 0).Distinct().ToArray();
        peers.Text = names.Length == 0 ? "—" : byProcess ? string.Join(", ", names)
            : $"{names.Length} · {string.Join(", ", names.Take(3))}{(names.Length > 3 ? "…" : "")}";

        windows.Visibility = stats == null ? Visibility.Collapsed : Visibility.Visible;
        if (stats != null)
        {
            for (int i = 0; i < stats.Traffic.Length; i++)
            {
                var (label, bytes) = stats.Traffic[i];
                if (i == byteValues.Count)
                {
                    byteValues.Add(Value());
                    windows.Children.Add(Field(label, byteValues[i]));
                }
                byteValues[i].Text = bytes;
            }
        }
        connections.Text = group.Items.Length == 0 ? L("当前没有活动连接") : string.Join("\n\n", group.Items.Select((c, i) =>
        {
            var meta = metadata[i];
            var host = TrafficHistory.Host(meta) is { Length: > 0 } target ? target : L("未知目标");
            var bytes = $"↑ {Format.Bytes(c.Int("upload"))}   ↓ {Format.Bytes(c.Int("download"))}";
            if (byProcess)
            {
                // The controller supplies the final outbound first.
                var chain = LocalForms.Strings(c.Get("chains")).Where(hop => hop.Length > 0).Reverse();
                return $"{host}\n{string.Join(" → ", chain.DefaultIfEmpty(L("链路未知")))} · {bytes}";
            }
            var process = meta.Str("process") is { Length: > 0 } name ? name : L("未知进程");
            return $"{process} → {host}\n{bytes}";
        }));
    }
}
