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
        var imports = ActionRow(ActionButton(L("批量导入"), () => ImportNodes("")),
            ActionButton(L("从文件导入"), async () =>
            {
                var file = await PickConfigFile();
                if (file != null) await ImportNodes(await Windows.Storage.FileIO.ReadTextAsync(file));
            }),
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
            ActionButton(item.Bool("enabled") ? L("停用") : L("启用"), async () => await Finish(await LocalStore.Change(s =>
            {
                var list = LocalStore.Array(s, field);
                list[LocalStore.Find(list, id)]!["enabled"] = !item.Bool("enabled");
            })))
        };
        if (field == Nodes && item.Bool("enabled"))
            buttons.Add(ActionButton(L("测速"), async () =>
            {
                var result = await Call("local:node-delay", name);
                var route = result.Str("kind") == "control" ? L("控制服务器") : L("节点");
                await Notice(name, result.Int("delay") > 0 ? LF($"{route}延迟 {result.Int("delay")} 毫秒") : L("未测得有效延迟。"));
            }));
        buttons.Add(ActionButton(L("删除"), async () =>
        {
            if (!await Confirm(L("确认删除"), LF($"删除“{name}”？引用它的本地规则可能会被跳过。"))) return;
            await Finish(await LocalStore.Change(s =>
            {
                var list = LocalStore.Array(s, field);
                list.RemoveAt(LocalStore.Find(list, id));
            }));
        }));
        var memberships = field == Nodes ? Strings(item.Get("groups")) : Strings(config.Get("proxies"));
        var missing = Strings(state.Get("missingGroups").Get(id));
        var detail = Stack(Label(name), ActionRow(buttons.ToArray()),
            Label((field == Nodes ? L("加入策略组") : L("成员")) + "   " +
                (memberships.Length == 0 ? "—" : string.Join("、", memberships)), true));
        if (missing.Length > 0) detail.Children.Add(Label(LF($"当前配置缺少 {string.Join("、", missing)}")));
        return detail;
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

    internal static async Task Node(FrameworkElement owner, JsonElement state, JsonElement item)
    {
        var config = item.Get("config");
        var name = Field(L("节点名称"), config.Str("name"));
        var type = Field(L("协议类型"), config.Str("type", "ss"));
        var server = Field(L("服务器"), config.Str("server"));
        var port = Field(L("端口"), config.Int("port") > 0 ? config.Int("port").ToString() : "");
        var password = new PasswordBox { Header = L("密码（按协议填写）"), Password = config.Str("password") };
        var groups = PickMany(L("加入策略组（可多选）"), state.Get("groups").Rows().Select(g => g.Str("name")), Strings(item.Get("groups")));
        var tail = new CheckBox { Content = L("将 Tailscale 网段和域名交给此节点"), IsChecked = item.Bool("tailnetRules", true) };
        void ShowTail() => tail.Visibility = type.Text.Trim().Equals("tailscale", StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
        type.TextChanged += (_, _) => ShowTail();
        ShowTail();
        var extra = Extra(config, "name", "type", "server", "port", "password");
        var options = Field(L("其他 mihomo 参数（JSON 对象）"), extra.ToJsonString(Pretty), 5);
        string warning = "";
        if (!await Edit(owner, item.Str("id").Length == 0 ? L("添加节点") : L("编辑节点"), L("保存"), async () =>
        {
            var next = Parse(options);
            next["name"] = Required(name.Text, L("名称"));
            next["type"] = Required(type.Text, L("协议类型")).ToLowerInvariant();
            if (server.Text.Trim().Length > 0) next["server"] = server.Text.Trim();
            if (port.Text.Trim().Length > 0)
            {
                if (!int.TryParse(port.Text, out int number) || number is < 1 or > 65535)
                    throw new InvalidOperationException(L("端口须在 1 到 65535 之间。"));
                next["port"] = number;
            }
            if (password.Password.Length > 0) next["password"] = password.Password;
            var draft = new JsonObject
            {
                ["config"] = next, ["groups"] = Values(groups.SelectedItems.Cast<string>()),
                ["tailnetRules"] = tail.IsChecked == true
            };
            warning = await Upsert(Nodes, item, draft);
        }, name, type, server, port, password, options,
            Label(L("例如，Shadowsocks 需要 cipher，VMess 和 VLESS 需要 uuid。留空的可选字段不写入配置。"), true),
            tail, groups)) return;
        if (owner.IsLoaded) await Ui.Window.RefreshAsync();
        await LocalStore.Feedback(warning);
    }

    internal static async Task Group(FrameworkElement owner, JsonElement state, JsonElement item)
    {
        var config = item.Get("config");
        var name = Field(L("策略组名称"), config.Str("name"));
        var icon = Field(L("图标（可选，推荐 HTTPS 地址）"), config.Str("icon"));
        var type = Choice(L("类型"), new[] { "select", "url-test", "fallback", "load-balance", "smart" }, config.Str("type"));
        var members = PickMany(L("固定成员（可多选）"), LocalStore.Targets(state).Where(n => n != config.Str("name")), Strings(config.Get("proxies")));
        var include = PickMany(L("包含以下策略组的成员"), state.Get("groups").Rows().Select(g => g.Str("name")).Where(n => n != config.Str("name")), Strings(item.Get("includeGroups")));
        var external = Field(L("外部代理集合"),
            string.Join("\n", item.Get("providers").Rows().Select(p => $"{p.Str("url")} {p.Int("interval")}")), 3);
        var extra = Field(L("其他 mihomo 参数（JSON 对象）"), Extra(config, "name", "type", "icon", "proxies").ToJsonString(Pretty), 5);
        string warning = "";
        if (!await Edit(owner, item.Str("id").Length == 0 ? L("新建策略组") : L("编辑策略组"), L("保存"), async () =>
        {
            var next = Parse(extra);
            next["name"] = Required(name.Text, L("名称"));
            next["type"] = (string)type.SelectedItem;
            if (!string.IsNullOrWhiteSpace(icon.Text)) next["icon"] = icon.Text.Trim();
            if (members.SelectedItems.Count != 0) next["proxies"] = Values(members.SelectedItems.Cast<string>());
            var providers = new JsonArray();
            foreach (var line in Lines(external.Text))
            {
                var pair = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                long seconds = 0;
                if (pair.Length > 2 || !Uri.TryCreate(pair[0], UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https")
                    || pair.Length == 2 && (!long.TryParse(pair[1], out seconds) || seconds < 0))
                    throw new InvalidOperationException(L("请检查代理集合 URL 和刷新间隔。"));
                providers.Add(new JsonObject { ["url"] = pair[0], ["interval"] = seconds });
            }
            var draft = new JsonObject
            {
                ["config"] = next, ["providers"] = providers, ["includeGroups"] = Values(include.SelectedItems.Cast<string>())
            };
            warning = await Upsert(Groups, item, draft);
        }, name, type, icon, members, include, Label(L("外部代理集合每行一个 URL，空格后填写刷新间隔秒数。"), true), external, extra,
            Label(L("可在附加参数中设置 use、filter、url、interval 等。smart 需要支持该类型的内核。"), true))) return;
        if (owner.IsLoaded) await Ui.Window.RefreshAsync();
        await LocalStore.Feedback(warning);
    }

    private async Task ImportNodes(string source)
    {
        var content = Field(L("mihomo 节点（YAML 或 JSON）"), source, 12);
        string warning = "";
        if (!await Edit(this, L("批量导入本地节点"), L("导入"), async () =>
        {
            var nodes = (await Call("winui:parse-nodes", Document(content))).Rows().ToArray();
            if (nodes.Length == 0) throw new InvalidOperationException(L("未找到节点。"));
            warning = await LocalStore.Change(s =>
            {
                var list = LocalStore.Array(s, Nodes);
                foreach (var node in nodes) list.Add(new JsonObject
                {
                    ["id"] = Guid.NewGuid().ToString(), ["config"] = LocalStore.Object(node),
                    ["groups"] = new JsonArray(), ["enabled"] = true, ["tailnetRules"] = true
                });
            });
        }, Label(L("支持单个节点、节点列表和含 proxies 的配置，只导入节点。"), true), content)) return;
        await Finish(warning);
    }

    private static Task<string> Upsert(string field, JsonElement item, JsonObject draft)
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
                int index = LocalStore.Find(list, id);
                if (!JsonNode.DeepEquals(list[index], LocalStore.Object(item)))
                    throw new InvalidOperationException(L("项目已更改，请刷新后重试。"));
                string previous = item.Get("config").Str("name"), next = draft["config"]!["name"]!.ToString();
                list[index] = draft;
                if (previous != next) Rename(s, previous, next);
            }
        });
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
