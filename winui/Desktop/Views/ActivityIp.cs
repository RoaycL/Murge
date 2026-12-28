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
    internal Dictionary<string, JsonElement> Results { get; } = new();
    internal JsonElement Current { get; private set; }
    internal string? Error { get; private set; }
    private Task? pending;
    private long next;
    internal bool Busy => pending is { IsCompleted: false };
    internal bool Due => !Busy && Environment.TickCount64 >= next;

    internal Task Resolve(Func<Task<JsonElement>> read) => Busy ? pending! : pending = Load(read);

    private async Task Load(Func<Task<JsonElement>> read)
    {
        try
        {
            var result = await read();
            var provider = result.Str("provider");
            if (provider.Length != 0) Results[provider] = result;
            if (result.Str("phase") == "ready" && result.Get("metadata").Str("ip").Length != 0)
            {
                Current = result;
                Error = null;
                next = Environment.TickCount64 + 30 * 60_000;
                return;
            }
            if (Current.Str("provider") != provider) Current = default;
            Error = result.Str("phase") == "idle" ? null : L(result.Str("error", "查询失败，请重试"));
        }
        catch (Exception error) { Error = error.Message; }
        // A failed refresh must neither erase a good reading nor poll every second.
        next = Environment.TickCount64 + 120_000;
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
