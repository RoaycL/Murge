using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Client.Views;

internal sealed partial class ProcessesPage : NativePage
{
    private readonly ActiveConnections groups;
    public override bool AutoRefresh => true;

    public ProcessesPage()
    {
        groups = new ActiveConnections(true, "新增进程规则", AddRule);
        Body.Children.Add(groups.View);
    }

    protected override async Task LoadAsync(CancellationToken token)
    {
        if (!await groups.Ready(token)) return;
        var snapshot = await Call("mihomo:get-connections");
        token.ThrowIfCancellationRequested();
        groups.Update(snapshot);
    }

    private async Task AddRule(ActiveConnections.Group group)
    {
        static bool Valid(string value) => value.Length > 0 && value.IndexOfAny([',', '\r', '\n']) < 0;
        var options = new Dictionary<string, string>();
        if (Valid(group.Path)) options.Add("完整路径", $"PROCESS-PATH,{group.Path}");
        if (Valid(group.Name)) options.Add("进程名称", $"PROCESS-NAME,{group.Name}");
        if (options.Count == 0)
            throw new InvalidOperationException("无法创建规则。进程名或路径为空，或包含逗号、换行符。");
        var targets = LocalStore.Targets(await Call("local:get-state"));
        if (!IsLoaded) return;
        var match = LocalForms.Choice("匹配方式", options.Keys);
        var route = LocalForms.Choice("目标策略", targets, "DIRECT");
        var preview = Label("");
        void Preview() => preview.Text = $"{options[(string)match.SelectedItem]},{route.SelectedItem}";
        match.SelectionChanged += (_, _) => Preview();
        route.SelectionChanged += (_, _) => Preview();
        Preview();
        string warning = "";
        if (!await LocalForms.Edit(this, "新增进程规则", "保存", async () =>
        {
            if (route.SelectedItem == null) throw new InvalidOperationException("请选择出站策略。");
            warning = await LocalRulesPage.SaveLine(default, preview.Text);
        }, Label("新增规则将排在本地规则首位，适用于所有配置。已建立的连接继续使用当前链路。", true),
            match, route, preview)) return;
        if (warning.Length != 0) await LocalStore.Feedback(warning);
        else await Notice("本地规则已保存并回读确认", $"{preview.Text}\n可在“规则”中的“本地规则”查看、调整顺序或删除。");
    }
}

// Both pages aggregate the same live snapshot. Never use the display label as an action target.
internal sealed class ActiveConnections
{
    internal sealed record Group(string Name, string Path, string Title, JsonElement[] Items, long Up, long Down);

