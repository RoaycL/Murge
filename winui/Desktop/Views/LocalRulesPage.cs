using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using static Client.Views.LocalForms;

namespace Client.Views;

internal sealed partial class LocalRulesPage : NativePage
{
    protected override async Task LoadAsync(CancellationToken token)
    {
        var state = await Call("local:get-state");
        token.ThrowIfCancellationRequested();
        var settings = state.Get("settings");
        var rules = settings.Get("rules").Rows().ToArray();
        var skipped = Strings(state.Get("skippedRules")).ToHashSet();
        var profile = state.Get("profile");
        string profileId = profile.Str("id");
        Body.Children.Clear();
        Body.Children.Add(Card("本地规则",
            Label("保存在订阅之外，按列表顺序优先匹配。更新订阅后仍会保留。", true),
            Row(ActionButton("添加规则", () => EditRule(default), true),
                ActionButton("运行规则", () => { Ui.Navigate("/rules"); return Task.CompletedTask; })),
            Browse(rules, "搜索本地规则", r =>
                $"{(!r.Bool("enabled") ? "已停用" : skipped.Contains(r.Str("id")) ? "策略不存在，已跳过" : "已启用")}    {r.Str("rule")}",
                r => Stack(Label(r.Str("rule")),
                    Row(ActionButton("编辑", () => EditRule(r)),
                        ActionButton(r.Bool("enabled") ? "停用" : "启用", () => ChangeRule(r, "toggle")),
                        ActionButton("上移", () => ChangeRule(r, "up")),
                        ActionButton("下移", () => ChangeRule(r, "down")),
                        ActionButton("删除", () => ChangeRule(r, "delete")))), "尚未添加本地规则。")));

        if (profileId.Length == 0) return;
        var edits = settings.Get("profileEdits").Get(profileId).Rows();
        var stale = Strings(state.Get("staleEdits")).ToHashSet();
        Body.Children.Add(Card($"订阅规则修改 · {profile.Str("name")}",
            Browse(edits, "搜索已修改规则", e =>
                $"{(stale.Contains(e.Str("id")) ? "已失效 · " : "")}{e.Str("ruleType")}  {e.Str("payload")} → {e.Str("target")}",
                e => Stack(Label(e.Str("action") switch
                {
                    "disable" => "已停用",
                    "replace" => $"替换为 {e.Str("replacement")}",
                    _ => $"改用 {e.Str("newTarget")}"
                }), Row(ActionButton("修改", async () =>
                {
                    await EditSubscription(this, state, e.Str("ruleType"), e.Str("payload"), e.Str("target"), e);
                    await LoadAsync(default);
                }), ActionButton("恢复原规则", async () =>
                {
                    if (!await Confirm("恢复原规则", "删除这项本地修改，改用订阅中的原规则？")) return;
                    var warning = await LocalStore.Change(s =>
                    {
                        var list = s["profileEdits"]![profileId]!.AsArray();
                        list.RemoveAt(LocalStore.Find(list, e.Str("id")));
                    }, activeProfile: profileId);
                    await LoadAsync(default);
                    await LocalStore.Feedback(warning);
                }))), "可在运行规则列表中选中一条规则，再点击“修改规则”。")));
    }

    private async Task ChangeRule(JsonElement row, string action)
    {
        string id = row.Str("id");
        if (action == "delete" && !await Confirm("删除本地规则", row.Str("rule"))) return;
        string warning = await LocalStore.Change(s =>
        {
            var list = LocalStore.Array(s, "rules");
            int index = LocalStore.Find(list, id);
            var rule = list[index]!;
            if (action == "toggle") rule["enabled"] = !row.Bool("enabled");
            else if (action == "delete") list.RemoveAt(index);
            else
            {
                int target = Math.Clamp(index + (action == "up" ? -1 : 1), 0, list.Count - 1);
                list.RemoveAt(index);
                list.Insert(target, rule);
            }
        });
        await LoadAsync(default);
        await LocalStore.Feedback(warning);
    }

    private async Task EditRule(JsonElement row)
    {
        if (await WriteRule(this, row)) await LoadAsync(default);
    }

