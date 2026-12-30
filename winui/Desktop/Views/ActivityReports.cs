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

    // Older usage files can include fractional bytes from integrating sampled rates.
    private static long RecordedBytes(JsonElement row, string key)
    {
        var value = row.Get(key);
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out var bytes)
            || bytes < 0 || bytes > long.MaxValue)
            throw new InvalidOperationException(LF($"流量记录的 {key} 字段无效，请检查本地用量记录。"));
        return (long)decimal.Round(bytes, MidpointRounding.AwayFromZero);
    }

    private readonly SplitView drawer = new();
    private readonly ScrollViewer details = new() { HorizontalScrollMode = ScrollMode.Disabled,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

    internal SplitView ReportDrawer => drawer;
    private readonly Border reportHeader = new();
    private Control? reportOrigin;

    private void SetupReports()
    {
        details.Content = report;
        var layout = new Grid
        {
            RowSpacing = 18, RowDefinitions = { new() { Height = GridLength.Auto }, new() },
            Children = { reportHeader, details }
        };
        Grid.SetRow(details, 1);
        drawer.Pane = new Border
        {
            Style = StyleFor("PanelCard"), Padding = new Thickness(20, 28, 12, 20),
            Margin = new Thickness(0, 12, 12, 12),
            TabFocusNavigation = Microsoft.UI.Xaml.Input.KeyboardNavigationMode.Cycle, Child = layout
        };
        ConfigureDrawer(drawer);
        drawer.PaneClosed += (_, _) => { if (!drawer.IsPaneOpen) DismissReport(); };
        Unloaded += (_, _) => DismissReport();
    }

    private void DismissReport()
    {
        ++reportId;
        drawer.IsPaneOpen = false;
        Ui.Window.Overlays.Children.Remove(drawer);
        reportHeader.Child = null;
        report.Children.Clear();
        if (IsLoaded && reportOrigin is { IsLoaded: true }) reportOrigin.Focus(FocusState.Programmatic);
        reportOrigin = null;
    }

    private void OpenReport(string title, params UIElement[] controls) => OpenReport(title, controls, null);

    private void OpenReport(string title, UIElement[] controls, FrameworkElement? headerAction)
    {
        if (!drawer.IsPaneOpen && XamlRoot != null)
            reportOrigin = Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(XamlRoot) as Control;
        var close = Dashboard.Quiet(L("收起"), () =>
        {
            drawer.IsPaneOpen = false;
            return Task.CompletedTask;
        }, "\uE711");
        AutomationProperties.SetAutomationId(close, "DrawerDismiss");
        close.Content = AppIcons.Create("PanelRightClose", 18);
        StyleDismiss(close);
        var heading = Dashboard.Heading(title);
        heading.FontSize = Ui.Scale(20);
        heading.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
        var line = Dashboard.Line(heading, headerAction == null ? close : Row(headerAction, close));
        line.Margin = new Thickness(0, 0, 8, 0);
        reportHeader.Child = line;
        report.Children.Clear();
        report.Visibility = Visibility.Visible;
        report.Spacing = 14;
        report.Padding = new Thickness(0, 0, 8, 0);
        close.Loaded += (_, _) => close.Focus(FocusState.Programmatic);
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
}
