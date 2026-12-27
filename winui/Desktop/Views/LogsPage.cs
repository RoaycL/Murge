using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Client.Views;

internal sealed partial class LogsPage : NativePage
{
    private readonly TextBox search = new() { PlaceholderText = "筛选日志", IsSpellCheckEnabled = false };
    private readonly ComboBox level = new()
    {
        ItemsSource = new[] { "全部级别", "调试", "信息", "警告", "错误" }, SelectedIndex = 0
    };
    private readonly CheckBox pause = new() { Content = "暂停刷新" };
    private readonly TextBlock count = Label("", true);
    private readonly TextBlock detail = Label("");
    private readonly ListView list = new() { Height = 240, Padding = new Thickness(0) };
    private sealed record Entry(string Time, string Level, string Module, string Message)
    {
        public string Text { get; } = $"{Time}   {Level.ToUpperInvariant()}   {Message}";
    }
    private readonly List<Entry> lines = [];
    private readonly ComboBox modules = new() { Visibility = Visibility.Collapsed, MaxWidth = 210 };
    private readonly ContentControl clear = new(), export = new();
    private bool app, switching;
    private Entry[] visible = [];
    private long cursor, generation;

    public override bool AutoRefresh => !app && !switching && pause.IsChecked != true;

    private static Brush Ink(string key) =>
        Application.Current.Resources.TryGetValue(key, out var value) && value is Brush brush
            ? brush : (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];

