using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Client.Views;

// Update existing cells so a live refresh preserves the scrolled position and focus.
internal sealed class DeviceDetails
{
    private readonly TextBlock up = Metric(), down = Metric(), active = Metric(), total = Metric();
    private readonly TextBlock address = Value(), kind = Value(), inbound = Value(), processes = Value();
    private readonly TextBlock top = Value(), first = Value();
    private readonly StackPanel windows = new() { Spacing = 6 };
    private readonly List<TextBlock> byteValues = [];
    private readonly TextBlock connections = Label("");
    internal StackPanel View { get; }

    internal DeviceDetails()
    {
        var note = SettingsLayout.Hint(L("\n仅包含本次运行中打开活动、进程或设备页时观测到的流量。").Trim());
        connections.FontSize = Ui.Scale(12);
        View = Stack(
            Section(L("带宽"), "UploadBrush", Dashboard.Columns(
                MetricCell(L("上传"), up), MetricCell(L("下载"), down))),
            Section(L("连接"), "SectionBrush", Dashboard.Columns(
                MetricCell(L("活动"), active), MetricCell(L("总计"), total))),
            Section(L("详情"), "AccentTextFillColorPrimaryBrush",
                Field(L("IP 地址"), address), Field(L("类型"), kind), Field(L("入站"), inbound),
                Field(L("进程"), processes), Field(L("最高流量主机名"), top), Field(L("首次出现"), first)),
            Section(L("流量"), "SystemFillColorCautionBrush", windows, note),
            Section(L("活动连接"), "TextFillColorPrimaryBrush", connections));
        View.Spacing = 18;
        AutomationProperties.SetAutomationId(View, "DeviceDetails");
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

    internal void Update(ActiveConnections.Group group)
    {
        var stats = Ui.Window.Activity.Traffic.Device(group.Name);
        up.Text = stats?.Up ?? "—";
        down.Text = stats?.Down ?? "—";
        active.Text = group.Items.Length.ToString("N0");
        total.Text = Math.Max(group.Items.Length, stats?.Connections ?? 0).ToString("N0");
        address.Text = group.Name.Length > 0 ? group.Name : "—";
        kind.Text = group.Items.Length > 0 ? group.Subtitle : "—";
        first.Text = LocalForms.Time(stats?.FirstSeen ?? 0);
        top.Text = stats?.TopHost ?? "—";
        var metadata = group.Items.Select(c => c.Get("metadata")).ToArray();
        var types = metadata.Select(m => m.Str("type")).Where(t => t.Length > 0)
            .GroupBy(t => t).OrderByDescending(g => g.Count()).Select(g => $"{g.Key} {g.Count()}");
        inbound.Text = string.Join(" · ", types.DefaultIfEmpty("—"));
        var names = metadata.Select(m => m.Str("process").Trim()).Where(n => n.Length > 0).Distinct().ToArray();
        processes.Text = names.Length == 0 ? "—" :
            $"{names.Length} · {string.Join(", ", names.Take(3))}{(names.Length > 3 ? "…" : "")}";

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
            var process = meta.Str("process") is { Length: > 0 } name ? name : L("未知进程");
            var host = TrafficHistory.Host(meta) is { Length: > 0 } target ? target : L("未知目标");
            return $"{process} → {host}\n↑ {Format.Bytes(c.Int("upload"))}   ↓ {Format.Bytes(c.Int("download"))}";
        }));
    }
}
