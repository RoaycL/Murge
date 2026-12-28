using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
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

        // Keep credentials, query strings and subscription tokens out of the table.
        public string PathLabel
        {
            get
            {
                if (!Uri.TryCreate(Config.Str("url", Data.Str("url")), UriKind.Absolute, out var url) ||
                    url.Scheme is not ("http" or "https")) return "—";
                string name = System.IO.Path.GetFileName(url.AbsolutePath);
                return name.Contains('.') ? $"{url.Host}/…/{name}" : url.Host;
            }
        }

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
        internal string Search = "";
        internal int Page;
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
        var tabs = Row();
        AutomationProperties.SetName(tabs, L("资源类型"));
        foreach (var category in categories)
        {
            int total = category == "all" ? entries.Count : entries.Count(e => e.Kind == category);
            var tab = new ToggleButton
            {
                Content = $"{Category(category)}  {total}", Tag = category, IsChecked = category == filters.Type,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(9, 3, 9, 3), MinWidth = 0, MinHeight = 26, FontSize = Ui.Scale(12)
            };
            tab.Resources["ToggleButtonBackgroundChecked"] = Application.Current.Resources["SubtleFillColorSecondaryBrush"];
            tab.Resources["ToggleButtonForegroundChecked"] = Application.Current.Resources["TextFillColorPrimaryBrush"];
            tabs.Children.Add(tab);
        }
        var pending = new ToggleSwitch
        {
            OnContent = "", OffContent = "", Width = 40, MinWidth = 0, IsOn = filters.Pending,
            VerticalAlignment = VerticalAlignment.Center
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(pending, L("仅显示未就绪"));
        var list = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var root = Stack();
        root.Spacing = 0;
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

        async Task Health(Entry item)
        {
            await Call("mihomo:health-check-proxy-provider", item.Name);
            var data = (await Call("mihomo:get-proxy-providers")).Get("providers").Get(item.Name);
            var rows = data.Get("proxies").Rows().Select(node =>
            {
                long delay = node.Get("history").Rows().LastOrDefault().Int("delay");
                return $"{node.Str("name")}    {(delay > 0 ? LF($"{delay} 毫秒") : L("未测得"))}";
            });
            await View(owner, item.Name, string.Join("\n", rows));
        }

        Task Detail(Entry item)
        {
            var config = item.Config;
            var description = LF($"{item.Count}   ·   最近更新  {(item.TimeText.Length > 0 ? item.TimeText : "—")}");
            if (item.Kind is "proxy" or "rule")
            {
                description += "\n" + LF($"来源  {item.Data.Str("vehicleType", "—")}    更新间隔  ") +
                    (config.Get("interval") is { ValueKind: JsonValueKind.Number } interval && interval.GetDouble() > 0
                        ? LF($"{interval.GetDouble():g} 秒") : L("未指定"));
                description += "\n\n" + (config.ValueKind != JsonValueKind.Object ? L("当前配置未单独声明该集合。")
                    : JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true }));
            }
            if (item.Error.Length > 0) description += "\n" + item.Error;
            return View(owner, item.Name, description);
        }

        var update = ActionButton(L("全部更新"), () => Update(Filtered()));
        update.FontSize = Ui.Scale(12);
        update.Padding = new Thickness(10, 2, 10, 2);
        var scope = L("批量更新包含当前分类中符合勾选条件的全部远程资源，搜索仅筛选列表。");
        ToolTipService.SetToolTip(update, scope);
        AutomationProperties.SetHelpText(update, scope);
        var search = new TextBox
        {
            PlaceholderText = L("搜索资源"), Text = filters.Search, IsSpellCheckEnabled = false,
            Visibility = filters.Search.Length == 0 ? Visibility.Collapsed : Visibility.Visible
        };
        AutomationProperties.SetName(search, L("搜索资源"));
        var find = IconButton(L("搜索资源"), "\uE721", () =>
        {
            if (search.Visibility == Visibility.Visible) { search.Text = ""; search.Visibility = Visibility.Collapsed; }
            else { search.Visibility = Visibility.Visible; search.Focus(FocusState.Programmatic); }
            return Task.CompletedTask;
        });
        var pendingLabel = Cell(L("仅显示未就绪"), true);
        int waiting = entries.Count(entry => !entry.Ready);
        if (waiting > 0) pendingLabel.Text += $"  {waiting}";
        var actions = Row(find, pendingLabel, pending, update);
        var toolbar = Dashboard.Line(tabs, actions, categories.Count > 3 ? 690 : 540);
        var searchRow = Stack(toolbar, search);
        searchRow.Padding = new Thickness(12, 9, 12, 9);
        root.Children.Add(searchRow);
        root.Children.Add(progress);
        root.Children.Add(list);

        const int pageSize = 48;
        void Render(bool reset = true)
        {
            if (reset) filters.Page = 0;
            filters.Pending = pending.IsOn;
            var matching = Filtered().ToArray();
            int count = matching.Count(e => e.Remote);
            update.Content = filters.Type == "all" && !filters.Pending ? L("全部更新") : LF($"更新所选范围（{count}）");
            update.IsEnabled = count > 0;
            var query = filters.Search.Trim();
            var rows = query.Length == 0 ? matching : matching.Where(e =>
                $"{e.Label} {e.Name} {e.Count} {e.State} {e.PathLabel}".Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
            int lastPage = Math.Max(0, (rows.Length - 1) / pageSize);
            filters.Page = Math.Clamp(filters.Page, 0, lastPage);
            var table = new StackPanel();
            table.Children.Add(TableRow(true, Cell(L("类型"), true), Cell(L("名称"), true), Cell(L("最后更新"), true),
                Cell(L("路径"), true), Cell(L("状态"), true), new Grid()));
            if (rows.Length == 0)
            {
                var empty = Label(entries.Count == 0 && warnings.Count == 0 ? L("当前配置没有可显示的资源。") : L("没有符合条件的资源。"), true);
                empty.TextAlignment = TextAlignment.Center;
                empty.FontSize = Ui.Scale(12);
                empty.Margin = new Thickness(14, 26, 14, 26);
                table.Children.Add(empty);
            }
            foreach (var entry in rows.Skip(pageSize * filters.Page).Take(pageSize))
            {
                var name = Dashboard.Quiet(entry.Name, () => Detail(entry));
                var caption = Cell(entry.Name);
                caption.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                var total = Cell(entry.Count, true);
                total.FontSize = Ui.Scale(10);
                var title = Dashboard.Line(caption, total);
                total.MaxWidth = Ui.Scale(72);
                title.ColumnSpacing = 6;
                name.Content = title;
                name.Padding = new Thickness(0);
                name.HorizontalAlignment = name.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                name.MinWidth = 0;
                name.MinHeight = 26;
                string hint = $"{entry.Name}  {entry.Count}  {entry.PathLabel}";
                AutomationProperties.SetName(name, hint);
                ToolTipService.SetToolTip(name, hint);
                var tools = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
                if (entry.Kind == "proxy")
                    tools.Children.Add(IconButton(L("健康检查"), "\uE9D9", () => Health(entry), entry.Name));
                if (entry.Kind is "proxy" or "rule")
                    tools.Children.Add(IconButton(L("查看内容"), "\uE7B3", async () =>
                    {
                        var result = await Call("profiles:get-provider-content", entry.Kind, entry.Name);
                        await View(owner, $"{entry.Name} · {result.Str("format")}", result.Str("content"));
                    }, entry.Name));
                if (entry.Remote)
                    tools.Children.Add(IconButton(L("更新"), "\uE72C", () => Update([entry]), entry.Name));
                var status = Cell(entry.State, true);
                var color = entry.Error.Length > 0 ? "SystemFillColorCriticalBrush" :
                    entry.Ready ? "SystemFillColorSuccessBrush" : "TextFillColorSecondaryBrush";
                var dot = new Border
                {
                    Width = 6, Height = 6, CornerRadius = new CornerRadius(3),
                    Background = (Brush)Application.Current.Resources[color]
                };
                var state = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Children = { dot, status } };
                ToolTipService.SetToolTip(state, entry.Error.Length > 0 ? entry.Error : entry.State);
                var row = TableRow(false, Cell(entry.Label, true), name, Cell(entry.TimeText.Length > 0 ? entry.TimeText : "—", true),
                    Cell(entry.PathLabel, true), state, tools);
                if (table.Children.Count % 2 == 0) row.Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"];
                table.Children.Add(row);
            }
            if (lastPage > 0)
            {
                Button PageButton(string text, int index)
                {
                    var button = ActionButton(text, () =>
                    {
                        filters.Page = index;
                        Render(false);
                        toolbar.StartBringIntoView();
                        return Task.CompletedTask;
                    });
                    button.IsEnabled = index >= 0 && index <= lastPage;
                    return button;
                }
                var pages = Row(PageButton(L("上一页"), filters.Page - 1), Cell($"{filters.Page + 1} / {lastPage + 1}"),
                    PageButton(L("下一页"), filters.Page + 1));
                pages.HorizontalAlignment = HorizontalAlignment.Center;
                pages.Margin = new Thickness(0, 8, 0, 8);
                table.Children.Add(pages);
            }
            list.Content = table;
        }
        foreach (var tab in tabs.Children.OfType<ToggleButton>())
            tab.Click += (_, _) =>
            {
                foreach (var other in tabs.Children.OfType<ToggleButton>()) other.IsChecked = other == tab;
                filters.Type = (string)tab.Tag;
                Render();
            };
        pending.Toggled += (_, _) => Render();
        search.TextChanged += (_, _) =>
        {
            if (filters.Search == search.Text) return;
            filters.Search = search.Text;
            Render();
        };
        Render(false);
        var card = Card(remoteOnly ? "" : L("内核集合"), controls);
        if (remoteOnly) card.Padding = new Thickness(0, 0, 0, 6);
        return card;
    }

    private static Button IconButton(string title, string glyph, Func<Task> action, string item = "")
    {
        var button = Dashboard.Quiet(title, action, glyph);
        button.Width = button.Height = 27;
        button.MinWidth = button.MinHeight = 0;
        button.Padding = new Thickness(0);
        if (button.Content is FontIcon icon) icon.FontSize = 15;
        if (item.Length > 0) AutomationProperties.SetName(button, $"{title} · {item}");
        return button;
    }

    private static TextBlock Cell(string text, bool muted = false)
    {
        var label = Label(text, muted);
        label.IsTextSelectionEnabled = false;
        label.FontSize = Ui.Scale(muted ? 11 : 12);
        label.TextWrapping = TextWrapping.NoWrap;
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        ToolTipService.SetToolTip(label, text);
        return label;
    }

    private static Grid TableRow(bool heading, params FrameworkElement[] cells)
    {
        var row = new Grid
        {
            Padding = new Thickness(14, 0, 14, 0), ColumnSpacing = 10, MinHeight = heading ? 30 : 40,
            BorderThickness = new Thickness(0, 1, 0, 0),
            BorderBrush = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"]
        };
        foreach (var cell in cells)
        {
            Grid.SetColumn(cell, row.Children.Count);
            cell.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(cell);
            row.ColumnDefinitions.Add(new ColumnDefinition());
        }
        void Arrange(double width)
        {
            bool compact = width < Ui.Scale(670);
            row.ColumnDefinitions[0].Width = new GridLength(Ui.Scale(62));
            bool narrow = width < Ui.Scale(530);
            row.ColumnDefinitions[2].Width = new GridLength(narrow ? 0 : Ui.Scale(105));
            cells[2].Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
            row.ColumnDefinitions[3].Width = compact ? new GridLength(0) : new GridLength(1.35, GridUnitType.Star);
            cells[3].Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            row.ColumnDefinitions[4].Width = new GridLength(Ui.Scale(83));
            row.ColumnDefinitions[5].Width = new GridLength(81);
        }
        Arrange(820);
        row.SizeChanged += (_, e) => Arrange(e.NewSize.Width);
        return row;
    }
}
