using System.Globalization;
using System.Net;

namespace Client.Views;

// Connections identify a rule by type and payload, never by the current list index.
// A reload can also change the target while existing connections keep their old paths.
internal static class RuleUsage
{
    private static (string, string) Key(string kind, string payload)
    {
        string type = LocalRulesPage.TypeKey(kind);
        return (type, type switch
        {
            "MATCH" => "",
            "DOMAIN" or "DOMAINSUFFIX" or "DOMAINKEYWORD" or "DOMAINWILDCARD" => payload.ToLowerInvariant(),
            _ => payload
        });
    }

    internal static string Query(string type, string payload) => $"rule={type} {payload}".TrimEnd();

    internal static bool ValidField(string text) =>
        !string.IsNullOrWhiteSpace(text) && text.IndexOfAny([',', '\r', '\n', '\0']) < 0;

    internal static JsonElement Existing(JsonElement state, string type, string payload, bool profileOnly)
    {
        var key = Key(type, payload);
        bool Same(JsonElement row)
        {
            var (parts, target) = LocalRulesPage.SplitRule(row.Str("rule"));
            return row.Str("id").Length != 0 && parts.Length > target && target == 2 && Key(parts[0], parts[1]) == key;
        }
        if (!profileOnly) return state.Get("settings").Get("rules").Rows().FirstOrDefault(Same);
        string profile = state.Get("profile").Str("id");
        return profile.Length == 0 ? default : state.Get("ruleSources").Rows().FirstOrDefault(row =>
            row.Str("kind") == "override" && row.Str("profileId") == profile && Same(row));
    }

    internal static bool MatchesQuery(string query, string type, string payload)
    {
        int space = query.IndexOf(' ');
        return Key(space < 0 ? query[5..] : query[5..space], space < 0 ? "" : query[(space + 1)..]) == Key(type, payload);
    }

    internal static void Attach(RuleRow[] rules, ConnectionRow[]? live)
    {
        var index = new Dictionary<(string, string), RuleRow>();
        foreach (var rule in rules)
        {
            rule.ActiveCount = live == null || rule.Disabled ? null : 0;
            rule.ActiveBytes = 0;
            rule.Ambiguous = false;
            var key = Key(rule.Type, rule.Payload);
            if (index.TryAdd(key, rule)) continue;
            var first = index[key];
            rule.ActiveCount = first.ActiveCount = null;
            rule.Ambiguous = first.Ambiguous = true;
        }
        if (live == null) return;
        foreach (var row in live)
        {
            if (row.RuleType.Length == 0 || !index.TryGetValue(Key(row.RuleType, row.RulePayload), out var rule)
                || rule.ActiveCount == null || row.Hops?.FirstOrDefault() != rule.Proxy) continue;
            ++rule.ActiveCount;
            rule.ActiveBytes = ConnectionsPage.AddBytes(rule.ActiveBytes, row);
        }
    }

    internal static string Describe(RuleRow row)
    {
        var last = DateTimeOffset.TryParse(row.LastHit, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var hit)
            && hit.Year > 1 ? hit.LocalDateTime.ToString("G") : "—";
        string info = LF($"内核命中 {row.Hits?.ToString("N0") ?? "—"} · 上次命中 {last}");
        if (row.Ambiguous) return info + "\n" + L("有多条同条件规则，连接仅按条件筛选，不归到某一条规则。");
        if (row.Disabled) return info + "\n" + L("已停用");
        return info + "\n" + (row.ActiveCount is int count
            ? LF($"策略一致的活动连接 {count} · 累计 {Format.Bytes(row.ActiveBytes)}")
            : L("活动连接暂不可用"));
    }

    internal static bool NewTarget(ConnectionRow row, string host, DateTimeOffset since) =>
        row.Host.TrimEnd('.').Equals(host.TrimEnd('.'), StringComparison.OrdinalIgnoreCase) && ConnectionsPage.StartedAt(row) > since;

    internal static bool Observed(RuleRow rule, ConnectionRow row) =>
        Key(row.RuleType, row.RulePayload) == Key(rule.Type, rule.Payload)
        && row.Hops?.FirstOrDefault() == rule.Proxy;

    internal static string Preview(JsonElement state, string host, bool profileOnly)
    {
        // A local insertion precedes existing local rules. Profile +rules is
        // prepended to the subscription but still follows local and tailnet rules.
        long prefix = state.Int("runtimeRulePrefix");
        foreach (var source in state.Get("ruleSources").Rows())
        {
            if (source.Str("kind") is not ("local" or "tailnet" or "override")) continue;
            var (parts, target) = LocalRulesPage.SplitRule(source.Str("rule"));
            if (parts.Length <= target) continue;
            string value = parts[1].TrimEnd('.');
            if (value.Length == 0) continue;
            bool matches = LocalRulesPage.TypeKey(parts[0]) switch
            {
                "MATCH" => true,
                "DOMAIN" => host.Equals(value, StringComparison.OrdinalIgnoreCase),
                "DOMAINSUFFIX" => host.Equals(value, StringComparison.OrdinalIgnoreCase) ||
                    host.EndsWith("." + value, StringComparison.OrdinalIgnoreCase),
                "DOMAINKEYWORD" => host.Contains(value, StringComparison.OrdinalIgnoreCase),
                "IPCIDR" => IPAddress.TryParse(host, out var ip) && IPNetwork.TryParse(value, out var network) && network.Contains(ip),
                _ => false
            };
            if (!matches) continue;
            var first = LF($"#{prefix + source.Int("position")} {parts[0]} → {parts[target]}");
            return profileOnly && source.Str("kind") != "override"
                ? LF($"此目标可能被前序规则 {first} 遮挡。")
                : LF($"新规则将优先于现有规则 {first}。");
        }
        return profileOnly ? L("仅当前配置，作为覆写插入本地规则之后。") : L("插入全局本地规则首位。已有连接保留原链路。");
    }

