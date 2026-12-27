using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.System;

namespace Client.Views;

internal sealed partial class AppearancePage : EditorPage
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
            Ui.Window.Report(error, L("无法保存窗口外观"));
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

    private static Grid Preference(string name, TextBlock description, FrameworkElement control)
    {
        var title = Dashboard.Heading(name);
        title.FontSize = Ui.Scale(13);
        description.FontSize = Ui.Scale(11);
        if (control is ToggleSwitch toggle)
        {
            toggle.OnContent = toggle.OffContent = "";
            toggle.MinWidth = 0;
            toggle.Width = 42;
        }
        AutomationProperties.SetName(control, name);
        var row = Dashboard.Line(new StackPanel { Spacing = 4, Children = { title, description } }, control,
            stackBelow: control is ToggleSwitch ? 0 : 480);
        row.MinHeight = 65;
        row.Padding = new Thickness(14, 10, 14, 10);
        return row;
    }

    private static Border Group(params Grid[] rows)
    {
        foreach (var row in rows.Skip(1))
        {
            row.BorderThickness = new Thickness(0, 1, 0, 0);
            row.BorderBrush = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"];
        }
        var panel = Stack(rows);
        panel.Spacing = 0;
        return new Border { Style = StyleFor("PanelCard"), Padding = new Thickness(0), CornerRadius = new CornerRadius(10), Child = panel };
    }

    protected override async Task LoadAsync(CancellationToken token)
    {
        var style = await Call("ui-style:get");
        token.ThrowIfCancellationRequested();
        ResetEditors();
        Body.Spacing = 25;
        var choices = new Grid { ColumnSpacing = 12, MaxWidth = 804 };
        var ticks = new Dictionary<string, FontIcon>();
        var themes = new[] { ("system", L("跟随系统"), L("自动匹配 Windows 的浅色或深色外观。")), ("light", L("浅色"), L("始终使用浅色界面。")),
            ("dark", L("深色"), L("始终使用深色界面。")) };
        Brush BrushFor(string key) => (Brush)Application.Current.Resources[key];
        foreach (var (theme, title, hint) in themes)
        {
            var tick = new FontIcon { Glyph = "\uE73E", FontSize = 14, Foreground = BrushFor("AccentTextFillColorPrimaryBrush") };
            ticks[theme] = tick;
            var name = Dashboard.Heading(title);
            name.FontSize = Ui.Scale(13);
            name.Margin = new Thickness(0, 6, 0, 0);
            var illustration = new Border { CornerRadius = new CornerRadius(7), Child = PreviewWindow(theme),
                BorderThickness = new Thickness(1), BorderBrush = BrushFor("DividerStrokeColorDefaultBrush") };
            var button = new Button
            {
                VerticalAlignment = VerticalAlignment.Stretch, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(11), CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1),
                VerticalContentAlignment = VerticalAlignment.Top, MinHeight = 157,
                Background = BrushFor("CardBackgroundFillColorDefaultBrush"), Tag = theme,
                Content = new StackPanel { IsHitTestVisible = false, Spacing = 3, Children =
                    { illustration, Dashboard.Line(name, tick),
                        new TextBlock { Text = hint, Style = StyleFor("ColumnLabel"), FontSize = Ui.Scale(10), TextWrapping = TextWrapping.Wrap } } }
            };
            AutomationProperties.SetName(button, title);
            AutomationProperties.SetHelpText(button, hint);
            button.Click += (_, _) => Save(Ui.Window.Appearance with { Theme = theme });
            Grid.SetColumn(button, choices.ColumnDefinitions.Count);
            choices.ColumnDefinitions.Add(new ColumnDefinition());
            choices.Children.Add(button);
        }
        Body.Children.Add(Stack(new TextBlock { Text = L("主题"), Style = StyleFor("SectionHeading") }, choices));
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
                ticks[(string)item.Tag].Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
                item.BorderBrush = BrushFor(selected ? "AccentFillColorDefaultBrush" : "CardStrokeColorDefaultBrush");
                if (selected && !Ui.Window.ContrastEnabled)
                {
                    var color = ((SolidColorBrush)BrushFor("AccentFillColorDefaultBrush")).Color;
                    color.A = 20;
                    item.Background = new SolidColorBrush(color);
                }
                else item.Background = BrushFor("CardBackgroundFillColorDefaultBrush");
                AutomationProperties.SetItemStatus(item, selected ? L("已选择") : "");
            }
            glass.IsOn = Ui.Window.Material.Length != 0;
            glass.IsEnabled = Ui.Window.TransparencyAvailable && (!settings.Translucent || glass.IsOn);
            contrast.IsOn = Ui.Window.ContrastEnabled;
            contrast.IsEnabled = !Ui.Window.SystemContrast;
            motion.IsOn = settings.ReduceMotion;
            material.Text = Ui.Window.ContrastEnabled ? L("高对比度下使用不透明背景。") :
                !Ui.Window.TransparencyAvailable ? L("Windows 已关闭透明效果。可在系统的“视觉效果”中调整。") :
                !settings.Translucent ? L("已关闭磨砂效果，使用不透明背景。") :
                Ui.Window.Material.Length == 0 ? L("Windows 当前未启用透明效果或设备不支持，已使用不透明背景。") :
                LF($"窗口使用 {Ui.Window.Material}，透明度由 Windows 根据系统状态调整。");
            syncing = false;
        };
        Synchronize();
        glass.Toggled += (_, _) => { if (!syncing) Save(Ui.Window.Appearance with { Translucent = glass.IsOn }); };
        contrast.Toggled += (_, _) => { if (!syncing) Save(Ui.Window.Appearance with { HighContrast = contrast.IsOn }); };
        motion.Toggled += (_, _) => { if (!syncing) Save(Ui.Window.Appearance with { ReduceMotion = motion.IsOn }); };
        Body.Children.Add(Stack(Dashboard.Heading(L("窗口"), true), Group(Preference(L("磨砂半透明背景"), material, glass))));
        string[] scales = ["small", "default", "large", "larger"];
        var size = new SelectorBar();
        foreach (var name in new[] { L("小"), L("标准"), L("大"), L("特大") }) size.Items.Add(new SelectorBarItem { Text = name });
        size.SelectedItem = size.Items[Math.Max(0, Array.IndexOf(scales, style.Str("fontScale", "default")))];
        int SizeIndex() => size.SelectedItem == null ? -1 : size.Items.IndexOf(size.SelectedItem);
        var font = new TextBox { Text = style.Str("fontFamily"), PlaceholderText = L("系统默认"), Width = 260 };
        var accent = new TextBox { Header = L("自定义强调色"), Text = style.Str("accent"), PlaceholderText = "#1587F8", IsSpellCheckEnabled = false };
        AutomationProperties.SetName(accent, L("强调色十六进制值"));
        var palette = AccentPalette(accent);
        var edits = Track();
        edits.Watch(() => (SizeIndex(), font.Text.Trim(), accent.Text.Trim().ToLowerInvariant()));
        var validation = Label("", true);
        validation.Visibility = Visibility.Collapsed;
        var preview = Label(L("显示效果预览  ·  Windows  123"));
        void Preview()
        {
            preview.FontSize = SizeIndex() switch { 0 => 13, 2 => 15, 3 => 16, _ => 14 };
            preview.FontFamily = DisplayFont(font.Text);
        }
        size.SelectionChanged += (_, _) => Preview();
        font.TextChanged += (_, _) => Preview();
        Preview();
        var apply = new ContentControl
        {
            Content = ActionButton(L("应用样式"), async () =>
            {
                var color = accent.Text.Trim().ToLowerInvariant();
                if (SizeIndex() < 0) throw new ArgumentException(L("请选择字号。"));
                var requestedFont = font.Text.Trim();
                var savedStyle = edits.Checkpoint();
                var saved = await Call("ui-style:set", new { accent = color, fontFamily = requestedFont, fontScale = scales[SizeIndex()] });
                ApplyStyle(saved);
                if (!IsLoaded) return;
                if (accent.Text.Trim().Equals(color, StringComparison.OrdinalIgnoreCase)) accent.Text = saved.Str("accent");
                if (requestedFont.Length > 0 && saved.Str("fontFamily").Length == 0)
                    throw new ArgumentException(L("无法识别字体名称，已恢复系统字体。"));
                savedStyle();
                await Notice(L("样式已保存"), L("部分控件会在重新打开页面后采用新样式。"));
            }, true)
        };
        void ValidateAccent()
        {
            bool invalid = accent.Text.Trim().Length > 0 && ParseAccent(accent.Text) == null;
            validation.Text = invalid ? L("请在调色板中输入 #RGB 或 #RRGGBB，例如 #1587F8。") : "";
            validation.Visibility = invalid ? Visibility.Visible : Visibility.Collapsed;
            apply.IsEnabled = !invalid;
        }
        accent.TextChanged += (_, _) => ValidateAccent();
        ValidateAccent();
        var reset = ActionButton(L("填入默认值"), () =>
        {
            size.SelectedItem = size.Items[1];
            accent.Text = font.Text = "";
            return Task.CompletedTask;
        });
        Body.Children.Add(Stack(Dashboard.Line(Dashboard.Heading(L("样式"), true), reset),
            Group(Preference(L("强调色"), Label(L("按钮、开关和选中项的颜色。"), true), palette),
                Preference(L("字体"), Label(L("填写已安装的字体名，留空使用系统默认字体。"), true), font),
                Preference(L("字号"), Label(L("调整界面文字的大小。"), true), size)),
            validation, Dashboard.Line(preview, apply),
            Label(L("网页自定义 CSS 会保留，原生控件不加载 CSS。"), true)));
        Body.Children.Add(Stack(Dashboard.Heading(L("辅助功能"), true),
            Group(Preference(L("高对比度"), Label(L("加强文字与边框对比，始终遵循 Windows 对比度主题。"), true), contrast),
                Preference(L("减少动态效果"), Label(L("关闭页面切换动效，系统控件动画由 Windows 管理。"), true), motion)),
            Row(ActionButton(L("对比度主题"), () => OpenSettings("easeofaccess-highcontrast")),
                ActionButton(L("视觉效果"), () => OpenSettings("easeofaccess-visualeffects")))));
        Body.Children.Add(Card(L("导航"), ActionButton(L("自定义侧栏"), () =>
        {
            Navigate("/sidebar");
            return Task.CompletedTask;
        })));
    }

    private static Panel AccentPalette(TextBox field)
    {
        // Match the web preferences and keep custom colors editable as hex.
        (string Name, string Hex)[] presets = [
            (L("默认蓝"), ""), (L("紫色"), "#8e5af7"), (L("粉色"), "#e5508f"), (L("红色"), "#e0443e"),
            (L("橙色"), "#f2862e"), (L("黄色"), "#e8b21c"), (L("绿色"), "#3fb34f"), (L("石墨色"), "#8c8c91")
        ];
        var palette = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        var blue = ParseAccent("#1587f8")!.Value;
        foreach (var (name, hex) in presets)
        {
            var color = ParseAccent(hex) ?? blue;
            var mark = new FontIcon { Glyph = "\uE73E", FontSize = 14, Foreground = new SolidColorBrush(MainWindow.AccentInk(color)) };
            var option = new Button
            {
                Content = new Border { Width = 20, Height = 20, CornerRadius = new CornerRadius(10),
                    Background = new SolidColorBrush(color), Child = mark },
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), Width = 26, Height = 26,
                MinWidth = 0, MinHeight = 0,
                Padding = new Thickness(0), CornerRadius = new CornerRadius(16)
            };
            AutomationProperties.SetName(option, name);
            ToolTipService.SetToolTip(option, name);
            option.Click += (_, _) => field.Text = hex;
            void Update()
            {
                var selected = (field.Text.Trim().Length == 0 ? blue : ParseAccent(field.Text)) == color;
                mark.Opacity = selected ? 1 : 0;
                AutomationProperties.SetItemStatus(option, selected ? L("已选择") : "");
                option.BorderThickness = new Thickness(selected ? 2 : 0);
                option.BorderBrush = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"];
            }
            field.TextChanged += (_, _) => Update();
            Update();
            palette.Children.Add(option);
        }
        var pickerHost = new ContentControl();
        var flyout = new Flyout { Content = ScrollContent(Stack(field, pickerHost), 320) };
        var pick = new Button { Flyout = flyout, Width = 34, Height = 32, Padding = new Thickness(0),
            Content = AppIcons.Create("Palette", 16) };
        AutomationProperties.SetName(pick, L("自定义强调色"));
        ToolTipService.SetToolTip(pick, L("自定义强调色"));
        flyout.Opening += (_, _) =>
        {
            var picker = new ColorPicker { Color = ParseAccent(field.Text) ?? blue, IsAlphaEnabled = false, IsMoreButtonVisible = false };
            picker.ColorChanged += (_, e) => field.Text = $"#{e.NewColor.R:X2}{e.NewColor.G:X2}{e.NewColor.B:X2}";
            pickerHost.Content = picker;
        };
        palette.Children.Add(pick);
        return palette;
    }

    private static async Task OpenSettings(string section)
    {
        if (!await Launcher.LaunchUriAsync(new Uri($"ms-settings:{section}")))
            throw new InvalidOperationException(L("无法打开 Windows 设置，请在系统设置的“辅助功能”中调整。"));
    }
}
