using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using System.Text.Json.Nodes;
using static Client.Views.LocalForms;

namespace Client.Views;

internal sealed partial class LocalNodesPage : NativePage
{
    private const string Nodes = "nodes", Groups = "groups";
    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    protected override async Task LoadAsync(CancellationToken token)
    {
        var state = await Call("local:get-state");
        token.ThrowIfCancellationRequested();
        var settings = state.Get("settings");
        var skipped = Strings(state.Get("skippedNodes")).Concat(Strings(state.Get("skippedGroups"))).ToHashSet();
        string Summary(JsonElement item) =>
            $"{item.Get("config").Str("name")}   ·   {item.Get("config").Str("type")}   ·   " +
            (!item.Bool("enabled") ? L("已停用") : skipped.Contains(item.Str("id")) ? L("已跳过") : L("已启用"));
        Body.Children.Clear();
        var rules = ActionButton(L("本地规则"), () => { Ui.Navigate("/local-rules"); return Task.CompletedTask; });
        var imports = ActionRow(ActionButton(L("批量导入"), () => Node(this, state, default, "text")),
            ActionButton(L("从文件导入"), () => ImportFile(state)),
            ActionButton(L("添加节点"), () => Node(this, state, default), true));
        Body.Children.Add(Card(L("本地节点"), Dashboard.Line(rules, imports, 480),
            Browse(settings.Get(Nodes).Rows(), L("搜索节点"), Summary, item => Actions(state, item, Nodes), L("暂无本地节点。"))));
        Body.Children.Add(Card(L("本地策略组"), ActionRow(ActionButton(L("新建策略组"), () => Group(this, state, default), true)),
            Browse(settings.Get(Groups).Rows(), L("搜索策略组"), Summary, item => Actions(state, item, Groups), L("暂无本地策略组。"))));
        var ts = state.Get("tailscale");
        bool coexist = settings.Bool("tailscaleCoexist", true);
        var adapter = ts.Bool("detected") ? LF($"已检测到网卡 {ts.Str("interface")}") : L("未检测到 Tailscale 网卡");
        var status = !coexist ? L("共存已关闭") : ts.Bool("active") ? L("共存已生效") : L("共存已开启，尚未生效");
        var change = ActionButton(coexist ? L("关闭共存") : L("启用共存"), async () =>
            await Finish(await LocalStore.Change(s => s["tailscaleCoexist"] = !coexist)));
        Body.Children.Add(Card(L("Tailscale 共存"), Dashboard.Line(Label($"{status}   ·   {adapter}", true), change, 410)));
        string[] warnings = Strings(state.Get("warnings"));
        if (warnings.Length > 0) Body.Children.Add(Card(L("当前配置提示"), Label(string.Join("\n", warnings))));
    }

    private UIElement Actions(JsonElement state, JsonElement item, string field)
    {
        var config = item.Get("config");
        string name = config.Str("name"), id = item.Str("id");
        var buttons = new List<UIElement>
        {
            ActionButton(L("编辑"), () => field == Nodes ? Node(this, state, item) : Group(this, state, item)),
            ActionButton(item.Bool("enabled") ? L("停用") : L("启用"), () => Mutate(this, state, item, field == Groups, Change.Toggle))
        };
        if (field == Groups)
            buttons.Insert(1, ActionButton(L("编辑名称与图标"), () => GroupNameIcon(this, state, item)));
        else
        {
            buttons.Add(ActionButton(L("复制节点"), () => Mutate(this, state, item, false, Change.Duplicate)));
            if (item.Bool("enabled")) buttons.Add(ActionButton(L("测速"), () => TestNode(name)));
        }
        buttons.Add(ActionButton(L("删除"), () => Mutate(this, state, item, field == Groups, Change.Delete)));
        var memberships = field == Nodes ? Strings(item.Get("groups")) : Strings(config.Get("proxies"));
        var missing = Strings(state.Get("missingGroups").Get(id));
        var detail = Stack(Label(name), ActionRow(buttons.ToArray()),
            Label((field == Nodes ? L("加入策略组") : L("成员")) + "   " +
                (memberships.Length == 0 ? "—" : string.Join("、", memberships)), true));
        if (missing.Length > 0) detail.Children.Add(Label(LF($"当前配置缺少 {string.Join("、", missing)}")));
        return detail;
    }

