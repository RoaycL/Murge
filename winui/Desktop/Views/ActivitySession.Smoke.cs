using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Automation;

namespace Client.Views;

internal sealed partial class ActivityPage
{
    internal async Task CheckCardEditorAsync(Func<string, FrameworkElement?, Task> capture)
    {
        var window = Ui.Window;
        var initial = order;
        var file = File.Exists(CardFile) ? File.ReadAllText(CardFile) : null;
        bool Unchanged() => file == (File.Exists(CardFile) ? File.ReadAllText(CardFile) : null);
        Grid Tile(string id) => live.Children.OfType<Grid>().Single(g => g.Tag as string == id);
        Button Hide(string id) => Tile(id).Children.OfType<Button>().Single();
        await EditCards();
        await window.WaitForViewAsync(() => cardCommands.ActualHeight > 0 && Hide("upload").IsLoaded &&
            Hide("upload").ActualWidth > 0, "The inline card editor did not mount.");
        var save = MainWindow.Descendants<Button>(cardCommands).Single(b => b.Content as string == L("保存"));
        var edge = save.TransformToVisual(this).TransformPoint(new(save.ActualWidth, save.ActualHeight));
        if (window.ActiveDialog != null || HasCardEdits || Math.Abs(edge.X - ActualWidth + 12) > 2 ||
            edge.Y > ActualHeight + 1 || edge.Y < ActualHeight - 5)
            throw new InvalidOperationException($"Card commands are misplaced at {edge} in {ActualWidth} × {ActualHeight}.");
        await capture("actions", null);
        var scroll = MainWindow.DocumentScroll(this)!;
        if (ActualWidth < 700 && scroll.ScrollableHeight > 1)
        {
            scroll.ChangeView(null, scroll.ScrollableHeight, null, true);
            await window.WaitForViewAsync(() => scroll.VerticalOffset >= scroll.ScrollableHeight - 1,
                "The activity editor could not reach the last card.");
            var end = save.TransformToVisual(this).TransformPoint(new(save.ActualWidth, save.ActualHeight));
            if (Math.Abs(end.Y - edge.Y) > 1 || Math.Abs(end.X - edge.X) > 1)
                throw new InvalidOperationException("Scrolling the dashboard displaced the save button.");
            await capture("bottom", null);
            scroll.ChangeView(null, 0, null, true);
            await window.WaitForViewAsync(() => scroll.VerticalOffset < 1, "Could not return to the first card.");
        }

        MainWindow.InvokeSmokeButton(Hide("upload"));
        await window.WaitForViewAsync(() => !order.Contains("upload"), "The minus button failed to hide a card.");
        await RefreshAsync(default);
        if (!HasCardEdits || !order.Contains("-upload") || !Unchanged())
            throw new InvalidOperationException("Live refresh lost the layout draft or prematurely wrote it.");
        MainWindow.InvokeSmokeButton(addCard);
        await window.WaitForViewAsync(() => FlyoutBase.GetAttachedFlyout(addCard) is Flyout { IsOpen: true }
            && previewId != null, "Could not preview a hidden card.");
        var picker = (Flyout)FlyoutBase.GetAttachedFlyout(addCard);
        var popup = (FrameworkElement)picker.Content;
        var upload = MainWindow.Descendants<Button>(popup).Single(b => AutomationProperties.GetName(b) == cards["upload"].Title);
        upload.Focus(FocusState.Keyboard);
        await window.WaitForViewAsync(() => previewId == "upload" && cards["upload"].View.ActualWidth > 0,
            "Keyboard navigation did not preview the selected card.");
        await capture("popup", popup);
        MainWindow.InvokeSmokeButton(upload);
        await window.WaitForViewAsync(() => !picker.IsOpen && previewId == null && order.Contains("upload"),
            "The preview still owns the card after it was added.");
        if (order.Last() != "upload" || order.Count(x => x.TrimStart('-') == "upload") != 1)
            throw new InvalidOperationException("Restoring a hidden card duplicated it or left it hidden.");
        MainWindow.InvokeSmokeButton(resetCards);
        await window.WaitForViewAsync(() => SameCards(order, InitialLayout()), "Could not restore the default layout.");

        MoveCard("download", "connections");
        int Slot(string id) => Grid.GetRow(Tile(id)) * 4 + Grid.GetColumn(Tile(id));
        if (Slot("download") <= Slot("connections"))
            throw new InvalidOperationException("A half card jumped back into a hole before its drop target.");
        foreach (var id in order.Where(x => !x.StartsWith('-')).Skip(1).ToArray()) HideCard(id);
        var last = order.Single(x => !x.StartsWith('-'));
        HideCard(last);
        if (!order.Contains(last) || Hide(last).IsEnabled) throw new InvalidOperationException("Can hide the last card.");
        await FinishCards(false);
        if (EditingCards || !initial.SequenceEqual(order) || !Unchanged())
            throw new InvalidOperationException("Cancel failed to restore the original dashboard.");

        // This smoke runs in a disposable, isolated profile. Exercise the real
        // save path, then restore the fixture before the next theme is checked.
        if (file != null) return;
        try
        {
            await EditCards();
            HideCard("download");
            await FinishCards(true);
            if (!File.ReadAllLines(CardFile).SequenceEqual(order) || !order.Contains("-download") || HasCardEdits)
                throw new InvalidOperationException("The saved layout does not match the final preview.");
        }
        finally
        {
            File.Delete(CardFile);
            ApplyCards(initial);
        }
    }

