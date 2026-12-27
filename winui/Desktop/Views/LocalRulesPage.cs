using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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
        Button Move(JsonElement rule, bool up)
        {
            var button = ActionButton(up ? "上移" : "下移", () => ChangeRule(rule, up ? "up" : "down"));
            button.IsEnabled = rule.Str("id") != (up ? rules[0] : rules[^1]).Str("id");
            return button;
        }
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
                        Move(r, true), Move(r, false),
                        ActionButton("删除", () => ChangeRule(r, "delete")))), "尚未添加本地规则。")));

        if (profileId.Length == 0) return;
        var edits = settings.Get("profileEdits").Get(profileId).Rows();
        var stale = Strings(state.Get("staleEdits")).ToHashSet();
        Body.Children.Add(Card("订阅规则修改", Label($"当前配置 · {profile.Str("name")}", true),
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
                }))), "可在运行规则列表中点击对应行右侧的“修改”。")));
    }

    private async Task ChangeRule(JsonElement row, string action)
    {
        var warning = await MutateRule(row, action);
        if (warning == null) return;
        await LoadAsync(default);
        await LocalStore.Feedback(warning);
    }

    internal static async Task<string?> MutateRule(JsonElement row, string action, Action<JsonElement>? readBack = null)
    {
        string id = row.Str("id");
        if (action == "delete" && !await Confirm("删除本地规则", row.Str("rule"))) return null;
        return await LocalStore.Change(s =>
        {
            var list = LocalStore.Array(s, "rules");
            int index = LocalStore.Find(list, id);
            var rule = list[index]!;
            if (rule["rule"]?.ToString() != row.Str("rule"))
                throw new InvalidOperationException("规则已被修改，请刷新后重试。");
            if (action == "toggle") rule["enabled"] = !row.Bool("enabled");
            else if (action == "delete") list.RemoveAt(index);
            else
            {
                int target = Math.Clamp(index + (action == "up" ? -1 : 1), 0, list.Count - 1);
                list.RemoveAt(index);
                list.Insert(target, rule);
            }
        }, state => { readBack?.Invoke(state); return true; });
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

    internal static async Task<bool> WriteRule(FrameworkElement owner, JsonElement existing,
        JsonElement state = default, Action<JsonElement>? readBack = null)
    {
        if (state.ValueKind != JsonValueKind.Object) state = await Call("local:get-state");
        var line = Field("规则内容（可直接修改）", existing.Str("rule"));
        line.TextWrapping = TextWrapping.Wrap;
        line.MaxHeight = 108;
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
            warning = await SaveLine(existing, text, readBack);
        }, kind, payload, target, line, Label("更改类型、匹配值或策略会重新生成规则内容。保存时以规则内容为准，新规则放在首位。", true));
        if (ok) await LocalStore.Feedback(warning);
        return ok;
    }

    internal static async Task<string> SaveLine(JsonElement existing, string line, Action<JsonElement>? readBack = null)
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
            readBack?.Invoke(read);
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

    private static string TypeKey(string type) => type.Replace("-", "").Replace("_", "").ToUpperInvariant() switch
    {
        "IPCIDR6" => "IPCIDR", "SRCIPCIDR6" => "SRCIPCIDR", "FINAL" => "MATCH",
        "SUBRULE" => "SUBRULES", var key => key
    };

    internal static async Task<string> CheckRuntime(string line)
    {
        var (fields, index) = SplitRule(line);
        var type = TypeKey(fields[0]);
        var target = fields[index];
        var rules = await Core.RulesAsync(default);
        var match = rules.FirstOrDefault(r => TypeKey(r.Type) == type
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

    internal enum Origin { Managed, Local, Tailnet, Edited, Override, Subscription, Fixed, Unconfirmed }

    // Source IDs come from the composition pass. Never infer ownership from a
    // domain alone: local, override and subscription rows can be identical.
    internal sealed class RuntimeSources
    {
        private readonly record struct Key(string Type, string Payload, string Proxy);
        private readonly Dictionary<int, JsonElement> _confirmed = [];
        private readonly HashSet<Key> _unconfirmed = [];
        private readonly HashSet<string> _managed;
        internal InlineRule[] Inline { get; }

        private static string Network(string value)
        {
            int slash = value.IndexOf('/');
            if (slash <= 0 || !System.Net.IPAddress.TryParse(value[..slash], out var address)) return value;
            return $"{address}/{value[(slash + 1)..].Trim()}";
        }

        private static Key Identity(string kind, string value, string proxy)
        {
            string type = TypeKey(kind);
            // Rule-set names, process paths and regular expressions can differ by case.
            string payload = type switch
            {
                "MATCH" => "",
                "IPCIDR" or "SRCIPCIDR" => Network(value.Trim()),
                "DOMAIN" or "DOMAINSUFFIX" or "DOMAINKEYWORD" or "DOMAINWILDCARD" => value.Trim().ToLowerInvariant(),
                _ => value.Trim()
            };
            return new(type, payload, proxy.Trim());
        }

        internal RuntimeSources(JsonElement state, RuleRow[] runtime)
        {
            _managed = Strings(state.Get("managedProxies")).ToHashSet();
            var skipped = Strings(state.Get("skippedRules")).ToHashSet();
            var locals = state.Get("settings").Get("rules").Rows().ToArray();
            var positions = new Dictionary<string, int>();
            var combined = new List<InlineRule>();
            var count = state.Int("ruleCount");
            var match = Array.FindIndex(runtime, r => !r.Disabled && TypeKey(r.Type) == "MATCH");
            var reloadFailed = state.Str("reloadError").Length > 0;
            // Runtime-only layers prepend rules. Validate each shifted position
            // against the controller before displaying a number or allowing edits.
            long prefix = runtime.Length - count;
            foreach (var source in state.Get("ruleSources").Rows())
            {
                var (fields, target) = SplitRule(source.Str("rule"));
                int? position = null;
                if (fields.Length > target)
                {
                    var key = Identity(fields[0], fields[1], fields[target]);
                    var slot = source.Int("position");
                    if (!reloadFailed && prefix >= 0 && slot > 0 && slot <= count &&
                        runtime[(int)(prefix + slot - 1)] is { } row &&
                        key == Identity(row.Type, row.Payload, row.Proxy))
                    {
                        if (!row.Disabled) position = row.Index;
                        _confirmed.Add(row.Index, source);
                    }
                    else _unconfirmed.Add(key);
                }
                if (source.Str("kind") == "override")
                    combined.Add(new InlineRule(source, position));
                else if (source.Str("kind") == "local" && position.HasValue)
                    positions[source.Str("id")] = position.Value;
            }
            for (int i = 0; i < locals.Length; i++)
            {
                var local = locals[i];
                var id = local.Str("id");
                combined.Add(new InlineRule(local, positions.TryGetValue(id, out var index) ? index : null,
                    i > 0, i + 1 < locals.Length, skipped.Contains(id)));
            }
            // Preserve the configured order of unnumbered local rows and their
            // original move targets, even while a search hides other entries.
            Inline = combined.OrderBy(r => r.Position ?? int.MaxValue).ThenBy(r => r.IsOverride)
                .Select(r => match >= 0 && r.Position > runtime[match].Index ? r with { AfterMatch = true } : r)
                .ToArray();
        }

        internal Origin Find(RuleRow row, out JsonElement source)
        {
            if (_confirmed.TryGetValue(row.Index, out source))
                return source.Str("kind") switch
                {
                    "local" => Origin.Local, "tailnet" => Origin.Tailnet,
                    "override" => Origin.Override, "edited" => Origin.Edited,
                    _ => Origin.Unconfirmed
                };
            if (_managed.Contains(row.Proxy)) return Origin.Managed;
            var key = Identity(row.Type, row.Payload, row.Proxy);
            if (_unconfirmed.Contains(key)) return Origin.Unconfirmed;
            return key.Type is "AND" or "OR" or "NOT" or "SUBRULES" or "SCRIPT"
                ? Origin.Fixed : Origin.Subscription;
        }
    }

    internal static bool SameRule(RuleRow a, RuleRow b) =>
        a.Index == b.Index && a.Type == b.Type && a.Payload == b.Payload && a.Proxy == b.Proxy && a.Disabled == b.Disabled;

    internal static async Task EditRuntime(FrameworkElement owner, RuleRow row, string profile, RuntimeSources displayed)
    {
        var state = await Call("local:get-state");
        if (!owner.IsLoaded) return;
        if (state.Get("profile").Str("id") != profile)
            throw new InvalidOperationException("当前配置已变更，请刷新后再选择规则。");
        var rows = await Core.RulesAsync(default);
        if (!owner.IsLoaded) return;
        var previous = displayed.Find(row, out var before);
        var origin = new RuntimeSources(state, rows).Find(row, out var source);
        if (row.Index < 1 || row.Index > rows.Length || !SameRule(rows[row.Index - 1], row) ||
            previous != origin || source.Str("id") != before.Str("id") || source.Str("editId") != before.Str("editId"))
            throw new InvalidOperationException("规则顺序或来源已变更，请刷新后再选择规则。");
        if (origin == Origin.Unconfirmed) throw new InvalidOperationException("当前配置与内核规则不一致，请重载后再试。");
        if (origin == Origin.Tailnet) { Ui.Navigate("/local-nodes"); return; }
        if (origin == Origin.Managed) throw new InvalidOperationException("这条规则由应用自动管理。");
        var settings = state.Get("settings");
        if (origin == Origin.Local)
        {
            var local = settings.Get("rules").Rows().Single(r => r.Str("id") == source.Str("id"));
            await WriteRule(owner, local, state);
            return;
        }
        if (origin == Origin.Override && source.Str("editId").Length == 0)
        {
            await OverridesPage.EditById(owner, source.Str("id"));
            return;
        }
        if (origin == Origin.Fixed) throw new InvalidOperationException("复合规则请在配置文档中编辑。");
        if (profile.Length == 0)
            throw new InvalidOperationException("请先启用一个配置。");
        var edit = source.Str("editId").Length == 0 ? default :
            settings.Get("profileEdits").Get(profile).Rows().Single(e => e.Str("id") == source.Str("editId"));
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
        replacement.TextWrapping = TextWrapping.Wrap;
        replacement.MaxHeight = 108;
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