    internal static async Task TestNode(string name)
    {
        var result = await Call("local:node-delay", name);
        var route = result.Str("kind") == "control" ? L("控制服务器") : L("节点");
        await Notice(name, result.Int("delay") > 0 ? LF($"{route}延迟 {result.Int("delay")} 毫秒") : L("未测得有效延迟。"));
    }

    internal enum Change { Toggle, Duplicate, Delete }

    internal static async Task Mutate(FrameworkElement owner, JsonElement state, JsonElement item, bool group, Change change)
    {
        string name = item.Get("config").Str("name");
        if (change == Change.Delete &&
            !await Confirm(L("确认删除"), LF($"删除“{name}”？引用它的本地规则可能会被跳过。"))) return;
        if (!owner.IsLoaded) return;
        var warning = await LocalStore.Change(settings =>
        {
            var list = LocalStore.Array(settings, group ? Groups : Nodes);
            int index = FindOriginal(list, item);
            switch (change)
            {
                case Change.Delete: list.RemoveAt(index); break;
                case Change.Toggle: list[index]!["enabled"] = !item.Bool("enabled"); break;
                case Change.Duplicate when !group:
                    var names = list.Concat(LocalStore.Array(settings, Groups)).Select(x => x?["config"]?["name"]?.ToString())
                        .Concat(LocalStore.Targets(state)).ToHashSet(StringComparer.Ordinal);
                    var stem = LF($"{name} 副本");
                    string unique = stem;
                    for (int i = 2; names.Contains(unique); ++i) unique = $"{stem} {i}";
                    var copy = LocalStore.Object(item);
                    copy["id"] = Guid.NewGuid().ToString();
                    copy["config"]!["name"] = unique;
                    list.Insert(index + 1, copy);
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(change));
            }
        }, activeProfile: state.Get("profile").Str("id"));
        if (owner.IsLoaded) await Ui.Window.RefreshAsync();
        await LocalStore.Feedback(warning);
    }

    private static int FindOriginal(JsonArray list, JsonElement item)
    {
        int index = LocalStore.Find(list, item.Str("id"));
        if (!JsonNode.DeepEquals(list[index], LocalStore.Object(item)))
            throw new InvalidOperationException(L("项目已更改，请刷新后重试。"));
        return index;
    }

    private async Task Finish(string warning)
    {
        await LoadAsync(default);
        await LocalStore.Feedback(warning);
    }

    private static ListView PickMany(string title, IEnumerable<string> names, string[] selected)
    {
        var list = new ListView
        {
            Header = title, SelectionMode = ListViewSelectionMode.Multiple, MaxHeight = 168,
            ItemsSource = names.Concat(selected).Where(s => !string.IsNullOrEmpty(s)).Distinct().ToArray()
        };
        AutomationProperties.SetName(list, title);
        if (list.Items.Count == 0)
        {
            list.Header = LF($"{title} · 暂无可选项");
            list.IsTabStop = false;
        }
        foreach (string name in selected.Distinct()) list.SelectedItems.Add(name);
        return list;
    }

    private static JsonArray Values(IEnumerable<string> items) =>
        new(items.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());

    private static JsonObject Extra(JsonElement config, params string[] keys)
    {
        var copy = config.ValueKind == JsonValueKind.Object ? LocalStore.Object(config) : new JsonObject();
        foreach (string key in keys) copy.Remove(key);
        return copy;
    }

    private static JsonObject Parse(TextBox box) => JsonNode.Parse(Document(box)) as JsonObject
        ?? throw new InvalidOperationException(L("附加参数应为 JSON 对象。"));

    private static async Task<JsonElement> ParseNodesAsync(string document, bool draft = false, string name = "")
    {
        var text = document.TrimStart('\ufeff').Trim();
        if (text.Length == 0) throw new InvalidOperationException(L("请输入节点内容。"));
        if (WireGuardFile.Read(text, name) is { } tunnel)
            return JsonSerializer.SerializeToElement(new[] { tunnel });
        if (NodeImports.ParseLines(text) is { } rows) return JsonSerializer.SerializeToElement(rows);
        return await Call("winui:parse-nodes", text, draft);
    }

    private static async Task<string> NodeTextAsync(JsonObject config) =>
        (await Call("winui:node-yaml", config)).GetString()!;

    private static Task<string> AddNodes(IEnumerable<JsonObject> drafts, string? activeProfile = null) =>
        LocalStore.Change(settings =>
        {
            var nodes = LocalStore.Array(settings, Nodes);
            foreach (var draft in drafts)
            {
                draft["id"] = Guid.NewGuid().ToString();
                draft["enabled"] = true;
                nodes.Add(draft);
            }
        }, activeProfile: activeProfile);

    private async Task ImportFile(JsonElement state)
    {
        var file = await PickConfigFile(nodes: true);
        if (file == null || !IsLoaded) return;
        var text = await Windows.Storage.FileIO.ReadTextAsync(file);
        var source = await ParseNodesAsync(text, name: System.IO.Path.GetFileNameWithoutExtension(file.Name));
        var drafts = source.Rows().Select(node => new JsonObject
        {
            ["config"] = LocalStore.Object(node), ["groups"] = new JsonArray(), ["tailnetRules"] = true
        }).ToArray();
        if (!await Confirm(L("批量导入本地节点"), LF($"将添加 {drafts.Length} 个节点。确认导入？"))) return;
        await Finish(await AddNodes(drafts, state.Get("profile").Str("id")));
    }

    private static Task<string> Upsert(string field, JsonElement item, JsonObject draft, string? activeProfile = null)
    {
        string id = item.Str("id", Guid.NewGuid().ToString());
        draft["id"] = id;
        draft["enabled"] = item.Bool("enabled", true);
        return LocalStore.Change(s =>
        {
            var list = LocalStore.Array(s, field);
            if (item.Str("id").Length == 0) list.Add(draft);
            else
            {
                int index = FindOriginal(list, item);
                string previous = item.Get("config").Str("name"), next = draft["config"]!["name"]!.ToString();
                list[index] = draft;
                if (previous != next) Rename(s, previous, next);
            }
        }, activeProfile: activeProfile);
    }

    private static void Rename(JsonObject settings, string from, string to)
    {
        void Swap(JsonArray? items)
        {
            if (items == null) return;
            for (int i = 0; i < items.Count; i++) if (items[i]?.ToString() == from) items[i] = to;
        }
        void Retarget(JsonNode? entry, string key)
        {
            if (entry?[key]?.ToString() is not { } text) return;
            var (parts, target) = LocalRulesPage.SplitRule(text);
            if (parts.Length > target && parts[target] == from) { parts[target] = to; entry[key] = string.Join(",", parts); }
        }
        foreach (var g in LocalStore.Array(settings, Groups))
        {
            Swap(g?["config"]?["proxies"] as JsonArray);
            Swap(g?["includeGroups"] as JsonArray);
        }
        foreach (var n in LocalStore.Array(settings, Nodes))
        {
            Swap(n?["groups"] as JsonArray);
            if (n?["config"]?["dialer-proxy"]?.ToString() == from) n["config"]!["dialer-proxy"] = to;
        }
        foreach (var r in LocalStore.Array(settings, "rules")) Retarget(r, "rule");
        if (settings["profileEdits"] is JsonObject map)
            foreach (var edit in map.SelectMany(pair => pair.Value!.AsArray()))
            {
                if (edit?["newTarget"]?.ToString() == from) edit["newTarget"] = to;
                Retarget(edit, "replacement");
            }
    }
}