    internal static void Check()
    {
        var rule = new RuleRow(1, "DomainSuffix", "example.org", "A", 3);
        var row = new ConnectionRow("a", "api.example.org", "192.0.2.1", "Browser.exe", "tcp",
            "DomainSuffix example.org", "A → B", 100, 20, "2026-01-01T00:00:01Z", "", ["A", "B"], "DOMAIN-SUFFIX", "EXAMPLE.org");
        Attach([rule], [row, row with { Hops = ["B"] }, row with { RulePayload = "other.org" }]);
        if (rule.ActiveCount != 1 || rule.ActiveBytes != 120) throw new Exception("rule usage included an unrelated route");
        var duplicate = new RuleRow(2, "DOMAIN-SUFFIX", "example.org", "B", 0);
        Attach([rule, duplicate], [row]);
        if (rule.ActiveCount != null || duplicate.ActiveCount != null || !rule.Ambiguous || !duplicate.Ambiguous)
            throw new Exception("duplicate condition was attributed to a single rule");
        var start = ConnectionsPage.StartedAt(row);
        if (NewTarget(row, row.Host, start) || NewTarget(row, "other.org", start.AddSeconds(-1)) ||
            !NewTarget(row, row.Host, start.AddSeconds(-1)) || !Observed(rule, row) || Observed(rule, row with { Hops = ["B"] }))
            throw new Exception("rule observation included a stale or unrelated connection");
        Attach([rule], null);
        if (rule.ActiveCount != null) throw new Exception("failed snapshot became zero");
        if (!ConnectionQuery.Parse("host:example process:browser !network:udp")(row) ||
            ConnectionQuery.Parse("host:example !chain:b")(row) ||
            ConnectionQuery.Parse("host:example !")(row) ||
            !ConnectionQuery.Parse(Query(rule.Type, rule.Payload))(row)) throw new Exception("connection filter failed");
        var ipv6 = row with { Address = "2001:db8::1" };
        if (new[] { "!proccess:browser", "host:example !unknown:value", "!ip:", "!!browser", "!host:\"  \"", "!host:\"missing" }
            .Any(term => ConnectionQuery.Parse(term)(row)) ||
            ConnectionQuery.Parse("!\"2001:db8::1\"")(ipv6) || !ConnectionQuery.Parse("!ip:\"2001:db8::1\"")(row) ||
            ConnectionQuery.Parse("!2001:db8::1")(ipv6) || !ConnectionQuery.Parse("!2001:db8::1")(row))
            throw new Exception("malformed exclusion widened the bulk-close selection or rejected an IPv6 literal");
        var state = JsonSerializer.SerializeToElement(new { runtimeRulePrefix = 2, ruleSources = new[] {
            new { kind = "local", position = 1, rule = "DOMAIN-SUFFIX,ample.org,B" },
            new { kind = "local", position = 2, rule = "DOMAIN-SUFFIX,example.org,A" } } });
        if (!Preview(state, row.Host, true).Contains("#4") || Preview(state, row.Host, true) == Preview(state, row.Host, false))
            throw new Exception("rule precedence or suffix boundary mismatch");
        var same = JsonSerializer.SerializeToElement(new {
            profile = new { id = "p" },
            settings = new { rules = new[] { new { id = "local", rule = "DOMAIN,EXAMPLE.org,A" } } },
            ruleSources = new[] {
                new { kind = "override", id = "global", profileId = "", rule = "DOMAIN,example.org,C" },
                new { kind = "override", id = "other", profileId = "q", rule = "DOMAIN,example.org,A" },
                new { kind = "override", id = "scoped", profileId = "p", rule = "DOMAIN,example.org,B" }
            }
        });
        var onlyGlobal = JsonSerializer.SerializeToElement(new {
            profile = new { id = "p" }, settings = same.Get("settings"),
            ruleSources = new[] { new { kind = "override", id = "global", rule = "DOMAIN,example.org,B" } }
        });
        if (Existing(same, "Domain", "example.org", false).Str("id") != "local" ||
            Existing(same, "DOMAIN", "example.org", true).Str("id") != "scoped" ||
            Existing(onlyGlobal, "DOMAIN", "example.org", true).ValueKind != JsonValueKind.Undefined ||
            Existing(same, "DOMAIN-SUFFIX", "example.org", true).ValueKind != JsonValueKind.Undefined ||
            ValidField("group,REJECT") || ValidField("example.org\n") || ValidField("a\rb"))
            throw new Exception("unsafe rule fields or wrong edit source");
    }
}
