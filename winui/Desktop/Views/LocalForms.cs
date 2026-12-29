using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System.Text.Json.Nodes;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace Client.Views;

// Shared editors for profiles, overrides and local settings. Keep the input intact
// on validation errors so correcting a long document never requires retyping it.
internal static class LocalForms
{
    internal static Action? ExitReminder { get; private set; }

    internal static MenuFlyoutItem Option(string title, Func<Task> action)
    {
        var option = new MenuFlyoutItem { Text = title };
        option.Click += async (_, _) =>
        {
            option.IsEnabled = false;
            try { await action(); }
            catch (Exception error) { Ui.Window.Report(error, LF($"{title}失败")); }
            finally { option.IsEnabled = true; }
        };
        return option;
    }

    internal static async Task<StorageFile?> PickConfigFile(bool nodes = false)
    {
        var picker = new FileOpenPicker();
        foreach (string extension in new[] { ".yaml", ".yml", ".json", ".txt" }) picker.FileTypeFilter.Add(extension);
        if (nodes) picker.FileTypeFilter.Add(".conf");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(Ui.Window));
        return await picker.PickSingleFileAsync();
    }

    internal static TextBox Field(string title, string value = "", int lines = 1) => new()
    {
        Header = title, AcceptsReturn = lines > 1, IsSpellCheckEnabled = false,
        IsTextPredictionEnabled = false, TextWrapping = lines > 1 ? TextWrapping.Wrap : TextWrapping.NoWrap,
        Height = lines > 1 ? lines * 20 + 14 : double.NaN, MaxLength = 0, Text = value,
        FontFamily = new FontFamily(lines > 1 ? "Consolas" : "Segoe UI")
    };

    internal static ComboBox Choice(string title, IEnumerable<string> values, string current = "")
    {
        var options = values.Distinct(StringComparer.Ordinal).ToArray();
        var box = new ComboBox { Header = title, ItemsSource = options, HorizontalAlignment = HorizontalAlignment.Stretch };
        if (options.Length != 0) box.SelectedIndex = Math.Max(0, Array.IndexOf(options, current));
        return box;
    }

    internal static string Required(string text, string field)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException(LF($"请填写{field}。"));
        return text.Trim();
    }

    internal static string Document(TextBox field, string original = "")
    {
        // WinUI presents line breaks in a multiline TextBox as CR.
        var newline = original.Contains("\r\n") ? "\r\n" : "\n";
        return field.Text.ReplaceLineEndings(newline);
    }

    internal static string[] Strings(JsonElement items) =>
        items.Rows().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToArray();

    internal static string[] Lines(string input) => input.ReplaceLineEndings("\n")
        .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Distinct(StringComparer.Ordinal).ToArray();

    internal static string Time(long millis) =>
        millis is > 0 and <= 253402300799999 ? DateTimeOffset.FromUnixTimeMilliseconds(millis).ToLocalTime().ToString("g") : "—";

    internal static async Task<bool> Edit(FrameworkElement owner, string title, string action, Func<Task> apply,
        params UIElement[] fields)
    {
        if (owner.XamlRoot is null) return false;
        var problem = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false };
        var editor = new ContentControl
        {
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch
        };
        var documents = new EditGroup();
        foreach (var box in fields.OfType<TextBox>().Where(box => box.AcceptsReturn && !box.IsReadOnly))
            documents.Watch(() => Document(box));
        var discard = new Button { Content = L("放弃修改") };
        var warning = new InfoBar
        {
            Severity = InfoBarSeverity.Warning, Title = L("有未保存的修改"),
            Message = L("关闭编辑器将丢失未保存的修改。"), ActionButton = discard
        };
        var profile = fields.OfType<ProfileYamlEditor>().SingleOrDefault();
        var alerts = Stack(problem, warning);
        var scroller = ScrollContent(alerts, profile == null ? 420 : 120);
        FrameworkElement body = scroller;
        if (profile == null)
        {
            editor.Content = Stack(fields);
            alerts.Children.Add(editor);
        }
        else
        {
            // Measure the optional import fields and alerts at their actual height.
            // Only the YAML pane fills the remaining space and scrolls its own text.
            documents.Watch(() => profile.Document);
            var form = new Grid { RowSpacing = 10 };
            foreach (FrameworkElement field in fields)
            {
                Grid.SetRow(field, form.RowDefinitions.Count);
                form.RowDefinitions.Add(new() { Height = field == profile ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
                form.Children.Add(field);
            }
            editor.Content = form;
            Grid.SetRow(editor, 1);
            body = new Grid
            {
                RowDefinitions = { new() { Height = GridLength.Auto }, new() }, Children = { scroller, editor }
            };
        }
        var dialog = Ui.Dialog(title, body, action, profile == null ? 560 : 1480);
        if (profile != null) dialog.Panel.VerticalAlignment = VerticalAlignment.Stretch;
        bool discarded = false;
        discard.Click += (_, _) =>
        {
            discarded = true;
            dialog.Hide();
        };
        dialog.CanCancel = () =>
        {
            if (discarded || !documents.Changed) return true;
            problem.IsOpen = false;
            warning.IsOpen = true;
            scroller.ChangeView(null, 0, null, true);
            return false;
        };
        dialog.Apply = async () =>
        {
            editor.IsEnabled = false;
            problem.IsOpen = false;
            warning.IsOpen = false;
            try { await apply(); return true; }
            catch (Exception error)
            {
                problem.Content = Label(error.Message);
                problem.IsOpen = true;
                scroller.ChangeView(null, 0, null, true);
                return false;
            }
            finally { editor.IsEnabled = true; }
        };
        ExitReminder = () =>
        {
            problem.Content = Label(L("请先保存或关闭编辑器，再退出应用。"));
            problem.IsOpen = true;
            scroller.ChangeView(null, 0, null, true);
        };
        try { return await dialog.ShowAsync(); }
        finally
        {
            ExitReminder = null;
            Ui.Window.ResumePendingActions();
        }
    }

    internal static async Task View(FrameworkElement owner, string title, string content)
    {
        if (owner.XamlRoot is null) return;
        var text = Field("", content, 16);
        text.IsReadOnly = true;
        await Ui.Dialog(title, text).ShowAsync();
    }

    // A bounded ListView keeps large provider and local-rule collections virtualized.
    internal static UIElement Browse<T>(IEnumerable<T> source, string hint, Func<T, string> caption,
        Func<T, UIElement> details, string? empty = null)
    {
        var rows = source.Select(item => (Item: item, Caption: caption(item))).ToArray();
        if (rows.Length == 0) return Label(empty ?? L("暂无记录"), true);
        var search = new TextBox { PlaceholderText = hint };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(search, hint);
        var list = new ListView { MaxHeight = 245, SelectionMode = ListViewSelectionMode.Single };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(list, hint);
        list.ContainerContentChanging += (_, args) =>
        {
            if (!args.InRecycleQueue && args.Item is string caption)
                ToolTipService.SetToolTip(args.ItemContainer, caption);
        };
        var panel = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var filtered = rows;
        list.SelectionChanged += (_, _) =>
        {
            var index = list.SelectedIndex;
            panel.Content = index >= 0 && index < filtered.Length ? details(filtered[index].Item) : null;
        };
        void FilterRows()
        {
            var key = search.Text.Trim();
            filtered = rows.Where(r => r.Caption.Contains(key, StringComparison.OrdinalIgnoreCase)).ToArray();
            list.ItemsSource = filtered.Select(r => r.Caption).ToArray();
            if (filtered.Length == 0) panel.Content = Label(L("没有匹配的项目"), true);
            else list.SelectedIndex = 0;
        }
        search.TextChanged += (_, _) => FilterRows();
        FilterRows();
        return Stack(search, list, panel);
    }
}

