using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static Client.Views.LocalForms;

namespace Client.Views;

internal sealed partial class OverridesPage : NativePage
{
    private string _search = "";

    protected override async Task LoadAsync(CancellationToken token)
    {
        var snapshot = await Call("overrides:list");
        var profiles = (await Call("profiles:list")).Rows().ToArray();
        var last = await Call("overrides:last-known-good");
        token.ThrowIfCancellationRequested();

        string Scope(JsonElement item) => item.Str("scope") == "global" ? L("全局") :
            profiles.FirstOrDefault(p => p.Str("id") == item.Str("profileId")).Str("name", L("绑定配置已删除"));
        var items = snapshot.Get("items").Rows().OrderBy(o => o.Int("order")).ToArray();
        var validate = ActionButton(L("校验"), ValidateOverrides);
        var preview = ActionButton(L("预演"), Preview);
        // Both operations also work on the active profile without any overrides.
        if (items.Length == 0) _search = "";
        var search = new TextBox { PlaceholderText = L("搜索名称、作用范围或类型"), Text = _search };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(search, L("搜索覆写"));
        var list = Stack();
        var count = Label("", true);
        var enabled = items.Count(o => o.Bool("enabled"));

        Grid Item(JsonElement item)
        {
            var id = item.Str("id");
            var name = item.Str("name");
            var index = item.Int("order");
            var active = item.Bool("enabled");
            var up = Dashboard.Quiet(L("上移"), () => Write("overrides:move", id, "up"), "\uE74A");
            var down = Dashboard.Quiet(L("下移"), () => Write("overrides:move", id, "down"), "\uE74B");
            up.IsEnabled = index > 0;
            down.IsEnabled = index < items.Length - 1;
            var toggle = new ToggleSwitch
            {
                IsOn = active, Width = 52, MinWidth = 0, OnContent = "", OffContent = "",
                VerticalAlignment = VerticalAlignment.Center
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(toggle, LF($"启用{name}"));
            ToolTipService.SetToolTip(toggle, active ? L("停用") : L("启用"));
            toggle.Toggled += async (_, _) =>
            {
                if (!toggle.IsEnabled || toggle.IsOn == active) return;
                toggle.IsEnabled = false;
                try { await Write("overrides:set-enabled", id, !active); }
                catch (Exception error)
                {
                    toggle.IsOn = active;
                    Ui.Window.Report(error, L("切换覆写失败"));
                }
                finally { toggle.IsEnabled = true; }
            };
            var edit = Dashboard.Quiet(L("编辑"), () => Editor(item, profiles), "\uE70F");
            var remove = Dashboard.Quiet(L("删除"), async () =>
            {
                if (await Confirm(L("删除覆写"), name)) await Write("overrides:remove", id);
            }, "\uE74D");
            var info = new StackPanel { Spacing = 4 };
            var heading = Dashboard.Heading($"{index + 1}.  {name}");
            heading.MaxLines = 2;
            heading.TextTrimming = TextTrimming.CharacterEllipsis;
            ToolTipService.SetToolTip(heading, name);
            info.Children.Add(heading);
            info.Children.Add(Row(Dashboard.Heading(item.Str("kind").ToUpperInvariant(), true), Label(Scope(item), true)));
            return Dashboard.Line(info, Row(up, down, edit, remove, toggle), stackBelow: 500);
        }

        void Render()
        {
            _search = search.Text;
            var term = _search.Trim();
            list.Children.Clear();
            foreach (var item in items)
            {
                var caption = $"{item.Int("order") + 1}. {item.Str("name")} {item.Str("kind")} {Scope(item)} {(item.Bool("enabled") ? L("已启用") : L("已停用"))}";
                if (caption.Contains(term, StringComparison.OrdinalIgnoreCase)) list.Children.Add(Item(item));
            }
            count.Text = term.Length == 0 ? LF($"共 {items.Length} 项，已启用 {enabled} 项") : LF($"匹配 {list.Children.Count} / {items.Length} 项");
            if (list.Children.Count == 0)
                list.Children.Add(Label(items.Length == 0 ? L("尚未添加覆写。可添加 YAML 或 JavaScript 来调整现有配置。") : L("没有匹配的覆写。"), true));
        }

        search.Visibility = items.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        search.TextChanged += (_, _) => Render();
        Render();
        Body.Children.Clear();
        Body.Children.Add(Label(L("按顺序在配置启动前应用 YAML、脚本与资源覆写。"), true));
        Body.Children.Add(new Border
        {
            Height = 1, Margin = new Thickness(0, 18, 0, 0),
            Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"]
        });
        Body.Children.Add(Dashboard.Line(Stack(Dashboard.Heading(L("配置覆写")),
            Label(L("在订阅配置之上叠加自定义规则、分组或 DNS。可全局生效，也可仅绑定到一份配置。"), true)),
            ActionButton(L("＋ 新增"), () => Editor(default, profiles), true)));
        if (items.Length > 0) Body.Children.Add(Stack(search, count, list));
        var actions = Row(validate, preview);
        if (last.ValueKind == JsonValueKind.Object)
        {
            int savedCount = last.Get("snapshot").Rows().Count();
            var restore = ActionButton(L("回滚到最后可用"), async () =>
            {
                if (!await Confirm(L("恢复上次可用的覆写"), L("当前覆写列表将由上一次校验通过的版本替换。"))) return;
                var current = await Call("overrides:last-known-good");
                if (current.Int("capturedAt") != last.Int("capturedAt"))
                    throw new InvalidOperationException(L("可恢复的版本已更改，请刷新后核对。"));
                await Write("overrides:reset-to-last-good");
            });
            restore.IsEnabled = items.Length > 0 || savedCount > 0;
            var hint = LF($"{Time(last.Int("capturedAt"))}   ·   {savedCount} 项");
            ToolTipService.SetToolTip(restore, hint);
            Body.Children.Add(Dashboard.Line(actions, restore));
            if (restore.IsEnabled) Body.Children.Add(Label(LF($"上次可用的覆写   ·   {hint}"), true));
        }
        else Body.Children.Add(actions);
    }

    private async Task Write(string channel, params object?[] args)
    {
        var result = await Call(channel, args);
        await LoadAsync(default);
        await LocalStore.Feedback(result.Str("reloadError"));
    }

    internal static bool AppliesTo(JsonElement item, JsonElement[] profiles, string profile) =>
        profile.Length > 0 && profiles.Any(p => p.Str("id") == profile && p.Bool("active")) &&
        item.Bool("enabled") && (item.Str("scope") == "global" ||
            (item.Str("scope") == "profile" && item.Str("profileId") == profile));

    internal static async Task EditById(FrameworkElement owner, string id, string profile)
    {
        var snapshot = await Call("overrides:list");
        var item = snapshot.Get("items").Rows().FirstOrDefault(o => o.Str("id") == id);
        if (id.Length == 0 || item.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException(L("这项覆写已不存在，请刷新规则列表。"));
        var profiles = (await Call("profiles:list")).Rows().ToArray();
        if (!AppliesTo(item, profiles, profile))
            throw new InvalidOperationException(L("当前配置或覆写范围已变更，请刷新后再选择规则。"));
        if (owner.IsLoaded) await EditDocument(owner, item, profiles, profile);
    }

    private async Task Editor(JsonElement item, JsonElement[] profiles)
    {
        if (!await EditDocument(this, item, profiles)) return;
        if (item.Str("id").Length == 0) _search = "";
        if (IsLoaded) await LoadAsync(default);
    }

    private static async Task<bool> EditDocument(FrameworkElement owner, JsonElement item, JsonElement[] profiles,
        string? activeProfile = null)
    {
        var id = item.Str("id");
        var name = Field(L("名称"), item.Str("name"));
        var kind = Choice(L("覆写类型"), new[] { "YAML", "JavaScript" }, item.Str("kind") == "js" ? "JavaScript" : "YAML");
        var scope = Choice(L("作用范围"), new[] { L("全局") }.Concat(profiles.Select((p, i) => $"{i + 1} · {p.Str("name")}")));
        if (item.Str("scope") == "profile")
        {
            int index = Array.FindIndex(profiles, p => p.Str("id") == item.Str("profileId"));
            scope.SelectedIndex = index < 0 ? -1 : index + 1;
            scope.PlaceholderText = L("原配置已删除，请选择配置");
        }
        var content = Field(L("覆写内容"), item.Str("content"), 11);
        string warning = "";
        if (!await Edit(owner, id.Length == 0 ? L("新增覆写") : L("编辑整项覆写"), L("保存"), async () =>
        {
            if (scope.SelectedIndex < 0) throw new InvalidOperationException(L("请选择作用范围。"));
            var input = new
            {
                name = Required(name.Text, L("名称")),
                scope = scope.SelectedIndex == 0 ? "global" : "profile",
                profileId = scope.SelectedIndex == 0 ? null : profiles[scope.SelectedIndex - 1].Str("id"),
                kind = kind.SelectedIndex == 0 ? "yaml" : "js",
                content = Document(content, item.Str("content"))
            };
            if (input.content.Trim().Length == 0) throw new InvalidOperationException(L("请填写覆写内容。"));
            if (id.Length > 0)
            {
                var current = (await Call("overrides:list")).Get("items").Rows().FirstOrDefault(o => o.Str("id") == id);
                if (current.ValueKind != JsonValueKind.Object || !JsonElement.DeepEquals(current, item))
                    throw new InvalidOperationException(L("这项覆写已被修改或删除，请重新打开后核对。"));
                if (activeProfile != null && !AppliesTo(current, (await Call("profiles:list")).Rows().ToArray(), activeProfile))
                    throw new InvalidOperationException(L("当前配置已变更，请重新打开规则列表。"));
            }
            var saved = id.Length == 0 ? await Call("overrides:create", input) : await Call("overrides:update", id, input);
            warning = saved.Str("reloadError");
        }, name, kind, scope, content, Label(L("YAML 使用 +rules 在原规则前插入，使用 rules+ 在末尾追加。JavaScript 需定义 main(config)。"), true))) return false;
        await LocalStore.Feedback(warning);
        return true;
    }

    private async Task ValidateOverrides()
    {
        var result = await Call("overrides:validate");
        var lines = result.Get("issues").Rows().Select(i => $"{i.Str("itemName")}  {i.Str("message")}".Trim()).ToArray();
        await Notice(result.Bool("valid") ? L("覆写校验通过") : L("覆写校验未通过"),
            lines.Length > 0 ? string.Join("\n", lines) : result.Bool("valid") ? L("当前配置的覆写未发现问题。") : L("未返回详细原因，请检查覆写内容。"));
        await LoadAsync(default);
    }

    private async Task Preview()
    {
        var result = await Call("overrides:preview");
        string warnings = string.Join("\n", Strings(result.Get("warnings")));
        if (result.Bool("unavailable")) { await Notice(L("无法预演"), warnings); return; }
        var mode = Choice(L("查看文档"), new[] { L("应用覆写后"), L("应用覆写前") });
        var content = Field("YAML", result.Str("appliedText"), 13);
        content.IsReadOnly = true;
        mode.SelectionChanged += (_, _) => content.Text = result.Str(mode.SelectedIndex == 0 ? "appliedText" : "baseText");
        if (XamlRoot != null)
        {
            var panel = Stack(mode);
            if (warnings.Length > 0) panel.Children.Add(Label(warnings));
            panel.Children.Add(content);
            await Dialog(L("覆写预演（已脱敏）"), ScrollContent(panel)).ShowAsync();
        }
    }
}
