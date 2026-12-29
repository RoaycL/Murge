using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Client;

public sealed partial class MainWindow
{
    private async Task CheckTrafficHistoryAsync(Views.ActivityPage page, string suffix)
    {
        // Hold the original 24h response until a newer range has been painted.
        var original = new TaskCompletionSource<(JsonElement, JsonElement)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<string>();
        Task<(JsonElement, JsonElement)> Read(string range)
        {
            calls.Add(range);
            if (range == "24h") return original.Task;
            if (range == "30d" && calls.Count == 3) throw new System.IO.IOException("usage-read-probe");
            int size = range == "7d" ? 7 : 30;
            var buckets = Enumerable.Range(0, size).Select(i => new
            {
                bucketStart = 1_735_689_600_000L + 86_400_000L * i,
                up = i == 0 ? 1024 : 0, down = i == 1 ? 8192 : 0, count = i == 2 ? 17 : 0
            });
            var snapshot = JsonSerializer.SerializeToElement(new
            {
                buckets, totals = new { up = 1024, down = 8192, total = 9216, count = 17 }
            });
            var processes = JsonSerializer.SerializeToElement(new
            {
                observedBytes = 9216,
                entries = new[] { new { name = "browser.exe", up = 1024, down = 8192, total = 9216 } }
            });
            return Task.FromResult((snapshot, processes));
        }

        var drawer = page.ReportDrawer;
        Button ButtonById(string id) => Descendants<Button>(drawer.Pane).Single(b => AutomationProperties.GetAutomationId(b) == id);
        Grid? Chart() => Descendants<Grid>(drawer.Pane).FirstOrDefault(g =>
            AutomationProperties.GetAutomationId(g) == "HistoryChart" && g.ActualWidth > 0);
        string? FirstRank() => Descendants<Grid>(drawer.Pane).FirstOrDefault(g => g.Tag is "history-rank")?.Children
            .OfType<TextBlock>().Last().Text;
        var opening = page.OpenHistoryAsync(Read);
        try
        {
            await WaitForViewAsync(() => drawer.IsPaneOpen && drawer.Pane is Border { IsLoaded: true, ActualWidth: > 0 } &&
                Descendants<Button>(drawer.Pane).Any(b => AutomationProperties.GetAutomationId(b) == "HistoryRange2" &&
                    b.IsLoaded && b.ActualWidth > 0), "History range buttons did not open.");
            CheckButtonHit(ButtonById("HistoryRange2"));
            InvokeSmokeButton(ButtonById("HistoryRange2"));
            await WaitForViewAsync(() => Chart()?.Children.Count == 7, "A slow initial read blocked changing the history period.");
            original.SetResult(default);
            await opening.WaitAsync(TimeSpan.FromSeconds(5));
            await CheckDrawerAsync(drawer);
            CheckButtonRows(drawer, "usage-history");
            if (!calls.SequenceEqual(new[] { "24h", "7d" }) || FirstRank() != "8 KB" || Chart()?.Children.Count != 7)
                throw new InvalidOperationException("A late response replaced the selected history period or its ranking.");
            await CaptureAsync(Smoke.ScreenshotPath($"activity{suffix}-history-drawer"));
            InvokeSmokeButton(ButtonById("HistoryMetric3"));
            await WaitForViewAsync(() => FirstRank() == LF($"{17:N0} 个") && Chart()?.Children[2] is Border { Height: 88 },
                "Selecting connections did not update the chart and ranking together.");
            if (calls.Count != 2 || !drawer.IsPaneOpen)
                throw new InvalidOperationException("Changing a metric reloaded the source or dismissed history.");
            InvokeSmokeButton(ButtonById("HistoryRange3"));
            await WaitForViewAsync(() => Descendants<TextBlock>(drawer.Pane).Any(t => t.Text.Contains("usage-read-probe")) &&
                ButtonById("HistoryRefresh").IsEnabled, "History did not expose its read error and offer retry.");
            InvokeSmokeButton(ButtonById("HistoryRefresh"));
            await WaitForViewAsync(() => Chart()?.Children.Count == 30 && FirstRank() == LF($"{17:N0} 个"),
                "Retry lost the selected metric or failed to load the new period.");
        }
        finally
        {
            original.TrySetResult(default);
            Activity.HistoryRange = 1;
            Activity.HistoryMetric = 0;
            drawer.IsPaneOpen = false;
        }
        await WaitForViewAsync(() => !Overlays.Children.Contains(drawer), "History drawer did not detach.");
    }
}
