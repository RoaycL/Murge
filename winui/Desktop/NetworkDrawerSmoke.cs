using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace Client;

public sealed partial class MainWindow
{
    private static async Task WaitForDrawerIconAsync(Button button)
    {
        // BitmapIcon can have a full layout slot before its PNG has decoded.
        var icon = (BitmapIcon)button.Content;
        var bitmap = new RenderTargetBitmap();
        for (int attempt = 0; attempt < 40; attempt++)
        {
            if (icon.IsLoaded && icon.ActualWidth > 0 && icon.ActualHeight > 0)
            {
                await bitmap.RenderAsync(icon);
                var buffer = await bitmap.GetPixelsAsync();
                using var reader = DataReader.FromBuffer(buffer);
                var pixels = new byte[buffer.Length];
                reader.ReadBytes(pixels);
                for (int alpha = 3; alpha < pixels.Length; alpha += 4)
                    if (pixels[alpha] != 0) return;
            }
            await Task.Delay(30);
        }
        throw new InvalidOperationException($"Drawer icon did not render: {icon.UriSource}");
    }

    // AutomationPeer.Invoke alone bypasses the actual pointer target. Check
    // the topmost hit first, including any full-window dismissal overlay.
    private void CheckButtonHit(Button button)
    {
        var point = button.TransformToVisual(null).TransformPoint(new(button.ActualWidth / 2, button.ActualHeight / 2));
        DependencyObject? hit = VisualTreeHelper.FindElementsInHostCoordinates(point, Surface).FirstOrDefault();
        for (var node = hit; node != null; node = VisualTreeHelper.GetParent(node))
            if (node == button) return;
        throw new InvalidOperationException($"Button at {point} is covered by {hit?.GetType().Name ?? "nothing"}.");
    }

    private async Task CheckNetworkActionsAsync(Views.ActivityPage page)
    {
        Smoke.Record("Check network drawer hit targets, automatic completion and service actions without external traffic");
        var drawer = page.ReportDrawer;
        var header = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var primary = Activity.Exit.Resolve(() => header.Task);
        int reads = 0, tests = 0;
        string[] requested = [];
        static JsonElement Ready(string provider, string ip) =>
            JsonSerializer.SerializeToElement(new { provider, phase = "ready", metadata = new { ip, city = "Example", asn = "AS64500" } });
        Task<JsonElement> Read(string[] ids)
        {
            ++reads;
            requested = ids;
            return Task.FromResult(JsonSerializer.SerializeToElement(new
            {
                results = ids.Select(id => new
                {
                    providerId = id, state = id == "ipapi" && reads > 1
                        ? JsonSerializer.SerializeToElement(new { provider = id, phase = "error", error = "Offline" })
                        : Ready(id, id == "ipinfo" ? "2001:db8::3" : id == "ipapi" ? "192.0.2.2" : "203.0.113.1")
                })
            }));
        }
        var result = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<JsonElement> Probe(string? name)
        {
            ++tests;
            return name == null ? result.Task : Task.FromResult(
                JsonSerializer.SerializeToElement(new[] { new { name, status = "unsupported" } }));
        }
        Button Action(string label) => Descendants<Button>(drawer.Pane).Single(b => b.Content as string == L(label));
        Grid[] Rows(string tag) => Descendants<Grid>(drawer.Pane).Where(row => row.Tag as string == tag).ToArray();
        string[] Addresses() => Rows("network-provider").Select(row => ((TextBlock)row.Children[1]).Text).ToArray();
        var opening = page.ShowNetwork(true, Read, Probe);
        await CheckDrawerAsync(drawer);
        await WaitForViewAsync(() => Rows("network-provider").Length == 3, "Missing network provider rows.");
        if (reads != 0) throw new InvalidOperationException("Drawer did not join the pending header lookup.");
        header.SetResult(Ready("ipwhois", "203.0.113.1"));
        await Task.WhenAll(primary, opening).WaitAsync(TimeSpan.FromSeconds(5));
        Surface.UpdateLayout();
        if (reads != 1 || !requested.SequenceEqual(new[] { "ipapi", "ipinfo" }) || tests != 0 ||
            !Addresses().SequenceEqual(new[] { "203.•••.•••.1", "192.•••.•••.2", "2001:•••:3" }))
            throw new InvalidOperationException("The drawer must complete only the missing sources and mask all three addresses.");

        var one = Descendants<Button>(Rows("network-service")[0]).Single();
        await WaitForDrawerIconAsync(one);
        await WaitForDrawerIconAsync(Descendants<Button>(drawer.Pane).Single(b =>
            Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(b) == "DrawerDismiss"));
        await CaptureAsync(Smoke.ScreenshotPath("activity-sources-drawer"));
        var all = Action("测试全部");
        CheckButtonHit(all);
        InvokeSmokeButton(all);
        await WaitForViewAsync(() => tests == 1 && !all.IsEnabled, "Test all did not start.");
        await page.RefreshAsync(default);
        if (!drawer.IsPaneOpen || all.IsEnabled) throw new InvalidOperationException("Polling interrupted the service test.");
        result.SetResult(JsonSerializer.SerializeToElement(new[] { new { name = "ChatGPT", status = "supported", region = "US" } }));
        await WaitForViewAsync(() => all.IsEnabled && Descendants<TextBlock>(drawer.Pane).Any(t => t.Text == "US"),
            "The service test did not render in the open drawer.");
        CheckButtonHit(one);
        InvokeSmokeButton(one);
        await WaitForViewAsync(() => tests == 2 && Descendants<TextBlock>(drawer.Pane).Any(t => t.Text == L("不支持")),
            "A single service could not be retested.");
        InvokeSmokeButton(Action("显示"));
        await WaitForViewAsync(() => Addresses()[1] == "192.0.2.2", "Reveal did not update the table.");
        InvokeSmokeButton(Action("刷新全部"));
        await WaitForViewAsync(() => reads == 2 && requested.Length == 3 && Addresses()[1] == "192.•••.•••.2" &&
            Descendants<TextBlock>(drawer.Pane).Any(t => t.Text == L("刷新失败，显示上次结果")),
            "One source failure lost the previous reading or exposed a full address.");
        if (!drawer.IsPaneOpen || Activity.Exit.Error != null)
            throw new InvalidOperationException("An unrelated source failure interrupted the drawer or header.");
        drawer.IsPaneOpen = false;
        await WaitForViewAsync(() => !Overlays.Children.Contains(drawer), "Network drawer failed to close.");
        await page.ShowNetwork(true, Read, Probe);
        await CheckDrawerAsync(drawer);
        await WaitForViewAsync(() => Addresses().Length == 3, "Failed to reopen network drawer.");
        if (reads != 2 || tests != 2) throw new InvalidOperationException("Reopening repeated a fresh or failed measurement.");
        drawer.IsPaneOpen = false;
        await WaitForViewAsync(() => !Overlays.Children.Contains(drawer), "Reopened network drawer failed to close.");
        Activity.Reset();
        await page.RefreshAsync(default);
    }
}
