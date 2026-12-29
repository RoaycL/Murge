using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Client.Views;

internal sealed partial class ProcessesPage : Page, IRefreshPage
{
    private readonly ActiveConnections groups;

    public ProcessesPage()
    {
        groups = new ActiveConnections(true, L("新增进程规则"), AddRule, this);
        Content = groups.View;
    }

    public async Task RefreshAsync(CancellationToken token)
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
        if (Valid(group.Path)) options.Add(L("完整路径"), $"PROCESS-PATH,{group.Path}");
        if (Valid(group.Name)) options.Add(L("进程名称"), $"PROCESS-NAME,{group.Name}");
        if (options.Count == 0)
            throw new InvalidOperationException(L("无法创建规则。进程名或路径为空，或包含逗号、换行符。"));
        var targets = LocalStore.Targets(await Call("local:get-state"));
        if (!IsLoaded) return;
        var match = LocalForms.Choice(L("匹配方式"), options.Keys);
        var route = LocalForms.Choice(L("目标策略"), targets, "DIRECT");
        var preview = Label("");
        void Preview() => preview.Text = $"{options[(string)match.SelectedItem]},{route.SelectedItem}";
        match.SelectionChanged += (_, _) => Preview();
        route.SelectionChanged += (_, _) => Preview();
        Preview();
        string warning = "";
        if (!await LocalForms.Edit(this, L("新增进程规则"), L("保存"), async () =>
        {
            if (route.SelectedItem == null) throw new InvalidOperationException(L("请选择出站策略。"));
            warning = await LocalRulesPage.SaveLine(default, preview.Text);
        }, Label(L("新增规则将排在本地规则首位，适用于所有配置。已建立的连接继续使用当前链路。"), true),
            match, route, preview)) return;
        if (warning.Length != 0) await LocalStore.Feedback(warning);
        else await Notice(L("本地规则已保存并回读确认"), LF($"{preview.Text}\n可在“规则”中的“本地规则”查看、调整顺序或删除。"));
    }
}

// Both pages aggregate the same live snapshot. Never use the display label as an action target.
internal sealed class ActiveConnections
{
    internal sealed record Group(string Name, string Path, string Title, string Subtitle, JsonElement[] Items, long Up, long Down);

