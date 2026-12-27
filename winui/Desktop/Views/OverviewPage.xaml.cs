using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Controls;

namespace Client.Views;

public sealed partial class OverviewPage : Page, IRefreshPage
{
    private int _refresh;

    public OverviewPage()
    {
        InitializeComponent();
        Unloaded += (_, _) => ++_refresh;
    }

    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var request = ++_refresh;
        var data = await Core.OverviewAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (request != _refresh) return;

        UploadValue.Text = Format.Bytes(data.Upload);
        DownloadValue.Text = Format.Bytes(data.Download);
        ConnectionsValue.Text = data.Connections.ToString("N0");
        MemoryValue.Text = Format.Bytes(data.Memory);
        VersionValue.Text = string.IsNullOrWhiteSpace(data.Version) ? "—" : data.Version;
        ModeValue.Text = data.Mode.ToLowerInvariant() switch
        {
            "rule" => "规则",
            "global" => "全局",
            "direct" => "直连",
            "" => "—",
            _ => data.Mode
        };
        TunValue.Text = data.Tun ? "已启用" : "未启用";
        MixedValue.Text = data.MixedPort > 0 ? data.MixedPort.ToString() : "未启用";
        ControllerValue.Text = data.ControllerPort > 0 ? data.ControllerPort.ToString() : "—";
    }
}
