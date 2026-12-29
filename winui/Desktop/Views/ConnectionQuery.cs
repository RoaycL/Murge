using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static Client.Views.LocalForms;

namespace Client.Views;

internal static class ConnectionQuery
{
    // Free text remains a single substring (including spaces). A field or an
    // exclusion opts into AND syntax. Never broaden a malformed query on close.
    internal static Func<ConnectionRow, bool> Parse(string query)
    {
        if (query.StartsWith("rule=", StringComparison.Ordinal))
        {
            if (query.Length == 5 || char.IsWhiteSpace(query[5])) return _ => false;
            return row => RuleUsage.MatchesQuery(query, row.RuleType, row.RulePayload);
        }
        var terms = new List<(string Key, string Text, bool Exclude)>();
        int start = 0;
        bool quoted = false, structured = false;
        for (int i = 0; i <= query.Length; ++i)
        {
            if (i < query.Length)
            {
                if (query[i] == '"') quoted = !quoted;
                if (quoted || !char.IsWhiteSpace(query[i])) continue;
            }
            if (i > start)
            {
                var part = query[start..i];
                bool exclude = part.StartsWith('!');
                if (exclude) part = part[1..];
                int colon = part.IndexOf(':');
                string key = colon < 0 ? "" : part[..colon].ToLowerInvariant();
                if (key is "host" or "ip" or "process" or "network" or "chain" or "rule") part = part[(colon + 1)..];
                else
                {
                    // Never negate a misspelled field as free text. A negative
                    // predicate that matches everything also enables bulk close.
                    if (exclude && (part.StartsWith('!') ||
                        (colon >= 0 && !part.StartsWith('"') && !System.Net.IPAddress.TryParse(part, out _))))
                        return _ => false;
                    key = "";
                }
                structured |= exclude || key.Length != 0;
                if (part.Length >= 2 && part.StartsWith('"') && part.EndsWith('"')) part = part[1..^1];
                if (string.IsNullOrWhiteSpace(part) || part.Contains('"')) return _ => false;
                terms.Add((key, part, exclude));
            }
            start = i + 1;
        }
        if (quoted) return _ => false;
        if (!structured) return row => Match(row, "", terms.Count == 1 ? terms[0].Text : query);
        return row =>
        {
            foreach (var term in terms)
                if (Match(row, term.Key, term.Text) == term.Exclude) return false;
            return true;
        };
    }

    private static bool Match(ConnectionRow row, string key, string text)
    {
        bool Has(string value) => value.Contains(text, StringComparison.OrdinalIgnoreCase);
        return key switch
        {
            "host" => Has(row.Host),
            "ip" => Has(row.Address),
            "process" => Has(row.Process) || Has(row.ProcessPath),
            "network" => Has(row.Network),
            "chain" => Has(row.Chain),
            "rule" => Has(row.Rule),
            _ => Has(row.Host) || Has(row.Address) || Has(row.Process) || Has(row.ProcessPath)
                || Has(row.Network) || Has(row.Rule) || Has(row.Chain)
        };
    }

    internal static async Task EditAsync(FrameworkElement owner, TextBox filter)
    {
        string file = Path.Combine(Ui.DataDirectory, "connection-filters.txt");
        var presets = File.Exists(file) ? File.ReadAllLines(file).Where(s => s.Trim().Length > 0).ToList() : [];
        var input = Field(L("筛选条件"), filter.Text);
        var save = new CheckBox { Content = L("在此设备保存当前条件") };
        var list = Choice(L("已保存的筛选"), presets);
        list.SelectedIndex = -1;
        list.PlaceholderText = L("选择筛选条件");
        var remove = new Button { Content = L("删除"), IsEnabled = false };
        bool changed = false;
        list.SelectionChanged += (_, _) =>
        {
            remove.IsEnabled = list.SelectedItem != null;
            if (list.SelectedItem is string query) input.Text = query;
        };
        remove.Click += (_, _) =>
        {
            if (list.SelectedItem is not string query) return;
            presets.Remove(query);
            list.ItemsSource = presets.ToArray();
            list.SelectedIndex = -1;
            changed = true;
        };
        if (await Edit(owner, L("筛选连接"), L("应用筛选"), () =>
        {
            if (save.IsChecked == true)
            {
                var text = Required(input.Text, L("筛选条件"));
                if (!presets.Contains(text)) { presets.Add(text); changed = true; }
            }
            if (changed)
            {
                Directory.CreateDirectory(Ui.DataDirectory);
                var temp = file + ".tmp";
                try
                {
                    File.WriteAllLines(temp, presets);
                    File.Move(temp, file, true);
                }
                finally { File.Delete(temp); }
            }
            return Task.CompletedTask;
        }, input, Label(L("用空格组合条件，以 ! 排除。支持 host、ip、process、network、chain、rule，含空格的值用双引号。"), true),
            Label("process:browser host:example !network:udp", true), save, list, ActionRow(remove)))
            filter.Text = input.Text.Trim();
    }
}
