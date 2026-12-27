using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static Client.Views.LocalForms;

namespace Client.Views;

internal sealed partial class ProvidersPage : NativePage
{
    protected override async Task LoadAsync(CancellationToken token)
    {
        var panel = await Build(this, false, () => LoadAsync(default), token, filters);
        token.ThrowIfCancellationRequested();
        if (filters.Updating) return;
        Body.Children.Clear();
        Body.Children.Add(panel);
    }

    private sealed record Entry(string Kind, string Name, string Count, string TimeText, string Error,
        bool Remote, JsonElement Data, JsonElement Config)
    {
        public bool Ready => Error.Length == 0 && (TimeText.Length > 0 ||
            (Kind == "proxy" && Data.Get("proxies").Rows().Any()) || (Kind == "rule" && Data.Int("ruleCount") > 0));
        public string State => Error.Length != 0 ? L("失败") : !Ready ? L("未加载") :
            TimeText.Length == 0 ? L("更新时间未知") : L("就绪");
        public string Label => Category(Kind);

        public async Task Update()
        {
            switch (Kind)
            {
                case "proxy": await Call("mihomo:refresh-proxy-provider", Name); break;
                case "rule": await Call("mihomo:refresh-rule-provider", Name); break;
                case "module": await Call("mitm:update-module", Data.Str("id")); break;
                case "script": await Call("mitm:update-script", Data.Str("url")); break;
            }
        }
    }

    private static string Category(string kind) => kind switch
    {
        "proxy" => L("代理集合"), "rule" => L("规则集合"), "module" => L("模块"), "script" => L("脚本"), _ => L("全部")
    };

    internal sealed class Filters
    {
        internal string Type = "all";
        internal bool Pending;
        internal bool Updating;
    }

    private readonly Filters filters = new();

