using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using static Client.Views.LocalForms;

namespace Client.Views;

internal sealed partial class ProvidersPage : NativePage
{
    private static async Task ViewProvider(FrameworkElement owner, Entry entry)
    {
        var result = await Call("profiles:get-provider-content", entry.Kind, entry.Name);
        if (owner.XamlRoot == null) return;
        var content = result.Str("content");
        var text = Field("", content, 20);
        text.IsReadOnly = true;
        text.TextWrapping = TextWrapping.NoWrap;
        ScrollViewer.SetHorizontalScrollBarVisibility(text, ScrollBarVisibility.Auto);
        ScrollViewer.SetHorizontalScrollMode(text, ScrollMode.Enabled);
        AutomationProperties.SetName(text, entry.Name);
        var source = result.Str("source") == "inline" ? L("内联配置") : L("资源缓存");
        var dialog = Dialog(entry.Name, text, L("复制全部"), 840);
        dialog.CustomizeEditor(subtitle: $"{source} · {result.Str("format")}", keepClose: true);
        dialog.CloseButtonText = L("关闭");
        dialog.Accept.IsEnabled = content.Length > 0;
        var reset = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        reset.Tick += (_, _) => { reset.Stop(); dialog.Accept.Content = L("复制全部"); };
        dialog.Apply = () =>
        {
            var package = new DataPackage();
            package.SetText(content);
            // A provider can contain connection details. Copy only on request,
            // without adding the document to clipboard history or cloud sync.
            bool copied;
            try
            {
                copied = Clipboard.SetContentWithOptions(package, new ClipboardContentOptions
                {
                    IsAllowedInHistory = false, IsRoamable = false
                });
            }
            catch (System.Runtime.InteropServices.COMException) { copied = false; }
            dialog.Accept.Content = copied ? L("已复制") : L("复制失败，请重试");
            reset.Stop();
            reset.Start();
            return Task.FromResult(false);
        };
        try { await dialog.ShowAsync(); }
        finally { reset.Stop(); }
    }

    protected override async Task LoadAsync(CancellationToken token)
    {
        var panel = await Build(this, false, () => LoadAsync(default), token, filters);
        token.ThrowIfCancellationRequested();
        if (filters.Updating) return;
        Body.Children.Clear();
        Body.Children.Add(panel);
    }

