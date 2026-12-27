using System.Net;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Client.Views;

internal sealed partial class DevicesPage : NativePage
{
    private readonly ActiveConnections groups;
    private readonly TextBlock adapters = Label("", true);
    private bool closing;
    private int generation;
    public override bool AutoRefresh => true;

    public DevicesPage()
    {
        groups = new ActiveConnections(false, L("断开所选设备的连接"), CloseDevice);
        Body.Children.Add(groups.View);
        var hint = Label(L("设备按来源 IP 区分。其他设备需通过本机的局域网代理或网关接入，才能在此显示。"), true);
        hint.FontSize = Ui.Scale(11);
        var overview = new HyperlinkButton { Content = L("前往概览"), FontSize = Ui.Scale(11) };
        overview.Click += (_, _) => Navigate("/overview");
        var local = Dashboard.Quiet(L("本机地址"), () => Notice(L("本机地址"), adapters.Text));
        local.FontSize = Ui.Scale(11);
        Body.Spacing = 4;
        Body.Children.Add(Dashboard.Line(hint, Row(overview, local), stackBelow: 450));
    }

    protected override async Task LoadAsync(CancellationToken token)
    {
        if (closing) return;
        var version = ++generation;
        var local = await Call("app:list-local-addresses");
        if (token.IsCancellationRequested || version != generation) return;
        var addresses = local.Rows().Select(a => a.Str("address")).ToHashSet();
        adapters.Text = addresses.Count == 0 ? L("未发现本机网卡地址。") :
            string.Join("\n", local.Rows().Select(a => $"{a.Str("name")}   {a.Str("address")}"));
        if (!await groups.Ready(token)) return;
        var snapshot = await Call("mihomo:get-connections");
        if (token.IsCancellationRequested || version != generation) return;
        groups.Update(snapshot, address =>
        {
            if (!IPAddress.TryParse(address, out var ip)) return L("未知地址");
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (IPAddress.IsLoopback(ip)) return L("本机 · 回环地址");
            if (ip.GetAddressBytes() is [198, 18 or 19, _, _]) return L("本机 · TUN");
            return addresses.Contains(ip.ToString()) ? L("本机 · 网卡地址") : L("来源地址");
        });
    }

    private async Task CloseDevice(ActiveConnections.Group group)
    {
        var ids = group.Items.Select(c => c.Str("id")).ToHashSet();
        if (!IPAddress.TryParse(group.Name, out _) || ids.Contains(""))
            throw new InvalidOperationException(L("缺少有效来源地址或连接标识，无法断开。"));
        if (!await Confirm(L("断开设备连接"), LF($"仅断开 {group.Title} 的这 {ids.Count} 条连接，不影响新建连接。确定继续吗？")) || !IsLoaded) return;
        closing = true;
        generation++;
        string? error = null;
        try
        {
            foreach (var batch in ids.Chunk(4))
            {
                try { await Task.WhenAll(batch.Select(id => Call("mihomo:close-connection", id))); }
                catch (Exception ex) { error ??= ex.Message; }
            }
            var snapshot = await Call("mihomo:get-connections");
            if (!IsLoaded) return;
            var remaining = snapshot.Get("connections").Rows().Count(c => ids.Contains(c.Str("id")));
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