    internal static async Task<UIElement> Build(FrameworkElement owner, bool remoteOnly, Func<Task> reload, CancellationToken token, Filters? filters = null)
    {
        filters ??= new Filters();
        var warnings = new List<string>();
        var entries = new List<Entry>();
        async Task<JsonElement> Read(string channel, string label)
        {
            token.ThrowIfCancellationRequested();
            try { return await Call(channel); }
            catch (Exception error) { warnings.Add(LF($"{label}读取失败。{error.Message}")); return default; }
        }
        var catalog = await Read("profiles:get-active-provider-catalog", L("配置声明"));
        void AddProviders(string kind, JsonElement response)
        {
            var map = response.Get("providers");
            if (map.ValueKind != JsonValueKind.Object) return;
            var config = catalog.Get(kind).Rows().ToDictionary(x => x.Str("name"), StringComparer.Ordinal);
            foreach (var property in map.EnumerateObject())
            {
                var value = property.Value;
                string name = value.Str("name", property.Name);
                bool remote = value.Str("vehicleType").Equals("http", StringComparison.OrdinalIgnoreCase) || value.Str("url").Length > 0;
                if (remoteOnly && !remote) continue;
                string count = kind == "proxy" ? LF($"{value.Get("proxies").Rows().Count()} 个节点") : LF($"{value.Int("ruleCount")} 条规则");
                var time = DateTimeOffset.TryParse(value.Str("updatedAt"), out var date) && date.Year > 1
                    ? date.ToLocalTime().ToString("g") : "";
                entries.Add(new(kind, name, count, time, "", remote, value, config.GetValueOrDefault(name)));
            }
        }
        AddProviders("proxy", await Read("mihomo:get-proxy-providers", L("代理集合")));
        AddProviders("rule", await Read("mihomo:get-rule-providers", L("规则集合")));
        if (remoteOnly)
        {
            var mitm = await Read("mitm:get-state", L("模块和脚本"));
            foreach (var item in mitm.Get("modules").Rows().Where(m => m.Str("url").Length > 0))
                entries.Add(new("module", item.Str("name"), LF($"{item.Int("ruleCount")} 条规则"),
                    item.Int("updatedAt") > 0 ? Time(item.Int("updatedAt")) : "", item.Str("error"), true, item, default));
            foreach (var item in mitm.Get("scriptResources").Rows())
            {
                string name = item.Str("name");
                if (name.Length == 0 && Uri.TryCreate(item.Str("url"), UriKind.Absolute, out var uri))
                    name = System.IO.Path.GetFileName(uri.AbsolutePath);
                entries.Add(new("script", name, string.Join("、", Strings(item.Get("sources"))),
                    item.Bool("cached") ? Time(item.Int("updatedAt")) : "", item.Str("error"), true, item, default));
            }
        }
        token.ThrowIfCancellationRequested();

        var categories = new List<string> { "all", "proxy", "rule" };
        if (remoteOnly)
        {
            if (entries.Any(e => e.Kind == "module") || filters.Type == "module") categories.Add("module");
            if (entries.Any(e => e.Kind == "script") || filters.Type == "script") categories.Add("script");
        }
        var filter = new SelectorBar();
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(filter, L("资源类型"));
        foreach (var category in categories)
        {
            int total = category == "all" ? entries.Count : entries.Count(e => e.Kind == category);
            filter.Items.Add(new SelectorBarItem { Text = $"{Category(category)}  {total}", Tag = category });
        }
        filter.SelectedItem = filter.Items.FirstOrDefault(i => (string)i.Tag == filters.Type) ?? filter.Items[0];
        var pending = new ToggleSwitch
        {
            OnContent = "", OffContent = "", Width = 40, MinWidth = 0, IsOn = filters.Pending,
            VerticalAlignment = VerticalAlignment.Center
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(pending, L("仅显示未就绪"));
        var list = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var root = Stack();
        var controls = new ContentControl { Content = root, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var progress = Label("", true);
        progress.Visibility = Visibility.Collapsed;
        foreach (var warning in warnings) root.Children.Add(Label(warning, true));

        IEnumerable<Entry> Filtered() => entries.Where(e =>
            (filters.Type == "all" || e.Kind == filters.Type) && (!filters.Pending || !e.Ready));

        async Task Update(IEnumerable<Entry> selected)
        {
            var items = selected.Where(e => e.Remote).ToArray();
            if (items.Length == 0) { await Notice(L("没有可更新的资源"), L("仅支持更新远程资源。")); return; }
            if (filters.Updating) return;
            filters.Updating = true;
            controls.IsEnabled = false;
            progress.Visibility = Visibility.Visible;
            var errors = new List<string>();
            try
            {
                foreach (var item in items)
                {
                    if (!owner.IsLoaded) return;
                    progress.Text = LF($"正在更新  {item.Name}");
                    try { await item.Update(); }
                    catch (Exception e) { errors.Add($"{item.Name}   {e.Message}"); }
                }
                if (!owner.IsLoaded) return;
                filters.Updating = false;
                await reload();
                if (!owner.IsLoaded) return;
                await Notice(LF($"已更新 {items.Length - errors.Count} / {items.Length} 项"), errors.Count > 0
                    ? string.Join("\n", errors) : L("资源已刷新。"));
            }
            finally
            {
                filters.Updating = false;
                controls.IsEnabled = true;
                progress.Visibility = Visibility.Collapsed;
            }
        }

        UIElement Detail(Entry item)
        {
            var stack = Stack(Label(item.Name), Label(LF($"{item.Count}   ·   最近更新  {(item.TimeText.Length > 0 ? item.TimeText : "—")}"), true));
            if (item.Error.Length > 0) stack.Children.Add(Label(item.Error));
            var tools = new List<UIElement>();
            if (item.Remote) tools.Add(ActionButton(L("更新"), () => Update(new[] { item })));
            if (item.Kind is "proxy" or "rule")
            {
                stack.Children.Add(Label(LF($"来源  {item.Data.Str("vehicleType", "—")}    更新间隔  ") +
                    (item.Config.Get("interval") is { ValueKind: JsonValueKind.Number } interval && interval.GetDouble() > 0
                        ? LF($"{interval.GetDouble():g} 秒") : L("未指定")), true));
                tools.Add(ActionButton(L("查看配置"), () =>
                {
                    var config = item.Config;
                    string text = config.ValueKind != JsonValueKind.Object ? L("当前配置未单独声明该集合。")
                        : JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
                    return View(owner, item.Name, text);
                }));
                tools.Add(ActionButton(L("查看内容"), async () =>
                {
                    var result = await Call("profiles:get-provider-content", item.Kind, item.Name);
                    await View(owner, $"{item.Name} · {result.Str("format")}", result.Str("content"));
                }));
                if (item.Kind == "proxy") tools.Add(ActionButton(L("健康检查"), async () =>
                {
                    await Call("mihomo:health-check-proxy-provider", item.Name);
                    var data = (await Call("mihomo:get-proxy-providers")).Get("providers").Get(item.Name);
                    var rows = data.Get("proxies").Rows().Select(node =>
                    {
                        long delay = node.Get("history").Rows().LastOrDefault().Int("delay");
                        return $"{node.Str("name")}    {(delay > 0 ? LF($"{delay} 毫秒") : L("未测得"))}";
                    });
                    await View(owner, item.Name, string.Join("\n", rows));
                }));
            }
            if (tools.Count > 0) stack.Children.Add(Row(tools.ToArray()));
            return stack;
        }
        var update = ActionButton(L("更新远程资源"), () => Update(Filtered()));
        var scope = Label(L("批量更新包含当前分类中符合勾选条件的全部远程资源，搜索仅筛选列表。"), true);
        void Render()
        {
            filters.Type = filter.SelectedItem?.Tag as string ?? "all";
            filters.Pending = pending.IsOn;
            var rows = Filtered().ToArray();
            int count = rows.Count(e => e.Remote);
            update.Content = filters.Type == "all" && !filters.Pending ? L("全部更新") : LF($"更新所选范围（{count}）");
            update.IsEnabled = count > 0;
            scope.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (rows.Length == 0)
            {
                var empty = Label(entries.Count == 0 && warnings.Count == 0 ? L("当前配置没有可显示的资源。") : L("没有符合条件的资源。"), true);
                empty.TextAlignment = TextAlignment.Center;
                empty.Margin = new Thickness(0, 14, 0, 14);
                list.Content = Stack(Dashboard.Columns(Label(L("类型"), true), Label(L("名称"), true), Label(L("最后更新"), true),
                    Label(L("数量"), true), Label(L("状态"), true)), empty);
            }
            else list.Content = Browse(rows, L("搜索资源"),
                e => $"{e.Label}    {e.Name}    ·    {e.State}    {e.Count}", Detail);
        }
        filter.SelectionChanged += (_, _) => Render();
        pending.Toggled += (_, _) => Render();
        Render();
        root.Children.Add(Dashboard.Line(filter, Row(Label(L("仅显示未就绪"), true), pending, update),
            stackBelow: categories.Count > 3 ? 850 : 620));
        root.Children.Add(scope);
        root.Children.Add(progress);
        root.Children.Add(list);
        return Card(remoteOnly ? "" : L("内核集合"), controls);
    }
}