    private sealed record Entry(string Kind, string Name, string Count, DateTimeOffset? Updated, string Error,
        bool Remote, JsonElement Data, JsonElement Config)
    {
        public string TimeText => Updated?.ToLocalTime().ToString("g") ?? "—";
        public bool Ready => Error.Length == 0 && (Updated.HasValue ||
            (Kind == "proxy" && Data.Get("proxies").Rows().Any()) || (Kind == "rule" && Data.Int("ruleCount") > 0));
        public string State => Error.Length != 0 ? L("失败") : !Ready ? L("未加载") : L("就绪");
        public string Label => Category(Kind);

        // Show a useful suffix only when its basename is already the visible
        // provider name. Other path segments can contain subscription tokens.
        public (string Origin, string Tail) PathParts
        {
            get
            {
                if (!Uri.TryCreate(Config.Str("url", Data.Str("url")), UriKind.Absolute, out var url) ||
                    url.Scheme is not ("http" or "https")) return ("—", "");
                var origin = $"{url.Scheme}://{url.Host}" + (url.IsDefaultPort ? "" : $":{url.Port}");
                var file = Uri.UnescapeDataString(System.IO.Path.GetFileName(url.AbsolutePath));
                var ext = System.IO.Path.GetExtension(file).ToLowerInvariant();
                if (ext is not (".yaml" or ".yml" or ".mrs" or ".txt" or ".list" or ".js" or ".sgmodule" or ".json"))
                    return (origin, url.AbsolutePath == "/" ? "" : "/…");
                var safe = file.Equals(Name, StringComparison.OrdinalIgnoreCase) ||
                    System.IO.Path.GetFileNameWithoutExtension(file).Equals(Name, StringComparison.OrdinalIgnoreCase);
                return (origin, safe ? "/…/" + file : "/…/*" + ext);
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

    private static DateTimeOffset? Recorded(JsonElement row, string key)
    {
        if (row.Get(key).ValueKind == JsonValueKind.Number)
            return row.Int(key) is > 0 and <= 253402300799999 ? DateTimeOffset.FromUnixTimeMilliseconds(row.Int(key)) : null;
        return DateTimeOffset.TryParse(row.Str(key), out var date) && date.Year > 1 ? date : null;
    }

    private static string Relative(DateTimeOffset? updated)
    {
        if (!updated.HasValue) return "—";
        var elapsed = DateTimeOffset.UtcNow - updated.Value;
        if (elapsed.TotalMinutes < -1) return updated.Value.ToLocalTime().ToString("g");
        if (elapsed.TotalMinutes < 1) return L("刚刚");
        if (elapsed.TotalHours < 1) return LF($"{elapsed.Minutes} 分钟前");
        if (elapsed.TotalDays < 1) return LF($"{elapsed.Hours} 小时前");
        return LF($"{elapsed.Days} 天前");
    }

    internal static async Task<UIElement> Build(FrameworkElement owner, bool remoteOnly, Func<Task> reload, CancellationToken token,
        Filters filters, Func<string, Task<JsonElement>>? read = null)
    {
        if (read != null && !Smoke.Enabled) throw new InvalidOperationException("Test data requires smoke mode.");
        var warnings = new List<string>();
        var entries = new List<Entry>();
        async Task<JsonElement> Read(string channel, string label)
        {
            token.ThrowIfCancellationRequested();
            try { return read == null ? await Call(channel) : await read(channel); }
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
                entries.Add(new(kind, name, count, Recorded(value, "updatedAt"), "", remote, value, config.GetValueOrDefault(name)));
            }
        }
        AddProviders("proxy", await Read("mihomo:get-proxy-providers", L("代理集合")));
        AddProviders("rule", await Read("mihomo:get-rule-providers", L("规则集合")));
        if (remoteOnly)
        {
            var mitm = await Read("mitm:get-state", L("模块和脚本"));
            foreach (var item in mitm.Get("modules").Rows().Where(m => m.Str("url").Length > 0))
                entries.Add(new("module", item.Str("name"), LF($"{item.Int("ruleCount")} 条规则"),
                    Recorded(item, "updatedAt"), item.Str("error"), true, item, default));
            foreach (var item in mitm.Get("scriptResources").Rows())
            {
                string name = item.Str("name");
                if (name.Length == 0 && Uri.TryCreate(item.Str("url"), UriKind.Absolute, out var uri))
                    name = System.IO.Path.GetFileName(uri.AbsolutePath);
                entries.Add(new("script", name, string.Join("、", Strings(item.Get("sources"))),
                    item.Bool("cached") ? Recorded(item, "updatedAt") : null, item.Str("error"), true, item, default));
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
        AutomationProperties.SetAutomationId(tabs, "ResourceTabs");
        AutomationProperties.SetName(tabs, L("资源类型"));
        foreach (var category in categories)
        {
            int total = category == "all" ? entries.Count : entries.Count(e => e.Kind == category);
            var tab = new ToggleButton
            {
                Content = $"{Category(category)}  {total}", Tag = category, IsChecked = category == filters.Type,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(9, 0, 9, 0), MinWidth = 0, MinHeight = 26, FontSize = Ui.Scale(11)
            };
            tab.Resources["ToggleButtonBackgroundChecked"] = Application.Current.Resources["ButtonBackground"];
            tab.Resources["ToggleButtonForegroundChecked"] = Application.Current.Resources["TextFillColorPrimaryBrush"];
            tabs.Children.Add(tab);
        }
        var pending = new ToggleSwitch
        {
            OnContent = "", OffContent = "", Width = 37, MinWidth = 0, MinHeight = 26, IsOn = filters.Pending,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(pending, L("仅显示未就绪"));
        AutomationProperties.SetAutomationId(pending, "ResourcePending");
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

        Task Detail(Entry item)
        {
            var config = item.Config;
            var description = LF($"{item.Count}   ·   最近更新  {item.TimeText}");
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
        AutomationProperties.SetAutomationId(update, "ResourceUpdate");
        update.FontSize = Ui.Scale(11);
        update.MinHeight = 28;
        update.MinWidth = 0;
        update.Padding = new Thickness(11, 1, 11, 1);
        // Keep the button, switch and search icon at the same positions for all
        // filter states. Measure the localized count label with the live font.
        var reserve = new TextBlock { Text = LF($"更新所选范围（{entries.Count}）"), Opacity = 0, IsHitTestVisible = false };
        AutomationProperties.SetAccessibilityView(reserve, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        var updateText = new TextBlock { HorizontalAlignment = HorizontalAlignment.Center };
        update.Content = new Grid { Children = { reserve, updateText } };
        update.Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"];
        update.BorderBrush = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"];
        var scope = L("批量更新包含当前分类中符合勾选条件的全部远程资源，搜索仅筛选列表。");
        ToolTipService.SetToolTip(update, scope);
        AutomationProperties.SetHelpText(update, scope);
        var search = new TextBox
        {
            PlaceholderText = L("搜索资源"), Text = filters.Search, IsSpellCheckEnabled = false,
            Visibility = filters.Search.Length == 0 ? Visibility.Collapsed : Visibility.Visible
        };
        AutomationProperties.SetName(search, L("搜索资源"));
        AutomationProperties.SetAutomationId(search, "ResourceSearch");
        var find = IconButton(L("搜索资源"), AppIcons.Create("Search", 15), () =>
        {
            if (search.Visibility == Visibility.Visible) { search.Text = ""; search.Visibility = Visibility.Collapsed; }
            else { search.Visibility = Visibility.Visible; search.Focus(FocusState.Programmatic); }
            return Task.CompletedTask;
        });
        AutomationProperties.SetAutomationId(find, "ResourceSearchButton");
        var onlyPending = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center,
            Children = { Cell(L("仅显示未就绪"), true) }
        };
        int waiting = entries.Count(entry => !entry.Ready);
        if (waiting > 0)
        {
            var count = Cell(waiting.ToString());
            count.FontSize = Ui.Scale(11);
            count.Foreground = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"];
            onlyPending.Children.Add(new Border
            {
                Background = (Brush)Application.Current.Resources["SystemFillColorCriticalBackgroundBrush"],
                CornerRadius = new CornerRadius(10), Padding = new Thickness(5, 0, 5, 0), Child = count
            });
        }
        onlyPending.Tapped += (_, _) => pending.IsOn = !pending.IsOn;
        var actions = ActionRow(find, onlyPending, pending, update);
        AutomationProperties.SetAutomationId(actions, "ResourceActions");
        var toolbar = Dashboard.Line(tabs, actions);
        AutomationProperties.SetAutomationId(toolbar, "ResourceToolbar");
        toolbar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        toolbar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        toolbar.ColumnSpacing = 10;
        // Fit the actual localized controls and counts before wrapping. 960 DIP
        // with the navigation pane open leaves roughly 680 DIP inside this card.
        void Fit(object sender, SizeChangedEventArgs args)
        {
            bool split = tabs.NaturalWidth + actions.NaturalWidth + toolbar.ColumnSpacing > toolbar.ActualWidth;
            Grid.SetColumnSpan(tabs, split ? 2 : 1);
            Grid.SetColumn(actions, split ? 0 : 1);
            Grid.SetColumnSpan(actions, split ? 2 : 1);
            Grid.SetRow(actions, split ? 1 : 0);
            toolbar.RowSpacing = split ? 8 : 0;
        }
        toolbar.SizeChanged += Fit;
        tabs.SizeChanged += Fit;
        actions.SizeChanged += Fit;
        var searchRow = Stack(toolbar, search);
        searchRow.Padding = new Thickness(14, 10, 14, 10);
        root.Children.Add(searchRow);
        root.Children.Add(progress);
        root.Children.Add(list);

        var times = new List<(TextBlock Cell, DateTimeOffset? Value)>();
        var clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        clock.Tick += (_, _) => { foreach (var (cell, value) in times) cell.Text = Relative(value); };
        void UpdateClock()
        {
            if (!Ui.Window.IsPresenting) { clock.Stop(); return; }
            foreach (var (cell, value) in times) cell.Text = Relative(value);
            clock.Start();
        }
        list.Loaded += (_, _) => { Ui.Window.PresentationChanged += UpdateClock; UpdateClock(); };
        list.Unloaded += (_, _) => { Ui.Window.PresentationChanged -= UpdateClock; clock.Stop(); };
        const int pageSize = 48;
        void Render(bool reset = true)
        {
            if (reset) filters.Page = 0;
            filters.Pending = pending.IsOn;
            var matching = Filtered().ToArray();
            int count = matching.Count(e => e.Remote);
            updateText.Text = filters.Type == "all" && !filters.Pending ? L("全部更新") : LF($"更新所选范围（{count}）");
            AutomationProperties.SetName(update, updateText.Text);
            update.IsEnabled = read == null && count > 0;
            var query = filters.Search.Trim();
            var rows = query.Length == 0 ? matching : matching.Where(e =>
            {
                var (origin, tail) = e.PathParts;
                return $"{e.Label} {e.Name} {e.Count} {e.State} {origin}{tail}".Contains(query, StringComparison.OrdinalIgnoreCase);
            }).ToArray();
            int lastPage = Math.Max(0, (rows.Length - 1) / pageSize);
            filters.Page = Math.Clamp(filters.Page, 0, lastPage);
            times.Clear();
            var table = new StackPanel();
            AutomationProperties.SetAutomationId(table, "ResourceTable");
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
                caption.FontWeight = Microsoft.UI.Text.FontWeights.Medium;
                var total = Cell(entry.Count, true);
                total.FontSize = Ui.Scale(10);
                var title = Dashboard.Line(caption, total);
                title.ColumnSpacing = entry.Count.Length == 0 ? 0 : 8;
                name.Content = title;
                name.Padding = new Thickness(0);
                name.BorderThickness = new Thickness(0);
                name.HorizontalAlignment = HorizontalAlignment.Stretch;
                name.HorizontalContentAlignment = HorizontalAlignment.Left;
                name.MinWidth = 0;
                name.MinHeight = 26;
                // Let real counts take their natural width before trimming the name.
                // Script sources can be arbitrarily long, so leave room for both.
                name.SizeChanged += (_, e) => total.MaxWidth = e.NewSize.Width / 2;
                var (origin, tail) = entry.PathParts;
                string hint = $"{entry.Name}  {entry.Count}  {origin}{tail}";
                AutomationProperties.SetName(name, hint);
                ToolTipService.SetToolTip(name, hint);
                var tools = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
                var health = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, Visibility = Visibility.Collapsed };
                if (entry.Kind == "proxy")
                {
                    var check = IconButton(L("健康检查"), AppIcons.Create("Activity", 15), () => ShowHealth(entry, health, read), entry.Name);
                    AutomationProperties.SetAutomationId(check, "ResourceHealthButton");
                    tools.Children.Add(check);
                }
                if (entry.Kind is "proxy" or "rule")
                {
                    var inspect = IconButton(L("查看内容"), new FontIcon { Glyph = "\uE7B3", FontSize = 15 },
                        () => ViewProvider(owner, entry), entry.Name);
                    inspect.IsEnabled = read == null;
                    tools.Children.Add(inspect);
                }
                if (entry.Remote)
                {
                    var refresh = IconButton(L("更新"), AppIcons.Create("RotateCw", 15), () => Update(new[] { entry }), entry.Name);
                    refresh.IsEnabled = read == null;
                    tools.Children.Add(refresh);
                }
                var status = Cell(entry.State, !entry.Ready);
                status.FontSize = Ui.Scale(11);
                var color = entry.Error.Length > 0 ? "SystemFillColorCriticalBrush" :
                    entry.Ready ? "SystemFillColorSuccessBrush" : "TextFillColorSecondaryBrush";
                var dot = new Border
                {
                    Width = 6, Height = 6, CornerRadius = new CornerRadius(3),
                    Background = (Brush)Application.Current.Resources[color]
                };
                if (entry.Error.Length > 0) caption.Foreground = status.Foreground = dot.Background;
                var state = Dashboard.Line(dot, status);
                state.ColumnDefinitions[0].Width = GridLength.Auto;
                state.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
                state.ColumnSpacing = 6;
                ToolTipService.SetToolTip(state, entry.Error.Length > 0 ? entry.Error : entry.State);
                var date = Cell(Relative(entry.Updated), true);
                date.FontSize = Ui.Scale(12);
                ToolTipService.SetToolTip(date, entry.Updated.HasValue ? entry.TimeText : L("更新时间未知"));
                times.Add((date, entry.Updated));
                var path = Dashboard.Line(Cell(origin, true), Cell(tail, true));
                path.ColumnDefinitions[1].MaxWidth = Ui.Scale(110);
                path.ColumnSpacing = 0;
                path.HorizontalAlignment = HorizontalAlignment.Left;
                ToolTipService.SetToolTip(path, origin + tail);
                var row = TableRow(false, Cell(entry.Label, true), name, date, path, state, tools);
                if (entry.Kind == "proxy")
                {
                    row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto, MinHeight = 39 });
                    row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    Grid.SetRow(health, 1);
                    Grid.SetColumnSpan(health, 6);
                    row.Children.Add(health);
                }
                var background = table.Children.Count % 2 == 0
                    ? (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"]
                    : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                row.Background = background;
                row.PointerEntered += (_, _) => row.Background = (Brush)Application.Current.Resources["SubtleFillColorTertiaryBrush"];
                row.PointerExited += (_, _) => row.Background = background;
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
        if (remoteOnly)
        {
            card.Padding = new Thickness(0);
            card.CornerRadius = new CornerRadius(14);
        }
        return card;
    }

    private static async Task ShowHealth(Entry entry, ContentControl panel, Func<string, Task<JsonElement>>? read)
    {
        var results = Stack();
        var close = Dashboard.Quiet(L("收起"), () =>
        {
            panel.Visibility = Visibility.Collapsed;
            panel.Content = null;
            return Task.CompletedTask;
        });
        var title = Cell(L("测速中…"), true);
        panel.Content = Stack(Dashboard.Line(title, close), results);
        panel.Padding = new Thickness(8, 0, 8, 12);
        AutomationProperties.SetAutomationId(panel, "ResourceHealth");
        panel.Visibility = Visibility.Visible;
        JsonElement[] nodes;
        try
        {
            if (read == null) await Call("mihomo:health-check-proxy-provider", entry.Name);
            var snapshot = read == null ? await Call("mihomo:get-proxy-providers") : await read("mihomo:get-proxy-providers");
            if (panel.Visibility == Visibility.Collapsed || (read == null && !panel.IsLoaded)) return;
            var provider = snapshot.Get("providers").Get(entry.Name);
            if (provider.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException(L("项目已不存在，请刷新后重试。"));
            nodes = provider.Get("proxies").Rows().ToArray();
        }
        catch (Exception error)
        {
            title.Text = L("健康检查");
            results.Children.Add(Label(error.Message));
            return;
        }
        title.Text = $"{L("健康检查")} · {LF($"{nodes.Length} 个节点")}";
        const int size = 12;
        void Show(int page)
        {
            results.Children.Clear();
            if (nodes.Length == 0) results.Children.Add(Cell(L("暂无记录"), true));
            foreach (var node in nodes.Skip(page * size).Take(size))
            {
                var sample = node.Get("history").Rows().LastOrDefault();
                long ms = sample.Int("delay");
                var delay = Cell(ms > 0 ? $"{ms} ms" : L("未测得"));
                if (sample.ValueKind == JsonValueKind.Object) delay.Foreground = PoliciesPage.LatencyBrush(ms);
                var time = Recorded(sample, "time")?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "—";
                results.Children.Add(Dashboard.Line(Cell(node.Str("name", "—")), Row(delay, Cell(time, true)), 320));
            }
            if (nodes.Length <= size) return;
            int pages = (nodes.Length + size - 1) / size;
            var previous = Dashboard.Quiet(L("上一页"), () => { Show(page - 1); return Task.CompletedTask; });
            var next = Dashboard.Quiet(L("下一页"), () => { Show(page + 1); return Task.CompletedTask; });
            previous.IsEnabled = page > 0;
            next.IsEnabled = page + 1 < pages;
            results.Children.Add(Row(previous, Cell($"{page + 1} / {pages}"), next));
        }
        Show(0);
    }

    private static Button IconButton(string title, IconElement icon, Func<Task> action, string item = "")
    {
        var button = Dashboard.Quiet(title, action);
        button.Content = icon;
        button.Width = button.Height = 26;
        button.MinWidth = button.MinHeight = 0;
        button.Padding = new Thickness(0);
        button.Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        ToolTipService.SetToolTip(button, title);
        AutomationProperties.SetName(button, item.Length > 0 ? $"{title} · {item}" : title);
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
            bool compact = width < Ui.Scale(598);
            row.ColumnDefinitions[0].Width = new GridLength(Ui.Scale(LanguageTag == "en-US" ? 88 : 64));
            bool narrow = width < Ui.Scale(442);
            row.ColumnDefinitions[2].Width = new GridLength(narrow ? 0 : Ui.Scale(80));
            cells[2].Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
            row.ColumnDefinitions[3].Width = compact ? new GridLength(0) : new GridLength(1.6, GridUnitType.Star);
            cells[3].Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            row.ColumnDefinitions[4].Width = new GridLength(Ui.Scale(LanguageTag == "en-US" ? 76 : 60));
            row.ColumnDefinitions[5].Width = new GridLength(78);
        }
        Arrange(820);
        row.SizeChanged += (_, e) => Arrange(e.NewSize.Width);
        return row;
    }
}