internal static class LocalStore
{
    private static readonly SemaphoreSlim Writer = new(1, 1);

    internal static JsonObject Object(JsonElement element) => JsonNode.Parse(element.GetRawText())!.AsObject();
    internal static JsonArray Array(JsonObject settings, string field) => (settings[field] ??= new JsonArray()).AsArray();

    internal static int Find(JsonArray items, string id)
    {
        for (int i = 0; i < items.Count; i++)
            if (items[i]?["id"]?.ToString() == id) return i;
        throw new InvalidOperationException(L("项目已不存在，请刷新后重试。"));
    }

    // local:save replaces the entire document. Start every mutation with a fresh
    // snapshot and serialize writers across pages to retain unrelated settings.
    internal static async Task<string> Change(Action<JsonObject> change, Func<JsonElement, bool>? verify = null,
        string? activeProfile = null)
    {
        await Writer.WaitAsync();
        try
        {
            var before = await Call("local:get-state");
            if (activeProfile != null && before.Get("profile").Str("id") != activeProfile)
                throw new InvalidOperationException(L("使用中的配置已更改，请刷新后重试。"));
            var settings = Object(before.Get("settings"));
            change(settings);
            var saved = await Call("local:save", settings);
            var warning = saved.Str("reloadError");
            // A lost read-back must not invite submitting the same write a second time.
            try
            {
                var read = await Call("local:get-state");
                if (!JsonNode.DeepEquals(Object(saved.Get("settings")), Object(read.Get("settings"))) ||
                    (verify != null && !verify(warning.Length > 0 ? saved : read)))
                    return L("已提交，但回读结果与预期不符。请刷新后核对。\n") + warning;
            }
            catch (Exception error)
            {
                return LF($"已提交，但回读失败。请刷新后核对。\n{error.Message}\n{warning}");
            }
            return warning;
        }
        finally { Writer.Release(); }
    }

    internal static Task Feedback(string warning) => warning.Length == 0
        ? Task.CompletedTask : Notice(L("请核对保存结果"), warning);

    internal static string[] Targets(JsonElement state) => LocalForms.Strings(state.Get("targets"))
        .Except(LocalForms.Strings(state.Get("managedProxies")), StringComparer.Ordinal)
        .Where(name => name.Length > 0 && name.IndexOfAny([',', '\r', '\n']) < 0).ToArray();
}
