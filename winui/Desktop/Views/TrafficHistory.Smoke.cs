namespace Client.Views;

internal sealed partial class TrafficHistory
{
    internal static void CheckCounters()
    {
        const long minute = 60_000, day = 1440 * minute;
        const string source = "192.0.2.1";
        static object Row(long up, long down, string start = "A") =>
            new { id = "test", start, upload = up, download = down, metadata = new { sourceIP = source, process = "app" } };
        static TrafficSample[] Frame(params object[] rows) =>
            TrafficSample.Read(JsonSerializer.SerializeToElement(new { connections = rows }));
        static void Reject(Action submit)
        {
            try { submit(); }
            catch (InvalidOperationException) { return; }
            throw new InvalidOperationException("Invalid connection data advanced traffic history.");
        }
        var history = new TrafficHistory();
        var now = 29_000_000 * minute + 50_000;
        history.Observe(Frame(Row(100, 0)), now);
        if (history.Total(true, "app", "") != 100 || history.Stats(true, "app", "")?.Up != L("正在采样"))
            throw new InvalidOperationException("The first frame must count open bytes without reporting a rate.");
        history.Observe(Frame(Row(70, 40)), now + 1_000);
        history.Observe([], now + 500);
        history.Observe([], now + 1_500);
        history.Observe(Frame(Row(110, 60)), now + 2_000);
        var process = history.entries[(true, "app", "")];
        if (history.Total(false, source, "") != 170 || (process.TotalUp, process.TotalDown) != (110, 60)
            || (process.Up, process.Down) != (10, 20))
            throw new InvalidOperationException("A late connection counter duplicated bytes or lost progress in the other direction.");

        history.Observe(Frame(Row(5, 7, "B")), now + minute);
        if (history.Total(false, source, "") != 182 || process.Connections != 2 || history.Rate(true, "app", "") != L("正在采样"))
            throw new InvalidOperationException("A reused connection ID lost traffic or an observation gap inflated the transfer rate.");

        var paths = new TrafficHistory();
        static object App(string id, string path, string host, long bytes) => new
        {
            id, start = "A", upload = bytes, download = 0,
            metadata = new { sourceIP = source, process = "app", processPath = path, host }
        };
        paths.Observe(Frame(App("1", "left", "large.test", 100), App("2", "left", "small.test", 5),
            App("3", "right", "other.test", 200)), now);
        paths.Observe(Frame(App("2", "left", "small.test", 10)), now + 1_000);
        if (paths.Total(true, "app", "left") != 110 || paths.Total(false, source, "") != 310 ||
            paths.Stats(true, "app", "left") is not { Connections: 2, TopHost: "large.test", Up: "5 B/s" } ||
            paths.Stats(true, "app", "right") is not { Connections: 1, TopHost: "other.test" } ||
            paths.Stats(true, "app", "missing") != null)
            throw new InvalidOperationException("A closed connection or same-name process changed the wrong totals or top host.");

        Reject(() => Frame(Row(-1, 0)));
        Reject(() => Frame(Row(long.MaxValue, 1)));
        Reject(() => Frame(Row(42, 5), Row(1, 1)));
        Reject(() => Frame(new { id = "test", upload = 1 }));
        var limit = new TrafficHistory();
        limit.Observe(Frame(Row(long.MaxValue - 1, 0)), now);
        Reject(() => limit.Observe(Frame(Row(2, 0, "B")), now + 1_000));
        limit.Observe(Frame(Row(long.MaxValue, 0)), now + 2_000);
        if (limit.Total(false, source, "") != long.MaxValue || limit.Stats(false, source, "")?.Connections != 1)
            throw new InvalidOperationException("An overflowing frame partially modified the traffic counters.");

        history.Reset();
        history.Observe(Frame(Row(500, 500, "B")), now + 2 * minute);
        history.Observe(Frame(Row(501, 501, "B")), now + 2 * minute + 1_000);
        if (history.Total(false, source, "") != 2 || history.Total(true, "app", "") != 2)
            throw new InvalidOperationException("Clearing history re-counted the bytes of an open connection.");

        var cutoff = now + 2 * minute + day - 30_000;
        history.Observe([], cutoff);
        if (history.Stats(false, source, "")?.Traffic[^1].Bytes != "↑ 1 B   ↓ 1 B")
            throw new InvalidOperationException("A partially overlapping minute expired before the 24-hour cutoff.");
        history.Observe([], cutoff + minute);
        if (history.Stats(false, source, "")?.Traffic[^1].Bytes != "↑ 0 B   ↓ 0 B" || history.Total(false, source, "") != 2)
            throw new InvalidOperationException("Expiration changed the lifetime total or kept an expired minute.");

        var adjusted = new TrafficHistory();
        adjusted.Receive(Frame(Row(20, 0)), now);
        adjusted.Receive(Frame(Row(21, 0)), now - 60 * minute);
        adjusted.Receive(Frame(Row(22, 0)), now - 60 * minute + 1000);
        if (adjusted.Total(false, source, "") != 22 || adjusted.Rate(true, "app", "") == L("正在采样"))
            throw new InvalidOperationException("A backwards local clock froze the active connection.");

        var dense = new Entry(now);
        for (int i = 0; i <= 3_200; ++i) dense.Add(i, 1, 2);
        if (dense.Since(1_700) != (1_501, 3_002) || dense.Since(3_200) != (1, 2))
            throw new InvalidOperationException("Compacting minute history broke the 25-hour daylight saving window.");
    }
}
