namespace Client.Views;

// Window lifetime, UI thread only. Never keep a reference to the page:
// a measurement can finish between navigating away and returning.
internal sealed partial class ActivitySession
{
    private readonly record struct Route(string Kernel, string Network, string Profile,
        long Revision, string Mode, bool Tun, string Proxy, long Port);

    private Route? route;
    private Task? pending;
    private long nextLatency;
    private readonly Func<Task<JsonElement>> measure;
    private readonly Func<long> now;

    internal ActivitySession(Func<Task<JsonElement>>? measure = null, Func<long>? now = null)
    {
        this.measure = measure ?? (() => Call("mihomo:internet-latency"));
        this.now = now ?? (() => Environment.TickCount64);
    }

    internal TrafficHistory Traffic { get; } = new();
    internal int Version { get; private set; }
    internal Queue<double> DnsSamples { get; } = new();
    internal JsonElement Latency { get; private set; }
    internal string? LatencyError { get; private set; }
    internal bool Probing => pending is { IsCompleted: false };
    internal bool Due => !Probing && now() >= nextLatency;

    internal void Bind(JsonElement kernel, JsonElement summary, JsonElement config)
    {
        var current = new Route(kernel.Str("startedAt"), summary.Str("networkName"),
            summary.Str("profileId"), summary.Int("profileUpdatedAt"), config.Str("mode"),
            config.Get("tun").Bool("enable"), summary.Str("proxyPhase"), config.Int("mixed-port"));
        if (route != current) Reset();
        route = current;
    }

    internal void Stop()
    {
        if (route != null) Reset();
    }

    partial void ResetIp();

    internal void Reset()
    {
        ++Version;
        route = null;
        pending = null;
        nextLatency = 0;
        Latency = default;
        LatencyError = null;
        DnsSamples.Clear();
        ResetIp();
    }

    internal Task Probe() => Probing ? pending! : pending = Measure(Version, pending == null);

    private async Task Measure(int version, bool first)
    {
        try
        {
            var result = await measure();
            if (version != Version) return;
            Latency = result;
            LatencyError = null;
            if (result.Get("dnsMs") is { ValueKind: JsonValueKind.Number } dns)
            {
                DnsSamples.Enqueue(dns.GetDouble());
                if (DnsSamples.Count > 30) DnsSamples.Dequeue();
            }
        }
        catch (Exception error)
        {
            if (version != Version) return;
            LatencyError = error.Message;
            throw;
        }
        finally
        {
            // Right after startup, the proxy group may still be warming up.
            // Let the visible page retry once, without a background timer.
            if (version == Version)
                nextLatency = now() + (first && Latency.Get("proxyMs").ValueKind != JsonValueKind.Number ? 3_000 : 60_000);
        }
    }
}
