using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.System;

namespace Client.Views;

internal sealed partial class AppearancePage : NativePage
{
    private Action? _sync;

    public AppearancePage()
    {
        Loaded += (_, _) => Ui.Window.AppearanceChanged += Synchronize;
        Unloaded += (_, _) => Ui.Window.AppearanceChanged -= Synchronize;
    }

    private void Synchronize() => _sync?.Invoke();

    private void Save(DesktopAppearance next)
    {
        try
        {
            next.Save();
            Ui.Window.SetAppearance(next);
        }
        catch (Exception error)
        {
            Synchronize();
            Ui.Window.Report(error, "无法保存窗口外观");
        }
    }

    private static Viewbox PreviewWindow(string theme)
    {
        // Use the same 240 × 75 illustration as ThemePreview, in device-independent units.
        var canvas = new Canvas { Width = 240, Height = 75 };
        void Block(int x, int y, int width, int height, double radius, uint light, uint dark, bool outline = false)
        {
            Brush Fill(uint day, uint night)
            {
                static Color Rgb(uint value) => Color.FromArgb(255, (byte)(value >> 16), (byte)(value >> 8), (byte)value);
                if (theme != "system") return new SolidColorBrush(Rgb(theme == "dark" ? night : day));
                // All rectangles share a single diagonal from (132,0) to (108,75).
                return new LinearGradientBrush
                {
                    MappingMode = BrushMappingMode.Absolute,
                    StartPoint = new(131.5 - x, -0.16 - y), EndPoint = new(132.5 - x, 0.16 - y),
                    GradientStops = { new GradientStop { Color = Rgb(day) }, new GradientStop { Color = Rgb(night), Offset = 1 } }
                };
            }
            var rect = new Border { Width = width, Height = height, CornerRadius = new CornerRadius(radius),
                Background = Fill(light, dark) };
            if (outline)
            {
                rect.BorderThickness = new Thickness(1);
                rect.BorderBrush = Fill(0xc9d3df, 0x3a414e);
            }
            Canvas.SetLeft(rect, x);
            Canvas.SetTop(rect, y);
            canvas.Children.Add(rect);
        }
        Block(0, 0, 240, 75, 0, 0xffffff, 0x111318);
        Block(0, 0, 62, 75, 0, 0xe5ebf2, 0x20242d);
        Block(10, 14, 30, 5, 2.5, 0x1587f8, 0x3d9bff);
        Block(10, 27, 40, 5, 2.5, 0xc9d3df, 0x3a414e);
        Block(10, 40, 34, 5, 2.5, 0xc9d3df, 0x3a414e);
        Block(10, 53, 38, 5, 2.5, 0xc9d3df, 0x3a414e);
        Block(76, 12, 56, 7, 3.5, 0xc9d3df, 0x3a414e);
        Block(76, 29, 70, 34, 6, 0xf2f5f9, 0x1b1f27, true);
        Block(154, 29, 70, 34, 6, 0xf2f5f9, 0x1b1f27, true);
        Block(84, 37, 28, 5, 2.5, 0x1587f8, 0x3d9bff);
        Block(162, 37, 34, 5, 2.5, 0xc9d3df, 0x3a414e);
        return new Viewbox { Child = canvas, MaxHeight = 100, IsHitTestVisible = false };
    }

    private static Grid Preference(string name, TextBlock description, ToggleSwitch toggle)
    {
        var row = new Grid { ColumnSpacing = 14 };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(new StackPanel { Spacing = 3, Children =
            { new TextBlock { Text = name, Style = StyleFor("BodyStrongTextBlockStyle") }, description } });
        toggle.OnContent = toggle.OffContent = "";
        toggle.MinWidth = 0;
        toggle.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(toggle, 1);
        AutomationProperties.SetName(toggle, name);
        row.Children.Add(toggle);
        return row;
    }

