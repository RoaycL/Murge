namespace Client.Views;

// Validate the whole frame before advancing any counters. In particular, a bad
// reading must not look like a real zero and turn the next sample into a spike.
internal readonly record struct TrafficSample(JsonElement Raw, string Id, string Start, long Up, long Down,
    string Process, string Path, string Source)
{
    internal string Host => TrafficHistory.Host(Raw.Get("metadata"));

    internal static InvalidOperationException Invalid(int index, string field) =>
        new(LF($"第 {index + 1} 条连接的 {field} 无效，请刷新重试。"));

    // These keys are fixed. Match JsonElement's UTF-8 fields without transcoding
    // every property name on each connection in every poll.
    private static string Text(JsonElement row, ReadOnlySpan<byte> key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var field)
            && field.ValueKind == JsonValueKind.String ? field.GetString()! : "";

    private static long Bytes(JsonElement row, ReadOnlySpan<byte> key, int index) =>
        row.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.Number
            && field.TryGetInt64(out var n) && n >= 0 ? n : throw Invalid(index, System.Text.Encoding.UTF8.GetString(key));

    internal static TrafficSample[] Read(JsonElement snapshot)
    {
        var rows = snapshot.Get("connections");
        if (rows.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException(L("连接列表无效，请刷新重试。"));
        var result = new TrafficSample[rows.GetArrayLength()];
        var ids = new HashSet<string>(result.Length);
        long remaining = long.MaxValue;
        int index = 0;
        foreach (var row in rows.EnumerateArray())
        {
            var id = Text(row, "id"u8);
            if (string.IsNullOrWhiteSpace(id) || !ids.Add(id)) throw Invalid(index, "id");
            row.TryGetProperty("start"u8, out var start);
            if (start.ValueKind is not (JsonValueKind.String or JsonValueKind.Undefined)) throw Invalid(index, "start");
            var up = Bytes(row, "upload"u8, index);
            var down = Bytes(row, "download"u8, index);
            if (up > remaining || down > remaining - up) throw Invalid(index, "Σ(upload + download)");
            remaining -= up + down;
            row.TryGetProperty("metadata"u8, out var meta);
            result[index++] = new(row, id, start.ValueKind == JsonValueKind.String ? start.GetString()! : "", up, down,
                Text(meta, "process"u8).Trim(), Text(meta, "processPath"u8).Trim(), Text(meta, "sourceIP"u8));
        }
        return result;
    }
}

// Activity totals start when the page opens. Device/process history lives for
// the window lifetime. Both must count the same byte growth for each interval.
internal sealed class TrafficCounters
{
    private Dictionary<string, (string Start, long Up, long Down, bool Missing)> previous = [];
    private long remaining = long.MaxValue;

    internal void Clear()
    {
        previous.Clear();
        remaining = long.MaxValue;
    }

    internal (long Up, long Down, bool Fresh)[] Observe(TrafficSample[] rows, bool baseline = false)
    {
        var next = new Dictionary<string, (string, long, long, bool)>(rows.Length);
        int matched = 0;
        var deltas = new (long, long, bool)[rows.Length];
        var budget = remaining;
        for (int i = 0; i < rows.Length; ++i)
        {
            ref readonly var row = ref rows[i];
            var fresh = !previous.TryGetValue(row.Id, out var before) || before.Start != row.Start;
            if (fresh) before = default;
            else matched++;
            // A stale response may regress one direction while the other advances.
            var up = Math.Max(row.Up, before.Up);
            var down = Math.Max(row.Down, before.Down);
            next.Add(row.Id, (row.Start, up, down, false));
            var addedUp = baseline ? 0 : up - before.Up;
            var addedDown = baseline ? 0 : down - before.Down;
            deltas[i] = (addedUp, addedDown, fresh);
            // Reject the entire frame before changing any visible aggregate.
            budget -= addedUp + addedDown;
            if (budget < 0) throw TrafficSample.Invalid(i, "Σ(upload + download)");
        }
        // Keep the same two-poll retirement rule as the hourly ledger.
        if (matched != previous.Count)
            foreach (var (id, old) in previous)
                if (!old.Missing && old.Start.Length > 0)
                    next.TryAdd(id, (old.Start, old.Up, old.Down, true));
        remaining = budget;
        previous = next;
        return deltas;
    }
}

internal sealed partial class TrafficHistory
{
    // One prefix per nonempty minute, recorded *before* its first byte. Each
    // window needs a binary search and subtraction, even with a full day's data.
    private readonly record struct Mark(long Minute, long Up, long Down) : IComparable<Mark>
    {
        public int CompareTo(Mark other) => Minute.CompareTo(other.Minute);
    }

    private sealed class Entry(long firstSeen)
    {
        private readonly List<Mark> minutes = [];
        internal long Up, Down, TotalUp, TotalDown, Connections, Last;
        internal readonly long FirstSeen = firstSeen;
        internal Dictionary<string, long>? Hosts;

        private int First(long minute)
        {
            int slot = minutes.BinarySearch(new(minute, 0, 0));
            return slot < 0 ? ~slot : slot;
        }

        internal void Add(long minute, long up, long down)
        {
            if (minutes.Count == 0 || minutes[^1].Minute != minute)
            {
                // Amortize removal, allowing for 25-hour local days at a DST transition.
                if (minutes.Count >= 1600) minutes.RemoveRange(0, First(minute - 1500));
                minutes.Add(new(minute, TotalUp, TotalDown));
            }
            TotalUp += up;
            TotalDown += down;
        }

        internal (long Up, long Down) Since(long minute)
        {
            var slot = First(minute);
            if (slot == minutes.Count) return default;
            var mark = minutes[slot];
            return (TotalUp - mark.Up, TotalDown - mark.Down);
        }
    }

    private readonly Dictionary<(bool Process, string Name, string Path), Entry> entries = [];
    private readonly TrafficCounters counters = new();
    private long last, minuteOffset;
    private double seconds;
    private bool cleared;

    internal void Reset()
    {
        counters.Clear();
        entries.Clear();
        cleared = true;
        last = minuteOffset = 0;
    }

    internal void Observe(TrafficSample[] rows) => Receive(rows, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    private void Receive(TrafficSample[] rows, long now)
    {
        // Only the local clock can move this boundary. Keep minute keys ordered
        // without rewriting every entry or reporting a rate across the jump.
        if (now < last)
        {
            minuteOffset += last / 60_000 - now / 60_000;
            last = now;
        }
        Observe(rows, now);
    }

    private void Observe(TrafficSample[] rows, long now)
    {
        // An older result cannot prove that a connection closed, nor erase history.
        if (now < last) return;
        var minute = now / 60_000 + minuteOffset;
        var deltas = counters.Observe(rows, baseline: cleared);
        seconds = last == 0 ? 0 : (now - last) / 1000d;
        var continuous = seconds is > 0 and < 15;
        foreach (var item in entries.Values) item.Up = item.Down = 0;
        for (int i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            var (up, down, fresh) = deltas[i];
            Add(true, row.Process, row.Path);
            Add(false, row.Source, "");

            void Add(bool process, string name, string path)
            {
                var key = (process, name, path);
                if (!entries.TryGetValue(key, out var entry)) entries[key] = entry = new(now);
                entry.Last = minute;
                if (fresh) entry.Connections++;
                // Device totals include open bytes on first display. After a user
                // clear, both trackers must start from the next observed baseline.
                if ((process && last == 0) || (up == 0 && down == 0)) return;
                if (continuous)
                {
                    entry.Up += up;
                    entry.Down += down;
                }
                if (!process) AddHost(entry, row.Host, up + down);
                entry.Add(minute, up, down);
            }
        }
        if (minute != last / 60_000 + minuteOffset)
            foreach (var (key, item) in entries)
                if (item.Last < minute - 1500) entries.Remove(key);
        last = now;
        cleared = false;
    }

    internal static string Host(JsonElement meta) =>
        meta.Str("host") is { Length: > 0 } host ? host :
        meta.Str("sniffHost") is { Length: > 0 } sniff ? sniff : meta.Str("destinationIP");

    private static void AddHost(Entry item, string host, long bytes)
    {
        if (host.Length == 0) return;
        var hosts = item.Hosts ??= new(StringComparer.OrdinalIgnoreCase);
        // Keep only the largest 64 hosts for a device, as in the original tracker.
        if (hosts.Count >= 64 && !hosts.ContainsKey(host))
        {
            var smallest = hosts.MinBy(pair => pair.Value);
            if (smallest.Value > bytes) return;
            hosts.Remove(smallest.Key);
        }
        hosts[host] = hosts.GetValueOrDefault(host) + bytes;
    }

    internal long? DeviceTotal(string name) =>
        entries.TryGetValue((false, name, ""), out var entry) ? entry.TotalUp + entry.TotalDown : null;

    internal sealed record DeviceStats(string Up, string Down, long Connections, long FirstSeen,
        string? TopHost, (string Label, string Bytes)[] Traffic);

    private string Speed(long delta)
    {
        if (seconds is <= 0 or >= 15) return L("正在采样");
        double rate = delta / seconds;
        return rate < long.MaxValue ? Format.Bytes((long)rate) + "/s" : "—";
    }

    internal DeviceStats? Device(string name)
    {
        if (!entries.TryGetValue((false, name, ""), out var item)) return null;
        return new(Speed(item.Up), Speed(item.Down), item.Connections, item.FirstSeen,
            item.Hosts?.MaxBy(pair => pair.Value).Key, Windows(item).ToArray());
    }

    internal string Rate(bool process, string name, string path) =>
        entries.TryGetValue((process, name, path), out var entry) ? Speed(entry.Up + entry.Down) : L("正在采样");

    internal string Describe(bool process, string name, string path)
    {
        if (!entries.TryGetValue((process, name, path), out var item)) return "";
        var speed = seconds is > 0 and < 15
            ? $"↑ {Speed(item.Up)}   ↓ {Speed(item.Down)}" : L("正在采样");
        var lines = new List<string> { LF($"实时  {speed}    ·   累计观测 {item.Connections} 条连接") };
        foreach (var (label, bytes) in Windows(item)) lines.Add($"{label}   {bytes}");
        return string.Join("\n", lines);
    }

    private IEnumerable<(string Label, string Bytes)> Windows(Entry item)
    {
        var date = DateTimeOffset.FromUnixTimeMilliseconds(last).LocalDateTime.Date;
        var midnight = new DateTimeOffset(date).ToUnixTimeMilliseconds() / 60_000;
        string Pair(long up, long down) => $"↑ {Format.Bytes(up)}   ↓ {Format.Bytes(down)}";
        yield return (L("观测累计"), Pair(item.TotalUp, item.TotalDown));
        foreach (var minutes in new[] { 0, 5, 15, 60, 360, 720, 1440 })
        {
            // Include the minute straddling the rolling cutoff until it expires.
            var start = minuteOffset + (minutes == 0 ? midnight : last / 60_000 - minutes);
            var label = minutes == 0 ? L("今天") : minutes < 60 ? LF($"{minutes} 分钟") : LF($"{minutes / 60} 小时");
            var (up, down) = item.Since(start);
            yield return (label, Pair(up, down));
        }
    }
}
