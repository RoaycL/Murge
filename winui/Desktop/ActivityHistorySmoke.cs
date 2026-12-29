using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Client;

public sealed partial class MainWindow
{
    private async Task CheckTrafficHistoryAsync(Views.ActivityPage page, string suffix)
    {
        // Hold the original 24h response until a newer range has been painted.
        var original = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<string>();
        var policies = new Dictionary<string, int> { ["Media"] = 4096 };
        Task<JsonElement> Read(string range)
        {
            calls.Add(range);
            if (range == "24h") return original.Task;
            if (range == "30d" && calls.Count == 3) throw new System.IO.IOException("usage-read-probe");
            int size = range == "7d" ? 7 : 30;
            var buckets = Enumerable.Range(0, size).Select(i => new
            {
                bucketStart = 1_735_689_600_000L + 86_400_000L * i,
                up = i == 0 ? 1024 : 0, down = i == 1 ? 8192 : 0, count = i == 2 ? 17 : 0,
                profiles = i == 1 ? new Dictionary<string, int> { ["work"] = 4096 } : [],
                policies = i == 1 ? policies : [],
                devices = i == 1 ? new Dictionary<string, int> { ["E3F3184A20444189"] = 6144 } : [],
                apps = new
                {
                    observedBytes = i == 1 ? 6144 : i == 0 ? 1024 : 0,
                    entries = i == 1 ? new[] { new { name = "player.exe", up = 0, down = 6144, total = 6144 } } : []
                }
            });
            return Task.FromResult(JsonSerializer.SerializeToElement(new
            {
                buckets, totals = new { up = 1024, down = 8192, total = 9216, count = 17 },
                profiles = new { work = 4096 }, profileNames = new { work = "Work" },
                policies,
                devices = new Dictionary<string, int> { ["E3F3184A20444189"] = 6144 },
                apps = new
                {
                    observedBytes = 7168,
                    entries = new[] { new { name = "browser.exe", up = 1024, down = 6144, total = 7168 } }
                }
            }));
        }

        var drawer = page.ReportDrawer;
        Button ButtonById(string id) => Descendants<Button>(drawer.Pane).Single(b => AutomationProperties.GetAutomationId(b) == id);
        // Layout can size a rebuilt chart before its buttons receive Loaded.
        async Task ClickAsync(string id)
        {
            Button? target = null;
            await WaitForViewAsync(() =>
            {
                target = Descendants<Button>(drawer.Pane).SingleOrDefault(b => AutomationProperties.GetAutomationId(b) == id);
                return target is { IsLoaded: true, IsEnabled: true, ActualWidth: > 0, ActualHeight: > 0 };
            }, $"History button {id} did not become interactive.");
            InvokeSmokeButton(target!);
        }
        Grid? Chart() => Descendants<Grid>(drawer.Pane).FirstOrDefault(g =>
            AutomationProperties.GetAutomationId(g) == "HistoryChart" && g.IsLoaded && g.ActualWidth > 0);
        string? FirstRank() => Descendants<Grid>(drawer.Pane).FirstOrDefault(g => g.Tag is "history-rank")?.Children
            .OfType<TextBlock>().Last().Text;
        ComboBox? Picker() => Descendants<ComboBox>(drawer.Pane).FirstOrDefault(p =>
            AutomationProperties.GetAutomationId(p) == "HistoryGroupFilter" && p.IsLoaded && p.ActualWidth > 0);
        bool HasGroupRow(string name, string value) => Descendants<Grid>(drawer.Pane).Any(row =>
            row.IsLoaded && row.ActualWidth > 0 && row.Children.OfType<TextBlock>().Select(t => t.Text).SequenceEqual([name, value]));
        async Task RepeatGroupAsync(string id)
        {
            var picker = Picker()!;
            int selected = picker.SelectedIndex;
            var button = ButtonById(id);
            bool clicked = false;
            void Observe(object sender, RoutedEventArgs e) => clicked = true;
            button.Click += Observe;
            try
            {
                await ClickAsync(id);
                await WaitForViewAsync(() => clicked, "The selected history segment did not receive its click.");
                if (selected <= 0 || Picker() != picker || picker.SelectedIndex != selected)
                    throw new InvalidOperationException("Clicking the active dimension reset its filter.");
            }
            finally { button.Click -= Observe; }
        }
        var opening = page.OpenHistoryAsync(Read);
        try
        {
            await WaitForViewAsync(() => drawer.IsPaneOpen && drawer.Pane is Border { IsLoaded: true, ActualWidth: > 0 } &&
                Descendants<Button>(drawer.Pane).Any(b => AutomationProperties.GetAutomationId(b) == "HistoryRange2" &&
                    b.IsLoaded && b.ActualWidth > 0), "History range buttons did not open.");
            CheckButtonHit(ButtonById("HistoryRange2"));
            await ClickAsync("HistoryRange2");
            await WaitForViewAsync(() => Chart()?.Children.Count == 7, "A slow initial read blocked changing the history period.");
            original.SetResult(default);
            await opening.WaitAsync(TimeSpan.FromSeconds(5));
            await CheckDrawerAsync(drawer);
            CheckButtonRows(drawer, "usage-history");
            if (!calls.SequenceEqual(new[] { "24h", "7d" }) || FirstRank() != "8 KB" || Chart()?.Children.Count != 7)
                throw new InvalidOperationException("A late response replaced the selected history period or its ranking.");
            await ClickAsync("HistoryGroup1");
            await WaitForViewAsync(() => Picker()?.Items.Count == 3 && Picker()?.Items[1].ToString()!.Contains("Media") == true,
                "Missing policy filter.");
            Picker()!.SelectedIndex = 2; // Unknown connections, not the difference from controller totals.
            await WaitForViewAsync(() => FirstRank() == "2 KB", "Unassigned policies included unsampled traffic.");
            Picker()!.SelectedIndex = 1;
            await WaitForViewAsync(() => FirstRank() == "4 KB" && Chart()?.Children[0] is Button { Content: Border { Height: 2 } },
                "Policy filter left unrelated traffic in the chart or ranking.");
            await RepeatGroupAsync("HistoryGroup1");
            await ClickAsync("HistorySlot1");
            await WaitForViewAsync(() => Descendants<TextBlock>(drawer.Pane).Any(t =>
                AutomationProperties.GetAutomationId(t) == "HistoryPeriodHint" && t.Text.EndsWith("4 KB")) &&
                !Descendants<TextBlock>(drawer.Pane).Any(t => t.Text == "player.exe"),
                "Filtered drill-down showed a full-period value or unrelated applications.");
            await CaptureAsync(Smoke.ScreenshotPath($"activity{suffix}-history-drawer"));
            await ClickAsync("HistoryGroup2");
            await WaitForViewAsync(() => FirstRank() == "8 KB" && Picker()?.Items.Count == 3,
                "Switching dimensions did not reset the previous filter.");
            Picker()!.SelectedIndex = 1;
            await WaitForViewAsync(() => FirstRank() == "6 KB", "Device totals included unsampled traffic.");
            await RepeatGroupAsync("HistoryGroup2");
            Picker()!.SelectedIndex = 0;
            await WaitForViewAsync(() => FirstRank() == "8 KB", "Clear filter lost the full-period chart.");
            await ClickAsync("HistorySlot1");
            await WaitForViewAsync(() => Descendants<TextBlock>(drawer.Pane).Any(t => t.Text == "player.exe") &&
                Descendants<TextBlock>(drawer.Pane).Any(t => t.Text == "Work") &&
                Descendants<TextBlock>(drawer.Pane).Any(t => t.Text == L("未归因")),
                "Period drill-down did not show its own applications and mixed profile attribution.");
            await ClickAsync("HistorySlotGroup2");
            var device = Views.GroupDetails.HistoryId("::ffff:192.168.0.1");
            await WaitForViewAsync(() => device == "E3F3184A20444189" &&
                Descendants<TextBlock>(drawer.Pane).Any(t => t.Text.Contains(device) && t.ActualWidth > 0),
                "The period did not show the same history identifier as device details.");
            await CaptureAsync(Smoke.ScreenshotPath($"activity{suffix}-history-slot-drawer"));
            await ClickAsync("HistoryReturn");
            await WaitForViewAsync(() => !Descendants<TextBlock>(drawer.Pane).Any(t => t.Text == "player.exe"),
                "The period drill-down did not return to the full view.");
            await ClickAsync("HistoryMetric3");
            await WaitForViewAsync(() => FirstRank() == LF($"{17:N0} 个") && Chart()?.Children[2] is Button { Content: Border { Height: 88 } },
                "Selecting connections did not update the chart and ranking together.");
            if (calls.Count != 2 || !drawer.IsPaneOpen)
                throw new InvalidOperationException("Changing a metric reloaded the source or dismissed history.");
            Picker()!.SelectedIndex = 1;
            await WaitForViewAsync(() => FirstRank() == "6 KB", "Could not filter before changing period.");
            await ClickAsync("HistoryRange3");
            await WaitForViewAsync(() => Descendants<TextBlock>(drawer.Pane).Any(t => t.Text.Contains("usage-read-probe")) &&
                ButtonById("HistoryRefresh").IsEnabled, "History did not expose its read error and offer retry.");
            for (int i = 0; i < 7; ++i) policies.Add($"Team {i}", i == 0 ? 256 : 128);
            await ClickAsync("HistoryRefresh");
            await WaitForViewAsync(() => Chart()?.Children.Count == 30 && FirstRank() == LF($"{17:N0} 个") &&
                Picker()?.SelectedIndex == 0, "Retry lost the metric or retained a filter from the old period.");
            await ClickAsync("HistoryGroup1");
            await WaitForViewAsync(() => Picker()?.Items.Count == 10 && HasGroupRow(L("未归因"), "2 KB"),
                "Eight named policies hid unassigned traffic.");
            Picker()!.SelectedIndex = 1;
            await WaitForViewAsync(() => FirstRank() == "4 KB", "Could not select the policy before refreshing.");
            policies["Media"] = 2048;
            policies["New"] = 3072;
            await ClickAsync("HistoryRefresh");
            await WaitForViewAsync(() => Picker() is { SelectedIndex: 2 } refreshed &&
                refreshed.SelectedItem?.ToString()?.Contains("Media") == true && FirstRank() == "2 KB",
                "Refresh lost the policy or followed its old rank instead of its ID.");
            Picker()!.SelectedIndex = 0;
            await WaitForViewAsync(() => HasGroupRow(L("其他"), "128 B") && HasGroupRow(L("未归因"), "1 KB"),
                "Named policies outside the top eight and unassigned traffic were combined.");
            Picker()!.SelectedIndex = 2;
            await WaitForViewAsync(() => FirstRank() == "2 KB", "Could not reselect the policy before removal.");
            policies.Remove("Media");
            await ClickAsync("HistoryRefresh");
            await WaitForViewAsync(() => Picker()?.SelectedIndex == 0 && FirstRank() == LF($"{17:N0} 个"),
                "A missing policy did not restore the full-period ranking.");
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
