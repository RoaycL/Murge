using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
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
        return new Viewbox { Child = canvas, Height = 75, Stretch = Stretch.UniformToFill, IsHitTestVisible = false };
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
        Body.Spacing = 27;
        var choices = new Grid { ColumnSpacing = 12, MaxWidth = 804, HorizontalAlignment = HorizontalAlignment.Left };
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
            var illustration = new Border { Height = 75, CornerRadius = new CornerRadius(7), Child = PreviewWindow(theme),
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
        var themePanel = Stack(Dashboard.Heading(L("主题"), true), choices);
        themePanel.Spacing = 11;
        themePanel.SizeChanged += (_, e) => choices.Width = Math.Min(e.NewSize.Width, 804);
        Body.Children.Add(themePanel);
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
        int scale = Math.Max(0, Array.IndexOf(scales, style.Str("fontScale", "default")));
        var size = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        var sizes = new Border
        {
            Background = BrushFor("ButtonBackground"), CornerRadius = new CornerRadius(7),
            Padding = new Thickness(3), Child = size
        };
        var font = new AutoSuggestBox { Text = style.Str("fontFamily"), PlaceholderText = L("系统默认"), Width = 260 };
        var accent = new TextBox { Header = L("自定义强调色"), Text = style.Str("accent"), PlaceholderText = "#1587F8", IsSpellCheckEnabled = false };
        AutomationProperties.SetName(accent, L("强调色十六进制值"));
        var palette = AccentPalette(accent);
        var edits = Track();
        // The core expands #rgb to #rrggbb. Compare the color while preserving invalid edits.
        edits.Watch(() => (scale, font.Text.Trim(), ParseAccent(accent.Text)?.ToString() ?? accent.Text.Trim()));
        var validation = Label("", true);
        validation.Visibility = Visibility.Collapsed;
        var preview = Label(L("显示效果预览  ·  Windows  123"));
        void Preview()
        {
            preview.FontSize = scale switch { 0 => 13, 2 => 15, 3 => 16, _ => 14 };
            preview.FontFamily = DisplayFont(font.Text);
        }
        void SelectScale(int index, bool focus = false)
        {
            scale = index;
            for (int i = 0; i < size.Children.Count; i++)
            {
                var choice = (ToggleButton)size.Children[i];
                choice.IsChecked = choice.IsTabStop = i == scale;
                if (focus && i == scale) choice.Focus(FocusState.Keyboard);
            }
            Preview();
        }
        foreach (var name in new[] { L("小"), L("标准"), L("大"), L("特大") })
        {
            int index = size.Children.Count;
            var choice = new ToggleButton
            {
                Content = name, MinWidth = 48, MinHeight = 24, FontSize = Ui.Scale(12),
                CornerRadius = new CornerRadius(5), Padding = new Thickness(8, 2, 8, 2),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0)
            };
            choice.Resources["ToggleButtonBackgroundChecked"] = BrushFor("CardBackgroundFillColorDefaultBrush");
            choice.Resources["ToggleButtonForegroundChecked"] = BrushFor("TextFillColorPrimaryBrush");
            choice.Click += (_, _) => SelectScale(index);
            choice.KeyDown += (_, e) =>
            {
                if (e.Key is not (VirtualKey.Left or VirtualKey.Right)) return;
                e.Handled = true;
                SelectScale(Math.Clamp(index + (e.Key == VirtualKey.Left ? -1 : 1), 0, scales.Length - 1), true);
            };
            size.Children.Add(choice);
        }
        SelectScale(scale);
        string[] fonts = ["Segoe UI Variable", "Segoe UI", "Microsoft YaHei UI", "HarmonyOS Sans SC", "MiSans",
            "Inter", "Noto Sans SC", "Cascadia Code", "Consolas"];
        font.TextChanged += (_, e) =>
        {
            if (e.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
                font.ItemsSource = fonts.Where(name => name.Contains(font.Text.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
            Preview();
        };
        var apply = new ContentControl
        {
            Content = ActionButton(L("应用样式"), async () =>
            {
                var color = accent.Text.Trim().ToLowerInvariant();
                var requestedFont = font.Text.Trim();
                var savedStyle = edits.Checkpoint();
                var saved = await Call("ui-style:set", new { accent = color, fontFamily = requestedFont, fontScale = scales[scale] });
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
            SelectScale(1);
            accent.Text = font.Text = "";
            return Task.CompletedTask;
        });
        Body.Children.Add(Stack(Dashboard.Heading(L("样式"), true),
            Group(Preference(L("强调色"), Label(L("按钮、开关和选中项的颜色。"), true), palette),
                Preference(L("字体"), Label(L("填写已安装的字体名，留空使用系统默认字体。"), true), font),
                Preference(L("字号"), Label(L("调整界面文字的大小。"), true), sizes)),
            validation, Dashboard.Line(preview, ActionRow(reset, apply), stackBelow: 500),
            SettingsLayout.Hint(L("网页自定义 CSS 会保留，原生控件不加载 CSS。"))));
        Body.Children.Add(Stack(Dashboard.Heading(L("辅助功能"), true),
            Group(Preference(L("高对比度"), Label(L("加强文字与边框对比，始终遵循 Windows 对比度主题。"), true), contrast),
                Preference(L("减少动态效果"), Label(L("关闭页面切换动效，系统控件动画由 Windows 管理。"), true), motion)),
            ActionRow(ActionButton(L("对比度主题"), () => OpenSettings("easeofaccess-highcontrast")),
                ActionButton(L("视觉效果"), () => OpenSettings("easeofaccess-visualeffects")))));
        Body.Children.Add(SidebarEditor());
    }

    private static StackPanel SidebarEditor()
    {
        var layout = Ui.Window.Layout;
        var left = new StackPanel { Spacing = 16 };
        var right = new StackPanel { Spacing = 16 };
        var columns = Dashboard.Columns(left, right);
        var reset = new Button { Content = L("恢复默认布局") };
        var groups = new List<FrameworkElement>();
        bool compact = true;

        void Arrange()
        {
            left.Children.Clear();
            right.Children.Clear();
            Grid.SetColumnSpan(left, compact ? 2 : 1);
            for (int i = 0; i < groups.Count; i++)
                (compact || i % 2 == 0 ? left : right).Children.Add(groups[i]);
        }

        void SaveLayout(List<SidebarEntry> next, string? focus = null, bool onGrip = false)
        {
            try
            {
                SidebarEntry.Save(next);
                Ui.Window.UpdateSidebar(next);
                layout = next;
            }
            catch (Exception error) { Ui.Window.Report(error, L("无法保存侧边栏")); }
            Render(focus, onGrip);
        }

        void Render(string? focus = null, bool onGrip = false)
        {
            groups.Clear();
            reset.IsEnabled = !layout.SequenceEqual(SidebarEntry.Defaults());
            foreach (var group in layout.GroupBy(entry => entry.Group))
            {
                var list = new StackPanel();
                int first = layout.IndexOf(group.First()), last = layout.IndexOf(group.Last());
                foreach (var entry in group)
                {
                    var index = layout.IndexOf(entry);
                    var route = Route.Find(entry.Id);
                    void Move(int offset)
                    {
                        int target = Math.Clamp(index + offset, first, last);
                        if (target == index) return;
                        var next = layout.ToList();
                        next.RemoveAt(index);
                        next.Insert(target, entry);
                        SaveLayout(next, entry.Id, true);
                    }
                    var toggle = new ToggleSwitch
                    {
                        IsOn = entry.Visible, MinWidth = 0, Width = 42, OnContent = "", OffContent = ""
                    };
                    AutomationProperties.SetName(toggle, LF($"在侧边栏显示{route.Title}"));
                    toggle.Toggled += (_, _) =>
                    {
                        if (!toggle.IsLoaded || toggle.IsOn == entry.Visible) return;
                        var next = layout.ToList();
                        next[index] = entry with { Visible = toggle.IsOn };
                        SaveLayout(next, entry.Id);
                    };
                    var grip = new Thumb
                    {
                        Width = 24, Height = 30, IsTabStop = true, UseSystemFocusVisuals = true,
                        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0)
                    };
                    var help = LF($"拖动调整「{route.Title}」的位置，或用上下方向键移动");
                    AutomationProperties.SetName(grip, help);
                    ToolTipService.SetToolTip(grip, help);
                    var handle = new Grid
                    {
                        Children = { grip, new FontIcon { Glyph = "\uE700", FontSize = 14, IsHitTestVisible = false,
                            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] } }
                    };
                    var icon = new Border
                    {
                        Width = 26, Height = 26, CornerRadius = new CornerRadius(7), Child = AppIcons.Create(route.Icon, 16),
                        Background = (Brush)Application.Current.Resources["ButtonBackground"]
                    };
                    var name = Label(route.Title, !entry.Visible);
                    name.IsTextSelectionEnabled = false;
                    name.FontSize = Ui.Scale(13);
                    var row = Dashboard.Line(name, entry.Visible ? toggle : Row(SettingsLayout.Hint(L("在「更多」中")), toggle));
                    var line = Dashboard.Line(new StackPanel
                    {
                        Orientation = Orientation.Horizontal, Spacing = 8, Children = { handle, icon }
                    }, row);
                    line.ColumnDefinitions[0].Width = GridLength.Auto;
                    line.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
                    line.Padding = new Thickness(6, 0, 14, 0);
                    line.MinHeight = 46;
                    if (index > first) line.BorderThickness = new Thickness(0, 1, 0, 0);
                    line.BorderBrush = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"];
                    list.Children.Add(line);
                    var offset = new TranslateTransform();
                    line.RenderTransform = offset;
                    grip.DragStarted += (_, _) =>
                    {
                        Canvas.SetZIndex(line, 1);
                        line.Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"];
                    };
                    grip.DragDelta += (_, e) => offset.Y = Math.Clamp(offset.Y + e.VerticalChange,
                        (first - index) * line.ActualHeight, (last - index) * line.ActualHeight);
                    grip.DragCompleted += (_, e) =>
                    {
                        int move = (int)Math.Round(offset.Y / Math.Max(1, line.ActualHeight));
                        offset.Y = 0;
                        line.Background = null;
                        Canvas.SetZIndex(line, 0);
                        if (!e.Canceled && grip.IsLoaded) Move(move);
                    };
                    grip.KeyDown += (_, e) =>
                    {
                        if (e.Key is not (VirtualKey.Up or VirtualKey.Down)) return;
                        e.Handled = true;
                        Move(e.Key == VirtualKey.Up ? -1 : 1);
                    };
                    if (focus == entry.Id)
                    {
                        Control target = onGrip ? grip : toggle;
                        target.Loaded += (_, _) => target.Focus(FocusState.Programmatic);
                    }
                }
                var section = Stack(SettingsLayout.Hint(L(group.Key)), new Border
                {
                    Style = StyleFor("PanelCard"), Padding = new Thickness(0), CornerRadius = new CornerRadius(10), Child = list
                });
                section.Spacing = 7;
                groups.Add(section);
            }
            Arrange();
        }
        reset.Click += (_, _) => SaveLayout(SidebarEntry.Defaults());
        Render();
        columns.SizeChanged += (_, args) =>
        {
            bool narrow = args.NewSize.Width < 620;
            if (narrow == compact) return;
            compact = narrow;
            Arrange();
        };
        var open = Dashboard.Quiet(L("自定义侧栏"), () =>
        {
            Navigate("/sidebar");
            return Task.CompletedTask;
        });
        return Stack(Dashboard.Line(Dashboard.Heading(L("侧边栏布局"), true), ActionRow(open, reset), 470),
            SettingsLayout.Hint(L("拖动左侧把手可在同一分组内调整顺序，分组之间不能互相移动。关闭开关的页面会收进「更多」，「更多」始终固定在侧边栏底部。")),
            columns);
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
        var flyout = new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight,
            Content = ScrollContent(Stack(field, pickerHost), 320) };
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