    internal static (string[] Parts, int Target) SplitRule(string line)
    {
        // A logical payload can contain commas inside parentheses.
        var fields = new List<string>();
        int depth = 0, start = 0;
        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] == '(') depth++;
            else if (line[i] == ')') depth--;
            else if (line[i] == ',' && depth <= 0)
            {
                fields.Add(line[start..i].Trim());
                start = i + 1;
            }
        }
        fields.Add(line[start..].Trim());
        return (fields.ToArray(), fields[0].ToUpperInvariant() is "MATCH" or "FINAL" ? 1 : 2);
    }

    private static string CheckRule(string line)
    {
        var (fields, index) = SplitRule(line);
        if (line.IndexOfAny(['\r', '\n']) >= 0 || fields.Length <= index || fields.Take(index + 1).Any(string.IsNullOrWhiteSpace))
            throw new InvalidOperationException("请填写完整的单行规则，格式为 类型,匹配值,策略 或 MATCH,策略。");
        return line;
    }

    private static async Task<bool> WriteRule(FrameworkElement owner, JsonElement existing)
    {
        var state = await Call("local:get-state");
        var line = Field("规则内容（可直接修改）", existing.Str("rule"));
        line.PlaceholderText = "DOMAIN,example.com,DIRECT";
        var (parts, index) = SplitRule(line.Text);
        string[] kinds = ["DOMAIN", "DOMAIN-SUFFIX", "DOMAIN-KEYWORD", "DOMAIN-WILDCARD", "DOMAIN-REGEX",
            "GEOSITE", "IP-CIDR", "IP-CIDR6", "GEOIP", "IP-ASN", "SRC-IP-CIDR", "DST-PORT", "PROCESS-NAME",
            "PROCESS-PATH", "RULE-SET", "NETWORK", "MATCH"];
        var kind = Choice("类型", parts[0].Length == 0 ? kinds : kinds.Append(parts[0]), parts[0]);
        var payload = Field("匹配值", index == 2 && parts.Length >= 2 ? parts[1] : "");
        var originalTarget = parts.ElementAtOrDefault(index) ?? "DIRECT";
        var target = Choice("出站策略", LocalStore.Targets(state).Append(originalTarget), originalTarget);
        string Compose()
        {
            var type = (string)kind.SelectedItem;
            if (type.ToUpperInvariant() is "MATCH" or "FINAL") return $"{type},{target.SelectedItem}";
            return string.Join(",", new[] { type, payload.Text.Trim(), (string)target.SelectedItem }.Concat(parts.Skip(index + 1)));
        }
        void SelectKind() => payload.Visibility = ((string)kind.SelectedItem).ToUpperInvariant() is "MATCH" or "FINAL"
            ? Visibility.Collapsed : Visibility.Visible;
        kind.SelectionChanged += (_, _) => SelectKind();
        SelectKind();
        kind.SelectionChanged += (_, _) => line.Text = Compose();
        payload.TextChanged += (_, _) => line.Text = Compose();
        target.SelectionChanged += (_, _) => line.Text = Compose();
        string warning = "";
        bool ok = await Edit(owner, existing.Str("id").Length == 0 ? "添加本地规则" : "编辑本地规则", "保存", async () =>
        {
            var text = Required(line.Text, "规则内容");
            warning = await SaveLine(existing, text);
        }, kind, payload, target, line, Label("以上方规则内容为准。新规则放在首位。", true));
        if (ok) await LocalStore.Feedback(warning);
        return ok;
    }

    internal static async Task<string> SaveLine(JsonElement existing, string line)
    {
        CheckRule(line);
        string id = existing.Str("id");
        bool create = id.Length == 0;
        if (create) id = Guid.NewGuid().ToString();
        var skipped = false;
        var inactive = false;
        string warning = await LocalStore.Change(settings =>
        {
            var rules = LocalStore.Array(settings, "rules");
            if (create)
            {
                if (rules.Any(r => r?["rule"]?.ToString() == line))
                    throw new InvalidOperationException("该规则已存在，请在本地规则中检查顺序和启用状态。");
                rules.Insert(0, new JsonObject { ["id"] = id, ["enabled"] = true, ["rule"] = line });
            }
            else
            {
                var current = rules[LocalStore.Find(rules, id)]!;
                if (current["rule"]?.ToString() != existing.Str("rule"))
                    throw new InvalidOperationException("规则已被修改，请刷新后重试。");
                current["rule"] = line;
            }
        }, read =>
        {
            skipped = Strings(read.Get("skippedRules")).Contains(id);
            inactive = read.Get("profile").Str("id").Length == 0;
            var rules = read.Get("settings").Get("rules").Rows();
            var entry = create ? rules.FirstOrDefault() : rules.FirstOrDefault(r => r.Str("id") == id);
            return entry.Str("id") == id && entry.Str("rule") == line && (!create || entry.Bool("enabled"));
        });
        if (warning.Length > 0) return warning;
        if (inactive) return "规则已保存。启用配置后才能应用此规则。";
        return skipped ? "规则已保存。当前配置缺少所选策略，内核已跳过这条规则。" : "";
    }

    internal static async Task FromConnection(FrameworkElement owner, string host)
    {
        var state = await Call("local:get-state");
        string normalized = host.Trim().TrimEnd('.');
        string type;
        if (IPAddress.TryParse(normalized, out var ip))
        {
            bool v6 = ip.AddressFamily == AddressFamily.InterNetworkV6;
            type = v6 ? "IP-CIDR6" : "IP-CIDR";
            normalized = $"{ip}/{(v6 ? 128 : 32)}";
        }
        else
        {
            if (Uri.CheckHostName(normalized) != UriHostNameType.Dns)
                throw new InvalidOperationException("这条连接没有可用的域名或 IP 地址。");
            normalized = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(normalized).ToLowerInvariant();
            type = "DOMAIN";
        }
        var scope = Choice("匹配范围", type == "DOMAIN" ? new[] { "仅此域名", "包含子域名" } : new[] { "仅此 IP 地址" });
        var target = Choice("出站策略", LocalStore.Targets(state), "DIRECT");
        var preview = Label("");
        string Rule() => $"{(scope.SelectedIndex == 1 ? "DOMAIN-SUFFIX" : type)},{normalized},{target.SelectedItem}{(type == "DOMAIN" ? "" : ",no-resolve")}";
        scope.SelectionChanged += (_, _) => preview.Text = Rule();
        target.SelectionChanged += (_, _) => preview.Text = Rule();
        preview.Text = Rule();
        var warning = "";
        if (!await Edit(owner, "添加本地分流规则", "保存", async () =>
        {
            if (target.SelectedItem is null) throw new InvalidOperationException("请选择出站策略。");
            warning = await SaveLine(default, Rule());
        }, Label("新增规则将排在本地规则首位，适用于所有配置。已建立的连接继续使用当前链路。", true),
            scope, target, preview)) return;
        if (warning.Length != 0)
        {
            await LocalStore.Feedback(warning);
            return;
        }
        string result;
        try
        {
            result = await CheckRuntime(preview.Text);
        }
        catch (Exception error)
        {
            result = $"尚未确认内核是否加载。{error.Message}";
        }
        await Notice("本地规则已保存", $"{preview.Text}\n{result}\n已建立的连接保留原策略。可在“规则 → 本地规则”调整顺序。");
    }

    internal static async Task<string> CheckRuntime(string line)
    {
        var (fields, index) = SplitRule(line);
        var type = fields[0].Replace("-", "");
        var target = fields[index];
        var rules = await Core.RulesAsync(default);
        var match = rules.FirstOrDefault(r => r.Type.Replace("-", "").Equals(type, StringComparison.OrdinalIgnoreCase)
            && r.Payload.Equals(fields[1], StringComparison.OrdinalIgnoreCase) && r.Proxy == target);
        if (match == null) return "当前内核没有这条规则。请检查策略是否可用，并在重载配置后核对。";
        var config = await Call("mihomo:get-config");
        var position = $"内核已加载，顺序为第 {match.Index} 条。";
        if (!config.Str("mode").Equals("rule", StringComparison.OrdinalIgnoreCase))
            return position + "当前未使用规则模式，切换到规则模式后才会按规则分流。";
        if (!type.Equals("DOMAIN", StringComparison.OrdinalIgnoreCase)) return position;
        var host = fields[1];
        var earlier = rules.TakeWhile(r => r.Index < match.Index).FirstOrDefault(r =>
            r.Type.ToUpperInvariant() switch
            {
                "DOMAIN" => host.Equals(r.Payload, StringComparison.OrdinalIgnoreCase),
                "DOMAINSUFFIX" => host.Equals(r.Payload, StringComparison.OrdinalIgnoreCase)
                    || host.EndsWith("." + r.Payload, StringComparison.OrdinalIgnoreCase),
                "DOMAINKEYWORD" => host.Contains(r.Payload, StringComparison.OrdinalIgnoreCase),
                "MATCH" => true,
                _ => false
            });
        return earlier == null ? position :
            position + $"第 {earlier.Index} 条 {earlier.Type} {earlier.Payload} → {earlier.Proxy} 在它之前匹配。";
    }

    internal static async Task EditRuntime(FrameworkElement owner, RuleRow row)
    {
        var state = await Call("local:get-state");
        if (Strings(state.Get("managedProxies")).Contains(row.Proxy))
            throw new InvalidOperationException("这条规则由应用自动管理。");
        static bool Matches(string line, RuleRow row)
        {
            var (parts, index) = SplitRule(line);
            if (parts.Length <= index || parts[index] != row.Proxy) return false;
            static string TypeKey(string type) => type.Replace("-", "").Replace("_", "").ToUpperInvariant() switch
            {
                "IPCIDR6" => "IPCIDR", "SRCIPCIDR6" => "SRCIPCIDR", "FINAL" => "MATCH", var key => key
            };
            return TypeKey(parts[0]) == TypeKey(row.Type) &&
                (index == 1 || parts[1].Equals(row.Payload.Trim(), StringComparison.OrdinalIgnoreCase));
        }
        var settings = state.Get("settings");
        var local = settings.Get("rules").Rows().FirstOrDefault(r => r.Bool("enabled") && Matches(r.Str("rule"), row));
        if (local.ValueKind == JsonValueKind.Object)
        {
            await WriteRule(owner, local);
            return;
        }
        string profile = state.Get("profile").Str("id");
        if (profile.Length == 0) throw new InvalidOperationException("请先启用一个配置。");
        if (row.Type.ToUpperInvariant() is "AND" or "OR" or "NOT" or "SUBRULE" or "SUBRULES" or "SCRIPT")
            throw new InvalidOperationException("复合规则请在配置文档中编辑。");
        var edit = settings.Get("profileEdits").Get(profile).Rows().FirstOrDefault(e =>
            e.Str("action") == "replace" ? Matches(e.Str("replacement"), row) :
            e.Str("ruleType") == row.Type && e.Str("payload") == row.Payload && e.Str("newTarget") == row.Proxy);
        await EditSubscription(owner, state, edit.Str("ruleType", row.Type), edit.Str("payload", row.Payload),
            edit.Str("target", row.Proxy), edit);
    }

    private static async Task EditSubscription(FrameworkElement owner, JsonElement state, string kind, string payload,
        string original, JsonElement edit)
    {
        var profileId = state.Get("profile").Str("id");
        var action = Choice("修改方式", new[] { "更换策略", "停用", "替换为其他规则" });
        action.SelectedIndex = edit.Str("action") switch { "disable" => 1, "replace" => 2, _ => 0 };
        var target = Choice("出站策略", LocalStore.Targets(state), edit.Str("newTarget", original));
        var replacement = Field("替换为", edit.Str("replacement"));
        void DisplayFields()
        {
            target.Visibility = action.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
            replacement.Visibility = action.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        }
        action.SelectionChanged += (_, _) => DisplayFields();
        DisplayFields();
        string warning = "";
        if (!await Edit(owner, "修改当前配置的规则", "保存", async () =>
        {
            string mode = action.SelectedIndex switch { 1 => "disable", 2 => "replace", _ => "retarget" };
            if (mode == "retarget" && (target.SelectedItem is not string selected || selected == original))
                throw new InvalidOperationException("请选择不同的策略。");
            string id = edit.Str("id", Guid.NewGuid().ToString());
            var value = new JsonObject
            {
                ["id"] = id, ["ruleType"] = kind, ["payload"] = payload, ["target"] = original, ["action"] = mode,
                ["newTarget"] = mode == "retarget" ? (string)target.SelectedItem : null,
                ["replacement"] = mode == "replace" ? CheckRule(Required(replacement.Text, "替换规则")) : null
            };
            warning = await LocalStore.Change(settings =>
            {
                var map = (settings["profileEdits"] ??= new JsonObject()).AsObject();
                var edits = LocalStore.Array(map, profileId);
                if (edit.Str("id").Length == 0) edits.Add(value);
                else edits[LocalStore.Find(edits, id)] = value;
            }, snapshot => !Strings(snapshot.Get("staleEdits")).Contains(id), profileId);
        }, Label($"{kind}  {payload} → {original}"), Label("修改仅应用于当前配置，按原始规则内容匹配。", true),
            action, target, replacement)) return;
        await LocalStore.Feedback(warning);
    }
}