    internal bool HasRateSample(long timestamp) => samples.Any(row => row.At == timestamp);

    internal async Task CheckHiddenRefreshAsync()
    {
        var response = new TaskCompletionSource<JsonElement>();
        var request = Ui.Window.Activity.Exit.Resolve(() => response.Task);
        var refresh = FetchIp(false);
        await ToggleIp();
        await HideIp();
        response.SetResult(JsonSerializer.SerializeToElement(new
        {
            phase = "ready", provider = "ipwhois", metadata = new { ip = "198.51.100.7" }
        }));
        await Task.WhenAll(request, refresh);
        if (external.Text != "198.•••.•••.7" || ip.Text.Length != 0)
            throw new InvalidOperationException("Hiding the address lost the new measurement or revealed it.");
    }
}

internal sealed partial class ActivitySession
{
    internal void SeedLatency() => Latency = JsonSerializer.SerializeToElement(new
    {
        gatewayMs = 2, dnsMs = 13, proxyMs = 37, proxyNode = "Smoke", directMs = 29
    });

    // No live probes, DNS requests or waits for a real minute in Windows smoke.
    internal static async Task CheckAsync()
    {
        TrafficHistory.CheckCounters();
        long time = 0;
        int requests = 0;
        TaskCompletionSource<JsonElement> response = new();
        var session = new ActivitySession(() => { requests++; return response.Task; }, () => time);
        var kernel = JsonSerializer.SerializeToElement(new { startedAt = "start" });
        var summary = JsonSerializer.SerializeToElement(new { networkName = "A", profileId = "profile" });
        var rule = JsonSerializer.SerializeToElement(new { mode = "rule" });
        var direct = JsonSerializer.SerializeToElement(new { mode = "direct" });
        static JsonElement Sample(int value) => JsonSerializer.SerializeToElement(new { proxyMs = value, dnsMs = value });

        session.Bind(kernel, summary, rule);
        var first = session.Probe();
        session.Bind(kernel, summary, rule);
        if (session.Due || session.Probe() != first || requests != 1)
            throw new InvalidOperationException("Navigating back duplicated a pending latency test.");
        response.SetResult(Sample(37));
        await first;
        time = 59_999;
        session.Bind(kernel, summary, rule);
        if (session.Due || session.Latency.Int("proxyMs") != 37 || session.DnsSamples.Single() != 37)
            throw new InvalidOperationException("Navigating back lost the last latency sample.");

        var old = response = new();
        var manual = session.Probe();
        if (requests != 2 || !session.Probing) throw new InvalidOperationException("Manual retest was throttled.");
        session.Bind(kernel, summary, direct);
        if (!session.Due || session.DnsSamples.Count != 0 || session.Latency.ValueKind != JsonValueKind.Undefined)
            throw new InvalidOperationException("The previous route's sample survived a mode change.");
        response = new();
        var fresh = session.Probe();
        response.SetResult(Sample(88));
        await fresh;
        old.SetResult(Sample(1));
        await manual;
        if (session.Latency.Int("proxyMs") != 88 || session.DnsSamples.Single() != 88)
            throw new InvalidOperationException("A stale response replaced the new route's sample.");
        time += 60_000;
        if (!session.Due) throw new InvalidOperationException("An expired latency reading never refreshed.");

        session.Bind(kernel, JsonSerializer.SerializeToElement(new { networkName = "B", profileId = "profile" }), direct);
        if (session.DnsSamples.Count != 0) throw new InvalidOperationException("The network change retained DNS samples.");
        response = new();
        var stopped = session.Probe();
        session.Reset();
        response.SetResult(Sample(1));
        await stopped;
        if (!session.Due || session.DnsSamples.Count != 0)
            throw new InvalidOperationException("Latency returned after kernel shutdown.");
    }
}
