using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Client.Views;

internal sealed partial class SubStorePage : NativePage
{
    private bool _working;
    private bool _transitioning;
    public override bool AutoRefresh => _transitioning;

    protected override async Task LoadAsync(CancellationToken token)
    {
        if (_working) return;
        var state = await Call("substore:get-state");
        token.ThrowIfCancellationRequested();
        if (_working) return;
        _transitioning = state.Str("phase") is "starting" or "downloading";
        bool enabled = state.Bool("enabled"), proxy = state.Bool("useProxy");
        bool running = state.Str("phase") == "running" && state.Int("port") is > 0 and <= 65535;
        var versions = state.Get("version");
        string phase = state.Str("phase") switch
        {
            "running" => running ? "运行中" : "未获取到有效端口",
            "starting" => "正在启动",
            "downloading" => "正在下载组件",
            "error" => "启动失败",
            _ => enabled ? "已停止" : "已停用"
        };
        var progress = new ProgressBar { IsIndeterminate = true, Visibility = _transitioning ? Visibility.Visible : Visibility.Collapsed };
        var actions = new List<Button>();

        async Task Run(Func<Task> work)
        {
            if (_working) return;
            _working = true;
            foreach (var button in actions) button.IsEnabled = false;
            progress.Visibility = Visibility.Visible;
            try { await work(); }
            finally
            {
                _working = false;
                progress.Visibility = Visibility.Collapsed;
                foreach (var button in actions) button.IsEnabled = true;
                if (IsLoaded) await Ui.Window.RefreshAsync();
            }
        }

        if (!running)
            actions.Add(ActionButton("启动", () => Run(async () =>
            {
                if (!enabled) await Call("app-settings:set", new { subStoreEnabled = true });
                await Call("substore:ensure-running");
            }), true));
        else
        {
            actions.Add(ActionButton("在浏览器中管理订阅", async () =>
            {
                var live = await Call("substore:get-state");
                long port = live.Int("port");
                if (live.Str("phase") != "running" || port is < 1 or > 65535)
                    throw new InvalidOperationException("Sub-Store 已停止，请刷新后重试。");
                string origin = $"http://127.0.0.1:{port}";
                await Call("substore:open-external", $"{origin}/?api={origin}");
            }, true));
            actions.Add(ActionButton("停止本次运行", () => Run(() => Call("substore:stop"))));
        }
        actions.Add(ActionButton("检查并安装更新", () => Run(() => Call("substore:check-update"))));
        actions.Add(ActionButton(proxy ? "改用直连" : "改用代理", () => Run(() => Call("app-settings:set", new { subStoreUseProxy = !proxy }))));
        if (enabled) actions.Add(ActionButton("停用服务", () => Run(() => Call("app-settings:set", new { subStoreEnabled = false }))));
        if (_transitioning) foreach (var button in actions) button.IsEnabled = false;

        Body.Children.Clear();
        Body.Children.Add(Card($"Sub-Store   ·   {phase}",
            Label("首次启动会下载并校验组件。订阅管理界面由本机服务提供，使用默认浏览器打开。", true),
            Label($"连接方式    {(proxy ? "代理" : "直连")}{(running ? $"     本地端口    {state.Int("port")}" : "")}"),
            Label(state.Bool("assetsReady") ? $"前端    {versions.Str("frontend", "—")}     后端    {versions.Str("backend", "—")}" : "组件尚未安装完成。"),
            Row(actions.ToArray()), progress));
        if (state.Str("error").Length > 0)
            Body.Children.Add(new InfoBar { Severity = InfoBarSeverity.Error, Message = state.Str("error"), IsOpen = true });
    }
}