    private readonly TextBox search = new() { Width = 225 };
    private readonly ComboBox order = new() { ItemsSource = new[] { "流量从高到低", "连接数从多到少", "名称顺序" }, SelectedIndex = 0 };
    private readonly ListView list = new() { MaxHeight = 240 };
    private readonly ContentControl command = new() { IsEnabled = false, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBlock status = Label("正在检查内核状态…", true);
    private readonly StackPanel content;
    private readonly TextBlock detail = Label("");
    private readonly TextBlock history = Label("", true);
    private Group? retained;
    private bool updating;
    private readonly bool byProcess;
    private Group[] groups = [], filtered = [];
    private Group? Selected => list.SelectedIndex is var index && index >= 0 && index < filtered.Length ? filtered[index] : null;
    internal Border View { get; }

    internal ActiveConnections(bool byProcess, string action, Func<Group, Task> run)
    {
        this.byProcess = byProcess;
        search.PlaceholderText = byProcess ? "筛选进程名或路径" : "筛选来源地址";
        AutomationProperties.SetName(search, search.PlaceholderText);
        AutomationProperties.SetName(order, byProcess ? "进程排序" : "设备排序");
        AutomationProperties.SetName(list, byProcess ? "活跃进程" : "已连接设备");
        command.Content = ActionButton(action, async () =>
        {
            var group = Selected ?? throw new InvalidOperationException(byProcess ? "请先选择一个进程。" : "请先选择一台设备。");
            if (!byProcess && group.Items.Length == 0) throw new InvalidOperationException("该设备当前没有活跃连接。");
            await run(group);
        });
        list.SelectionChanged += (_, _) => { if (!updating) Describe(); };
        search.TextChanged += (_, _) => Filter();
        order.SelectionChanged += (_, _) => Filter();
        content = Stack(Row(search, order), list, detail, command, history);
        content.Visibility = Visibility.Collapsed;
        View = Card(byProcess ? "活跃进程" : "已连接设备", Row(status, ActivityPage.Link("前往概览", "/overview")), content);
    }

    internal async Task<bool> Ready(CancellationToken token)
    {
        var kernel = await Call("kernel:get-status");
        token.ThrowIfCancellationRequested();
        if (ActivityPage.Unavailable(kernel) is not { } message) return true;
        groups = filtered = [];
        retained = null;
        list.Items.Clear();
        content.Visibility = Visibility.Collapsed;
        status.Text = message;
        return false;
    }

    internal void Update(JsonElement snapshot, Func<string, string>? describeAddress = null)
    {
        content.Visibility = Visibility.Visible;
        TrafficHistory.Observe(snapshot.Get("connections").Rows());
        groups = snapshot.Get("connections").Rows().GroupBy(connection =>
        {
            var meta = connection.Get("metadata");
            return byProcess ? (meta.Str("process").Trim(), meta.Str("processPath").Trim()) : (meta.Str("sourceIP"), "");
        }).Select(group =>
        {
            var (name, path) = group.Key;
            var title = name.Length == 0 ? (byProcess ? "未知进程" : "未知来源") : describeAddress?.Invoke(name) ?? name;
            return new Group(name, path, title, group.ToArray(), group.Sum(c => c.Int("upload")), group.Sum(c => c.Int("download")));
        }).ToArray();
        Filter();
    }

    private void Filter()
    {
        var previous = Selected;
        var term = search.Text.Trim();
        if (previous != null) retained = previous with { Items = [], Up = 0, Down = 0 };
        if (retained != null && groups.Any(g => g.Name == retained.Name && g.Path == retained.Path)) retained = null;
        var matches = groups.Where(g => g.Title.Contains(term, StringComparison.OrdinalIgnoreCase)
            || g.Path.Contains(term, StringComparison.OrdinalIgnoreCase));
        filtered = (order.SelectedIndex switch
        {
            1 => matches.OrderByDescending(g => g.Items.Length),
            2 => matches.OrderBy(g => g.Title, StringComparer.OrdinalIgnoreCase),
            _ => matches.OrderByDescending(g => g.Up + g.Down)
        }).ToArray();
        status.Text = groups.Length == 0 ? "等待新的网络连接" :
            $"当前 {filtered.Length} / {groups.Length} 项   ·   列表按活跃连接统计";
        if (retained != null && (retained.Title.Contains(term, StringComparison.OrdinalIgnoreCase)
            || retained.Path.Contains(term, StringComparison.OrdinalIgnoreCase))) filtered = filtered.Append(retained).ToArray();
        else retained = null;
        list.Visibility = filtered.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        // Updating traffic counters must not reset the scroll offset or focus.
        updating = true;
        try
        {
            while (list.Items.Count > filtered.Length) list.Items.RemoveAt(list.Items.Count - 1);
            for (int i = 0; i < filtered.Length; i++)
            {
                if (i == list.Items.Count)
                    list.Items.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, MaxLines = 2,
                        TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
                var row = (TextBlock)list.Items[i];
                var g = filtered[i];
                string text = g.Items.Length == 0 ? $"{g.Title}   ·   已结束" :
                    $"{g.Title}   ·   {g.Items.Length} 条   ↑ {Format.Bytes(g.Up)}   ↓ {Format.Bytes(g.Down)}";
                if (row.Text == text) continue;
                row.Text = text;
                ToolTipService.SetToolTip(row, text);
            }
            var index = previous == null ? -1 : Array.FindIndex(filtered, g => g.Name == previous.Name && g.Path == previous.Path);
            if (list.SelectedIndex != index) list.SelectedIndex = index;
        }
        finally { updating = false; }
        Describe();
    }

    private void Describe()
    {
        command.IsEnabled = Selected is { } selected && (byProcess
            ? selected.Name.Length > 0 || selected.Path.Length > 0
            : selected.Items.Length > 0 && System.Net.IPAddress.TryParse(selected.Name, out _));
        history.Visibility = Selected == null ? Visibility.Collapsed : Visibility.Visible;
        if (Selected is not { } group)
        {
            history.Text = "";
            detail.Text = filtered.Length > 0 ? "选择一项查看连接详情。" : search.Text.Trim().Length > 0
                ? "没有匹配的连接，请更换筛选条件。"
                : byProcess ? "应用通过内核联网后，活跃进程会显示在这里。" : "设备通过本机代理或网关联网后会显示在这里。";
            return;
        }
        history.Text = TrafficHistory.Describe(byProcess, group.Name, group.Path) +
            "\n仅包含本次运行中打开活动、进程或设备页时观测到的流量。";
        if (group.Items.Length == 0)
        {
            detail.Text = $"{group.Title}   ·   所有连接均已结束";
            return;
        }
        var metadata = group.Items.Select(c => c.Get("metadata")).ToArray();
        var types = metadata.Select(m => m.Str("type")).Where(t => t.Length > 0).Distinct();
        var peers = metadata.Select(m => m.Str(byProcess ? "sourceIP" : "process")).Where(p => p.Length > 0).Distinct().Take(6);
        var hosts = metadata.Select(m => m.Str("host") is { Length: > 0 } host ? host : m.Str("destinationIP"))
            .Where(h => h.Length > 0).GroupBy(h => h).OrderByDescending(g => g.Count()).Take(6).Select(g => $"{g.Key} × {g.Count()}");
        detail.Text = $"{group.Title}   {group.Path}\n入站  {string.Join("、", types)}\n" +
            $"{(byProcess ? "来源" : "进程")}  {string.Join("、", peers)}\n主要目标  {string.Join("、", hosts)}";
    }
}
