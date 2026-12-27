using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using static Client.Views.LocalForms;

namespace Client.Views;

internal sealed partial class RewritePage : MitmStatusPage
{
    protected override void Display(JsonElement state)
    {
        var settings = state.Get("settings");
        var enabled = settings.Bool("rewriteEnabled");
        var summary = state.Get("summary");
        var rules = state.Get("activeRules");
        var original = settings.Str("localModule");
        HeaderSwitch(enabled, L("重写"), enabled ? L("关闭重写并保留已有模块设置。") :
            L("启用已保存的重写配置。请确认规则和模块来自可信来源。"), "mitm:set-rewrite-enabled");
        if (!enabled) Body.Children.Add(Note(L("重写已关闭，已保存的配置仍可查看和编辑。")));
        else if (!state.Bool("active"))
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
            var edit = ActionButton(LF($"编辑{title}…"), () => EditLocal(original, section));
            ToolTipService.SetToolTip(edit, LF($"打开完整本地模块并查找 [{section}]"));
            edit.Padding = new Thickness(9, 2, 9, 2);
            edit.FontSize = Ui.Scale(12);
            edit.MinHeight = 24;
            edit.BorderBrush = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"];
            var copy = Note(description);
            copy.MinHeight = Ui.Scale(36);
            copy.VerticalAlignment = VerticalAlignment.Top;
            return Card("", heading, copy, Dashboard.Line(details, edit, stackBelow: 270));
        }
        var categories = Stack(
            Dashboard.Pair(Category(L("URL 重定向"), L("查看请求地址的重定向、改写和拒绝规则。"), "urlRewrites", "URL Rewrite"),
                Category(L("Header 重写"), L("查看请求头和响应头的修改规则。"), "headerRewrites", "Header Rewrite")),
            Dashboard.Pair(Category("Mock", L("查看本地映射和模拟响应。"), "mapLocals", "Map Local"),
                Category(L("Body 重写"), L("查看请求正文和响应正文的替换规则。"), "bodyRewrites", "Body Rewrite")),
            Dashboard.Pair(Category(L("脚本"), L("查看处理请求与响应的 JavaScript 脚本。"), "scripts", "Script"),
                Category(L("分流规则"), L("查看随模块生效的分流规则。此类规则无需解密。"), "rules", "Rule")));
        categories.Spacing = 12;
        Body.Children.Add(categories);
        Body.Children.Add(Row(Note(L("计数包含模块中的规则。")),
            Link(L("查看配置规则"), () => ShowRules(rules)), Link(L("编辑全部本地规则…"), () => EditLocal(original))));

        var modules = state.Get("modules").Rows().ToArray();
        var moduleList = Stack(
            Dashboard.Line(Note(L("只添加你信任的模块。")), Row(
                Link(L("管理外部资源"), () => { Navigate("resources"); return Task.CompletedTask; }),
                ActionButton(L("添加模块"), AddModule, true)), stackBelow: 450),
            Browse(modules, L("搜索模块"), m => LF($"{m.Str("name")}  ·  {(m.Bool("enabled") ? L("已启用") : L("已停用"))}  ·  {m.Int("ruleCount")} 条规则"),
                ShowModule, L("暂无已保存的模块。")));

        var storedKeys = summary.Int("scriptStoreKeys");
        if (storedKeys > 0)
            moduleList.Children.Add(Row(Note(LF($"本地存储中有 {storedKeys} 项脚本数据。")),
                Manage(L("清空脚本数据"), L("将删除所有脚本保存在本机的数据，无法撤销。"), "mitm:clear-script-store")));
        Body.Children.Add(Card(LF($"模块（{modules.Length}）"), moduleList));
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

