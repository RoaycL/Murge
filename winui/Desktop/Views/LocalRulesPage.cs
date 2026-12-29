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
            var button = ActionButton(up ? L("上移") : L("下移"), () => ChangeRule(rule, up ? "up" : "down"));
            button.IsEnabled = rule.Str("id") != (up ? rules[0] : rules[^1]).Str("id");
            return button;
        }
        Body.Children.Clear();
        Body.Children.Add(Card(L("本地规则"),
            Label(L("保存在订阅之外，按列表顺序优先匹配。更新订阅后仍会保留。"), true),
            Dashboard.Line(ActionButton(L("运行规则"), () => { Ui.Navigate("/rules"); return Task.CompletedTask; }),
                ActionButton(L("添加规则"), () => EditRule(default), true)),
            Browse(rules, L("搜索本地规则"), r =>
                $"{(!r.Bool("enabled") ? L("已停用") : skipped.Contains(r.Str("id")) ? L("策略不存在，已跳过") : L("已启用"))}    {r.Str("rule")}",
                r => Stack(Label(r.Str("rule")),
                    ActionRow(ActionButton(L("编辑"), () => EditRule(r)),
                        ActionButton(r.Bool("enabled") ? L("停用") : L("启用"), () => ChangeRule(r, "toggle")),
                        Move(r, true), Move(r, false),
                        ActionButton(L("删除"), () => ChangeRule(r, "delete")))), L("尚未添加本地规则。"))));

        if (profileId.Length == 0) return;
        var edits = settings.Get("profileEdits").Get(profileId).Rows();
        var stale = Strings(state.Get("staleEdits")).ToHashSet();
        Body.Children.Add(Card(L("订阅规则修改"), Label(LF($"当前配置 · {profile.Str("name")}"), true),
            Browse(edits, L("搜索已修改规则"), e =>
                $"{(stale.Contains(e.Str("id")) ? L("已失效 · ") : "")}{e.Str("ruleType")}  {e.Str("payload")} → {e.Str("target")}",
                e => Stack(Label(e.Str("action") switch
                {
                    "disable" => L("已停用"),
                    "replace" => LF($"替换为 {e.Str("replacement")}"),
                    _ => LF($"改用 {e.Str("newTarget")}")
                }), ActionRow(ActionButton(L("修改"), async () =>
                {
                    await EditSubscription(this, state, e.Str("ruleType"), e.Str("payload"), e.Str("target"), e);
                    await LoadAsync(default);
                }), ActionButton(L("恢复原规则"), async () =>
                {
                    if (!await Confirm(L("恢复原规则"), L("删除这项本地修改，改用订阅中的原规则？"))) return;
                    var warning = await LocalStore.Change(s =>
                    {
                        var list = s["profileEdits"]![profileId]!.AsArray();
                        list.RemoveAt(LocalStore.Find(list, e.Str("id")));
                    }, activeProfile: profileId);
                    await LoadAsync(default);
                    await LocalStore.Feedback(warning);
                }))), L("可在运行规则列表中点击对应行右侧的“修改”。"))));
    }

    private async Task ChangeRule(JsonElement row, string action)
    {
        var warning = await MutateRule(row, action);
        if (warning == null) return;
        await LoadAsync(default);
        await LocalStore.Feedback(warning);
    }

    internal static async Task<string?> MutateRule(JsonElement row, string action, Action<JsonElement>? readBack = null, string? neighbor = null)
    {
        string id = row.Str("id");
        if (action == "delete" && !await Confirm(L("删除本地规则"), row.Str("rule"))) return null;
        return await LocalStore.Change(s =>
        {
            var list = LocalStore.Array(s, "rules");
            int index = LocalStore.Find(list, id);
            var rule = list[index]!;
            if (rule["rule"]?.ToString() != row.Str("rule") || rule["enabled"]?.GetValue<bool>() != row.Bool("enabled"))
                throw new InvalidOperationException(L("规则已被修改，请刷新后重试。"));
            if (action == "toggle") rule["enabled"] = !row.Bool("enabled");
            else if (action == "delete") list.RemoveAt(index);
            else if (action is "up" or "down")
            {
                int delta = action == "up" ? -1 : 1;
                int target = neighbor == null ? index + delta : LocalStore.Find(list, neighbor);
                if (target < 0 || target >= list.Count || Math.Sign(target - index) != delta ||
                    (neighbor != null && list[target]?["enabled"]?.GetValue<bool>() != row.Bool("enabled")))
                    throw new InvalidOperationException(L("规则顺序或状态已变更，请刷新后重试。"));
                SwapRules(list, index, target);
            }
            else throw new InvalidOperationException(L("不支持的规则操作。"));
        }, state => { readBack?.Invoke(state); return true; });
    }

    internal static void SwapRules(JsonArray list, int index, int target)
    {
        // Detach first: a JsonNode cannot belong to two positions at once.
        var current = list[index];
        var neighbor = list[target];
        list[index] = null;
        list[target] = current;
        list[index] = neighbor;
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
            throw new InvalidOperationException(L("请填写完整的单行规则，格式为 类型,匹配值,策略 或 MATCH,策略。"));
        return line;
    }

    private static readonly string[] RuleTypes = ["DOMAIN-SUFFIX", "DOMAIN", "DOMAIN-KEYWORD", "DOMAIN-WILDCARD",
        "DOMAIN-REGEX", "GEOSITE", "IP-CIDR", "IP-CIDR6", "GEOIP", "IP-ASN", "IP-SUFFIX", "SRC-IP-CIDR",
        "DST-PORT", "PROCESS-NAME", "PROCESS-PATH", "RULE-SET", "NETWORK", "MATCH"];

    private static bool CanSkipLookup(string type) => type is "IP-CIDR" or "IP-CIDR6" or "GEOIP" or "IP-ASN" or "IP-SUFFIX";

    private static string ComposeRule(string type, string value, string target, bool noResolve) =>
        type == "MATCH" ? $"MATCH,{target}" :
        $"{type},{value.Trim()},{target}" + (noResolve && CanSkipLookup(type) ? ",no-resolve" : "");

    // Only move raw text into the form if every option has a corresponding control.
    private static bool FitsForm(string[] parts, int target)
    {
        var type = parts[0].ToUpperInvariant();
        return RuleTypes.Contains(type) && parts.Length > target && parts[target].Length > 0 &&
            (parts.Length == target + 1 || parts.Length == target + 2 && CanSkipLookup(type) &&
                parts[^1].Equals("no-resolve", StringComparison.OrdinalIgnoreCase));
    }

    internal static void CheckRuleOptions()
    {
        var (ip, index) = SplitRule("IP-CIDR,10.0.0.0/8,DIRECT,no-resolve");
        var (unsupported, extra) = SplitRule("IP-CIDR,10.0.0.0/8,DIRECT,no-resolve,src");
        if (!FitsForm(ip, index) || FitsForm(unsupported, extra) ||
            ComposeRule(ip[0], ip[1], "REJECT", true) != "IP-CIDR,10.0.0.0/8,REJECT,no-resolve" ||
            ComposeRule(ip[0], ip[1], "DIRECT", false) != "IP-CIDR,10.0.0.0/8,DIRECT" ||
            ComposeRule("DOMAIN", "example.test", "DIRECT", true) != "DOMAIN,example.test,DIRECT" ||
            ComposeRule("MATCH", ip[1], "DIRECT", true) != "MATCH,DIRECT")
            throw new InvalidOperationException("Local rule conversion lost an option or leaked an IP-only flag.");
    }

    internal static async Task<bool> WriteRule(FrameworkElement owner, JsonElement existing,
        JsonElement state = default, Action<JsonElement>? readBack = null)
    {
        if (state.ValueKind != JsonValueKind.Object) state = await Call("local:get-state");
        var line = Field(L("规则内容"), existing.Str("rule"));
        line.TextWrapping = TextWrapping.Wrap;
        line.MaxHeight = 108;
        line.PlaceholderText = "DOMAIN,example.com,DIRECT";
        var kind = Choice(L("类型"), RuleTypes);
        var payload = Field(L("匹配值"));
        var options = LocalStore.Targets(state).Append("DIRECT").Distinct().ToArray();
        var target = Choice(L("出站策略"), options, "DIRECT");
        var skip = SettingsLayout.Switch(L("不触发 DNS 解析（no-resolve）"), false);
        var form = Stack(kind, payload, target, skip);
        var raw = SettingsLayout.Switch(L("直接编辑规则内容"), false);
        var tip = Label(L("此规则无法完整转换为表单，请直接编辑规则内容。"), true);
        bool syncing = false;
        void Render()
        {
            if (syncing || raw.IsOn || kind.SelectedItem is not string type || target.SelectedItem is not string policy) return;
            payload.Visibility = type == "MATCH" ? Visibility.Collapsed : Visibility.Visible;
            skip.Visibility = CanSkipLookup(type) ? Visibility.Visible : Visibility.Collapsed;
            if (!CanSkipLookup(type)) skip.IsOn = false;
            line.Text = ComposeRule(type, payload.Text, policy, skip.IsOn);
        }
        void SwitchMode()
        {
            if (syncing) return;
            syncing = true;
            tip.Visibility = Visibility.Collapsed;
            if (!raw.IsOn && line.Text.Trim().Length == 0)
            {
                kind.SelectedIndex = 0;
                payload.Text = "";
                target.SelectedIndex = Array.IndexOf(options, "DIRECT");
                skip.IsOn = false;
            }
            else if (!raw.IsOn)
            {
                var (parts, index) = SplitRule(line.Text);
                if (FitsForm(parts, index))
                {
                    kind.SelectedIndex = Array.IndexOf(RuleTypes, parts[0].ToUpperInvariant());
                    payload.Text = index == 2 ? parts[1] : "";
                    var targets = options.Append(parts[index]).Distinct().ToArray();
                    target.ItemsSource = targets;
                    target.SelectedIndex = Array.IndexOf(targets, parts[index]);
                    skip.IsOn = parts.Length > index + 1;
                }
                else
                {
                    raw.IsOn = true;
                    tip.Visibility = Visibility.Visible;
                }
            }
            form.Visibility = raw.IsOn ? Visibility.Collapsed : Visibility.Visible;
            line.IsReadOnly = !raw.IsOn;
            syncing = false;
            Render();
        }
        kind.SelectionChanged += (_, _) => Render();
        payload.TextChanged += (_, _) => Render();
        target.SelectionChanged += (_, _) => Render();
        skip.Toggled += (_, _) => Render();
        raw.Toggled += (_, _) => SwitchMode();
        SwitchMode();
        string warning = "";
        bool ok = await Edit(owner, existing.Str("id").Length == 0 ? L("添加本地规则") : L("编辑本地规则"), L("保存"), async () =>
        {
            var text = Required(line.Text, L("规则内容"));
            warning = await SaveLine(existing, text, readBack);
        }, raw, form, line, tip);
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
                    throw new InvalidOperationException(L("该规则已存在，请在本地规则中检查顺序和启用状态。"));
                rules.Insert(0, new JsonObject { ["id"] = id, ["enabled"] = true, ["rule"] = line });
            }
            else
            {
                var current = rules[LocalStore.Find(rules, id)]!;
                if (current["rule"]?.ToString() != existing.Str("rule"))
                    throw new InvalidOperationException(L("规则已被修改，请刷新后重试。"));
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
        if (inactive) return L("规则已保存。启用配置后才能应用此规则。");
        return skipped ? L("规则已保存。当前配置缺少所选策略，内核已跳过这条规则。") : "";
    }

    internal static string TypeKey(string type) => type.Replace("-", "").Replace("_", "").ToUpperInvariant() switch
    {
        "IPCIDR6" => "IPCIDR", "SRCIPCIDR6" => "SRCIPCIDR", "FINAL" => "MATCH",
        "SUBRULE" => "SUBRULES", var key => key
    };

    internal static async Task<(string Id, string Warning)> SaveProfileRule(string profile, string line)
    {
        CheckRule(line);
        var state = await Call("local:get-state");
        if (profile.Length == 0 || state.Get("profile").Str("id") != profile)
            throw new InvalidOperationException(L("当前配置已变更，请重新打开规则列表。"));
        if (state.Get("ruleSources").Rows().Any(r => r.Str("kind") == "override" && r.Str("rule") == line))
            throw new InvalidOperationException(L("该覆写规则已存在，请检查规则顺序。"));
        var content = "+rules:\n  - " + JsonSerializer.Serialize(line);
        var result = await Call("overrides:create", new
        {
            name = LF($"连接分流 · {SplitRule(line).Parts[1]}"), scope = "profile", profileId = profile, kind = "yaml", content
        });
        var item = result.Get("items").Rows().LastOrDefault();
        if (item.Str("id").Length == 0 || !item.Bool("enabled") || item.Str("scope") != "profile"
            || item.Str("profileId") != profile || item.Str("content") != content)
            throw new InvalidOperationException(L("未确认覆写保存结果，请先检查覆写列表。"));
        return (item.Str("id"), result.Str("reloadError"));
    }

    internal static async Task<string> CheckRuntime(string line, JsonElement saved, string? overrideId,
        Action<RuleRow> loaded)
    {
        // Confirm the source ID, not an identical line from another source.
        if (overrideId != null) saved = await Call("local:get-state");
        var rules = await Core.RulesAsync(default);
        var id = overrideId ?? saved.Get("settings").Get("rules").Rows().FirstOrDefault().Str("id");
        var match = new RuntimeSources(saved, rules).Inline.FirstOrDefault(r =>
            r.IsOverride == (overrideId != null) && r.Source.Str("id") == id && r.Line == line);
        if (match?.Position is not int index) return L("尚未在内核中确认这条规则。请重载配置后核对。");
        var config = await Call("mihomo:get-config");
        var position = LF($"内核已加载，顺序为第 {index} 条。");
        if (!config.Str("mode").Equals("rule", StringComparison.OrdinalIgnoreCase))
            return position + "\n" + L("当前未使用规则模式，切换到规则模式后才会按规则分流。");
        if (match.AfterMatch) return position + "\n" + L("前方已有 MATCH，这条规则不会命中。");
        var earlier = match.CoveredBy;
        if (TypeKey(rules[index - 1].Type) == "DOMAIN")
        {
            // Only a single exact host needs a keyword search here.
            earlier = rules.Take((earlier?.Index ?? index) - 1).FirstOrDefault(r =>
                !r.Disabled && TypeKey(r.Type) == "DOMAINKEYWORD" && r.Payload.Length != 0 &&
                rules[index - 1].Payload.Contains(r.Payload, StringComparison.OrdinalIgnoreCase)) ?? earlier;
        }
        if (earlier != null)
            return position + "\n" + LF($"第 {earlier.Index} 条 {earlier.Type} {earlier.Payload} → {earlier.Proxy} 在它之前匹配。");
        var confirmed = rules[index - 1];
        var query = RuleUsage.Query(confirmed.Type, confirmed.Payload);
        if (rules.Any(r => r.Index != index && RuleUsage.MatchesQuery(query, r.Type, r.Payload)))
            return position + "\n" + L("有多条同条件规则，无法确认新连接命中了哪一条。");
        loaded(confirmed);
        return position;
    }

    internal enum Origin { Managed, Local, Tailnet, Edited, Override, Subscription, Fixed, Unconfirmed }

    // Source IDs come from the composition pass. Never infer ownership from a
    // domain alone: local, override and subscription rows can be identical.
    internal sealed class RuntimeSources
    {
        private readonly record struct Key(string Type, string Payload, string Proxy);
        private readonly Dictionary<int, JsonElement> _confirmed = [];
        private readonly bool _uncertain;
        private readonly long _prefix;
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
            var prefix = state.Int("runtimeRulePrefix");
            bool valid = state.Str("reloadError").Length == 0 && count >= 0 && prefix >= 0 &&
                count <= runtime.Length && runtime.Length - count == prefix;
            _prefix = valid ? prefix : 0;
            _uncertain = !valid;
            foreach (var source in state.Get("ruleSources").Rows())
            {
                var (fields, target) = SplitRule(source.Str("rule"));
                var slot = source.Int("position");
                int? position = null;
                if (valid && fields.Length > target && slot > 0 && slot <= count &&
                    runtime[(int)(prefix + slot - 1)] is { } row &&
                    Identity(fields[0], fields[1], fields[target]) == Identity(row.Type, row.Payload, row.Proxy))
                {
                    if (!row.Disabled) position = row.Index;
                    _confirmed.Add(row.Index, source);
                }
                else
                {
                    // A failed reload can leave the *old* text at this position.
                    // Never offer to edit an unmatched row as a subscription.
                    _uncertain = true;
                }
                if (source.Str("kind") == "override")
                    combined.Add(new InlineRule(source, position));
                else if (source.Str("kind") == "local" && position.HasValue)
                    positions[source.Str("id")] = position.Value;
            }
            foreach (var local in locals)
            {
                var id = local.Str("id");
                bool skip = skipped.Contains(id);
                combined.Add(new InlineRule(local,
                    local.Bool("enabled") && !skip && positions.TryGetValue(id, out var index) ? index : null, skip));
            }
            Inline = combined.OrderBy(r => r.Position ?? int.MaxValue).ThenBy(r => r.IsOverride).ToArray();
            MarkCoverage(Inline, runtime);
        }

        // Advance once in controller order, including subscription rules hidden
        // from the panel. A parent DOMAIN covers only that host, never a suffix.
        private static void MarkCoverage(InlineRule[] items, RuleRow[] runtime)
        {
            static string Host(string value)
            {
                var host = value.Trim().TrimEnd('.');
                return host.Length is > 0 and <= 253 && host[0] != '.' && !host.Contains("..")
                    && !host.Contains('*') && !host.Contains('?') && !host.Any(char.IsWhiteSpace) ? host : "";
            }

            var exact = new Dictionary<string, RuleRow>(StringComparer.OrdinalIgnoreCase);
            var suffix = new Dictionary<string, RuleRow>(StringComparer.OrdinalIgnoreCase);
            int cursor = 0;
            bool afterMatch = false;
            for (int i = 0; i < items.Length && items[i].Position is int position; i++)
            {
                while (!afterMatch && cursor < position - 1)
                {
                    var previous = runtime[cursor++];
                    if (previous.Disabled) continue;
                    switch (TypeKey(previous.Type))
                    {
                        case "MATCH": afterMatch = true; break;
                        case "DOMAIN": exact.TryAdd(Host(previous.Payload), previous); break;
                        case "DOMAINSUFFIX": suffix.TryAdd(Host(previous.Payload), previous); break;
                    }
                }
                if (afterMatch)
                {
                    items[i] = items[i] with { AfterMatch = true };
                    continue;
                }
                var row = runtime[position - 1];
                string type = TypeKey(row.Type);
                if (type is not ("DOMAIN" or "DOMAINSUFFIX")) continue;
                var host = Host(row.Payload);
                if (host.Length == 0) continue;
                RuleRow? first = type == "DOMAIN" ? exact.GetValueOrDefault(host) : null;
                while (host.Length > 0)
                {
                    if (suffix.TryGetValue(host, out var candidate) && (first == null || candidate.Index < first.Index))
                        first = candidate;
                    int dot = host.IndexOf('.');
                    if (dot < 0) break;
                    host = host[(dot + 1)..];
                }
                if (first != null) items[i] = items[i] with { CoveredBy = first };
            }
        }

        internal bool MatchesSource(RuleRow row, string query)
        {
            if (!_confirmed.TryGetValue(row.Index, out var source)) return false;
            var label = source.Str("kind") switch { "override" => L("覆写"), "local" => L("本地"), _ => "" };
            return label.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                source.Str("name").Contains(query, StringComparison.OrdinalIgnoreCase) ||
                source.Str("rule").Contains(query, StringComparison.OrdinalIgnoreCase);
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
            if (row.Index <= _prefix || _managed.Contains(row.Proxy)) return Origin.Managed;
            if (_uncertain) return Origin.Unconfirmed;
            return TypeKey(row.Type) is "AND" or "OR" or "NOT" or "SUBRULES" or "SCRIPT"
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
            throw new InvalidOperationException(L("当前配置已变更，请刷新后再选择规则。"));
        var rows = await Core.RulesAsync(default);
        if (!owner.IsLoaded) return;
        var previous = displayed.Find(row, out var before);
        var origin = new RuntimeSources(state, rows).Find(row, out var source);
        if (row.Index < 1 || row.Index > rows.Length || !SameRule(rows[row.Index - 1], row) ||
            previous != origin || source.Str("id") != before.Str("id") || source.Str("editId") != before.Str("editId"))
            throw new InvalidOperationException(L("规则顺序或来源已变更，请刷新后再选择规则。"));
        if (origin == Origin.Unconfirmed) throw new InvalidOperationException(L("当前配置与内核规则不一致，请重载后再试。"));
        if (origin == Origin.Tailnet) { Ui.Navigate("/local-nodes"); return; }
        if (origin == Origin.Managed) throw new InvalidOperationException(L("这条规则由应用自动管理。"));
        var settings = state.Get("settings");
        if (origin == Origin.Local)
        {
            var local = settings.Get("rules").Rows().Single(r => r.Str("id") == source.Str("id"));
            await WriteRule(owner, local, state);
            return;
        }
        if (origin == Origin.Override && source.Str("editId").Length == 0)
        {
            await OverridesPage.EditById(owner, source.Str("id"), profile);
            return;
        }
        if (origin == Origin.Fixed) throw new InvalidOperationException(L("复合规则请在配置文档中编辑。"));
        if (profile.Length == 0)
            throw new InvalidOperationException(L("请先启用一个配置。"));
        var edit = source.Str("editId").Length == 0 ? default :
            settings.Get("profileEdits").Get(profile).Rows().Single(e => e.Str("id") == source.Str("editId"));
        await EditSubscription(owner, state, edit.Str("ruleType", row.Type), edit.Str("payload", row.Payload),
            edit.Str("target", row.Proxy), edit);
    }

    private static async Task EditSubscription(FrameworkElement owner, JsonElement state, string kind, string payload,
        string original, JsonElement edit)
    {
        var profileId = state.Get("profile").Str("id");
        var action = Choice(L("修改方式"), new[] { L("更换策略"), L("停用"), L("替换为其他规则") });
        action.SelectedIndex = edit.Str("action") switch { "disable" => 1, "replace" => 2, _ => 0 };
        var target = Choice(L("出站策略"), LocalStore.Targets(state), edit.Str("newTarget", original));
        var replacement = Field(L("替换为"), edit.Str("replacement"));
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
        if (!await Edit(owner, L("修改当前配置的规则"), L("保存"), async () =>
        {
            string mode = action.SelectedIndex switch { 1 => "disable", 2 => "replace", _ => "retarget" };
            if (mode == "retarget" && (target.SelectedItem is not string selected || selected == original))
                throw new InvalidOperationException(L("请选择不同的策略。"));
            string id = edit.Str("id", Guid.NewGuid().ToString());
            var value = new JsonObject
            {
                ["id"] = id, ["ruleType"] = kind, ["payload"] = payload, ["target"] = original, ["action"] = mode,
                ["newTarget"] = mode == "retarget" ? (string)target.SelectedItem : null,
                ["replacement"] = mode == "replace" ? CheckRule(Required(replacement.Text, L("替换规则"))) : null
            };
            warning = await LocalStore.Change(settings =>
            {
                var map = (settings["profileEdits"] ??= new JsonObject()).AsObject();
                var edits = LocalStore.Array(map, profileId);
                if (edit.Str("id").Length == 0) edits.Add(value);
                else edits[LocalStore.Find(edits, id)] = value;
            }, snapshot => !Strings(snapshot.Get("staleEdits")).Contains(id), profileId);
        }, Label($"{kind}  {payload} → {original}"), Label(L("当前配置中类型、值和原策略均相同的订阅与覆写规则会一起修改。"), true),
            action, target, replacement)) return;
        await LocalStore.Feedback(warning);
    }
}
