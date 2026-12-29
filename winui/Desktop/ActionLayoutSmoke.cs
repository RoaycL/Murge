using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace Client;

public sealed partial class MainWindow
{
    // Check the actual child slots. The row itself can be correctly positioned
    // while its last child is painted over the next section.
    private static void CheckButtonRows(FrameworkElement root, string route)
    {
        foreach (var row in Descendants<ButtonRow>(root).Where(r => r.IsLoaded && r.ActualHeight > 0 && r.ActualWidth > 0))
        {
            var slots = row.Children.OfType<FrameworkElement>().Where(c => c.Visibility == Visibility.Visible)
                .Select(LayoutInformation.GetLayoutSlot).Where(s => s.Width > 0 && s.Height > 0).ToArray();
            if (slots.Any(s => s.X < -1 || s.Y < -1 || s.Right > row.ActualWidth + 1 || s.Bottom > row.ActualHeight + 1) ||
                row.Trailing && slots.GroupBy(s => s.Top).Any(line => Math.Abs(line.Max(s => s.Right) - row.ActualWidth) > 1))
                throw new InvalidOperationException($"{route} toolbar {row.ActualWidth} × {row.ActualHeight} has misplaced controls: {string.Join(" / ", slots)}.");
        }

        // The slots can line up while the controls inside them do not. Compare
        // the input baselines (headers excluded) or centers of headerless controls.
        void Aligned(FrameworkElement a, FrameworkElement b, string name, double fraction = 1)
        {
            double Y(FrameworkElement field) => field.TransformToVisual(root).TransformPoint(new(0, field.ActualHeight * fraction)).Y;
            if (a.ActualWidth <= 0 || b.ActualWidth <= 0 || Math.Abs(Y(a) - Y(b)) > 2)
                throw new InvalidOperationException($"{route} {name} misaligned at {Y(a)} and {Y(b)}.");
        }

        if (route == "general")
        {
            // The local restore and WebDAV forms both say "Backup passphrase" in English.
            var password = Descendants<PasswordBox>(root).Single(p => AutomationProperties.GetAutomationId(p) == "WebDavPassword");
            var key = Descendants<PasswordBox>(root).Single(p => AutomationProperties.GetAutomationId(p) == "WebDavPassphrase");
            var schedule = Descendants<CheckBox>(root).Single(c => c.Content as string == L("定时备份"));
            var interval = Descendants<ComboBox>(root).Single(c => c.Header as string == L("备份间隔"));
            Aligned(password, key, "WebDAV credentials");
            Aligned(schedule, interval, "WebDAV schedule");
        }
        if (route == "kernel-settings" && Descendants<ComboBox>(root).SingleOrDefault(c =>
            AutomationProperties.GetName(c) == L("内核通道") && c.ActualWidth > 0) is { } channel)
        {
            var change = Descendants<Button>(root).Single(b => b.Content as string == L("切换通道"));
            Aligned(channel, change, "channel selector", .5);
        }
        if (route == "resources")
        {
            var mode = Descendants<ToggleSwitch>(root).Single(t => AutomationProperties.GetName(t) == L("使用 GeoData 数据格式"));
            var loader = Descendants<ComboBox>(root).Single(c => c.Header is TextBlock h && h.Text == L("加载方式"));
            if (Grid.GetRow(loader) == 0) Aligned(mode, loader, "GeoData controls");
        }
    }

    private async Task CheckFormFooterAsync(NativePage page, string screenshot)
    {
        var geo = page is Views.ResourcesPage;
        var bars = Descendants<ButtonRow>(page).Where(row => row.Children.OfType<Button>()
            .Any(b => b.Content as string == L(geo ? "预览 YAML" : "预览配置"))).ToArray();
        int expected = page is Views.NetworkPage or Views.DnsSnifferPage ? 2 : 1;
        if (bars.Length != expected)
            throw new InvalidOperationException($"Expected {expected} save bars on {screenshot}, found {bars.Length}.");
        var scroll = (ScrollViewer)page.Content;
        ToggleSwitch? edited = null;
        if (geo)
        {
            // Revealing the unsaved label and reset action must not displace Save.
            var save = bars[0].Children.OfType<Button>().Last();
            var original = save.TransformToVisual(page).TransformPoint(new(0, 0)).X;
            edited = Descendants<ToggleSwitch>(page).Single(t => AutomationProperties.GetAutomationId(t) == "GeodataEnabled");
            edited.IsOn = !edited.IsOn;
            Surface.UpdateLayout();
            if (!save.IsEnabled || Math.Abs(original - save.TransformToVisual(page).TransformPoint(new(0, 0)).X) > 1)
                throw new InvalidOperationException("The unsaved marker displaced or disabled the geodata save action.");
        }
        foreach (var row in bars)
        {
            var buttons = row.Children.OfType<Button>().ToArray();
            var last = buttons[^1];
            var pos = last.TransformToVisual(page).TransformPoint(new(last.ActualWidth, 0));
            if (!row.Trailing || last.Content as string != L(geo ? "保存" : "保存设置") ||
                Math.Abs(pos.X - (page.ActualWidth - 12)) > 2 ||
                Math.Abs(buttons[^2].TransformToVisual(last).TransformPoint(new(0, 0)).Y) > 2)
                throw new InvalidOperationException($"{screenshot} preview/save are not aligned at the trailing edge: {pos}, width={page.ActualWidth}.");
        }
        var target = page is Views.NetworkPage ? bars[0] : bars[^1];
        var offset = target.TransformToVisual(scroll).TransformPoint(new(0, 0)).Y + scroll.VerticalOffset;
        var top = Math.Clamp(offset - scroll.ViewportHeight * (page is Views.NetworkPage ? .4 : .85), 0, scroll.ScrollableHeight);
        scroll.ChangeView(null, top, null, true);
        await WaitForViewAsync(() => Math.Abs(scroll.VerticalOffset - top) < 2, $"Could not reach {screenshot} actions.");
        await CaptureAsync(Smoke.ScreenshotPath(screenshot + "-actions"));
        if (edited != null) edited.IsOn = !edited.IsOn;
        scroll.ChangeView(null, 0, null, true);
        await WaitForViewAsync(() => scroll.VerticalOffset < 1, "Form did not return to the top.");
    }

