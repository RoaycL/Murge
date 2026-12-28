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

    private async Task CheckDeviceDrawerAsync(Views.DevicesPage page, string suffix)
    {
        if (suffix.Length == 0)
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
        var list = Descendants<ListView>(page).Single(v => AutomationProperties.GetAutomationId(v) == "DeviceList");
        var drawer = Overlays.Children.OfType<SplitView>().Single();
        if (list.Items.Count == 0) throw new InvalidOperationException("No device for the live loopback connections.");
        list.SelectedIndex = 0;
        await WaitForViewAsync(() => drawer.IsPaneOpen && Descendants<StackPanel>(drawer.Pane).Any(p =>
            AutomationProperties.GetAutomationId(p) == "DeviceDetails" && p.ActualHeight > 0), "Device details did not open.");
        var close = Descendants<Button>(drawer.Pane).Single(b => AutomationProperties.GetAutomationId(b) == "DeviceDisconnect");
        var bottom = close.TransformToVisual(Surface).TransformPoint(new(0, close.ActualHeight)).Y;
        if (bottom <= 0 || bottom > Surface.ActualHeight || !close.IsEnabled)
            throw new InvalidOperationException("Device disconnect must stay reachable below the scrollable details.");
        CheckDrawerBrush(drawer);
        await CaptureAsync(Smoke.ScreenshotPath("devices" + suffix + "-drawer"));
        drawer.IsPaneOpen = false;
        await WaitForViewAsync(() => drawer.Visibility == Visibility.Collapsed && list.SelectedIndex < 0,
            "Closing a device drawer left a stale selection.");
    }
}
