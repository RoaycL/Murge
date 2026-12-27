using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace Client.Views;

internal sealed partial class AboutPage : NativePage
{
    private readonly TextBlock status = Caption("");
    private readonly TextBlock notes = Label("", true);
    private readonly Button check, download, install, beta;
    private readonly ContentControl actions = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, Visibility = Visibility.Collapsed };
    private bool includeBeta, busy;
    private int generation;
    private string phase = "";

    public override bool AutoRefresh => !busy && phase is "checking" or "available" or "downloading";

    public AboutPage()
    {
        check = ActionButton(L("检查更新"), () => Update("updates:check"), true);
        download = ActionButton(L("下载更新"), () => Update("updates:download"), true);
        install = ActionButton(L("重启并安装"), async () =>
        {
            if (await Confirm(L("重启并安装"), L("应用将退出并安装已验证的更新，安装完成后重新启动。请先保存工作。")))
                await Update("updates:install");
        }, true);
        beta = ActionButton(L("包括 Beta 版本"), () => Update("app-settings:set"));
        actions.Content = Row(beta, check, download, install);
        status.Text = L("正在读取更新状态…");
        notes.Visibility = Visibility.Collapsed;
    }

    private static TextBlock Caption(string text) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, Style = StyleFor("ColumnLabel"),
        FontSize = Ui.Scale(11), IsTextSelectionEnabled = true
    };

    // Same 64-unit mark as BrandMark.vue, drawn at native DPI.
    private static Viewbox BrandMark()
    {
        var white = new SolidColorBrush(Microsoft.UI.Colors.White);
        var ink = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 17, 18, 22));
        static Polyline Stroke(Brush color, double width, params Point[] points)
        {
            var line = new Polyline
            {
                Stroke = color, StrokeThickness = width, StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                Points = new PointCollection()
            };
            foreach (var point in points) line.Points.Add(point);
            return line;
        }
        var canvas = new Canvas { Width = 64, Height = 64, Children =
        {
            new Border { Width = 60, Height = 60, Margin = new Thickness(2), CornerRadius = new CornerRadius(14), Background = white },
            Stroke(ink, 13, new(15, 48), new(15, 18), new(16, 15), new(19, 14), new(22, 15),
                new(32, 25), new(42, 15), new(45, 14), new(48, 15), new(49, 18), new(49, 48)),
            Stroke(white, 9, new(22, 35), new(29, 42), new(32, 43.5), new(35, 42), new(43, 35)),
            Stroke(ink, 7, new(29.5, 47), new(39.5, 38))
        }};
        return new Viewbox { Width = 38, Height = 38, Child = canvas };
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
            var platform = info.Str("platform") == "win32" ? "Windows" : info.Str("platform");
            var name = Dashboard.Heading(brand.Str("productName"));
            name.FontSize = Ui.Scale(20);
            var identity = Card("", new StackPanel { Spacing = 4, Children =
            {
                Row(BrandMark(), name), Caption(LF($"版本 {info.Str("version")} · {platform} / {info.Str("arch")}"))
            }});
            identity.Padding = new Thickness(18, 20, 18, 24);
            Body.Children.Add(identity);

            var updates = new StackPanel { Spacing = 6, Children =
            {
                Dashboard.Heading(L("检查并安装更新")),
                Caption(L("发现新版本后将自动下载并校验签名。可立即重启安装，也可在退出应用时安装。")), status
            }};
            Body.Children.Add(Card(L("更新"), Dashboard.Line(updates, actions, stackBelow: 560), notes));

            var links = Row();
            if (Uri.TryCreate(brand.Str("supportUrl"), UriKind.Absolute, out var support) && support.Scheme == "https")
                links.Children.Add(new HyperlinkButton { Content = L("反馈问题"), NavigateUri = support });
            if (Uri.TryCreate(brand.Str("repositoryUrl"), UriKind.Absolute, out var repo) && repo.Scheme == "https")
            {
                var open = new HyperlinkButton { Content = L("打开"), NavigateUri = repo };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(open, L("打开源代码仓库"));
                links.Children.Add(open);
                var project = new StackPanel { Spacing = 4, Children = { Dashboard.Heading(L("源代码仓库")), Caption(repo.AbsoluteUri) } };
                Body.Children.Add(Card(L("支持"), Dashboard.Line(project, links, stackBelow: 420)));
            }
            else if (links.Children.Count > 0) Body.Children.Add(Card(L("支持"), links));
            Body.Children.Add(Card(L("诊断"), Caption(L("收集运行环境、服务和内核状态。分享报告前请检查其中的信息。")),
                Row(ActionButton(L("导出诊断报告"), LogsPage.ExportDiagnostics, true),
                    ActionButton(L("打开日志目录"), () => Call("logs:open-folder")))));
            Body.Children.Add(Caption(brand.Str("copyright")));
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
            "app-settings:set" => L("正在保存更新通道…"),
            "updates:install" => L("正在启动安装程序…"),
            "updates:download" => L("正在下载更新…"),
            _ => L("正在检查更新…")
        };
        try
        {
            if (channel == "app-settings:set")
            {
                var applied = await Call(channel, new { updateIncludeBeta = !includeBeta });
                if (applied.Bool("updateIncludeBeta") == includeBeta)
                    throw new InvalidOperationException(L("更新通道未保存，请刷新并重试。"));
                includeBeta = !includeBeta;
                channel = "updates:get-state";
            }
            var state = await Call(channel);
            if (channel != "updates:install" && IsLoaded) Display(state);
        }
        catch
        {
            status.Text = L("操作失败，请刷新确认更新状态。");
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
            "checking" => L("正在检查更新…"),
            "available" => LF($"可更新到 {version}"),
            "downloading" => state.Get("progress").Get("percent") is { ValueKind: JsonValueKind.Number } percent
                ? LF($"正在下载 {version}   {percent.GetDouble():0.#}%") : LF($"正在下载 {version}…"),
            "downloaded" => LF($"{version} 已下载"),
            "not-available" => L("当前已是最新版本。"),
            "error" => state.Str("error", L("检查更新失败。")),
            _ => L("可手动检查新版本。")
        };
        notes.Text = state.Str("releaseNotes");
        notes.Visibility = notes.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        check.Visibility = phase is "checking" or "downloading" or "available" || state.Bool("canInstall")
            ? Visibility.Collapsed : Visibility.Visible;
        install.Visibility = state.Bool("canInstall") ? Visibility.Visible : Visibility.Collapsed;
        download.Visibility = phase == "available" ? Visibility.Visible : Visibility.Collapsed;
        beta.Visibility = state.Bool("channelsSupported") ? Visibility.Visible : Visibility.Collapsed;
        beta.Content = includeBeta ? L("切回稳定版") : L("包括 Beta 版本");
    }
}
