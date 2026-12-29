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
    private readonly TextBlock notes = Label("");
    private readonly Expander release;
    private readonly Button check, install;
    private readonly ToggleSwitch beta = new() { OnContent = "", OffContent = "" };
    private readonly Grid channel;
    private readonly ContentControl actions = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private bool includeBeta, settingsReady, saving, updating;
    private int generation;
    private string availableVersion = "";
    private string rawNotes = "";

    public AboutPage()
    {
        check = ActionButton(L("检查更新"), () => Ui.Window.CheckUpdatesAsync(), true);
        install = ActionButton(L("重启并安装"), () => Ui.Window.InstallUpdateAsync(availableVersion), true);
        install.Visibility = Visibility.Collapsed;
        actions.Content = ActionRow(check, install);
        release = new Expander
        {
            Header = L("更新内容"), Content = ScrollContent(notes, 180), Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(beta, L("包括 Beta 版本"));
        beta.IsEnabled = false;
        beta.Toggled += async (_, _) =>
        {
            if (!settingsReady || !beta.IsLoaded || saving || beta.IsOn == includeBeta) return;
            var desired = beta.IsOn;
            ++generation;
            saving = true;
            SetEnabled();
            try
            {
                var applied = await Call("app-settings:set", new { updateIncludeBeta = desired });
                if (applied.Bool("updateIncludeBeta", !desired) != desired)
                    throw new InvalidOperationException(L("更新通道未保存，请刷新并重试。"));
                includeBeta = desired;
            }
            catch (Exception error) { Ui.Window.Report(error, L("更新通道未保存，请刷新并重试。")); }
            finally
            {
                beta.IsOn = includeBeta;
                saving = false;
                SetEnabled();
                if (IsLoaded) Ui.Window.RefreshUpdateState();
            }
        };
        channel = Dashboard.Line(Description(L("包括 Beta 版本"),
            L("Beta 版本会更早提供新功能，但可能不够稳定。关闭后会等待下一个更高的正式版。")), beta);
        channel.Visibility = Visibility.Collapsed;
        status.Text = L("正在读取更新状态…");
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
        if (saving) return;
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
            Body.Children.Add(Card(L("更新"), Dashboard.Line(updates, actions, stackBelow: 410), channel, status, release));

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
        token.ThrowIfCancellationRequested();
        if (version != generation || saving) return;
        includeBeta = settings.Bool("updateIncludeBeta");
        beta.IsOn = includeBeta;
        settingsReady = true;
        SetEnabled();
        Ui.Window.RefreshUpdateState();
    }

    private void SetEnabled()
    {
        actions.IsEnabled = !saving && !updating;
        beta.IsEnabled = settingsReady && !saving && !updating;
    }

    internal void Display(JsonElement state)
    {
        var phase = state.Str("phase");
        updating = phase is "checking" or "available" or "downloading";
        availableVersion = state.Str("availableVersion");
        status.Text = UpdateDialog.Status(state);
        var ready = phase == "downloaded" && state.Bool("canInstall") && availableVersion.Length > 0;
        install.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
        check.Style = StyleFor(ready ? "SecondaryAction" : "AccentButtonStyle");
        channel.Visibility = state.Bool("channelsSupported") ? Visibility.Visible : Visibility.Collapsed;
        SetEnabled();
        var raw = state.Str("releaseNotes");
        if (rawNotes != raw)
        {
            rawNotes = raw;
            notes.Text = UpdateDialog.PlainNotes(raw);
            release.IsExpanded = false;
        }
        release.Visibility = notes.Text.Length > 0 && phase is "available" or "downloading" or "downloaded"
            ? Visibility.Visible : Visibility.Collapsed;
    }
}
