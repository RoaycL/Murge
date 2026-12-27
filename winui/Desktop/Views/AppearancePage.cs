using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace Client.Views;

internal sealed partial class AppearancePage : NativePage
{
    private static string ThemePath => Path.Combine(Ui.DataDirectory, "winui-theme.txt");

    internal static string ReadTheme()
    {
        try
        {
            return File.ReadAllText(ThemePath).Trim() switch
            {
                "light" => "light",
                "dark" => "dark",
                _ => "system"
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "system";
        }
    }

    protected override async Task LoadAsync(CancellationToken token)
    {
        var style = await Call("ui-style:get");
        token.ThrowIfCancellationRequested();
        string[] themes = ["system", "light", "dark"];
        var choice = new ComboBox
        {
            Header = "颜色模式",
            ItemsSource = new[] { "跟随系统", "浅色", "深色" },
            SelectedIndex = Array.IndexOf(themes, ReadTheme()),
            MinWidth = 160
        };
        Body.Children.Clear();
        Body.Children.Add(Card("窗口主题", Row(choice, ActionButton("应用主题", () =>
        {
            var theme = themes[choice.SelectedIndex];
            var folder = Directory.CreateDirectory(Ui.DataDirectory);
            var temp = Path.Combine(folder.FullName, Path.GetRandomFileName());
            try
            {
                File.WriteAllText(temp, theme);
                File.Move(temp, ThemePath, true);
            }
            finally { File.Delete(temp); }
            ApplyAppearance(theme);
            return Task.CompletedTask;
        }, true))));
        string[] scales = ["small", "default", "large", "larger"];
        var size = new ComboBox { Header = "字号", ItemsSource = new[] { "小", "标准", "大", "更大" },
            SelectedIndex = Math.Max(0, Array.IndexOf(scales, style.Str("fontScale", "default"))), MinWidth = 130 };
        var font = new TextBox { Header = "字体", Text = style.Str("fontFamily"), PlaceholderText = "跟随系统", Width = 220 };
        var accent = new TextBox { Header = "强调色", Text = style.Str("accent"), Width = 150, MaxLength = 7, PlaceholderText = "#0078D4" };
        var preview = Label("显示效果预览  ·  Windows  123");
        void Preview()
        {
            preview.FontSize = size.SelectedIndex switch { 0 => 13, 2 => 15, 3 => 16, _ => 14 };
            preview.FontFamily = DisplayFont(font.Text);
        }
        size.SelectionChanged += (_, _) => Preview();
        font.TextChanged += (_, _) => Preview();
        Preview();
        Body.Children.Add(Card("文本与强调色", Row(font, size, accent), preview,
            Label("留空使用系统默认值。网页版自定义 CSS 会保留，原生控件不加载 CSS。", true),
            Row(ActionButton("应用样式", async () =>
            {
                var color = accent.Text.Trim().ToLowerInvariant();
                if (color.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(color, "^#[0-9a-f]{6}$"))
                    throw new ArgumentException("请填写六位十六进制颜色，例如 #0078D4。");
                if (size.SelectedIndex < 0) throw new ArgumentException("请选择字号。");
                var saved = await Call("ui-style:set", new { accent = color, fontFamily = font.Text.Trim(), fontScale = scales[size.SelectedIndex] });
                ApplyStyle(saved);
                if (font.Text.Trim().Length > 0 && saved.Str("fontFamily").Length == 0)
                    throw new ArgumentException("无法识别字体名称，已恢复系统字体。");
                await Notice("样式已保存", "部分控件会在重新打开页面后采用新样式。");
            }, true), ActionButton("重置", () =>
            {
                size.SelectedIndex = 1;
                accent.Text = font.Text = "";
                return Task.CompletedTask;
            }))));
        Body.Children.Add(Card("导航", ActionButton("自定义侧栏", () =>
        {
            Navigate("/sidebar");
            return Task.CompletedTask;
        })));
        Body.Children.Add(Card("辅助功能", Label("对比度、动画和透明效果跟随 Windows 设置。", true),
            Row(ActionButton("对比度主题", () => OpenSettings("easeofaccess-highcontrast")),
                ActionButton("视觉效果", () => OpenSettings("easeofaccess-visualeffects")))));
    }

    private static async Task OpenSettings(string section)
    {
        if (!await Launcher.LaunchUriAsync(new Uri($"ms-settings:{section}")))
            throw new InvalidOperationException("无法打开 Windows 设置，请在系统设置的“辅助功能”中调整。");
    }
}