    // Only construct cells for realized ListView rows. The source strings remain
    // usable as full-text selections when a long message wraps or is truncated.
    private void ShowEntry(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || (uint)args.ItemIndex >= visible.Length) return;
        var entry = visible[args.ItemIndex];
        var item = args.ItemContainer;
        item.MinHeight = 29;
        item.Padding = new Thickness(0);
        item.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        AutomationProperties.SetName(item, entry.Text);
        var row = new Grid
        {
            Padding = new Thickness(10, 6, 10, 6), ColumnSpacing = 8,
            BorderBrush = Ink("DividerStrokeColorDefaultBrush"), BorderThickness = new Thickness(0, 0, 0, 1)
        };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Ui.Scale(entry.Time.StartsWith('#') ? 58 : 128)) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Ui.Scale(55)) });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        var time = new TextBlock
        {
            Text = entry.Time, FontSize = Ui.Scale(11), Foreground = Ink("TextFillColorSecondaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var severity = new TextBlock
        {
            Text = entry.Level.ToUpperInvariant(), FontSize = Ui.Scale(10),
            Foreground = Ink(entry.Level switch
            {
                "error" => "SystemFillColorCriticalBrush",
                "warning" => "SystemFillColorCautionBrush",
                "info" => "AccentTextFillColorPrimaryBrush",
                _ => "TextFillColorSecondaryBrush"
            })
        };
        var message = new TextBlock
        {
            Text = entry.Message, FontFamily = detail.FontFamily, FontSize = Ui.Scale(11),
            TextWrapping = TextWrapping.Wrap, MaxLines = 3, TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(severity, 1);
        Grid.SetColumn(message, 2);
        row.Children.Add(time);
        row.Children.Add(severity);
        row.Children.Add(message);
        item.Content = row;
        args.Handled = true;
    }

    public LogsPage()
    {
        var details = new ScrollViewer { Content = detail, MaxHeight = 112, Visibility = Visibility.Collapsed };
        detail.FontFamily = new FontFamily("Consolas");
        detail.FontSize = Ui.Scale(12);
        count.FontSize = Ui.Scale(11);
        list.ContainerContentChanging += ShowEntry;
        AutomationProperties.SetName(search, "筛选消息或模块");
        ToolTipService.SetToolTip(search, "筛选消息或模块 (Ctrl+F)");
        AutomationProperties.SetName(level, "日志级别");
        AutomationProperties.SetName(modules, "日志模块");
        AutomationProperties.SetName(list, "日志列表");
        AutomationProperties.SetHelpText(list, "选择一条日志以查看和复制完整内容。");
        var find = new KeyboardAccelerator { Key = VirtualKey.F, Modifiers = VirtualKeyModifiers.Control };
        find.Invoked += (_, args) =>
        {
            args.Handled = search.Focus(FocusState.Keyboard);
            if (args.Handled) search.SelectAll();
        };
        KeyboardAccelerators.Add(find);
        list.SelectionChanged += (_, _) =>
        {
            detail.Text = list.SelectedItem as string ?? "";
            details.Visibility = detail.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        };
        level.SelectionChanged += (_, _) => Filter();
        modules.SelectionChanged += (_, _) => Filter();
        search.TextChanged += (_, _) => Filter();
        pause.Checked += (_, _) => Filter();
        pause.Unchecked += async (_, _) =>
        {
            Filter();
            if (IsLoaded) await Ui.Window.RefreshAsync();
        };
        var core = new SelectorBarItem { Text = "内核" };
        var application = new SelectorBarItem { Text = "应用" };
        var source = new SelectorBar { Items = { core, application }, SelectedItem = core };
        AutomationProperties.SetName(source, "日志来源");
        source.SelectionChanged += async (_, _) =>
        {
            if (switching || source.SelectedItem == null || app == (source.SelectedItem == application)) return;
            switching = true;
            source.IsEnabled = false;
            try { await LoadSource(!app, CancellationToken.None); }
            catch (Exception error) { if (IsLoaded) Ui.Window.Report(error, "切换日志来源失败"); }
            finally
            {
                source.SelectedItem = app ? application : core;
                source.IsEnabled = true;
                switching = false;
                if (IsLoaded && AutoRefresh) await Ui.Window.RefreshAsync();
            }
        };
        clear.Content = ActionButton("清空", async () =>
        {
            if (!await Confirm("清空内核日志", "只清空内存中的内核日志，不会删除磁盘文件。")) return;
            var seq = (await Call("mihomo:clear-logs")).GetInt64();
            if (app) return;
            generation++;
            cursor = seq;
            lines.Clear();
            detail.Text = "";
            Filter();
        });
        export.Content = ActionButton("导出", async () =>
        {
            if (visible.Length == 0) throw new InvalidOperationException("没有可导出的日志。");
            await Save(await Call("logs:save-text", $"logs-{DateTime.Now:yyyyMMdd-HHmmss}.txt",
                string.Join(Environment.NewLine, visible.Select(line => line.Text))));
        });
        ToolTipService.SetToolTip(clear, "清空内核日志");
        ToolTipService.SetToolTip(export, "导出筛选结果");
        Filter();
        var header = Dashboard.Line(count, Row(source, clear, export), stackBelow: 455);
        var hint = Label("日志包含诊断信息，发送前请检查。", true);
        hint.FontSize = Ui.Scale(11);
        var title = Dashboard.Heading("问题排查");
        title.FontSize = Ui.Scale(12);
        var actions = Row(Tool("日志文件夹", new FontIcon { Glyph = "\uE8B7", FontSize = 13 }, () => Call("logs:open-folder")),
            Tool("导出诊断", AppIcons.Create("Cpu", 13), ExportDiagnostics),
            Tool("导出日志包", new FontIcon { Glyph = "\uE896", FontSize = 13 },
                async () => await Save(await Call("logs:export-bundle")), true));
        var help = Card("", Dashboard.Line(Row(title, hint), actions, stackBelow: 486));
        help.Padding = new Thickness(12, 7, 8, 7);
        help.CornerRadius = new CornerRadius(10);
        help.SizeChanged += (_, e) => hint.Visibility = e.NewSize.Width < Ui.Scale(645) ? Visibility.Collapsed : Visibility.Visible;
        level.MinWidth = Ui.Scale(112);
        var controls = Stack(header, help, Dashboard.Line(search, Row(modules, level, pause), stackBelow: 520));
        controls.Spacing = Body.Spacing = 12;
        var table = new Border { Child = list, Style = StyleFor("PanelCard"), CornerRadius = new CornerRadius(10), Padding = new Thickness(0) };
        Body.Children.Add(controls);
        Body.Children.Add(table);
        Body.Children.Add(details);
        void FitTable()
        {
            double extra = details.Visibility == Visibility.Visible ? details.ActualHeight + Body.Spacing : 0;
            list.Height = Math.Max(140, ActualHeight - controls.ActualHeight - Body.Spacing - Body.Padding.Bottom - extra - 2);
        }
        SizeChanged += (_, _) => FitTable();
        controls.SizeChanged += (_, _) => FitTable();
        details.SizeChanged += (_, _) => FitTable();
        details.RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => FitTable());
    }

    private static Button Tool(string title, IconElement icon, Func<Task> action, bool accent = false)
    {
        var button = Dashboard.Quiet(title, action);
        AutomationProperties.SetName(button, title);
        button.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 5,
            Children = { icon, new TextBlock { Text = title, FontSize = Ui.Scale(11) } }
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
            var names = LocalForms.Strings(snapshot.Get("modules")).Prepend("全部模块").ToArray();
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
            lines.Add(new Entry(time, severity, row.Str("module"), module + row.Str("payload", row.Str("message"))));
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
        var summary = lines.Count == 0 ? "暂无日志" : visible.Length == 0 ? "没有匹配的日志" :
            visible.Length == lines.Count ? $"{visible.Length} 条" : $"{visible.Length} / {lines.Count} 条";
        count.Text = $"{(app ? "应用日志" : pause.IsChecked == true ? "已暂停" : "内核日志")} · {summary}";
        clear.IsEnabled = !app && lines.Count > 0;
        export.IsEnabled = visible.Length > 0;
        if (prior.SequenceEqual(visible)) return;
        var previous = list.SelectedItem as string;
        var items = visible.Select(entry => entry.Text).ToArray();
        list.ItemsSource = items;
        if (previous != null && items.Contains(previous)) list.SelectedItem = previous;
    }

    internal static async Task ExportDiagnostics()
    {
        var report = await Call("diagnostics:collect");
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        await Save(await Call("logs:save-text", $"diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.json", json));
    }

    private static async Task Save(JsonElement result)
    {
        if (result.Bool("saved")) await Notice("文件已导出", result.Str("path"));
    }
}
