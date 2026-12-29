using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Client.Views;

// One lookup per network context. A request may finish after navigation or a
// route change. Its result belongs to the object that issued it, never its successor.
internal sealed partial class ActivitySession
{
    internal ExitLookup Exit { get; private set; } = new();
    partial void ResetIp() => Exit = new();

    private static string ManualFile => Path.Combine(Ui.DataDirectory, "activity-ip-manual");
    private bool? automatic;
    internal bool AutoIp => automatic ??= !Smoke.Enabled && !File.Exists(ManualFile);

    internal void SetAutoIp(bool enabled)
    {
        if (enabled) File.Delete(ManualFile);
        else
        {
            Directory.CreateDirectory(Ui.DataDirectory);
            File.WriteAllText(ManualFile, "");
        }
        automatic = enabled;
    }
}

internal sealed class ExitLookup
{
    private readonly Dictionary<string, (JsonElement State, JsonElement LastGood, long Next)> rows = new();
    internal JsonElement Current { get; private set; }
    internal string? Error { get; private set; }
    private Task? pending;
    private long next;
    internal bool Busy => pending is { IsCompleted: false };
    internal Task Pending => pending ?? Task.CompletedTask;
    internal bool Due => !Busy && Environment.TickCount64 >= next;
    internal bool NeedsLookup(string id) => Environment.TickCount64 >= rows.GetValueOrDefault(id).Next;
    internal JsonElement State(string id) => rows.GetValueOrDefault(id).State;
    internal JsonElement Metadata(string id) => rows.GetValueOrDefault(id).LastGood.Get("metadata");

    internal Task Resolve(Func<Task<JsonElement>> read) => Busy ? pending! : pending = Load(read);

    private void Record(JsonElement result, bool selected)
    {
        var id = result.Str("provider");
        if (id.Length == 0) throw new InvalidOperationException(L("数据源返回了无法解析的响应"));
        bool ready = result.Str("phase") == "ready" && result.Get("metadata").Str("ip").Length != 0;
        var lastGood = ready ? result : rows.GetValueOrDefault(id).LastGood;
        long retry = Environment.TickCount64 + (ready ? 30 * 60_000 : 120_000);
        rows[id] = (result, lastGood, result.Str("phase") == "idle" ? 0 : retry);
        if (!selected) return;
        Current = lastGood;
        Error = ready || result.Str("phase") == "idle" ? null : L(result.Str("error", "查询失败，请重试"));
        next = retry;
    }

    private async Task Load(Func<Task<JsonElement>> read)
    {
        try { Record(await read(), true); }
        catch (Exception error)
        {
            Error = error.Message;
            next = Environment.TickCount64 + 120_000;
        }
    }

    internal Task ResolveRows(string[] ids, string selected, Func<Task<JsonElement>> read)
    {
        async Task LoadRows()
        {
            JsonElement snapshot = default;
            string? failure = null;
            try { snapshot = await read(); }
            catch (Exception error) { failure = error.Message; }
            foreach (var id in ids)
            {
                var state = snapshot.Get("results").Rows().FirstOrDefault(r => r.Str("providerId") == id).Get("state");
                if (state.Str("provider") != id || state.Str("phase") != "error" &&
                    (state.Str("phase") != "ready" || state.Get("metadata").Str("ip").Length == 0))
                    state = JsonSerializer.SerializeToElement(new { provider = id, phase = "error",
                        error = failure ?? L("数据源返回了无法解析的响应") });
                Record(state, id == selected);
            }
        }
        return Busy ? pending! : pending = LoadRows();
    }
}

internal sealed partial class ActivityPage
{
    private readonly Button ipButton;
    private ExitLookup? displayedExit;
    private Action? refreshIpTable;

    private void RestoreIpFromSession()
    {
        var session = Ui.Window.Activity;
        var lookup = session.Exit;
        if (displayedExit != lookup)
        {
            ClearIp();
            displayedExit = lookup;
            PresentExit(lookup);
            if (lookup.Busy) _ = FetchIp(false);
        }
        if (session.AutoIp && lookup.Due && !drawer.IsPaneOpen && !Smoke.Enabled)
            _ = FetchIp(false);
    }

    private Task ToggleIp()
    {
        if (ip.Text.Length != 0) return HideIp();
        if (externalIp == null) return QueryIp();
        RevealIp(externalIp, ++ipRequest);
        return Task.CompletedTask;
    }

    private Task QueryIp() => FetchIp(true);

    private async Task FetchIp(bool reveal)
    {
        var lookup = Ui.Window.Activity.Exit;
        int request = ++ipRequest;
        ip.Text = "";
        external.Text = externalIp == null ? L("正在查询出口 IP…") : Mask(externalIp);
        // The backend's provider cache is not scoped to the route. Only reuse
        // this session's reading. A new route always needs a fresh measurement.
        await lookup.Resolve(() => Smoke.Enabled
            ? throw new InvalidOperationException("Smoke mode must not query external providers.")
            : Call("network-metadata:resolve", true));
        if (!IsLoaded || lookup != Ui.Window.Activity.Exit) return;
        // Hiding the address invalidates permission to reveal it, not the
        // measurement. The table must also leave its busy state.
        PresentExit(lookup);
        if (request == ipRequest && reveal && lookup.Error == null && externalIp != null)
            RevealIp(externalIp, request);
    }

    private void PresentExit(ExitLookup lookup)
    {
        var metadata = lookup.Current.Get("metadata");
        externalIp = metadata.Str("ip") is { Length: > 0 } address ? address : null;
        if (ip.Text != externalIp) ip.Text = "";
        external.Text = ip.Text.Length != 0 ? ip.Text : externalIp != null ? Mask(externalIp)
            : lookup.Busy ? L("正在查询出口 IP…")
            : lookup.Error != null ? L("点击重试") : "—";
        geography.Text = lookup.Error ?? (externalIp == null ? "" : string.Join("  ", new[]
        {
            externalIp.Contains(':') ? "IPv6" : "IPv4", metadata.Str("country"), metadata.Str("city"), metadata.Str("asn")
        }.Where(value => value.Length > 0)));
        ToolTipService.SetToolTip(ipButton, lookup.Error ?? (externalIp == null ? L("点击查询出口 IP") : external.Text));
        AutomationProperties.SetHelpText(ipButton, lookup.Error ?? "");
        refreshIpTable?.Invoke();
    }
}
