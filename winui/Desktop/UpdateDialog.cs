using System.Net;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Client;

internal sealed class UpdateDialog
{
    private readonly TextBlock current = Label("", true);
    private readonly TextBlock notes = Label("");
    private readonly Border announcement;
    private readonly ProgressBar progress = new() { Maximum = 100 };
    private readonly TextBlock status = Label("", true);
    private string? rawNotes;

    internal AppDialog Dialog { get; }

    internal UpdateDialog()
    {
        notes.FontSize = Ui.Scale(12);
        notes.Margin = new Thickness(12);
        AutomationProperties.SetAutomationId(notes, "UpdateNotes");
        AutomationProperties.SetName(notes, L("更新内容"));
        announcement = new Border
        {
            Background = (Brush)Application.Current.Resources["ButtonBackground"],
            CornerRadius = new CornerRadius(8), Child = ScrollContent(notes, 280)
        };
        AutomationProperties.SetAutomationId(progress, "UpdateProgress");
        AutomationProperties.SetName(progress, L("下载更新"));
        var footer = Stack(progress, ScrollContent(status, 100));
        var body = new Grid
        {
            RowSpacing = 12,
            RowDefinitions = { new() { Height = GridLength.Auto }, new(), new() { Height = GridLength.Auto } },
            Children = { current, announcement, footer }
        };
        Grid.SetRow(announcement, 1);
        Grid.SetRow(footer, 2);
        Dialog = Ui.Dialog(L("检查更新"), body, L("重启并安装"), 520);
        Dialog.Accept.IsEnabled = false;
    }

    internal void Display(JsonElement state)
    {
        var phase = state.Str("phase");
        var version = state.Str("availableVersion").TrimStart('v', 'V');
        bool offered = version.Length > 0 && phase is "available" or "downloading" or "downloaded";
        Dialog.TitleText = offered ? LF($"发现新版本 v{version}") : L("检查更新");
        var installed = state.Str("currentVersion").TrimStart('v', 'V');
        current.Text = installed.Length == 0 ? "" : LF($"当前版本 v{installed}");
        current.Visibility = installed.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        announcement.Visibility = offered ? Visibility.Visible : Visibility.Collapsed;
        var raw = state.Str("releaseNotes");
        // Preserve text selection and scroll position on progress notifications.
        if (offered && raw != rawNotes)
        {
            rawNotes = raw;
            var plain = PlainNotes(raw);
            notes.Text = plain.Length == 0 ? L("本次发布未附更新说明。") : plain;
        }
        var percent = Percent(state);
        progress.Visibility = phase == "downloading" ? Visibility.Visible : Visibility.Collapsed;
        progress.IsIndeterminate = phase == "downloading" && percent == null;
        progress.Value = percent ?? 0;
        status.Text = Status(state);
        Dialog.CloseButtonText = offered ? L("稍后") : L("关闭");
        Dialog.Accept.Content = phase == "downloaded" ? L("重启并安装") : L("下载中…");
        Dialog.Accept.Visibility = offered ? Visibility.Visible : Visibility.Collapsed;
        Dialog.Accept.IsEnabled = offered && phase == "downloaded" && state.Bool("canInstall");
    }

    private static double? Percent(JsonElement state)
    {
        var data = state.Get("progress");
        // The core reports zero percent when Content-Length is absent.
        return data.Int("total") > 0 && data.Get("percent") is { ValueKind: JsonValueKind.Number } percent
            ? Math.Clamp(percent.GetDouble(), 0, 100) : null;
    }

    internal static string Status(JsonElement state)
    {
        var version = state.Str("availableVersion");
        var error = state.Str("error").Trim();
        if (error == "当前构建不支持自动更新（仅安装版可用）")
            error = L("当前构建不支持自动更新（仅安装版可用）");
        return state.Str("phase") switch
        {
            "checking" => L("正在检查更新…"),
            "available" => LF($"发现新版本 {version}，正在准备下载。"),
            "downloading" => Percent(state) is double percent
                ? LF($"正在下载 {version}   {percent:0.#}%") : LF($"正在下载 {version}…"),
            "downloaded" when state.Bool("canInstall") => LF($"{version} 已下载并校验，退出应用时也会自动安装。")
                + (error.Length > 0 ? "\n" + LF($"上次检查更新失败 · {error}") : ""),
            "downloaded" => LF($"{version} 已下载"),
            "not-available" => L("当前已是最新版本。"),
            "error" => error.Length == 0 ? L("检查更新失败。") : error,
            _ => L("可手动检查新版本。")
        };
    }

    // Only consume known HTML tags from older feeds. A broad <...> pattern
    // would also erase Markdown links, placeholders and comparison operators.
    private static readonly Regex NoteMarkup = new(
        @"```[\s\S]*?```|`[^`\n]*`|" +
        @"<(?:(?<line>br|hr|/(?:p|li|div|pre|blockquote|h[1-6]|tr))|" +
        @"/?(?:p|li|ul|ol|div|span|h[1-6]|strong|em|b|i|u|s|del|a|img|code|pre|blockquote|table|thead|tbody|tr|td|th))" +
        @"(?:\s+[^<>]*)?/?>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static string PlainNotes(string raw)
    {
        if (!raw.Contains('<')) return raw.Trim();
        bool html = false;
        var plain = NoteMarkup.Replace(raw, match =>
        {
            if (match.Value[0] != '<') return match.Value;
            html = true;
            return match.Groups["line"].Success ? "\n" : "";
        });
        return (html ? WebUtility.HtmlDecode(plain) : plain).Trim();
    }
}
