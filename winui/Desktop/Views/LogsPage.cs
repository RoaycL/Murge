using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Client.Views;

public sealed record LogEntry(string Time, string Level, string Module, string Message)
{
    public string Severity => Level.ToUpperInvariant();
    public string Text => $"{Time}   {Severity}   {Message}";
    public Brush LevelBrush => LogsPage.Ink(Level switch
    {
        "error" => "SystemFillColorCriticalBrush",
        "warning" => "SystemFillColorCautionBrush",
        "info" => "AccentTextFillColorPrimaryBrush",
        _ => "TextFillColorSecondaryBrush"
    });
}

internal sealed partial class LogsPage : NativePage
{
    private readonly TextBox search = new() { PlaceholderText = L("筛选日志"), IsSpellCheckEnabled = false };
    private readonly ComboBox level = new()
    {
        ItemsSource = new[] { L("全部级别"), L("调试"), L("信息"), L("警告"), L("错误") }, SelectedIndex = 0
    };
    private readonly ToggleButton pause = new()
    {
        Content = new FontIcon { Glyph = "\uE769", FontSize = 13 }, MinHeight = 28, MinWidth = 30, Padding = new Thickness(6)
    };
    private readonly TextBlock empty = Label("", true);
    private readonly TextBlock count = Label("", true);
    private readonly TextBlock detail = Label("");
    private readonly ListView list = new() { Padding = new Thickness(0) };
    internal ListView LogList => list;
    private readonly List<LogEntry> lines = [];
    private readonly ComboBox modules = new() { Visibility = Visibility.Collapsed, MaxWidth = 210 };
    private readonly ContentControl clear = new(), export = new();
    private bool app, switching;
    private LogEntry[] visible = [];
    private long cursor, generation;

    public override bool AutoRefresh => !app && !switching && pause.IsChecked != true;

    internal static Brush Ink(string key) =>
        Application.Current.Resources.TryGetValue(key, out var value) && value is Brush brush
            ? brush : (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];

