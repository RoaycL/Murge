using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Client.Views;

internal sealed partial class AboutPage : NativePage
{
    private readonly TextBlock status = Label("");
    private readonly TextBlock notes = Label("", true);
    private readonly Button check, download, install, beta;
    private readonly ContentControl actions = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, Visibility = Visibility.Collapsed };
    private bool includeBeta, busy;
    private int generation;
    private string phase = "";

    public override bool AutoRefresh => !busy && phase is "checking" or "downloading";

    public AboutPage()
    {
        check = ActionButton("检查更新", () => Update("updates:check"), true);
        download = ActionButton("下载更新", () => Update("updates:download"), true);
        install = ActionButton("重启并安装", async () =>
        {
            if (await Confirm("重启并安装", "应用将退出并安装已下载的版本。正式更新可能将 WinUI 预览版替换为原版界面。请先保存工作。"))
                await Update("updates:install");
        }, true);
        beta = ActionButton("包括 Beta 版本", () => Update("app-settings:set"));
        actions.Content = Row(check, download, install, beta);
        status.Text = "正在读取更新状态…";
        notes.Visibility = Visibility.Collapsed;
    }

    protected override async Task LoadAsync(CancellationToken token)
    {
        if (busy) return;
        var version = ++generation;
        if (Body.Children.Count == 0)
        {
            var brand = await Call("app:get-brand");
            var info = await Call("app:get-info");
            token.ThrowIfCancellationRequested();
            var links = Row();
            foreach (var (key, title) in new[] { ("repositoryUrl", "项目主页"), ("supportUrl", "反馈问题") })
                if (Uri.TryCreate(brand.Str(key), UriKind.Absolute, out var url) && url.Scheme == "https")
                    links.Children.Add(new HyperlinkButton { Content = title, NavigateUri = url });
            var platform = info.Str("platform") == "win32" ? "Windows" : info.Str("platform");
            Body.Children.Add(Card(brand.Str("productName"), Label("基于 mihomo 内核的桌面网络客户端。"),
                Label($"版本 {info.Str("version")}   ·   {platform} {info.Str("arch")}", true), links));
            Body.Children.Add(Card("应用更新", Label("当前使用 WinUI 3 预览版。更新通道中的安装包可能使用原版界面。", true),
                status, actions, notes));
            Body.Children.Add(Card("故障诊断", Label("收集运行环境、服务和内核状态。分享报告前请检查其中的信息。", true),
                Row(ActionButton("导出诊断报告", LogsPage.ExportDiagnostics),
                    ActionButton("打开日志目录", () => Call("logs:open-folder")))));
            Body.Children.Add(Label(brand.Str("copyright"), true));
        }
        var settings = await Call("app-settings:get");
        var state = await Call("updates:get-state");
        token.ThrowIfCancellationRequested();
        if (version != generation || busy) return;
        includeBeta = settings.Bool("updateIncludeBeta");
        Display(state);
    }

    private async Task Update(string channel)
    {
        if (busy) return;
        generation++;
        busy = true;
        actions.IsEnabled = false;
        status.Text = channel switch
        {
            "app-settings:set" => "正在保存更新通道…",
            "updates:install" => "正在启动安装程序…",
            "updates:download" => "正在下载更新…",
            _ => "正在检查更新…"
        };
        try
        {
            if (channel == "app-settings:set")
            {
                var applied = await Call(channel, new { updateIncludeBeta = !includeBeta });
                if (applied.Bool("updateIncludeBeta") == includeBeta)
                    throw new InvalidOperationException("更新通道未保存，请刷新并重试。");
                includeBeta = !includeBeta;
                channel = "updates:get-state";
            }
            var state = await Call(channel);
            if (channel != "updates:install" && IsLoaded) Display(state);
        }
        catch
        {
            status.Text = "操作失败，请刷新确认更新状态。";
            throw;
        }
        finally
        {
            busy = false;
            actions.IsEnabled = phase is not ("checking" or "downloading");
        }
        if (IsLoaded && AutoRefresh) await Ui.Window.RefreshAsync();
    }

    private void Display(JsonElement state)
    {
        phase = state.Str("phase");
        actions.Visibility = Visibility.Visible;
        actions.IsEnabled = phase is not ("checking" or "downloading");
        var version = state.Str("availableVersion");
        status.Text = phase switch
        {
            "checking" => "正在检查更新…",
            "available" => $"可更新到 {version}",
            "downloading" => state.Get("progress").Get("percent") is { ValueKind: JsonValueKind.Number } percent
                ? $"正在下载 {version}   {percent.GetDouble():0.#}%" : $"正在下载 {version}…",
            "downloaded" => $"{version} 已下载",
            "not-available" => "当前已是最新版本。",
            "error" => state.Str("error", "检查更新失败。"),
            _ => "可手动检查新版本。"
        };
        notes.Text = state.Str("releaseNotes");
        notes.Visibility = notes.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        check.Visibility = phase is "checking" or "downloading" or "available" || state.Bool("canInstall")
            ? Visibility.Collapsed : Visibility.Visible;
        install.Visibility = state.Bool("canInstall") ? Visibility.Visible : Visibility.Collapsed;
        download.Visibility = phase == "available" ? Visibility.Visible : Visibility.Collapsed;
        beta.Visibility = state.Bool("channelsSupported") ? Visibility.Visible : Visibility.Collapsed;
        beta.Content = includeBeta ? "切回稳定版" : "包括 Beta 版本";
    }
}
