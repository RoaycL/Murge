using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static Client.Views.LocalForms;

namespace Client.Views;

internal sealed partial class OverridesPage : NativePage
{
    protected override async Task LoadAsync(CancellationToken token)
    {
        var snapshot = await Call("overrides:list");
        var profiles = (await Call("profiles:list")).Rows().ToArray();
        var last = await Call("overrides:last-known-good");
        token.ThrowIfCancellationRequested();

        string Scope(JsonElement item) => item.Str("scope") == "global" ? "全局" :
            profiles.FirstOrDefault(p => p.Str("id") == item.Str("profileId")).Str("name", "绑定配置已删除");
        var items = snapshot.Get("items").Rows().OrderBy(o => o.Int("order")).ToArray();
        var validate = ActionButton("校验", ValidateOverrides);
        var preview = ActionButton("预演", Preview);
        validate.IsEnabled = preview.IsEnabled = items.Length > 0;
        Body.Children.Clear();
        Body.Children.Add(Card("配置覆写", Label("按列表顺序合入配置。全局覆写作用于所有配置，也可仅绑定到一份配置。", true),
            Row(ActionButton("新增覆写", () => Editor(default, profiles), true), validate, preview),
            Browse(items, "搜索名称、作用范围或类型",
                o => $"{o.Int("order") + 1}.  {o.Str("name")}    {o.Str("kind").ToUpperInvariant()}  ·  {Scope(o)}  ·  {(o.Bool("enabled") ? "已启用" : "已停用")}",
                o =>
                {
                    var id = o.Str("id");
                    var up = ActionButton("上移", () => Write("overrides:move", id, "up"));
                    var down = ActionButton("下移", () => Write("overrides:move", id, "down"));
                    up.IsEnabled = o.Int("order") > 0;
                    down.IsEnabled = o.Int("order") < items.Length - 1;
                    return Stack(Label(o.Str("name")), Row(
                        ActionButton("编辑", () => Editor(o, profiles)),
                        ActionButton(o.Bool("enabled") ? "停用" : "启用", () => Write("overrides:set-enabled", id, !o.Bool("enabled"))),
                        up, down, ActionButton("删除", async () =>
                        {
                            if (await Confirm("删除覆写", o.Str("name"))) await Write("overrides:remove", id);
                        })));
                }, "尚未添加覆写。")));
        if (last.ValueKind == JsonValueKind.Object)
        {
            int savedCount = last.Get("snapshot").Rows().Count();
            var restore = ActionButton("恢复此版本", async () =>
            {
                if (!await Confirm("恢复上次可用的覆写", "当前覆写列表将由上一次校验通过的版本替换。")) return;
                var current = await Call("overrides:last-known-good");
                if (current.Int("capturedAt") != last.Int("capturedAt"))
                    throw new InvalidOperationException("可恢复的版本已更改，请刷新后核对。");
                await Write("overrides:reset-to-last-good");
            });
            restore.IsEnabled = items.Length > 0 || savedCount > 0;
            Body.Children.Add(Card("上次可用的覆写", Label($"{Time(last.Int("capturedAt"))}   ·   {savedCount} 项", true), restore));
        }
    }

    private async Task Write(string channel, params object?[] args)
    {
        var result = await Call(channel, args);
        await LoadAsync(default);
        await LocalStore.Feedback(result.Str("reloadError"));
    }

    private async Task Editor(JsonElement item, JsonElement[] profiles)
    {
        var id = item.Str("id");
        var name = Field("名称", item.Str("name"));
        var kind = Choice("覆写类型", new[] { "YAML", "JavaScript" }, item.Str("kind") == "js" ? "JavaScript" : "YAML");
        var scope = Choice("作用范围", new[] { "全局" }.Concat(profiles.Select((p, i) => $"{i + 1} · {p.Str("name")}")));
        if (item.Str("scope") == "profile")
        {
            int index = Array.FindIndex(profiles, p => p.Str("id") == item.Str("profileId"));
            scope.SelectedIndex = index < 0 ? -1 : index + 1;
            scope.PlaceholderText = "原配置已删除，请选择配置";
        }
        var content = Field("覆写内容", item.Str("content"), 11);
        string warning = "";
        if (!await Edit(this, id.Length == 0 ? "新增覆写" : "编辑覆写", "保存", async () =>
        {
            if (scope.SelectedIndex < 0) throw new InvalidOperationException("请选择作用范围。");
            var input = new
            {
                name = Required(name.Text, "名称"),
                scope = scope.SelectedIndex == 0 ? "global" : "profile",
                profileId = scope.SelectedIndex == 0 ? null : profiles[scope.SelectedIndex - 1].Str("id"),
                kind = kind.SelectedIndex == 0 ? "yaml" : "js",
                content = Document(content, item.Str("content"))
            };
            if (input.content.Trim().Length == 0) throw new InvalidOperationException("请填写覆写内容。");
            var saved = id.Length == 0 ? await Call("overrides:create", input) : await Call("overrides:update", id, input);
            warning = saved.Str("reloadError");
        }, name, kind, scope, content, Label("YAML 使用 +rules 在原规则前插入，使用 rules+ 在末尾追加。JavaScript 需定义 main(config)。", true))) return;
        await LoadAsync(default);
        await LocalStore.Feedback(warning);
    }

    private async Task ValidateOverrides()
    {
        var result = await Call("overrides:validate");
        var lines = result.Get("issues").Rows().Select(i => $"{i.Str("itemName")}  {i.Str("message")}".Trim()).ToArray();
        await Notice(result.Bool("valid") ? "覆写校验通过" : "覆写校验未通过",
            lines.Length == 0 ? "当前配置的覆写未发现问题。" : string.Join("\n", lines));
        await LoadAsync(default);
    }

    private async Task Preview()
    {
        var result = await Call("overrides:preview");
        string warnings = string.Join("\n", Strings(result.Get("warnings")));
        if (result.Bool("unavailable")) { await Notice("无法预演", warnings); return; }
        var mode = Choice("查看文档", new[] { "应用覆写后", "应用覆写前" });
        var content = Field("YAML", result.Str("appliedText"), 13);
        content.IsReadOnly = true;
        mode.SelectionChanged += (_, _) => content.Text = result.Str(mode.SelectedIndex == 0 ? "appliedText" : "baseText");
        if (XamlRoot != null)
            await new ContentDialog { Title = "覆写预演（已脱敏）", Content = Stack(mode, Label(warnings), content),
                CloseButtonText = "关闭", XamlRoot = XamlRoot }.ShowAsync();
    }
}