    private async Task EditLocal(string original, string? section = null)
    {
        var editor = Field(L("模块内容"), original, 14);
        if (section != null)
        {
            var tag = $"[{section}]";
            var offset = editor.Text.IndexOf(tag, StringComparison.OrdinalIgnoreCase);
            editor.Header = offset < 0 ? LF($"完整本地模块 · 暂无 {tag}") : LF($"完整本地模块 · {tag}");
            if (offset >= 0) editor.Loaded += (_, _) =>
            {
                editor.Focus(FocusState.Programmatic);
                editor.Select(offset, 0);
            };
        }
        await Edit(this, L("编辑本地模块"), L("保存"), async () =>
        {
            var text = Document(editor, original);
            if (text == original) return;
            if ((await Call("mitm:get-state")).Get("settings").Str("localModule") != original)
                throw new InvalidOperationException(L("模块已在其他位置修改。请保留本次内容并重新打开。"));
            await Apply("mitm:set-local-module", text);
        }, Label(L("保存会应用到当前配置。请先检查规则及脚本来源。"), true), editor);
    }

    private async Task AddModule()
    {
        var url = new PasswordBox { Header = L("模块订阅地址"), PlaceholderText = "https://" };
        await Edit(this, L("添加模块"), L("添加"), async () =>
        {
            if (!Uri.TryCreate(url.Password.Trim(), UriKind.Absolute, out var address) || address.Scheme != "https")
                throw new ArgumentException(L("请填写完整的 HTTPS 地址。"));
            await Apply("mitm:add-module", url.Password.Trim());
        }, url, Label(L("模块可能包含脚本并影响请求处理。只添加你信任的模块。"), true));
    }

    private UIElement ShowModule(JsonElement module)
    {
        var id = module.Str("id");
        var name = module.Str("name", L("未命名模块"));
        var active = module.Bool("enabled");
        var actions = Row(Manage(active ? L("停用") : L("启用"), LF($"{(active ? L("停用") : L("启用"))}「{name}」并更新配置？"), "mitm:set-module-enabled", id, !active));
        if (module.Get("arguments").Rows().Any()) actions.Children.Add(ActionButton(L("参数"), () => EditOptions(module)));
        if (module.Str("content").Length > 0) actions.Children.Add(ActionButton(L("查看内容"), () => View(this, L("模块内容"), module.Str("content"))));
        if (module.Str("url").Length > 0) actions.Children.Add(Manage(L("更新"), LF($"下载并更新「{name}」？"), "mitm:update-module", id));
        actions.Children.Add(Manage(L("移除"), LF($"将永久移除「{name}」及其本地配置。"), "mitm:remove-module", id));
        var panel = Stack(Label(LF($"{name}    更新于 {Time(module.Int("updatedAt"))}"), true), actions);
        foreach (var message in Strings(module.Get("warnings")).Prepend(module.Str("error")).Prepend(module.Str("description")))
            if (message.Length > 0) panel.Children.Add(Label(message));
        return panel;
    }

    private async Task EditOptions(JsonElement module)
    {
        var fields = new List<UIElement> { Label(module.Str("name")) };
        var values = new Dictionary<string, Func<string>>();
        if (module.Str("argumentsDesc").Length > 0) fields.Add(Label(module.Str("argumentsDesc"), true));
        foreach (var option in module.Get("arguments").Rows())
        {
            var name = option.Str("name");
            var title = option.Str("tag", name);
            var current = option.Str("value", option.Str("default"));
            var options = Strings(option.Get("options"));
            if (options.Length > 0)
            {
                var choice = Choice(title, options.Append(current), current);
                fields.Add(choice);
                values[name] = () => (string)choice.SelectedItem;
            }
            else
            {
                var input = Field(title, current);
                fields.Add(input);
                values[name] = () => input.Text;
            }
            if (option.Str("desc").Length > 0) fields.Add(Label(option.Str("desc"), true));
        }
        await Edit(this, L("编辑模块参数"), L("保存"), async () =>
        {
            var args = values.ToDictionary(pair => pair.Key, pair => pair.Value());
            if (args.Values.Any(value => System.Text.Encoding.UTF8.GetByteCount(value) > 4096))
                throw new ArgumentException(L("每个参数不能超过 4096 字节。"));
            await Apply("mitm:set-module-arguments", module.Str("id"), args);
        }, fields.ToArray());
    }
}
