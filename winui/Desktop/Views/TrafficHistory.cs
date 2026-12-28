namespace Client.Views;

// Only the active page samples the controller. A gap starts a new baseline instead of inventing a burst.
internal static class TrafficHistory
{
    private sealed class Entry
    {
        internal readonly SortedDictionary<long, (long Up, long Down)> Minutes = [];
        internal long Up, Down, TotalUp, TotalDown, Connections, Last, FirstSeen;
        internal Dictionary<string, long>? Hosts;
    }

    private static readonly Dictionary<(bool Process, string Name, string Path), Entry> Entries = [];
    private static Dictionary<string, (long Up, long Down)> previous = [];
    private static long last;
    private static double seconds;

    internal static void Reset()
    {
        previous.Clear();
        Entries.Clear();
        last = 0;
    }

    internal static void Observe(IEnumerable<JsonElement> connections)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var minute = now / 60000;
        seconds = (now - last) / 1000d;
        var continuous = seconds is > 0 and < 15;
        last = now;
        foreach (var pair in Entries.ToArray())
        {
            var item = pair.Value;
            if (item.Last <= minute - 1440 || minute < item.Last) Entries.Remove(pair.Key);
            item.Up = item.Down = 0;
        }
        var next = new Dictionary<string, (long Up, long Down)>();
        foreach (var connection in connections)
        {
            var id = connection.Str("id");
            var up = connection.Int("upload");
            var down = connection.Int("download");
            if (id.Length == 0 || !next.TryAdd(id, (up, down))) continue;
            var fresh = !previous.TryGetValue(id, out var before);
            var deltaUp = continuous ? Math.Max(0, up - before.Up) : 0;
            var deltaDown = continuous ? Math.Max(0, down - before.Down) : 0;
            var meta = connection.Get("metadata");
            Add(true, meta.Str("process").Trim(), meta.Str("processPath").Trim());
            Add(false, meta.Str("sourceIP"), "");

            void Add(bool process, string name, string path)
            {
                var key = (process, name, path);
                if (!Entries.TryGetValue(key, out var entry)) Entries[key] = entry = new() { FirstSeen = now };
                entry.Last = minute;
                if (fresh) entry.Connections++;
                entry.Up += deltaUp;
                entry.Down += deltaDown;
                // The device list also counts bytes already present in its first
                // snapshot. They have no measured interval and must not affect speed.
                var addedUp = !process && !continuous ? Math.Max(0, up - before.Up) : deltaUp;
                var addedDown = !process && !continuous ? Math.Max(0, down - before.Down) : deltaDown;
                if (addedUp == 0 && addedDown == 0) return;
                if (!process) AddHost(entry, Host(meta), addedUp + addedDown);
                entry.TotalUp += addedUp;
                entry.TotalDown += addedDown;
                var buckets = entry.Minutes;
                var bucket = buckets.GetValueOrDefault(minute);
                buckets[minute] = (bucket.Up + addedUp, bucket.Down + addedDown);
                while (buckets.First().Key <= minute - 1440) buckets.Remove(buckets.First().Key);
            }
        }
        previous = next;
    }

    internal static string Host(JsonElement meta) =>
        meta.Str("host") is { Length: > 0 } host ? host :
        meta.Str("sniffHost") is { Length: > 0 } sniff ? sniff : meta.Str("destinationIP");

    private static void AddHost(Entry item, string host, long bytes)
    {
        if (host.Length == 0) return;
        var hosts = item.Hosts ??= new(StringComparer.OrdinalIgnoreCase);
        // Keep only the largest 64 hosts for a device, as in the original tracker.
        if (!hosts.ContainsKey(host) && hosts.Count >= 64)
        {
            var smallest = hosts.MinBy(pair => pair.Value);
            if (smallest.Value > bytes) return;
            hosts.Remove(smallest.Key);
        }
        hosts[host] = hosts.GetValueOrDefault(host) + bytes;
    }

    internal static long? DeviceTotal(string name) =>
        Entries.TryGetValue((false, name, ""), out var entry) ? entry.TotalUp + entry.TotalDown : null;

    internal sealed record DeviceStats(string Up, string Down, long Connections, long FirstSeen,
        string? TopHost, (string Label, string Bytes)[] Traffic);

    internal static DeviceStats? Device(string name)
    {
        if (!Entries.TryGetValue((false, name, ""), out var item)) return null;
        string Speed(long delta) => seconds is > 0 and < 15
            ? Format.Bytes((long)(delta / seconds)) + "/s" : L("正在采样");
        return new(Speed(item.Up), Speed(item.Down), item.Connections, item.FirstSeen,
            item.Hosts?.MaxBy(pair => pair.Value).Key, Windows(item).ToArray());
    }

    internal static string Rate(bool process, string name, string path)
    {
        if (seconds is <= 0 or >= 15 || !Entries.TryGetValue((process, name, path), out var entry))
            return L("正在采样");
        return Format.Bytes((long)((entry.Up + (double)entry.Down) / seconds)) + "/s";
    }

    internal static string Describe(bool process, string name, string path)
    {
        if (!Entries.TryGetValue((process, name, path), out var item)) return "";
        var speed = seconds is > 0 and < 15
            ? $"↑ {Format.Bytes((long)(item.Up / seconds))}/s   ↓ {Format.Bytes((long)(item.Down / seconds))}/s" : L("正在采样");
        var lines = new List<string> { LF($"实时  {speed}    ·   累计观测 {item.Connections} 条连接") };
        foreach (var (label, bytes) in Windows(item)) lines.Add($"{label}   {bytes}");
        return string.Join("\n", lines);
    }

    private static IEnumerable<(string Label, string Bytes)> Windows(Entry item)
    {
        var minute = last / 60000;
        var midnight = new DateTimeOffset(DateTime.Today).ToUnixTimeMilliseconds() / 60000;
        string Pair(long up, long down) => $"↑ {Format.Bytes(up)}   ↓ {Format.Bytes(down)}";
        yield return (L("观测累计"), Pair(item.TotalUp, item.TotalDown));
        foreach (var minutes in new[] { 0, 5, 15, 60, 360, 720, 1440 })
        {
            var start = minutes == 0 ? midnight : minute - minutes + 1;
            var label = minutes == 0 ? L("今天") : minutes < 60 ? LF($"{minutes} 分钟") : LF($"{minutes / 60} 小时");
            long up = 0, down = 0;
            foreach (var (time, value) in item.Minutes)
                if (time >= start) { up += value.Up; down += value.Down; }
            yield return (label, Pair(up, down));
        }
    }
}
