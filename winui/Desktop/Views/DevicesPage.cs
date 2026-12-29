using System.Net;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Client.Views;

internal sealed partial class DevicesPage : Page, IRefreshPage
{
    private readonly ActiveConnections groups;
    private readonly FrameworkElement hint;
    private string adapters = "";
    private bool closing;
    private int generation;

    public DevicesPage()
    {
        var overview = new HyperlinkButton { Content = L("前往概览"), FontSize = Ui.Scale(11) };
        overview.Click += (_, _) => Navigate("/overview");
        var local = Dashboard.Quiet(L("本机地址"), () => Notice(L("本机地址"), adapters), "\uE968");
        local.Content = AppIcons.Create("Laptop", 16);
        local.Padding = new Thickness(6);
        var text = SettingsLayout.Hint(L("设备按来源 IP 区分。其他设备需通过本机的局域网代理或网关接入，才能在此显示。"));
        hint = Dashboard.Line(text, overview, 420);
        hint.Margin = new Thickness(14, 8, 14, 8);
        hint.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(hint, "DeviceLanHint");
        groups = new ActiveConnections(false, L("关闭该地址的全部连接"), CloseDevice, this, local, hint);
        Content = groups.View;
    }

    public async Task RefreshAsync(CancellationToken token)
    {
        if (closing) return;
        var version = ++generation;
        if (!await groups.Ready(token)) return;
        var snapshot = await Call("mihomo:get-connections");
        var local = await Call("app:list-local-addresses");
        if (token.IsCancellationRequested || version != generation) return;
        var addresses = local.Rows().Select(a => a.Str("address")).ToHashSet();
        adapters = addresses.Count == 0 ? L("未发现本机网卡地址。") :
            string.Join("\n", local.Rows().Select(a => $"{a.Str("name")}   {a.Str("address")}"));

        bool localOnly = true;
        groups.Update(snapshot, (address, connections) =>
        {
            var device = Classify(address, addresses,
                connections.Any(c => c.Get("metadata").Str("type").Equals("tun", StringComparison.OrdinalIgnoreCase)));
            localOnly &= device.Local;
            return device.Kind;
        });
        // Only the running core knows what it actually exposes. A missing or
        // unreadable setting must not imply that the LAN proxy is disabled.
        bool needsHint = false;
        if (localOnly)
        {
            try { needsHint = (await Call("mihomo:get-config")).Get("allow-lan").ValueKind == JsonValueKind.False; }
            catch (CoreException) { /* Optional hint. Keep the live device list available. */ }
        }
        if (!token.IsCancellationRequested && version == generation)
            hint.Visibility = needsHint ? Visibility.Visible : Visibility.Collapsed;
    }

    // The controller reports an address and inbound, not the client's hardware or OS.
    internal static (bool Local, string Kind) Classify(string address, HashSet<string> local, bool tun)
    {
        if (!IPAddress.TryParse(address, out var ip)) return (false, L("未知地址"));
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return (true, L("本机 · 回环地址"));
        var bytes = ip.GetAddressBytes();
        if (bytes is [198, 18 or 19, _, _]) return (true, L("本机 · TUN"));
        if (local.Contains(ip.ToString())) return (true, tun ? L("本机 · TUN") : L("本机"));
        if (bytes is [10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _] or [169, 254, _, _]
            || ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal)
            return (false, tun ? L("局域网设备 · 网关") : L("局域网设备 · 代理"));
        return (false, L("其他地址"));
    }

    private async Task CloseDevice(ActiveConnections.Group group)
    {
        var ids = group.Items.ToDictionary(c => c.Str("id"), c => c.Str("start"));
        if (!IPAddress.TryParse(group.Name, out _) || ids.ContainsKey(""))
            throw new InvalidOperationException(L("缺少有效来源地址或连接标识，无法断开。"));
        if (!await Confirm(L("断开设备连接"), LF($"仅断开 {group.Title} 的这 {ids.Count} 条连接，不影响新建连接。确定继续吗？")) || !IsLoaded) return;
        bool Original(TrafficSample row)
        {
            if (!ids.TryGetValue(row.Id, out var start) || start != row.Start) return false;
            if (row.Source != group.Name)
                throw new InvalidOperationException(L("缺少有效来源地址或连接标识，无法断开。"));
            return true;
        }
        closing = true;
        generation++;
        string? error = null;
        try
        {
            // The confirmation can stay open across reconnects and kernel restarts.
            // Recheck the original identities before issuing any close command.
            var current = TrafficSample.Read(await Call("mihomo:get-connections"));
            if (!IsLoaded) return;
            var targets = current.Where(Original).Select(c => c.Id).ToArray();
            foreach (var batch in targets.Chunk(4))
            {
                try { await Task.WhenAll(batch.Select(id => Call("mihomo:close-connection", id))); }
                catch (Exception ex) { error ??= ex.Message; }
            }
            var snapshot = await Call("mihomo:get-connections");
            if (!IsLoaded) return;
            var remaining = TrafficSample.Read(snapshot).Count(Original);
            if (remaining > 0)
                throw new InvalidOperationException(LF($"已核对 {ids.Count} 条连接，仍有 {remaining} 条未断开。{error}"));
            await Notice(L("设备连接已断开"), LF($"{group.Name} 原有的 {ids.Count} 条连接均已结束。"));
        }
        catch (Exception) when (!IsLoaded) { }
        finally
        {
            closing = false;
            // A partially successful disconnect also changes the live counts.
            if (IsLoaded) await Ui.Window.RefreshAsync();
        }
    }
}