    protected override async Task LoadAsync(CancellationToken token)
    {
        var style = await Call("ui-style:get");
        token.ThrowIfCancellationRequested();
        Body.Children.Clear();
        var choices = new Grid { ColumnSpacing = 12 };
        var themes = new[] { ("system", "跟随系统", "随 Windows 自动切换"), ("light", "浅色", "始终使用浅色外观"),
            ("dark", "深色", "始终使用深色外观") };
        Brush BrushFor(string key) => (Brush)Application.Current.Resources[key];
        foreach (var (theme, title, hint) in themes)
        {
            var button = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(10), CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(2),
                Background = BrushFor("CardBackgroundFillColorDefaultBrush"), Tag = theme,
                Content = new StackPanel { IsHitTestVisible = false, Spacing = 6, Children =
                    { PreviewWindow(theme), new TextBlock { Text = title, Style = StyleFor("BodyStrongTextBlockStyle") },
                        new TextBlock { Text = hint, Style = StyleFor("ColumnLabel"), TextWrapping = TextWrapping.Wrap } } }
            };
            AutomationProperties.SetName(button, title);
            button.Click += (_, _) => Save(Ui.Window.Appearance with { Theme = theme });
            Grid.SetColumn(button, choices.ColumnDefinitions.Count);
            choices.ColumnDefinitions.Add(new ColumnDefinition());
            choices.Children.Add(button);
        }
        Body.Children.Add(Stack(new TextBlock { Text = "主题", Style = StyleFor("SectionHeading") }, choices));
        var glass = new ToggleSwitch();
        var contrast = new ToggleSwitch();
        var motion = new ToggleSwitch();
        var material = Label("", true);
        bool syncing = false;
        _sync = () =>
        {
            syncing = true;
            var settings = Ui.Window.Appearance;
            foreach (Button item in choices.Children)
            {
                bool selected = (string)item.Tag == settings.Theme;
                item.BorderBrush = BrushFor(selected ? "AccentFillColorDefaultBrush" : "CardStrokeColorDefaultBrush");
                AutomationProperties.SetItemStatus(item, selected ? "已选择" : "");
            }
            glass.IsOn = settings.Translucent;
            glass.IsEnabled = !Ui.Window.ContrastEnabled;
            contrast.IsOn = settings.HighContrast;
            motion.IsOn = settings.ReduceMotion;
            material.Text = Ui.Window.ContrastEnabled ? "高对比度下使用不透明背景。" :
                !settings.Translucent ? "已关闭磨砂效果，使用不透明背景。" :
                Ui.Window.Material.Length == 0 ? "Windows 当前未启用透明效果或设备不支持，已使用不透明背景。" :
                $"窗口使用 {Ui.Window.Material}，透明度由 Windows 根据系统状态调整。";
            syncing = false;
        };
        Synchronize();
        glass.Toggled += (_, _) => { if (!syncing) Save(Ui.Window.Appearance with { Translucent = glass.IsOn }); };
        contrast.Toggled += (_, _) => { if (!syncing) Save(Ui.Window.Appearance with { HighContrast = contrast.IsOn }); };
        motion.Toggled += (_, _) => { if (!syncing) Save(Ui.Window.Appearance with { ReduceMotion = motion.IsOn }); };
        Body.Children.Add(Card("窗口", Preference("磨砂效果", material, glass)));
        string[] scales = ["small", "default", "large", "larger"];
        var size = new ComboBox { Header = "字号", ItemsSource = new[] { "小", "标准", "大", "更大" },
            SelectedIndex = Math.Max(0, Array.IndexOf(scales, style.Str("fontScale", "default"))), MinWidth = 130 };
        var font = new TextBox { Header = "字体", Text = style.Str("fontFamily"), PlaceholderText = "跟随系统", Width = 220 };
        var accent = new TextBox { Header = "强调色", Text = style.Str("accent"), Width = 150, MaxLength = 7, PlaceholderText = "#1587F8" };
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
                    throw new ArgumentException("请填写六位十六进制颜色，例如 #1587F8。");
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
        Body.Children.Add(Card("辅助功能",
            Preference("高对比度", Label("加强文字与边框对比，始终遵循 Windows 对比度主题。", true), contrast),
            Preference("减少动态效果", Label("关闭页面切换动效，系统控件动画由 Windows 管理。", true), motion),
            Row(ActionButton("对比度主题", () => OpenSettings("easeofaccess-highcontrast")),
                ActionButton("视觉效果", () => OpenSettings("easeofaccess-visualeffects")))));
        Body.Children.Add(Card("导航", ActionButton("自定义侧栏", () =>
        {
            Navigate("/sidebar");
            return Task.CompletedTask;
        })));
    }

    private static async Task OpenSettings(string section)
    {
        if (!await Launcher.LaunchUriAsync(new Uri($"ms-settings:{section}")))
            throw new InvalidOperationException("无法打开 Windows 设置，请在系统设置的“辅助功能”中调整。");
    }
}
