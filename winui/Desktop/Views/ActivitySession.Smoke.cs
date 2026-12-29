namespace Client.Views;

internal sealed partial class ActivityPage
{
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
