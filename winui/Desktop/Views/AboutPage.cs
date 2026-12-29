using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace Client.Views;

internal sealed partial class AboutPage : NativePage
{
    private readonly TextBlock status = Caption("");
    private readonly TextBlock notes = Label("", true);
    private readonly Button check, download, install;
    private readonly ToggleSwitch beta = new() { OnContent = "", OffContent = "" };
    private readonly Grid channel;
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
        actions.Content = ActionRow(check, download, install);
        AutomationProperties.SetName(beta, L("包括 Beta 版本"));
        beta.Toggled += async (_, _) =>
        {
            if (beta.IsOn == includeBeta || !beta.IsLoaded || busy) return;
            try { await Update("app-settings:set"); }
            catch (Exception error) { Ui.Window.Report(error, L("更新通道未保存，请刷新并重试。")); }
            finally { beta.IsOn = includeBeta; }
        };
        channel = Dashboard.Line(Description(L("包括 Beta 版本"),
            L("Beta 版本会更早提供新功能，但可能不够稳定。关闭后会等待下一个更高的正式版。")), beta);
        channel.Visibility = Visibility.Collapsed;
        status.Text = L("正在读取更新状态…");
        notes.Visibility = Visibility.Collapsed;
    }

    private static TextBlock Caption(string text) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, Style = StyleFor("ColumnLabel"),
        FontSize = Ui.Scale(11), IsTextSelectionEnabled = true
    };

    private static StackPanel Description(string title, string hint)
    {
        var label = Dashboard.Heading(title);
        label.FontSize = Ui.Scale(13);
        return new StackPanel { Spacing = 4, Children = { label, Caption(hint) } };
    }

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
            Body.Spacing = 23;
            var identity = Card("", Row(BrandMark(), name),
                Caption(LF($"版本 {info.Str("version")} · {platform} / {info.Str("arch")}")));
            if (brand.Str("description") is { Length: > 0 } description)
                ((StackPanel)identity.Child).Children.Add(Caption(description));
            identity.Padding = new Thickness(18);
            Body.Children.Add(identity);

            var updates = Description(L("检查并安装更新"),
                L("发现新版本后将自动下载并校验签名。可立即重启安装，也可在退出应用时安装。"));
            Body.Children.Add(Card(L("更新"), Dashboard.Line(updates, actions, stackBelow: 410), channel, status, notes));

            var links = new StackPanel { Spacing = 13 };
            void Link(string label, string url)
            {
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https") return;
                if (links.Children.Count > 0) links.Children.Add(SettingsLayout.Divider());
                var open = new HyperlinkButton { Content = L("打开"), NavigateUri = uri, FontSize = Ui.Scale(12) };
                AutomationProperties.SetName(open, $"{L("打开")} · {label}");
                links.Children.Add(Dashboard.Line(Description(label, uri.AbsoluteUri), open));
            }
            Link(L("源代码仓库"), brand.Str("repositoryUrl"));
            Link(L("问题与支持"), brand.Str("supportUrl"));
            if (links.Children.Count > 0) Body.Children.Add(Card(L("支持"), links));
            Body.Children.Add(Card(L("诊断"), Caption(L("收集运行环境、服务和内核状态。分享报告前请检查其中的信息。")),
                ActionRow(Dashboard.Quiet(L("打开日志目录"), () => Call("logs:open-folder")),
                    ActionButton(L("网络诊断"), NetworkHealth.ShowAsync),
                    ActionButton(L("导出诊断报告"), LogsPage.ExportDiagnostics, true))));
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
        actions.IsEnabled = beta.IsEnabled = false;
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
            actions.IsEnabled = beta.IsEnabled = phase is not ("checking" or "downloading");
        }
        if (IsLoaded && AutoRefresh) await Ui.Window.RefreshAsync();
    }

    private void Display(JsonElement state)
    {
        phase = state.Str("phase");
        actions.Visibility = Visibility.Visible;
        actions.IsEnabled = beta.IsEnabled = phase is not ("checking" or "downloading");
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
        channel.Visibility = state.Bool("channelsSupported") ? Visibility.Visible : Visibility.Collapsed;
        beta.IsOn = includeBeta;
    }
}