    public LogsPage()
    {
        var details = new ScrollViewer { Content = detail, MaxHeight = 112, Visibility = Visibility.Collapsed };
        detail.FontFamily = new FontFamily("Consolas");
        detail.FontSize = Ui.Scale(12);
        count.FontSize = Ui.Scale(11);
        // Let the native ListView own recycled containers. Replacing their Content
        // in ContainerContentChanging left realized rows empty after layout.
        list.ItemTemplate = (DataTemplate)Application.Current.Resources["LogRowTemplate"];
        list.ItemContainerStyle = StyleFor("LogRowContainer");
        AutomationProperties.SetName(search, L("筛选消息或模块"));
        ToolTipService.SetToolTip(search, L("筛选消息或模块 (Ctrl+F)"));
        AutomationProperties.SetName(level, L("日志级别"));
        AutomationProperties.SetName(modules, L("日志模块"));
        AutomationProperties.SetName(list, L("日志列表"));
        AutomationProperties.SetHelpText(list, L("选择一条日志以查看和复制完整内容。"));
        var find = new KeyboardAccelerator { Key = VirtualKey.F, Modifiers = VirtualKeyModifiers.Control };
        find.Invoked += (_, args) =>
        {
            args.Handled = search.Focus(FocusState.Keyboard);
            if (args.Handled) search.SelectAll();
        };
        KeyboardAccelerators.Add(find);
        list.SelectionChanged += (_, _) =>
        {
            detail.Text = (list.SelectedItem as LogEntry)?.Text ?? "";
            details.Visibility = detail.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        };
        level.SelectionChanged += (_, _) => Filter();
        modules.SelectionChanged += (_, _) => Filter();
        search.TextChanged += (_, _) => Filter();
        void SetPaused(bool paused)
        {
            var hint = paused ? L("恢复刷新") : L("暂停刷新");
            ((FontIcon)pause.Content).Glyph = paused ? "\uE768" : "\uE769";
            AutomationProperties.SetName(pause, hint);
            ToolTipService.SetToolTip(pause, hint);
        }
        SetPaused(false);
        pause.Checked += (_, _) => { SetPaused(true); Filter(); };
        pause.Unchecked += async (_, _) =>
        {
            SetPaused(false);
            Filter();
            if (IsLoaded) await Ui.Window.RefreshAsync();
        };

        var source = new StackPanel
        {
            Orientation = Orientation.Horizontal, Padding = new Thickness(2), CornerRadius = new CornerRadius(7),
            Background = Ink("ButtonBackground")
        };
        AutomationProperties.SetName(source, L("日志来源"));
        ToggleButton Segment(string text, bool application)
        {
            var button = new ToggleButton
            {
                Content = text, MinWidth = 60, MinHeight = 22, Padding = new Thickness(9, 0, 9, 0),
                BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(5), FontSize = Ui.Scale(11),
                IsChecked = app == application, Tag = application, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent)
            };
            button.Resources["ToggleButtonBackgroundChecked"] = Ink("TextFillColorSecondaryBrush");
            button.Resources["ToggleButtonForegroundChecked"] = Ink("TextOnAccentFillColorPrimaryBrush");
            button.Click += async (_, _) =>
            {
                if (switching || app == application) { SelectSource(); return; }
                switching = true;
                SelectSource();
                try { await LoadSource(application, CancellationToken.None); }
                catch (Exception error) { if (IsLoaded) Ui.Window.Report(error, L("切换日志来源失败")); }
                finally
                {
                    switching = false;
                    SelectSource();
                    if (IsLoaded && AutoRefresh) await Ui.Window.RefreshAsync();
                }
            };
            return button;
        }
        source.Children.Add(Segment(L("内核"), false));
        source.Children.Add(Segment(L("应用"), true));
        void SelectSource()
        {
            foreach (var button in source.Children.OfType<ToggleButton>())
            {
                button.IsChecked = app == (bool)button.Tag;
                button.IsEnabled = !switching;
            }
        }
        clear.Content = ActionButton(L("清空"), async () =>
        {
            if (!await Confirm(L("清空内核日志"), L("只清空内存中的内核日志，不会删除磁盘文件。"))) return;
            var seq = (await Call("mihomo:clear-logs")).GetInt64();
            if (app) return;
            generation++;
            cursor = seq;
            lines.Clear();
            detail.Text = "";
            Filter();
        });
        export.Content = ActionButton(L("导出"), async () =>
        {
            if (visible.Length == 0) throw new InvalidOperationException(L("没有可导出的日志。"));
            await Save(await Call("logs:save-text", $"logs-{DateTime.Now:yyyyMMdd-HHmmss}.txt",
                string.Join(Environment.NewLine, visible.Select(line => line.Text))));
        });
        ToolTipService.SetToolTip(clear, L("清空内核日志"));
        ToolTipService.SetToolTip(export, L("导出筛选结果"));
        Filter();
        foreach (var button in new[] { (Button)clear.Content, (Button)export.Content })
        {
            button.FontSize = Ui.Scale(12);
            button.MinHeight = 27;
            button.Padding = new Thickness(11, 2, 11, 2);
        }
        var header = ActionRow(source, clear, export);
        Loaded += (_, _) => Ui.Window.SetHeaderAccessory(header);
        var hint = Label(L("最近 3 天日志与运行诊断，导出时自动脱敏"), true);
        ToolTipService.SetToolTip(hint, L("日志包含诊断信息，发送前请检查。"));
        hint.FontSize = Ui.Scale(11);
        var title = Dashboard.Heading(L("问题排查"));
        title.FontSize = Ui.Scale(12);
        var actions = Row(Tool(L("日志文件夹"), new FontIcon { Glyph = "\uE8B7", FontSize = 13 }, () => Call("logs:open-folder")),
            Tool(L("导出诊断"), AppIcons.Create("Cpu", 13), ExportDiagnostics),
            Tool(L("导出日志包"), new FontIcon { Glyph = "\uE896", FontSize = 13 },
                async () => await Save(await Call("logs:export-bundle")), true));
        var description = Row(title, hint);
        var help = Card("", Dashboard.Line(description, actions, stackBelow: (int)Ui.Scale(486)));
        help.Padding = new Thickness(12, 7, 8, 7);
        help.CornerRadius = new CornerRadius(10);
        // Long translated action labels take more space than the Chinese ones.
        // Use the space left for the description after measuring those buttons.
        description.SizeChanged += (_, e) => hint.Visibility = e.NewSize.Width < Ui.Scale(300) ? Visibility.Collapsed : Visibility.Visible;
        level.MinWidth = Ui.Scale(112);
        level.FontSize = modules.FontSize = search.FontSize = Ui.Scale(12);
        level.MinHeight = modules.MinHeight = search.MinHeight = 29;
        search.Padding = new Thickness(11, 4, 10, 4);
        var controls = Stack(count, help, Dashboard.Line(search, Row(modules, level, pause), stackBelow: 510));
        controls.Spacing = 15;
        empty.HorizontalAlignment = HorizontalAlignment.Center;
        empty.VerticalAlignment = VerticalAlignment.Top;
        empty.Margin = new Thickness(12);
        var table = new Border
        {
            Child = new Grid { Children = { list, empty } }, Style = StyleFor("PanelCard"),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(0)
        };
        // Keep one bounded, virtualized log viewport; the shell holds the header.
        var layout = new Grid
        {
            RowSpacing = 12, Padding = new Thickness(0, 0, 12, 16),
            RowDefinitions = { new() { Height = GridLength.Auto }, new(), new() { Height = GridLength.Auto } },
            Children = { controls, table, details }
        };
        Grid.SetRow(table, 1);
        Grid.SetRow(details, 2);
        layout.SizeChanged += (_, e) => details.MaxHeight = Math.Clamp(e.NewSize.Height * .22, 50, 112);
        Content = layout;
    }

    private static Button Tool(string title, IconElement icon, Func<Task> action, bool accent = false)
    {
        var button = Dashboard.Quiet(title, action);
        AutomationProperties.SetName(button, title);
        icon.VerticalAlignment = VerticalAlignment.Center;
        button.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 5,
            Children = { icon, new TextBlock { Text = title, FontSize = Ui.Scale(11), VerticalAlignment = VerticalAlignment.Center } }
        };
        button.Padding = new Thickness(9, 4, 9, 4);
        button.MinHeight = 26;
        button.BorderThickness = new Thickness(1);
        button.BorderBrush = Ink(accent ? "AccentFillColorDefaultBrush" : "DividerStrokeColorDefaultBrush");
        if (accent) button.Foreground = Ink("AccentTextFillColorPrimaryBrush");
        return button;
    }

    protected override Task LoadAsync(CancellationToken token) =>
        switching || (!app && pause.IsChecked == true) ? Task.CompletedTask : LoadSource(app, token);

    private async Task LoadSource(bool next, CancellationToken token)
    {
        var version = ++generation;
        var after = next == app ? cursor : 0;
        var snapshot = next ? await Call("logs:read-app") : await Call("mihomo:logs-snapshot", after);
        if (token.IsCancellationRequested || version != generation || (switching && !IsLoaded)) return;
        if (!next && !app && after > 0 && snapshot.Int("lastSeq") == after) return;
        if (next || app != next) lines.Clear();
        app = next;
        modules.Visibility = app ? Visibility.Visible : Visibility.Collapsed;
        if (app)
        {
            var previous = modules.SelectedItem as string;
            var names = LocalForms.Strings(snapshot.Get("modules")).Prepend(L("全部模块")).ToArray();
            modules.ItemsSource = names;
            modules.SelectedIndex = Math.Max(0, Array.IndexOf(names, previous));
        }
        clear.Visibility = pause.Visibility = app ? Visibility.Collapsed : Visibility.Visible;
        cursor = snapshot.Int("lastSeq");
        foreach (var row in snapshot.Get("entries").Rows())
        {
            var severity = row.Str("type", row.Str("level", "info")).ToLowerInvariant() switch
            {
                "warn" => "warning",
                "fatal" => "error",
                var other => other
            };
            // The kernel buffer adds a sequence number but does not stamp capture times.
            var time = row.Str("time");
            if (DateTimeOffset.TryParse(time, out var parsed)) time = parsed.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
            else if (row.Get("seq").ValueKind == JsonValueKind.Number) time = $"#{row.Int("seq")}";
            else if (time.Length == 0) time = "—";
            var module = app ? $"[{row.Str("module")}] " : "";
            lines.Add(new LogEntry(time, severity, row.Str("module"), module + row.Str("payload", row.Str("message"))));
        }
        if (!app && lines.Count > 2000) lines.RemoveRange(0, lines.Count - 2000);
        Filter();
    }

    private void Filter()
    {
        string[] levels = ["", "debug", "info", "warning", "error"];
        var selected = levels[Math.Max(0, level.SelectedIndex)];
        var term = search.Text.Trim();
        var module = app && modules.SelectedIndex > 0 ? modules.SelectedItem as string : null;
        var prior = visible;
        visible = lines.Where(l => (selected == "" || selected == l.Level)
            && (module == null || module == l.Module)
            && l.Text.Contains(term, StringComparison.OrdinalIgnoreCase)).Reverse().ToArray();
        var summary = lines.Count == 0 ? L("暂无日志") : visible.Length == 0 ? L("没有匹配的日志") :
            visible.Length == lines.Count ? LF($"{visible.Length} 条") : LF($"{visible.Length} / {lines.Count} 条");
        count.Text = $"{(app ? L("应用日志") : pause.IsChecked == true ? L("已暂停") : L("内核日志"))} · {summary}";
        empty.Text = summary;
        empty.Visibility = visible.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        clear.IsEnabled = !app && lines.Count > 0;
        export.IsEnabled = visible.Length > 0;
        if (prior.SequenceEqual(visible)) return;
        var previous = list.SelectedItem as LogEntry;
        list.ItemsSource = visible;
        if (previous != null) list.SelectedIndex = Array.IndexOf(visible, previous);
    }

    internal static async Task ExportDiagnostics() => await ExportDiagnostics(await Call("diagnostics:collect"));

    internal static async Task ExportDiagnostics(JsonElement report)
    {
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        await Save(await Call("logs:save-text", $"diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.json", json));
    }

    private static async Task Save(JsonElement result)
    {
        if (result.Bool("saved")) await Notice(L("文件已导出"), result.Str("path"));
    }
}