    private async Task CheckGroupDrawerAsync(Page page, string suffix)
    {
        bool device = page is Views.DevicesPage;
        var kind = device ? "devices" : "processes";
        if (device && suffix.Length == 0)
        {
            var addresses = new HashSet<string> { "192.168.1.2" };
            foreach (var (ip, tun, own, expected) in new[]
            {
                ("::ffff:127.0.0.1", false, true, "本机 · 回环地址"), ("198.19.1.1", false, true, "本机 · TUN"),
                ("192.168.1.2", false, true, "本机"), ("172.31.2.7", true, false, "局域网设备 · 网关"),
                ("fd00::3", false, false, "局域网设备 · 代理"), ("172.32.0.1", false, false, "其他地址")
            })
                if (Views.DevicesPage.Classify(ip, addresses, tun) != (own, L(expected)))
                    throw new InvalidOperationException($"Incorrect source classification for {ip}.");
        }
        var list = Descendants<ListView>(page).Single(v => AutomationProperties.GetAutomationId(v) == (device ? "DeviceList" : "ProcessList"));
        var drawer = Overlays.Children.OfType<SplitView>().Single();
        if (list.Items.Count == 0) throw new InvalidOperationException($"No {kind} for the live loopback connections.");
        list.SelectedIndex = 0;
        string detailId = device ? "DeviceDetails" : "ProcessDetails";
        await WaitForViewAsync(() => drawer.IsPaneOpen && drawer.Pane is Border { IsLoaded: true, ActualWidth: > 0 } &&
            Descendants<StackPanel>(drawer.Pane).Any(p => AutomationProperties.GetAutomationId(p) == detailId &&
                p.ActualHeight > 0), $"{kind} details did not open.");
        var action = Descendants<Button>(drawer.Pane).Single(b =>
            AutomationProperties.GetAutomationId(b) == (device ? "DeviceDisconnect" : "ProcessRule"));
        var bottom = action.TransformToVisual(Surface).TransformPoint(new(0, action.ActualHeight)).Y;
        // The fixture may have no process name, in which case a process rule is disabled.
        if (action.ActualHeight <= 0 || bottom <= 0 || bottom > Surface.ActualHeight || (device && !action.IsEnabled))
            throw new InvalidOperationException($"{kind} action must stay below the scrollable details.");
        await CheckDrawerAsync(drawer);
        await CaptureAsync(Smoke.ScreenshotPath(kind + suffix + "-drawer"));
        var scroll = Descendants<ScrollViewer>(drawer.Pane).Single(view =>
            view.Content is StackPanel body && AutomationProperties.GetAutomationId(body) == detailId);
        var values = Descendants<TextBlock>(scroll).ToArray();
        var connections = values.Single(t => AutomationProperties.GetAutomationId(t) == "GroupConnections");
        if (!values.Any(t => t.Text == L("观测累计")) || !connections.Text.Contains('↑') ||
            !connections.Text.Contains('↓') || (!device && !values.Any(t => t.Text == L("来源地址"))))
            throw new InvalidOperationException($"{kind} drawer lost its observed history or active connections.");
        scroll.ChangeView(null, scroll.ScrollableHeight, null, true);
        await WaitForViewAsync(() => scroll.VerticalOffset >= scroll.ScrollableHeight - 1, $"{kind} connections are unreachable.");
        var end = connections.TransformToVisual(action).TransformPoint(new(0, connections.ActualHeight)).Y;
        if (end > 1 || Math.Abs(action.TransformToVisual(Surface).TransformPoint(new(0, action.ActualHeight)).Y - bottom) > 1)
            throw new InvalidOperationException($"{kind} connections overlap or move the pinned action.");
        await CaptureAsync(Smoke.ScreenshotPath(kind + suffix + "-drawer-bottom"));
        drawer.IsPaneOpen = false;
        await WaitForViewAsync(() => drawer.Visibility == Visibility.Collapsed && list.SelectedIndex < 0,
            $"Closing the {kind} drawer left a stale selection.");
    }
}
