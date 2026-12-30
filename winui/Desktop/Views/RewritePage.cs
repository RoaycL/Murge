using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using static Client.Views.LocalForms;

namespace Client.Views;

internal sealed partial class RewritePage : MitmStatusPage
{
    private PasswordBox? _address;
    private string _query = "";

    protected override void Display(JsonElement state)
    {
        var settings = state.Get("settings");
        var enabled = settings.Bool("rewriteEnabled");
        var summary = state.Get("summary");
        var rules = state.Get("activeRules");
        var original = settings.Str("localModule");
        HeaderSwitch(enabled, L("重写"), enabled ? L("关闭重写并保留已有模块设置。") :
            L("启用已保存的重写配置。请确认规则和模块来自可信来源。"), "mitm:set-rewrite-enabled");
        if (enabled && !state.Bool("active"))
        {
            var reason = state.Str("inactiveReason");
            var hint = Note(L("HTTPS 重写需要先开启解密。") + (reason.Length > 0 ? $"（{reason}）" : ""));
            if (Application.Current.Resources.TryGetValue("SystemFillColorCautionBrush", out var color) && color is Brush brush)
                hint.Foreground = brush;
            Body.Children.Add(Row(hint, Link(L("前往解密"), () => { Navigate("mitm"); return Task.CompletedTask; })));
        }
        foreach (var warning in Strings(state.Get("localWarnings"))) Body.Children.Add(Label(warning));

        Border Category(string title, string description, string key, string section)
        {
            var heading = Dashboard.Heading(title);
            heading.FontSize = Ui.Scale(13);
            var count = summary.Int(key);
            var caption = LF($"已加载 {count} 条规则");
            FrameworkElement details = rules.Get(section).Rows().Any()
                ? Link(caption, () => ShowRules(rules, section)) : Note(caption);
            details.HorizontalAlignment = HorizontalAlignment.Left;
            if (details is Button) AutomationProperties.SetName(details, LF($"{title}，{caption}，查看来源"));
            var edit = ActionButton(LF($"编辑{Spaced(title)}…"), () => EditLocal(original, section, title));
            ToolTipService.SetToolTip(edit, $"[{section}]");
            edit.Padding = new Thickness(9, 2, 9, 2);
            edit.FontSize = Ui.Scale(12);
            edit.MinHeight = 24;
            edit.BorderBrush = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"];
            var copy = Note(description);
            copy.VerticalAlignment = VerticalAlignment.Top;
            copy.MinHeight = Ui.Scale(42);
            var footer = Dashboard.Line(details, edit, stackBelow: 248);
            var grid = new Grid { RowSpacing = 7 };
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition());
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(copy, 1);
            Grid.SetRow(footer, 2);
            grid.Children.Add(heading);
            grid.Children.Add(copy);
            grid.Children.Add(footer);
            return new Border
            {
                Style = StyleFor("PanelCard"), MinHeight = 132, Padding = new Thickness(16, 14, 16, 12), Child = grid
            };
        }
        var categories = Stack(
            Dashboard.Pair(Category(L("URL 重定向"), L("重定向 HTTP 请求。此功能也称为 Map Remote。可以用跳转、直接改写和拒绝 3 种方法重写请求的 URL。"), "urlRewrites", "URL Rewrite"),
                Category(L("Header 重写"), L("可以修改发送到服务器的 HTTP Header，以及修改返回响应的 Header。"), "headerRewrites", "Header Rewrite"), 580),
            Dashboard.Pair(Category("Mock", L("您可以模拟 API 服务器并返回静态响应。此功能也可称为 Map Local 或 API Mocking。"), "mapLocals", "Map Local"),
                Category(L("Body 重写"), L("可以重写 HTTP 请求或响应的 Body，用正则表达式或 jq 替换原始内容。"), "bodyRewrites", "Body Rewrite"), 580),
            Dashboard.Pair(Category(L("脚本"), L("使用 JavaScript 脚本处理 HTTP 请求与响应，兼容 Surge、Loon 和 Quantumult X 的脚本。"), "scripts", "Script"),
                Category(L("分流规则"), L("随模块一起生效的分流规则，只能使用 DIRECT 或 REJECT 策略，不需要解密。"), "rules", "Rule"), 580));
        categories.Spacing = 12;
        if (!enabled && !Ui.Window.ContrastEnabled) categories.Opacity = 0.55;
        var countHint = Note(enabled ? L("计数包含模块中的规则。") : L("重写已关闭，已保存的配置仍可查看和编辑。"));
        var note = Dashboard.Line(countHint, ActionRow(Link(L("查看配置规则"), () => ShowRules(rules)),
            Link(L("编辑全部本地规则…"), () => EditLocal(original))), 460);
        note.Margin = new Thickness(14, 0, 0, 0);
        var column = Stack(categories, note);
        var modules = ModuleList(state.Get("modules").Rows().ToArray(), summary.Int("scriptStoreKeys"));
        var layout = Dashboard.Pair(column, modules, 1180);
        layout.ColumnSpacing = 28;
        layout.ColumnDefinitions[0].Width = new GridLength(1.2, GridUnitType.Star);
        layout.Margin = new Thickness(0, 12, 0, 0);
        layout.SizeChanged += (_, args) => layout.RowSpacing = args.NewSize.Width < 1180 ? 30 : 0;
        Body.Children.Add(layout);
    }

    private Task ShowRules(JsonElement rules, string? category = null)
    {
        var list = new List<string>();
        if (rules.ValueKind == JsonValueKind.Object)
            foreach (var section in rules.EnumerateObject())
            {
                if (category != null && section.Name != category) continue;
                foreach (var row in section.Value.Rows())
                    list.Add($"[{section.Name}]  {row.Str("source")}\n{row.Str("text")}");
            }
        return View(this, L("配置规则与来源"), list.Count > 0 ? string.Join("\n\n", list) : L("暂无配置规则。"));
    }

    // Keep the original offsets. Joining duplicate sections moves rules past
    // intervening sections and can change the order in which they take effect.
    private readonly record struct Block(int Header, int Body, int End);

    private static IEnumerable<(int Start, int Body, string Name)> Headers(string text)
    {
        for (int start = text.StartsWith('\uFEFF') ? 1 : 0; start < text.Length;)
        {
            int length = text.AsSpan(start).IndexOfAny('\r', '\n');
            if (length < 0) length = text.Length - start;
            int next = start + length;
            if (next < text.Length && text[next] == '\r') next++;
            if (next < text.Length && text[next] == '\n') next++;
            var line = text.AsSpan(start, length).Trim();
            if (line.Length >= 2 && line[0] == '[' && line[^1] == ']')
                yield return (start, next, line[1..^1].Trim().ToString());
            start = next;
        }
    }

    private static Block[] Sections(string text, string name)
    {
        var blocks = new List<Block>();
        int header = -1, body = 0;
        foreach (var (start, next, key) in Headers(text).Append((text.Length, text.Length, "")))
        {
            if (header >= 0)
            {
                int end = start;
                while (end > body && text[end - 1] is '\r' or '\n') end--;
                blocks.Add(new(header, body, end));
            }
            header = key.Equals(name, StringComparison.OrdinalIgnoreCase) ? start : -1;
            body = next;
        }
        if (blocks.Count == 0) blocks.Add(new(text.Length, text.Length, text.Length));
        return blocks.ToArray();
    }

    private static string ReplaceSections(string text, string name, Block[] blocks, string[] edits)
    {
        var output = new System.Text.StringBuilder(text.Length);
        int cursor = 0;
        for (int i = 0; i < blocks.Length; i++)
        {
            var (header, body, end) = blocks[i];
            var edit = edits[i].ReplaceLineEndings("\n");
            if (edit == text[body..end].ReplaceLineEndings("\n")) continue;
            if (Headers(edit).Any())
                throw new ArgumentException(L("分类编辑中不能添加其他段落，请使用“编辑全部本地规则”。"));
            output.Append(text, cursor, header - cursor);
            cursor = end;
            if (string.IsNullOrWhiteSpace(edit))
            {
                if (cursor < text.Length && text[cursor] == '\r') cursor++;
                if (cursor < text.Length && text[cursor] == '\n') cursor++;
                continue;
            }
            var eol = body > 0 && text[body - 1] == '\r' ? "\r" :
                text.AsSpan(0, body).EndsWith("\r\n") ? "\r\n" : "\n";
            if (body > 0 && text[body - 1] is not ('\r' or '\n') && text.Contains("\r\n")) eol = "\r\n";
            if (header == text.Length)
            {
                if (text.Length != 0 && text[^1] is not ('\r' or '\n')) output.Append(eol);
                output.Append('[').Append(name).Append(']').Append(eol);
            }
            else
            {
                output.Append(text, header, body - header);
                if (text[body - 1] is not ('\r' or '\n')) output.Append(eol);
            }
            output.Append(edit.ReplaceLineEndings(eol));
            // A previously empty section may be immediately followed by a header.
            if (end < text.Length && text[end] is not ('\r' or '\n') && !edit.EndsWith('\n')) output.Append(eol);
        }
        return output.Append(text, cursor, text.Length - cursor).ToString();
    }

    internal static void CheckSections()
    {
        static string Replace(string original, params string[] edits) =>
            ReplaceSections(original, "Rule", Sections(original, "Rule"), edits);
        const string first = "\uFEFF[ rUle ]  \r\n# note\r\none";
        const string rest = "\r\n\r\n[Other]\n; untouched\n[Rule]\ntwo\n[Other]\nlast";
        if (Replace(first + rest, "# note\rone", "two") != first + rest ||
            Replace(first + rest, "# note\rone", "three") != first + rest.Replace("two", "three") ||
            Replace("[Rule]\r\n[Other]", "a\rb") != "[Rule]\r\na\r\nb\r\n[Other]" ||
            Replace(first + rest, "", "two") != "\uFEFF" + rest[2..] ||
            Replace("", "one") != "[Rule]\none" ||
            Replace("[Other]\r\n[Rule]", "one") != "[Other]\r\n[Rule]\r\none" ||
            Replace("[Other]\r\nlast", "one") != "[Other]\r\nlast\r\n[Rule]\r\none")
            throw new InvalidOperationException("Editing a local section changed another block or line ending.");
        try { Replace(first, "one\r[Other]"); }
        catch (ArgumentException) { return; }
        throw new InvalidOperationException("A local section accepted a nested header.");
    }

    private async Task EditLocal(string original, string? section = null, string? title = null)
    {
        var blocks = section == null ? [new Block(0, 0, original.Length)] : Sections(original, section);
        var editors = blocks.Select((block, i) => Field(section == null ? L("模块内容") :
            blocks.Length == 1 ? $"[{section}]" : $"[{section}] · {i + 1}/{blocks.Length}",
            original[block.Body..block.End], blocks.Length == 1 ? 14 : 7)).ToArray();
        var hint = section == null ? L("保存会应用到当前配置。请先检查规则及脚本来源。") :
            LF($"本地规则中的 [{section}] 段，每行一条。模块里的规则请在模块中修改。");
        await Edit(this, title ?? L("编辑本地模块"), L("保存"), async () =>
        {
            if (section == null && Document(editors[0]) == original.ReplaceLineEndings("\n")) return;
            var text = section == null ? Document(editors[0], original) :
                ReplaceSections(original, section, blocks, editors.Select(editor => editor.Text).ToArray());
            if (text == original) return;
            if ((await Call("mitm:get-state")).Get("settings").Str("localModule") != original)
                throw new InvalidOperationException(L("模块已在其他位置修改。请保留本次内容并重新打开。"));
            await Apply("mitm:set-local-module", text);
        }, [Label(hint, true), .. editors]);
    }

    private StackPanel ModuleList(JsonElement[] modules, long storedKeys)
    {
        var address = new PasswordBox { PlaceholderText = L("模块订阅地址"), MinWidth = 0, FontSize = Ui.Scale(12) };
        AutomationProperties.SetName(address, L("模块订阅地址"));
        Track().Watch(() => address.Password.Length != 0);
        // An unrelated module operation also refreshes the page. Preserve a pending URL in that case.
        if (Applying && _address != null) address.Password = _address.Password;
        _address = address;
        var add = ActionButton(L("添加"), async () =>
        {
            var text = address.Password.Trim();
            if (!Uri.TryCreate(text, UriKind.Absolute, out var url) || url.Scheme != "https")
                throw new ArgumentException(L("请填写完整的 HTTPS 地址。"));
            if (!await Confirm(L("添加模块"), L("模块可能包含脚本并影响请求处理。只添加你信任的模块。"))) return;
            address.IsEnabled = false;
            try
            {
                await Apply("mitm:add-module", text);
                if (_address != null) _address.Password = "";
            }
            finally { address.IsEnabled = true; }
        }, true);
        add.IsEnabled = address.Password.Length > 0;
        address.PasswordChanged += (_, _) => add.IsEnabled = address.Password.Length > 0;
        var search = new TextBox { Text = _query, PlaceholderText = L("搜索模块"), IsSpellCheckEnabled = false };
        AutomationProperties.SetName(search, L("搜索模块"));
        search.Visibility = _query.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        var find = Dashboard.Quiet(L("搜索模块"), () =>
        {
            if (search.Visibility == Visibility.Visible) { search.Text = ""; search.Visibility = Visibility.Collapsed; }
            else { search.Visibility = Visibility.Visible; search.Focus(FocusState.Programmatic); }
            return Task.CompletedTask;
        }, "\uE721");
        var rows = new StackPanel();
        void Filter()
        {
            _query = search.Text;
            rows.Children.Clear();
            foreach (var module in modules)
                if ($"{module.Str("name")} {module.Str("description")} {(module.Bool("enabled") ? L("已启用") : L("已停用"))} {module.Int("ruleCount")}"
                    .Contains(_query.Trim(), StringComparison.OrdinalIgnoreCase))
                    rows.Children.Add(ShowModule(module));
            if (rows.Children.Count == 0) rows.Children.Add(Note(modules.Length == 0 ? L("暂无已保存的模块。") : L("没有匹配的项目")));
        }
        search.TextChanged += (_, _) => Filter();
        Filter();
        var panel = Stack(Dashboard.Line(address, add), search, rows);
        if (storedKeys > 0)
            panel.Children.Add(Dashboard.Line(Note(LF($"本地存储中有 {storedKeys} 项脚本数据。")),
                Manage(L("清空脚本数据"), L("将删除所有脚本保存在本机的数据，无法撤销。"), "mitm:clear-script-store"), 350));
        var tools = Row(Link(L("管理外部资源"), () => { Navigate("resources"); return Task.CompletedTask; }), find);
        return Stack(Dashboard.Line(Dashboard.Heading(LF($"模块（{modules.Length}）"), true), tools), Card("", panel));
    }

    private Border ShowModule(JsonElement module)
    {
        var id = module.Str("id");
        var name = module.Str("name", L("未命名模块"));
        var active = module.Bool("enabled");
        var toggle = Switch(active, name, LF($"{(active ? L("停用") : L("启用"))}「{name}」并更新配置？"),
            () => Apply("mitm:set-module-enabled", id, !active));
        var actions = Row();
        if (module.Str("content").Length > 0)
            actions.Children.Add(Dashboard.Quiet(L("查看内容"), () => View(this, L("模块内容"), module.Str("content")), "\uE7B3"));
        if (module.Get("arguments").Rows().Any()) actions.Children.Add(ActionButton(L("参数"), () => EditOptions(module)));
        if (module.Str("url").Length > 0) actions.Children.Add(Manage(L("更新"), LF($"下载并更新「{name}」？"), "mitm:update-module", id));
        var remove = Manage(L("移除"), LF($"将永久移除「{name}」及其本地配置。"), "mitm:remove-module", id);
        remove.Foreground = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"];
        actions.Children.Add(remove);
        foreach (var button in actions.Children.OfType<Button>())
        {
            button.MinHeight = 26;
            button.Padding = new Thickness(8, 2, 8, 2);
            button.FontSize = Ui.Scale(12);
            AutomationProperties.SetName(button, $"{(button.Content is string text ? text : L("查看内容"))} · {name}");
        }
        actions.Children.Add(toggle);
        var heading = Dashboard.Heading(name);
        heading.FontSize = Ui.Scale(13);
        var info = Stack(heading);
        info.Spacing = 3;
        if (module.Str("description").Length > 0) info.Children.Add(Note(module.Str("description")));
        var updated = module.Int("updatedAt") > 0 ? Time(module.Int("updatedAt")) : "—";
        info.Children.Add(Note(LF($"{module.Int("ruleCount")} 条规则") + "  ·  " + LF($"更新于 {updated}")));
        if (module.Str("error").Length > 0) info.Children.Add(Label(module.Str("error")));
        var warnings = Strings(module.Get("warnings"));
        if (warnings.Length > 0) info.Children.Add(Link(LF($"{warnings.Length} 条未生效的内容"),
            () => View(this, name, string.Join("\n", warnings))));
        return new Border
        {
            Child = Dashboard.Line(info, actions, 515), Padding = new Thickness(0, 10, 0, 10),
            BorderThickness = new Thickness(0, 1, 0, 0), BorderBrush = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"]
        };
    }

    private async Task EditOptions(JsonElement module)
    {
        var id = module.Str("id");
        var resets = new List<Action>();
        var reset = ActionButton(L("恢复默认设置"), () =>
        {
            foreach (var restore in resets) restore();
            return Task.CompletedTask;
        });
        var fields = new List<UIElement> { Dashboard.Line(Dashboard.Heading(module.Str("name")), reset, 320) };
        var values = new Dictionary<string, Func<string>>();
        foreach (var option in module.Get("arguments").Rows())
        {
            var name = option.Str("name");
            var fallback = option.Str("default");
            var current = option.Str("value", fallback);
            var options = Strings(option.Get("options"));
            Control control;
            if (option.Str("kind") == "switch" && current is "true" or "false" && fallback is "true" or "false")
            {
                var toggle = SettingsLayout.Switch(name, current == "true", false);
                toggle.HorizontalAlignment = HorizontalAlignment.Right;
                toggle.MinWidth = 0;
                toggle.Width = 46;
                control = toggle;
                values[name] = () => toggle.IsOn ? "true" : "false";
                resets.Add(() => toggle.IsOn = fallback == "true");
            }
            else if (option.Str("kind") == "select" && options.Length > 0)
            {
                var choice = Choice("", options.Append(current).Append(fallback), current);
                choice.Header = null;
                control = choice;
                values[name] = () => (string)choice.SelectedItem;
                resets.Add(() => choice.SelectedItem = fallback);
            }
            else
            {
                var input = Field("", current);
                input.Header = null;
                input.PlaceholderText = fallback;
                input.TextAlignment = TextAlignment.Right;
                control = input;
                values[name] = () => input.Text;
                resets.Add(() => input.Text = fallback);
            }
            var caption = Stack(Dashboard.Heading(name));
            caption.Spacing = 2;
            if (option.Str("tag").Length > 0) caption.Children.Add(Note(option.Str("tag")));
            AutomationProperties.SetName(control, name);
            var row = Dashboard.Pair(caption, control, 320);
            if (option.Str("desc").Length > 0)
            {
                ToolTipService.SetToolTip(row, option.Str("desc"));
                AutomationProperties.SetHelpText(control, option.Str("desc"));
            }
            fields.Add(SettingsLayout.Divider());
            fields.Add(row);
        }
        if (module.Str("argumentsDesc").Length > 0) fields.Add(Note(module.Str("argumentsDesc")));
        await Edit(this, L("编辑模块参数"), L("保存参数"), async () =>
        {
            var args = values.ToDictionary(pair => pair.Key, pair => pair.Value());
            if (args.Values.Any(value => System.Text.Encoding.UTF8.GetByteCount(value) > 4096))
                throw new ArgumentException(L("每个参数不能超过 4096 字节。"));
            var latest = (await Call("mitm:get-state")).Get("modules").Rows().FirstOrDefault(m => m.Str("id") == id);
            if (latest.ValueKind != JsonValueKind.Object || latest.Str("content") != module.Str("content") ||
                !JsonElement.DeepEquals(latest.Get("arguments"), module.Get("arguments")))
                throw new InvalidOperationException(L("模块已在其他位置修改。请保留本次内容并重新打开。"));
            await Apply("mitm:set-module-arguments", id, args);
        }, fields.ToArray());
    }
}