    private readonly TextBox search = new() { Visibility = Visibility.Collapsed, IsSpellCheckEnabled = false };
    private readonly ComboBox order = new() { Width = Ui.Scale(132), FontSize = Ui.Scale(12) };
    private readonly ListView list = new() { SingleSelectionFollowsFocus = false };
    private readonly ContentControl command = new() { IsEnabled = false, HorizontalAlignment = HorizontalAlignment.Right };
    private readonly TextBlock status = Label(L("正在检查内核状态…"), true);
    private readonly Panel content;
    private readonly SplitView drawer;
    private readonly TextBlock drawerTitle = new() { FontSize = Ui.Scale(20), FontWeight = Microsoft.UI.Text.FontWeights.Bold, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock drawerSubtitle = new() { Style = StyleFor("ColumnLabel"), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock empty = Label("", true);
    private readonly StackPanel overview;
    private readonly Panel tools;
    private readonly FrameworkElement details;
    private readonly DeviceDetails? deviceDetails;
    private readonly TextBlock detail = Label("");
    private readonly TextBlock history = Label("", true);
    private Group? retained;
    private bool updating;
    private readonly bool byProcess;
    private readonly TrafficHistory traffic = Ui.Window.Activity.Traffic;
    private Group[] groups = [], filtered = [];
    private Group? Selected => list.SelectedIndex is var index && index >= 0 && index < filtered.Length ? filtered[index] : null;
    internal Panel View { get; }

    internal ActiveConnections(bool byProcess, string action, Func<Group, Task> run, Page owner,
        Button? accessory = null, FrameworkElement? listFooter = null)
    {
        this.byProcess = byProcess;
        order.ItemsSource = new[] { L("按流量排序"), L("按连接数排序"), byProcess ? L("按名称排序") : L("按 IP 排序") };
        order.SelectedIndex = byProcess ? 0 : 2;
        search.PlaceholderText = byProcess ? L("筛选进程名或路径") : L("筛选来源地址");
        AutomationProperties.SetName(search, search.PlaceholderText);
        AutomationProperties.SetName(order, byProcess ? L("进程排序") : L("设备排序"));
        AutomationProperties.SetName(list, byProcess ? L("活跃进程") : L("已连接设备"));
        var button = ActionButton(action, async () =>
        {
            var group = Selected ?? throw new InvalidOperationException(byProcess ? L("请先选择一个进程。") : L("请先选择一台设备。"));
            if (!byProcess && group.Items.Length == 0) throw new InvalidOperationException(L("该设备当前没有活跃连接。"));
            await run(group);
        });
        command.Content = button;
        if (byProcess)
        {
            AutomationProperties.SetAutomationId(list, "ProcessList");
            AutomationProperties.SetAutomationId(button, "ProcessRule");
            details = Card("", detail, history);
        }
        else
        {
            AutomationProperties.SetAutomationId(list, "DeviceList");
            AutomationProperties.SetAutomationId(button, "DeviceDisconnect");
            button.Foreground = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"];
            deviceDetails = new DeviceDetails();
            details = deviceDetails.View;
        }
        details.Visibility = Visibility.Collapsed;
        status.FontSize = Ui.Scale(byProcess ? 10 : 11);
        overview = Stack(ActivityPage.Link(L("前往概览"), "/overview"));
        // Both lists keep a finite viewport; details scroll independently in the drawer.
        var root = new Grid { Padding = new Thickness(0, 0, 12, 16) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition());
        root.Children.Add(Stack(status, overview, search));
        if (byProcess) root.RowSpacing = 16;
        empty.HorizontalAlignment = HorizontalAlignment.Center;
        empty.VerticalAlignment = VerticalAlignment.Top;
        empty.Margin = new Thickness(0, 20, 0, 0);
        if (listFooter != null)
        {
            list.Footer = Stack(empty, listFooter);
            list.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            content = new Grid { Children = { list } };
        }
        else content = new Grid { Children = { list, empty } };
        Grid.SetRow(content, 1);
        root.Children.Add(content);
        View = root;
        drawer = CreateDrawer(owner, root);
        list.SelectionChanged += (_, _) =>
        {
            if (updating) return;
            Describe();
            if (Selected == null) return;
            drawer.Visibility = Visibility.Visible;
            drawer.IsPaneOpen = true;
        };
        search.TextChanged += (_, _) => Filter();
        order.SelectionChanged += (_, _) => Filter();
        content.Visibility = Visibility.Collapsed;
        var find = Dashboard.Quiet(L("筛选 (Ctrl+F)"), () =>
        {
            if (search.Visibility == Visibility.Visible)
            {
                search.Text = "";
                search.Visibility = Visibility.Collapsed;
            }
            else ShowSearch();
            return Task.CompletedTask;
        }, "\uE721");
        find.Content = AppIcons.Create("Search", 15);
        find.Padding = new Thickness(6);
        var shortcut = new KeyboardAccelerator { Key = VirtualKey.F, Modifiers = VirtualKeyModifiers.Control };
        shortcut.Invoked += (_, args) =>
        {
            if (content.Visibility != Visibility.Visible || drawer.IsPaneOpen) return;
            ShowSearch();
            args.Handled = true;
        };
        View.KeyboardAccelerators.Add(shortcut);
        tools = ActionRow();
        if (byProcess)
        {
            var link = Dashboard.Quiet(L("前往概览"), () => { Navigate("/overview"); return Task.CompletedTask; }, "\uE950");
            link.Content = AppIcons.Create("LayoutDashboard", 15);
            link.Padding = new Thickness(6);
            tools.Children.Add(link);
        }
        if (accessory != null) tools.Children.Add(accessory);
        tools.Children.Add(find);
        tools.Children.Add(order);
        tools.Visibility = Visibility.Collapsed;
        View.Loaded += (_, _) => Ui.Window.SetHeaderAccessory(tools);
        void ShowSearch()
        {
            search.Visibility = Visibility.Visible;
            search.Focus(FocusState.Keyboard);
            search.SelectAll();
        }
    }

    private SplitView CreateDrawer(Page owner, Grid root)
    {
        var close = Dashboard.Quiet(L("收起详情"), () => { drawer.IsPaneOpen = false; return Task.CompletedTask; }, "\uE711");
        close.Content = AppIcons.Create("PanelRightClose", 18);
        close.Padding = new Thickness(6);
        var title = new StackPanel { Spacing = 4, Children = { drawerTitle, drawerSubtitle } };
        var heading = new Grid { ColumnSpacing = 8 };
        heading.ColumnDefinitions.Add(new ColumnDefinition());
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        heading.Children.Add(title);
        Grid.SetColumn(close, 1);
        heading.Children.Add(close);

        var scroll = new ScrollViewer
        {
            Content = details, HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        var layout = new Grid { RowSpacing = 18 };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition());
        layout.Children.Add(heading);
        Grid.SetRow(scroll, 1);
        layout.Children.Add(scroll);
        // Keep the action accessible even when paths and hosts fill the viewport.
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(command, 2);
        layout.Children.Add(command);
        var pane = new Border
        {
            Style = StyleFor("PanelCard"),
            Margin = new Thickness(0, 12, 12, 12), Padding = new Thickness(20, 26, 18, 18),
            CornerRadius = new CornerRadius(19), Child = layout, TabFocusNavigation = KeyboardNavigationMode.Cycle
        };
        var sheet = new SplitView
        {
            OpenPaneLength = 384, DisplayMode = SplitViewDisplayMode.Overlay, PanePlacement = SplitViewPanePlacement.Right,
            LightDismissOverlayMode = LightDismissOverlayMode.Off, Visibility = Visibility.Collapsed, Pane = pane,
            PaneBackground = new SolidColorBrush(Microsoft.UI.Colors.Transparent)
        };
        root.Children.Add(sheet);
        PrepareDrawer(owner, root, sheet, close);
        sheet.PaneOpened += (_, _) => scroll.ChangeView(null, 0, null, true);
        sheet.PaneClosed += (_, _) =>
        {
            if (sheet.IsPaneOpen) return;
            sheet.Visibility = Visibility.Collapsed;
            if (!owner.IsLoaded) return;
            var selected = list.SelectedItem as ListViewItem;
            list.SelectedIndex = -1;
            if (retained != null) { retained = null; Filter(); }
            if (selected?.IsLoaded == true) selected.Focus(FocusState.Programmatic);
            else if (list.Items.Count > 0) list.Focus(FocusState.Programmatic);
        };
        return sheet;
    }

    internal async Task<bool> Ready(CancellationToken token)
    {
        var kernel = await Call("kernel:get-status");
        token.ThrowIfCancellationRequested();
        if (ActivityPage.Unavailable(kernel) is not { } message) return true;
        groups = filtered = [];
        retained = null;
        list.Items.Clear();
        tools.Visibility = content.Visibility = Visibility.Collapsed;
        search.Visibility = Visibility.Collapsed;
        search.Text = "";
        drawer.IsPaneOpen = false;
        overview.Visibility = status.Visibility = Visibility.Visible;
        status.Text = message;
        return false;
    }

    internal void Update(JsonElement snapshot, Func<string, JsonElement[], string>? describeAddress = null)
    {
        var rows = TrafficSample.Read(snapshot);
        traffic.Observe(rows);
        tools.Visibility = content.Visibility = Visibility.Visible;
        overview.Visibility = Visibility.Collapsed;
        groups = rows.GroupBy(c => byProcess ? (c.Process, c.Path) : (c.Source, "")).Select(group =>
        {
            var (name, path) = group.Key;
            var title = name.Length == 0 ? (byProcess ? L("未知进程") : L("未知来源")) : name;
            var items = group.Select(item => item.Raw).ToArray();
            var meta = items[0].Get("metadata");
            var subtitle = describeAddress?.Invoke(name, items) ?? (path.Length > 0 ? path :
                $"{meta.Str("network", L("未知网络"))} · {meta.Str("type", L("连接"))}");
            return new Group(name, path, title, subtitle, items, group.Sum(c => c.Up), group.Sum(c => c.Down));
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
            || g.Subtitle.Contains(term, StringComparison.OrdinalIgnoreCase));
        filtered = (order.SelectedIndex switch
        {
            1 => matches.OrderByDescending(g => g.Items.Length),
            2 when !byProcess => matches.OrderBy(g => System.Net.IPAddress.TryParse(g.Name, out var ip)
                ? Convert.ToHexString(ip.MapToIPv6().GetAddressBytes()) : "~", StringComparer.Ordinal),
            2 => matches.OrderBy(g => g.Title, StringComparer.OrdinalIgnoreCase),
            _ when !byProcess => matches.OrderByDescending(g => traffic.DeviceTotal(g.Name) ?? (g.Up + g.Down)),
            _ => matches.OrderByDescending(g => g.Up + g.Down)
        }).ToArray();
        status.Text = groups.Length == 0 ? L("等待新的网络连接") : term.Length > 0 ?
            LF($"匹配 {filtered.Length} / {groups.Length} 项") : LF($"{groups.Length} 个活动进程 · 点击查看详情");
        status.Visibility = byProcess || term.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (retained != null && (retained.Title.Contains(term, StringComparison.OrdinalIgnoreCase)
            || retained.Subtitle.Contains(term, StringComparison.OrdinalIgnoreCase))) filtered = filtered.Append(retained).ToArray();
        else retained = null;
        list.Visibility = !byProcess || filtered.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        // Updating traffic counters must not reset the scroll offset or focus.
        updating = true;
        try
        {
            while (list.Items.Count > filtered.Length) list.Items.RemoveAt(list.Items.Count - 1);
            for (int i = 0; i < filtered.Length; i++)
            {
                if (i == list.Items.Count) list.Items.Add(CreateItem(i));
                var row = (ListViewItem)list.Items[i];
                if (row.IsLoaded) UpdateItem(row, filtered[i]);
            }
            var index = previous == null ? -1 : Array.FindIndex(filtered, g => g.Name == previous.Name && g.Path == previous.Path);
            if (list.SelectedIndex != index) list.SelectedIndex = index;
        }
        finally { updating = false; }
        Describe();
    }

    private sealed record Cells(TextBlock Name, TextBlock Subtitle, TextBlock Rate, TextBlock Total, LocalIcon Icon);

    private ListViewItem CreateItem(int index)
    {
        var item = new ListViewItem
        {
            Padding = new Thickness(0), Margin = new Thickness(0), MinHeight = 52,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        // Only realized rows need the visual tree and a process icon lookup.
        item.Loaded += (_, _) =>
        {
            if (index < filtered.Length) UpdateItem(item, filtered[index]);
        };
        item.Unloaded += (_, _) => (item.Tag as Cells)?.Icon.Clear();
        return item;
    }

    private void UpdateItem(ListViewItem item, Group group)
    {
        if (item.Tag is not Cells cells)
        {
            static Brush Color(string key) => (Brush)Application.Current.Resources[key];
            TextBlock Text(int size, bool muted = false) => new()
            {
                Style = StyleFor(muted ? "ColumnLabel" : "BodyTextBlockStyle"),
                FontSize = Ui.Scale(size), TextTrimming = TextTrimming.CharacterEllipsis
            };
            var fallback = AppIcons.Create(byProcess ? "AppWindow" : "Laptop", 16);
            if (byProcess) fallback.Foreground = Color("AccentTextFillColorPrimaryBrush");
            var image = new Image { Visibility = Visibility.Collapsed };
            cells = new Cells(Text(14), Text(10, true), Text(13), Text(10, true), new LocalIcon(image, fallback));
            item.Tag = cells;
            var icon = new Grid
            {
                Width = 29, Height = 29, CornerRadius = new CornerRadius(7),
                Background = Color("ButtonBackground"), Children = { fallback, image }
            };
            var name = new StackPanel { Spacing = 2, Children = { cells.Name, cells.Subtitle } };
            cells.Total.TextAlignment = cells.Rate.TextAlignment = TextAlignment.Right;
            var values = new StackPanel { Spacing = 2, Children = { cells.Rate, cells.Total } };
            var arrow = AppIcons.Create("ChevronRight", 14);
            arrow.Foreground = Color("TextFillColorSecondaryBrush");
            var row = new Grid
            {
                MinHeight = 52, Padding = new Thickness(8, 4, 12, 4), ColumnSpacing = 5,
                BorderBrush = Color("DividerStrokeColorDefaultBrush"), BorderThickness = new Thickness(0, 0, 0, 1)
            };
            foreach (var child in new FrameworkElement[] { icon, name, values, arrow })
            {
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = child == name ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
                child.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(child, row.Children.Count);
                row.Children.Add(child);
            }
            item.Content = row;
        }
        cells.Name.Text = group.Title;
        cells.Subtitle.Text = group.Subtitle;
        cells.Rate.Text = group.Items.Length == 0 ? L("已结束") : traffic.Rate(byProcess, group.Name, group.Path);
        var total = !byProcess ? traffic.DeviceTotal(group.Name) : null;
        cells.Total.Text = LF($"总计 {Format.Bytes(total ?? (group.Up + group.Down))} · {group.Items.Length} 个连接");
        cells.Icon.Show(group.Path);
        var description = $"{group.Title}   {group.Subtitle}\n↑ {Format.Bytes(group.Up)}   ↓ {Format.Bytes(group.Down)}";
        ToolTipService.SetToolTip(item, description);
        AutomationProperties.SetName(item, $"{description}   {cells.Rate.Text}   {cells.Total.Text}");
    }

    private void Describe()
    {
        command.IsEnabled = Selected is { } selected && (byProcess
            ? selected.Name.Length > 0 || selected.Path.Length > 0
            : selected.Items.Length > 0 && System.Net.IPAddress.TryParse(selected.Name, out _));
        details.Visibility = Selected != null || filtered.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        history.Visibility = command.Visibility = Selected == null ? Visibility.Collapsed : Visibility.Visible;
        if (Selected is not { } group)
        {
            history.Text = "";
            detail.Text = search.Text.Trim().Length > 0
                ? L("没有匹配的连接，请更换筛选条件。")
                : byProcess ? L("应用通过内核联网后，活跃进程会显示在这里。") : L("设备通过本机代理或网关联网后会显示在这里。");
            drawer.IsPaneOpen = false;
            empty.Text = !byProcess && search.Text.Trim().Length == 0 ? L("暂无活动设备") + "\n" + detail.Text : detail.Text;
            empty.Visibility = filtered.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            return;
        }
        empty.Visibility = Visibility.Collapsed;
        drawerTitle.Text = group.Title;
        drawerSubtitle.Text = group.Items.Length == 0 && !byProcess ? L("当前没有活动连接") : group.Subtitle;
        ToolTipService.SetToolTip(drawerTitle, group.Title);
        ToolTipService.SetToolTip(drawerSubtitle, drawerSubtitle.Text);
        if (deviceDetails != null)
        {
            command.Visibility = group.Items.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            deviceDetails.Update(group);
            return;
        }
        history.Text = traffic.Describe(true, group.Name, group.Path) +
            L("\n仅包含本次运行中打开活动、进程或设备页时观测到的流量。");
        if (group.Items.Length == 0)
        {
            detail.Text = LF($"{group.Title}   ·   所有连接均已结束");
            return;
        }
        var metadata = group.Items.Select(c => c.Get("metadata")).ToArray();
        var types = metadata.Select(m => m.Str("type")).Where(t => t.Length > 0).Distinct();
        var peers = metadata.Select(m => m.Str("sourceIP")).Where(p => p.Length > 0).Distinct().Take(6);
        var hosts = metadata.Select(TrafficHistory.Host)
            .Where(h => h.Length > 0).GroupBy(h => h, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).Take(6).Select(g => $"{g.Key} × {g.Count()}");
        detail.Text = LF($"{group.Title}   {group.Subtitle}\n↑ {Format.Bytes(group.Up)}   ↓ {Format.Bytes(group.Down)}\n入站  {string.Join("、", types)}\n") +
            LF($"{L("来源")}  {string.Join("、", peers)}\n主要目标  {string.Join("、", hosts)}");
    }
}
