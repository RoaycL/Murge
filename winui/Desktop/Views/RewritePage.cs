using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static Client.Views.LocalForms;

namespace Client.Views;

internal sealed partial class RewritePage : MitmStatusPage
{
    protected override void Display(JsonElement state)
    {
        var settings = state.Get("settings");
        var enabled = settings.Bool("rewriteEnabled");
        var summary = state.Get("summary");
        var hasRules = new[] { "urlRewrites", "headerRewrites", "bodyRewrites", "mapLocals", "rules", "scripts" }
            .Any(field => summary.Int(field) > 0);
        var status = Stack(Label(enabled ? "重写开关已开启" : "重写开关已关闭"),
            Label(hasRules ? $"URL 重写 {summary.Int("urlRewrites")}    请求头与响应头 {summary.Int("headerRewrites")}    正文 {summary.Int("bodyRewrites")}\n" +
                $"本地映射 {summary.Int("mapLocals")}    规则 {summary.Int("rules")}    脚本 {summary.Int("scripts")}" : "暂无已加载的重写规则或脚本。", true),
            Row(Manage(enabled ? "关闭重写" : "开启重写", enabled ? "关闭重写并保留已有模块设置。" :
                    "启用已保存的重写配置。请确认规则和模块来自可信来源。", "mitm:set-rewrite-enabled", !enabled),
                ActionButton("查看配置规则", () => ShowRules(state.Get("activeRules"))),
                ActionButton("编辑本地模块", () => EditLocal(settings.Str("localModule")))));
        foreach (var warning in Strings(state.Get("localWarnings"))) status.Children.Add(Label(warning));
        Body.Children.Add(Card("重写设置", status));

        var modules = state.Get("modules").Rows().ToArray();
        Body.Children.Add(Card($"已保存的模块（{modules.Length}）",
            Row(ActionButton("添加模块", AddModule, true),
                ActionButton("管理外部资源", () => { Navigate("resources"); return Task.CompletedTask; })),
            Browse(modules, "搜索模块", m => $"{m.Str("name")}  ·  {(m.Bool("enabled") ? "已启用" : "已停用")}  ·  {m.Int("ruleCount")} 条规则",
                ShowModule, "暂无已保存的模块。")));

        var count = summary.Int("scriptStoreKeys");
        var store = Stack(Label($"本地存储中有 {count} 项数据。", true));
        if (count > 0)
            store.Children.Add(Manage("清空脚本数据", "将删除所有脚本保存在本机的数据，无法撤销。", "mitm:clear-script-store"));
        Body.Children.Add(Card("脚本数据", store));
    }

    private Task ShowRules(JsonElement rules)
    {
        var list = new List<string>();
        if (rules.ValueKind == JsonValueKind.Object)
            foreach (var section in rules.EnumerateObject())
                foreach (var row in section.Value.Rows())
                    list.Add($"[{section.Name}]  {row.Str("source")}\n{row.Str("text")}");
        return View(this, "配置规则与来源", list.Count > 0 ? string.Join("\n\n", list) : "暂无配置规则。");
    }

    private async Task EditLocal(string original)
    {
        var editor = Field("模块内容", original, 14);
        await Edit(this, "编辑本地模块", "保存", async () =>
        {
            var text = Document(editor, original);
            if (text == original) return;
            if ((await Call("mitm:get-state")).Get("settings").Str("localModule") != original)
                throw new InvalidOperationException("模块已在其他位置修改。请保留本次内容并重新打开。");
            await Apply("mitm:set-local-module", text);
        }, Label("保存会应用到当前配置。请先检查规则及脚本来源。", true), editor);
    }

    private async Task AddModule()
    {
        var url = new PasswordBox { Header = "模块订阅地址", PlaceholderText = "https://" };
        await Edit(this, "添加模块", "添加", async () =>
        {
            if (!Uri.TryCreate(url.Password.Trim(), UriKind.Absolute, out var address) || address.Scheme != "https")
                throw new ArgumentException("请填写完整的 HTTPS 地址。");
            await Apply("mitm:add-module", url.Password.Trim());
        }, url, Label("模块可能包含脚本并影响请求处理。只添加你信任的模块。", true));
    }

    private UIElement ShowModule(JsonElement module)
    {
        var id = module.Str("id");
        var name = module.Str("name", "未命名模块");
        var active = module.Bool("enabled");
        var actions = Row(Manage(active ? "停用" : "启用", $"{(active ? "停用" : "启用")}「{name}」并更新配置？", "mitm:set-module-enabled", id, !active));
        if (module.Get("arguments").Rows().Any()) actions.Children.Add(ActionButton("参数", () => EditOptions(module)));
        if (module.Str("content").Length > 0) actions.Children.Add(ActionButton("查看内容", () => View(this, "模块内容", module.Str("content"))));
        if (module.Str("url").Length > 0) actions.Children.Add(Manage("更新", $"下载并更新「{name}」？", "mitm:update-module", id));
        actions.Children.Add(Manage("移除", $"将永久移除「{name}」及其本地配置。", "mitm:remove-module", id));
        var panel = Stack(Label($"{name}    更新于 {Time(module.Int("updatedAt"))}", true), actions);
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
        await Edit(this, "编辑模块参数", "保存", async () =>
        {
            var args = values.ToDictionary(pair => pair.Key, pair => pair.Value());
            if (args.Values.Any(value => System.Text.Encoding.UTF8.GetByteCount(value) > 4096))
                throw new ArgumentException("每个参数不能超过 4096 字节。");
            await Apply("mitm:set-module-arguments", module.Str("id"), args);
        }, fields.ToArray());
    }
}
