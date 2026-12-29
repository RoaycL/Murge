using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Shapes;
using static Client.Views.LocalForms;

namespace Client.Views;

public sealed partial class PoliciesPage : Page, IRefreshPage
{
    private PolicyGroup[] _groups = [];
    private readonly LocalIcon _groupIcon;
    private readonly Dictionary<string, int> _order = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PolicyGroup> _byName = new(StringComparer.Ordinal);
    private readonly HashSet<Border> _members = [];
    private readonly HashSet<string> _testing = new(StringComparer.Ordinal);
    private readonly Stack<string> _parents = new();
    private readonly Dictionary<string, DelayResult> _delays = new(StringComparer.Ordinal);
    private bool _testingGroup;
    private readonly Dictionary<string, GroupTile> _tiles = new(StringComparer.Ordinal);
    private string[]? _visibleGroups;
    private string? _mode;
    private bool _changingMode;
    private long _nextOrderRead;
    private PolicyGroup? _active;
    private string? _preferredGroup;
    private string? _pending;
    private int _refresh;
    private int _probe;
    private bool _rendering;
    private CancellationTokenSource? _switch;

    internal SplitView MemberDrawer => Drawer;
    internal string? SelectedMember => MemberList.SelectedItem as string;
    private bool _editingLocal;
    private readonly Dictionary<string, string> _localGroups = new(StringComparer.Ordinal);

    public PoliciesPage()
    {
        InitializeComponent();
        LoadLayout();
        _groupIcon = new(GroupIcon);
        EnableSearch(this, GroupSearch, L("搜索策略组"), Management.Flyout as MenuFlyout);
        PrepareDrawer(this, PageRoot, Drawer, Dismiss);
        MemberHeading.FontSize = Ui.Scale(23);
        GroupType.FontSize = Ui.Scale(11);
        var memberMenu = new MenuFlyout();
        MemberList.ContextFlyout = memberMenu;
        EnableSearch(Drawer, MemberSearch, L("搜索节点"), memberMenu);
        Drawer.PaneClosing += (_, _) =>
        {
            ResetProbes();
        };
        Drawer.PaneClosed += (_, _) =>
        {
            if (Drawer.IsPaneOpen) return;
            Drawer.Visibility = Visibility.Collapsed;
            if (!IsLoaded) return;
            if (_switch == null) _pending = null;
            if (_active != null && _tiles.TryGetValue(_active.Name, out var item))
                item.Button.Focus(FocusState.Programmatic);
            else if (GroupSearch.Visibility == Visibility.Visible) GroupSearch.Focus(FocusState.Programmatic);
            else Management.Focus(FocusState.Programmatic);
        };
        if (Core.IsStandalone)
        {
            PolicyTools.Visibility = Management.Visibility = Visibility.Visible;
            MemberTools.Visibility = Visibility.Visible;
            MemberTools.FontSize = Ui.Scale(12);
        }
        Unloaded += (_, _) =>
        {
            ++_refresh;
            ++_probe;
            _groupIcon.Clear();
            var operation = _switch;
            _switch = null;
            operation?.Cancel();
        };
    }

    private void Manage(object sender, RoutedEventArgs args) => Ui.Navigate((string)((MenuFlyoutItem)sender).Tag);

    internal void OpenMembers(string name)
    {
        if (_switch != null || !_byName.ContainsKey(name)) return;
        _parents.Clear();
        ShowMembers(name);
        Drawer.Visibility = Visibility.Visible;
        Drawer.IsPaneOpen = true;
    }

    private void EnterNestedGroup(object sender, RoutedEventArgs args)
    {
        if (_switch != null || sender is not Button { DataContext: string name } ||
            _active == null || !_byName.ContainsKey(name)) return;
        _parents.Push(_active.Name);
        ShowMembers(name);
    }

    private void BackToGroup(object sender, RoutedEventArgs args)
    {
        if (_switch != null) return;
        while (_parents.TryPop(out var name))
            if (_byName.ContainsKey(name)) { ShowMembers(name); return; }
        Drawer.IsPaneOpen = false;
    }

    private void ShowMembers(string name)
    {
        ++_refresh; // A poll started before navigating cannot replace the newly opened group.
        MemberSearch.Text = "";
        MemberSearch.Visibility = Visibility.Collapsed;
        AvailableOnly.IsChecked = false;
        _preferredGroup = name;
        SelectionError.IsOpen = false;
        ParentGroup.Visibility = _parents.TryPeek(out var parent) ? Visibility.Visible : Visibility.Collapsed;
        string back = $"{L("返回")} · {parent}";
        ToolTipService.SetToolTip(ParentGroup, back);
        AutomationProperties.SetName(ParentGroup, back);
        Render(navigate: true);
    }

    private void CloseMembers(object sender, RoutedEventArgs args) => Drawer.IsPaneOpen = false;

    private async Task EditLocal(string? id, bool group = false, bool rename = false, LocalNodesPage.Change? change = null)
    {
        if (_editingLocal) return;
        _editingLocal = true;
        try
        {
            var state = await Call("local:get-state");
            if (!IsLoaded) return;
            var item = id == null ? default : state.Get("settings").Get(group ? "groups" : "nodes").Rows()
                .FirstOrDefault(n => n.Str("id") == id);
            if (id != null && item.ValueKind == JsonValueKind.Undefined)
                throw new InvalidOperationException(L("项目已不存在，请刷新后重试。"));
            if (change.HasValue) await LocalNodesPage.Mutate(this, state, item, group, change.Value);
            else if (rename) await LocalNodesPage.GroupNameIcon(this, state, item);
            else if (group) await LocalNodesPage.Group(this, state, item);
            else await LocalNodesPage.Node(this, state, item);
        }
        finally { _nextOrderRead = 0; _editingLocal = false; }
    }

    private MenuFlyout GroupMenu(string name, string localId)
    {
        var menu = new MenuFlyout();
        menu.Items.Add(Option(L("查看策略"), () => { OpenMembers(name); return Task.CompletedTask; }));
        menu.Items.Add(Option(L("测试当前组"), async () =>
        {
            OpenMembers(name);
            if (_active?.Name == name) await ProbeAsync();
        }));
        if (!Core.IsStandalone) return menu;
        var source = _context;
        if (source.Id.Length > 0)
            menu.Items.Add(Option(Pinned(name) ? L("取消置顶") : L("置顶策略组"), () => TogglePin(name, source)));
        menu.Items.Add(new MenuFlyoutSeparator());
        if (localId.Length == 0)
            menu.Items.Add(Option(L("新建策略组"), () => EditLocal(null, true)));
        else
        {
            menu.Items.Add(Option(L("编辑名称与图标"), () => EditLocal(localId, true, rename: true)));
            menu.Items.Add(Option(L("编辑策略组"), () => EditLocal(localId, true)));
            menu.Items.Add(Option(L("删除"), () => EditLocal(localId, true, change: LocalNodesPage.Change.Delete)));
        }
        return menu;
    }

    private sealed record GroupTile(Button Button, TextBlock Kind, TextBlock Current, Border Selected, LocalIcon Icon);

    private static Grid Cards(IEnumerable<FrameworkElement> tiles)
    {
        var grid = TileGrid(tiles, 150, 10);
        grid.RowSpacing = 10;
        return grid;
    }

    private static Brush Tint(string key) => (Brush)Application.Current.Resources[key];

    // Same bands as the original policy latency chart. Nonpositive values have no valid measurement.
    private static readonly Brush GoodLatency = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x68, 0xD2, 0x1D));
    private static readonly Brush FairLatency = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xD8, 0x88, 0x1E));
    private static readonly Brush PoorLatency = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xD6, 0x4F, 0x4F));
    internal static Brush LatencyBrush(long ms) => Ui.Window.ContrastEnabled ? Tint("TextFillColorPrimaryBrush") : ms switch
    {
        > 0 and < 200 => GoodLatency,
        >= 200 and < 500 => FairLatency,
        _ => PoorLatency
    };

    private Button Tile(string title, Func<Task> click, UIElement content)
    {
        var button = ActionButton(title, click);
        button.Style = (Style)Resources["PolicyButton"];
        button.CornerRadius = new CornerRadius(10);
        button.Padding = new Thickness(0);
        button.BorderThickness = new Thickness(0);
        button.MinHeight = Math.Max(86, Ui.Scale(80));
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.VerticalAlignment = VerticalAlignment.Stretch;
        button.VerticalContentAlignment = VerticalAlignment.Stretch;
        button.Content = content;
        AutomationProperties.SetName(button, title);
        ToolTipService.SetToolTip(button, title);
        return button;
    }

    private Button AddCard(bool group)
    {
        string title = group ? L("新建策略组") : L("添加节点");
        var frame = new Rectangle
        {
            RadiusX = 10, RadiusY = 10, Stroke = Tint("DividerStrokeColorDefaultBrush"),
            StrokeDashArray = new DoubleCollection { 4, 3 }
        };
        var plus = new Border
        {
            Background = Tint("ButtonBackground"), CornerRadius = new CornerRadius(6),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Width = 22, Height = 22, Child = new FontIcon { Glyph = "\uE710", FontSize = 12 }
        };
        return Tile(title, () => EditLocal(null, group), new Grid { Children = { frame, plus } });
    }

    private static TextBlock Caption(string text) => new()
    {
        Text = text, FontSize = Ui.Scale(10), TextTrimming = TextTrimming.CharacterEllipsis,
        Foreground = Tint("TextFillColorSecondaryBrush")
    };

    private GroupTile CardTile(string name, Func<Task> click, bool local = false)
    {
        var kind = Caption("");
        var current = Caption("");
        current.VerticalAlignment = VerticalAlignment.Bottom;
        var title = new TextBlock
        {
            Text = name, FontSize = Ui.Scale(12), FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
        };
        var selected = new Border
        {
            Background = Tint("AccentFillColorDefaultBrush"), Opacity = 0.08,
            CornerRadius = new CornerRadius(10), Visibility = Visibility.Collapsed
        };
        var image = new Image { Width = 25, Height = 25, Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Top };
        var grid = new Grid { Padding = new Thickness(10), ColumnSpacing = 6 };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition());
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(title, 1);
        Grid.SetRow(current, 2);
        grid.Children.Add(kind);
        grid.Children.Add(title);
        grid.Children.Add(current);
        if (!local)
        {
            var next = AppIcons.Create("ChevronRight", 14);
            next.Foreground = Tint("TextFillColorSecondaryBrush");
            next.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(next, 1);
            Grid.SetRowSpan(next, 3);
            Grid.SetColumn(image, 1);
            Grid.SetRowSpan(image, 2);
            image.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) =>
                next.VerticalAlignment = image.Visibility == Visibility.Visible ? VerticalAlignment.Bottom : VerticalAlignment.Center);
            grid.Children.Add(next);
            grid.Children.Add(image);
        }
        var button = Tile(name, click, new Grid { Children = { selected, grid } });
        button.Background = Tint("CardBackgroundFillColorDefaultBrush");
        button.BorderThickness = new Thickness(1);
        return new(button, kind, current, selected, new LocalIcon(image));
    }

    private void ShowLocalNodes(JsonElement state)
    {
        _localGroups.Clear();
        var skippedNodes = Strings(state.Get("skippedNodes")).ToHashSet(StringComparer.Ordinal);
        var skipped = Strings(state.Get("skippedGroups")).ToHashSet(StringComparer.Ordinal);
        foreach (var group in state.Get("settings").Get("groups").Rows())
            if (group.Bool("enabled", true) && !skipped.Contains(group.Str("id")))
                _localGroups.TryAdd(group.Get("config").Str("name"), group.Str("id"));

        Button Node(JsonElement item)
        {
            var config = item.Get("config");
            string id = item.Str("id");
            var tile = CardTile(config.Str("name"), () => EditLocal(id), true);
            var menu = new MenuFlyout();
            menu.Items.Add(Option(L("编辑节点"), () => EditLocal(id)));
            menu.Items.Add(Option(L("复制节点"), () => EditLocal(id, change: LocalNodesPage.Change.Duplicate)));
            menu.Items.Add(Option(item.Bool("enabled") ? L("停用") : L("启用"),
                () => EditLocal(id, change: LocalNodesPage.Change.Toggle)));
            menu.Items.Add(Option(L("删除"), () => EditLocal(id, change: LocalNodesPage.Change.Delete)));
            if (item.Bool("enabled") && !skippedNodes.Contains(id))
                menu.Items.Add(Option(L("测速"), () => LocalNodesPage.TestNode(config.Str("name"))));
            tile.Button.ContextFlyout = menu;
            tile.Kind.Text = config.Str("type");
            tile.Current.Text = config.Str("server");
            tile.Button.Opacity = item.Bool("enabled", true) ? 1 : 0.55;
            return tile.Button;
        }
        // The minute poll must not detach the owner of an open context menu.
        if (NodeTiles.Content is Grid grid && grid.Children.OfType<Button>().Any(b => b.ContextFlyout?.IsOpen == true))
            return;
        NodeTiles.Content = Cards(state.Get("settings").Get("nodes").Rows().Select(Node).Append(AddCard(false)));
        LocalPanel.Visibility = Visibility.Visible;
    }

    private void ShowGroups(PolicyGroup[] groups)
    {
        // The add action occupies the next cell, including at a row boundary.
        // Keep buttons across polls so updating summaries doesn't swallow focus.
        if (_visibleGroups == null || !_visibleGroups.SequenceEqual(groups.Select(g => g.Name)))
        {
            _visibleGroups = groups.Select(g => g.Name).ToArray();
            foreach (var old in _tiles.Values) old.Icon.Clear();
            _tiles.Clear();
            var buttons = new List<Button>();
            foreach (var name in _visibleGroups)
            {
                var tile = CardTile(name, () => { OpenMembers(name); return Task.CompletedTask; });
                _tiles[name] = tile;
                buttons.Add(tile.Button);
            }
            if (Core.IsStandalone) buttons.Add(AddCard(true));
            GroupList.Content = Cards(buttons);
        }
        foreach (var group in groups)
        {
            var tile = _tiles[group.Name];
            var localId = _localGroups.GetValueOrDefault(group.Name, "");
            var menuKey = (localId, _context, Pinned(group.Name));
            if (!menuKey.Equals(tile.Button.Tag))
            {
                tile.Button.ContextFlyout = GroupMenu(group.Name, localId);
                tile.Button.Tag = menuKey;
            }
            bool selected = group.Name == _active?.Name;
            tile.Selected.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
            tile.Button.BorderBrush = Tint(selected ? "AccentFillColorDefaultBrush" : "CardStrokeColorDefaultBrush");
            tile.Kind.Text = Pinned(group.Name) ? $"{L("已置顶")} · {KindName(group.Type)}" : KindName(group.Type);
            tile.Current.Text = group.Current.Length == 0 ? LF($"{group.Members.Length} 个节点") : group.Current;
            ToolTipService.SetToolTip(tile.Button, $"{group.Name} · {tile.Current.Text}");
            tile.Icon.Show(group.Icon, group.Name);
        }
    }

    private void ResizeTiles(object sender, SizeChangedEventArgs args) => ResizeCards();

    private void ResizeCards()
    {
        if (MemberList.ItemsPanelRoot is not ItemsWrapGrid grid || MemberList.ActualWidth <= 0) return;
        double width = Math.Max(1, MemberList.ActualWidth - 2);
        grid.ItemWidth = Math.Floor(width / Math.Max(1, (int)(width / 142)));
        grid.ItemHeight = 14 + Math.Max(94, Ui.Scale(94));
    }

    private static string KindName(string type) => type switch
    {
        "Selector" => L("手动选择"), "URLTest" => L("自动测速"), "Fallback" => L("故障转移"),
        "LoadBalance" => L("负载均衡"), "Relay" => L("链式代理"), _ => type
    };

    private void MemberLoaded(object sender, RoutedEventArgs args)
    {
        var tile = (Border)sender;
        ResizeCards();
        _members.Add(tile);
        DisplayMember(tile);
    }

    private void MemberUnloaded(object sender, RoutedEventArgs args) => _members.Remove((Border)sender);

    private void MemberDataChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is Border { IsLoaded: true } tile) DisplayMember(tile);
    }

    private void ResetProbes()
    {
        ++_probe;
        _testingGroup = false;
        _testing.Clear();
        _delays.Clear();
        _manual.Clear();
        GroupProgress.Text = "";
        MemberTools.IsEnabled = true;
    }

    private void DisplayMember(Border tile)
    {
        if (tile.DataContext is not string name) return;
        bool selected = name == MemberList.SelectedItem as string;
        if (selected) tile.BorderBrush = Tint("AccentFillColorDefaultBrush");
        else tile.ClearValue(Border.BorderBrushProperty);
        if (tile.FindName("MemberFill") is Border fill)
        {
            fill.Background = Tint(selected ? "AccentFillColorDefaultBrush" : "ButtonBackground");
            fill.Opacity = selected ? 0.12 : 1;
        }
        if (tile.FindName("NodeName") is TextBlock titleBlock && tile.FindName("CountryFlag") is Image flag)
            ShowName(tile, name, titleBlock, flag);
        var nested = _byName.GetValueOrDefault(name);
        if (tile.FindName("NestedType") is TextBlock kind)
        {
            kind.Visibility = nested == null ? Visibility.Collapsed : Visibility.Visible;
            kind.Text = nested == null ? "" : KindName(nested.Type);
        }
        if (tile.FindName("EnterGroup") is Button enter)
        {
            enter.Visibility = nested == null ? Visibility.Collapsed : Visibility.Visible;
            string title = $"{L("策略组详情")} · {name}";
            ToolTipService.SetToolTip(enter, title);
            AutomationProperties.SetName(enter, title);
        }
        if (tile.FindName("TestNode") is not Button test) return;
        test.Visibility = Core.IsStandalone ? Visibility.Visible : Visibility.Collapsed;
        bool testing = _testing.Contains(name);
        test.IsEnabled = !testing && !_testingGroup;
        var result = _delays.GetValueOrDefault(name);
        var delay = Delay(name);
        var measured = Samples(name).Length > 0;
        var status = testing ? L("测速中…") : result?.Text ?? (!measured ? L("选择测试") :
            delay > 0 ? $"{delay} ms" : L("不可用"));
        var latency = (TextBlock)test.Content;
        latency.Text = status;
        latency.FontSize = Ui.Scale(15);
        latency.Opacity = testing || measured || Ui.Window.ContrastEnabled ? 1 : 0.72;
        latency.Foreground = testing || !measured ? Tint("TextFillColorSecondaryBrush") : LatencyBrush(delay);
        var detail = testing ? status : HistoryDetail(name, result?.Detail ?? L("节点测速"));
        AutomationProperties.SetName(test, $"{name} · {L("节点测速")} · {status}");
        AutomationProperties.SetHelpText(test, detail);
        ToolTipService.SetToolTip(test, detail);
        if (tile.FindName("HistoryCaption") is TextBlock summary)
        {
            summary.Visibility = _layout.Rows && measured ? Visibility.Visible : Visibility.Collapsed;
            if (summary.Visibility == Visibility.Visible)
            {
                summary.Text = HistorySummary(Samples(name));
                ToolTipService.SetToolTip(summary, detail);
            }
        }
    }

    private sealed record DelayResult(string Text, long Delay, string Detail);

    private async Task<DelayResult?> MeasureAsync(string group, string member, Func<string, Task<long>>? fixture)
    {
        try
        {
            var delay = fixture == null
                ? (await Call("mihomo:group-member-delay-test", group, member, new { timeout = 10000 }, _context.Revision)).Int("delay")
                : await fixture(member);
            if (delay <= 0) return new(L("不可用"), 0, L("未测得有效延迟。"));
            return new($"{delay} ms", delay, LF($"{member}延迟 {delay} 毫秒"));
        }
        catch (CoreException error) when (error.Code == "PROFILE_CHANGED") { return null; }
        catch (Exception error)
        {
            var status = error switch
            {
                TimeoutException or CoreException { Code: "UPSTREAM_TIMEOUT" } => L("超时"),
                CoreException { Code: "UPSTREAM_TEST_FAILED" or "UPSTREAM_UNREACHABLE" } => L("不可用"),
                _ => L("失败")
            };
            var detail = error is CoreException core ? $"{core.Code} · {core.Message}" : error.Message;
            return new(status, 0, detail);
        }
    }

    private async void TestGroupClicked(object sender, RoutedEventArgs args) => await ProbeAsync();

    private async void TestClicked(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: string name }) await ProbeAsync(name);
    }

    internal Task SmokeProbeAsync(Func<string, Task<long>> fixture, string? member = null)
    {
        if (!Smoke.Enabled || fixture == null) throw new InvalidOperationException();
        return ProbeAsync(member, fixture);
    }

    private async Task ProbeAsync(string? single = null, Func<string, Task<long>>? fixture = null)
    {
        if (!Drawer.IsPaneOpen || !IsLoaded || _testingGroup || _active is not { Members.Length: > 0 } group) return;
        if (single == null ? _testing.Count != 0 : _testing.Contains(single) || !group.Members.Contains(single)) return;

        ++_refresh;
        // Keep URLTest/Fallback pins intact by probing individual members, never the group endpoint.
        string[] targets = single == null ? MemberList.Items.Cast<string>().Distinct(StringComparer.Ordinal).ToArray() : [single];
        if (targets.Length == 0) return;
        int revision = single == null ? ++_probe : _probe, next = 0, completed = 0;
        if (single == null)
        {
            _testingGroup = true;
            GroupProgress.Text = L("测速中…");
        }
        _testing.UnionWith(targets);
        UpdateAction();
        foreach (var tile in _members) DisplayMember(tile);

        async Task Worker()
        {
            while (revision == _probe && next < targets.Length)
            {
                var member = targets[next++];
                var result = await MeasureAsync(group.Name, member, fixture);
                if (revision != _probe || !Drawer.IsPaneOpen || !IsLoaded) return;
                if (result == null)
                {
                    ResetProbes();
                    _pending = null;
                    Render();
                    await Ui.Window.RefreshAsync();
                    return;
                }
                _delays[member] = result;
                _manual[member] = [.. (_manual.GetValueOrDefault(member) ?? []).TakeLast(9), result.Delay];
                _testing.Remove(member);
                if (single == null) GroupProgress.Text = LF($"测速 {++completed}/{targets.Length}");
                foreach (var tile in _members)
                    if (tile.DataContext as string == member) DisplayMember(tile);
            }
        }
        try
        {
            await Task.WhenAll(Enumerable.Range(0, Math.Min(8, targets.Length)).Select(_ => Worker()));
        }
        finally
        {
            if (revision == _probe)
            {
                _testingGroup = false;
                if (_testing.Count == 0) Render();
            }
        }
    }

    private void ShowMode(string value)
    {
        if (_mode == value) return;
        _mode = value;
        Modes.Children.Clear();
        foreach (var (mode, label) in new[] { ("rule", L("规则判定")), ("global", L("全局代理")), ("direct", L("直接连接")) })
        {
            var button = ActionButton(label, () => ChangeMode(mode), mode == value);
            if (mode != value) button.Style = StyleFor("SubtleButtonStyle");
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.CornerRadius = new CornerRadius(15);
            button.Padding = new Thickness(5, 2, 5, 2);
            button.MinHeight = 27;
            button.FontSize = Ui.Scale(13);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, mode == value ? LF($"{label}，当前模式") : LF($"切换到{label}模式"));
            Grid.SetColumn(button, Modes.Children.Count);
            Modes.Children.Add(button);
        }
    }

    private async Task ChangeMode(string mode)
    {
        if (_mode == mode || _changingMode || _switch != null) return;
        _changingMode = true;
        ++_refresh;
        try
        {
            await Call("mihomo:patch-config", new { mode });
            var actual = (await Call("mihomo:get-config")).Str("mode").ToLowerInvariant();
            if (IsLoaded) ShowMode(actual);
            if (actual != mode) throw new InvalidOperationException(L("内核未应用所选出站模式，请刷新确认。"));
        }
        finally { _changingMode = false; }
    }

    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_switch is not null || _changingMode) return;
        var request = ++_refresh;
        var snapshot = await Core.PolicySnapshotAsync(cancellationToken);
        var groups = snapshot.Groups;
        cancellationToken.ThrowIfCancellationRequested();
        if (request != _refresh) return;
        // A tray switch must invalidate even a long-running group test. An
        // ordinary poll for the same profile must leave its progress intact.
        if ((_testingGroup || _testing.Count != 0) && snapshot.Profile == _context) return;
        if (Core.IsStandalone)
        {
            var config = await Call("mihomo:get-config");
            cancellationToken.ThrowIfCancellationRequested();
            if (request != _refresh) return;
            ShowMode(config.Str("mode").ToLowerInvariant());
        }

        if (Core.IsStandalone && (snapshot.Profile != _context || _editingLocal || Environment.TickCount64 >= _nextOrderRead ||
            !_groups.Select(g => g.Name).ToHashSet().SetEquals(groups.Select(g => g.Name))))
        {
            // The order is parsed from the profile document, not the controller.
            // Avoid reparsing a large subscription on every five-second poll.
            string[] names;
            try { names = LocalForms.Strings(await Call("profiles:get-active-group-order")); }
            catch (CoreException) { names = []; }
            cancellationToken.ThrowIfCancellationRequested();
            if (request != _refresh) return;
            try
            {
                var state = await Call("local:get-state");
                cancellationToken.ThrowIfCancellationRequested();
                if (request != _refresh) return;
                // A second activation may have won while we read the document.
                if (state.Get("profile").Str("id") != snapshot.Profile.Id) return;
                ShowLocalNodes(state);
            }
            catch (CoreException error)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (request != _refresh) return;
                _localGroups.Clear();
                LocalPanel.Visibility = Visibility.Collapsed;
                Ui.Window.Report(error, L("本地节点读取失败，仍可使用内核策略组"));
            }
            _order.Clear();
            foreach (var name in names) _order.TryAdd(name, _order.Count);
            _nextOrderRead = Environment.TickCount64 + 60_000;
        }
        ApplySnapshot(snapshot);
    }

    private void ApplySnapshot(PolicySnapshot snapshot)
    {
        if (_context != snapshot.Profile) ChangeProfile(snapshot.Profile);
        var groups = snapshot.Groups;
        _history = snapshot.History;
        _groups = _order.Count == 0 ? groups :
            groups.OrderBy(group => _order.GetValueOrDefault(group.Name, int.MaxValue)).ToArray();
        _byName.Clear();
        foreach (var group in _groups) _byName[group.Name] = group;
        Render();
    }

    private static bool Matches(string name, string query) =>
        name.Contains(query, StringComparison.OrdinalIgnoreCase);

    // Keep the same ListView source while polling so focus and scroll position survive.
    private static void ShowList(ListView list, string[] names, string? selection)
    {
        if (list.ItemsSource is not string[] old || !old.SequenceEqual(names))
            list.ItemsSource = names;
        var index = selection is null ? -1 : Array.IndexOf(names, selection);
        if (list.SelectedIndex != index) list.SelectedIndex = index;
    }

    private void Render(bool navigate = false)
    {
        _rendering = true;
        try
        {
            var query = GroupSearch.Text.Trim();
            var groups = query.Length == 0 ? _groups : _groups.Where(g => Matches(g.Name, query)).ToArray();
            var group = (navigate || Drawer.IsPaneOpen ? _groups : groups)
                .FirstOrDefault(g => g.Name == _preferredGroup) ?? groups.FirstOrDefault();
            _preferredGroup ??= group?.Name;
            bool sameGroup = _active?.Name == group?.Name && _active?.Type == group?.Type;
            if (!sameGroup || group != null && _active != null && !_active.Members.SequenceEqual(group.Members))
                ResetProbes();
            if (!sameGroup) SelectionError.IsOpen = false;
            if (_pending is not null && (group is null || !sameGroup || !group.CanChoose ||
                _pending == group.Highlight || !group.Members.Contains(_pending))) _pending = null;
            _active = group;
            _groupIcon.Show(group?.Icon ?? "", group?.Name ?? "");
            if (Drawer.IsPaneOpen && !navigate && group?.Name != _preferredGroup) Drawer.IsPaneOpen = false;
            GroupHeading.Text = query.Length == 0 ? L("策略组") : LF($"策略组  {groups.Length}");
            ShowGroups(_preferences.Pins.ContainsKey(ProfileId) ? groups.OrderByDescending(g => Pinned(g.Name)).ToArray() : groups);
            EmptyGroups.Text = _groups.Length == 0 ? L("暂无策略组") : L("无匹配的策略组");
            EmptyGroups.Visibility = group is null ? Visibility.Visible : Visibility.Collapsed;

            var selectable = group?.CanChoose == true;
            var testable = Core.IsStandalone && group != null;
            MemberList.SelectionMode = selectable || testable ? ListViewSelectionMode.Single : ListViewSelectionMode.None;
            var members = Filtered(group?.Members ?? []);
            ShowList(MemberList, members, selectable ? _pending ?? group?.Highlight :
                testable ? (sameGroup ? MemberList.SelectedItem as string : null) ?? group?.Current : null);
            foreach (var tile in _members) DisplayMember(tile);
            MemberHeading.Text = group?.Name ?? L("节点");
            ToolTipService.SetToolTip(MemberHeading, MemberHeading.Text);
            GroupType.Text = group == null ? "" : string.Join(" › ", _parents.Reverse().Append(KindName(group.Type)));
            ToolTipService.SetToolTip(GroupType, group == null ? "" : LF($"{KindName(group.Type)} · {members.Length} 个节点"));
            CurrentMember.Text = group is null ? "" : string.IsNullOrEmpty(group.Current)
                ? L("暂无当前节点") : LF($"当前使用  {group.Current}");
            FixedMember.Visibility = group is { CanPin: true } ? Visibility.Visible : Visibility.Collapsed;
            FixedMember.Text = group is { Fixed.Length: > 0 } ? LF($"固定节点  {group.Fixed}") : L("未固定节点");
            ToolTipService.SetToolTip(FixedMember, FixedMember.Text);
            ToolTipService.SetToolTip(CurrentMember, CurrentMember.Text);
            EmptyMembers.Text = group is null ? L("请选择策略组") :
                group.Members.Length == 0 ? L("当前策略组没有节点") : AvailableOnly.IsChecked == true
                    ? L("暂无可用节点。关闭“只看可用”后可重新测速。") : L("无匹配的节点");
            EmptyMembers.Visibility = members.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateAction();
        }
        finally
        {
            _rendering = false;
        }
    }

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (!_rendering && IsLoaded) Render();
    }

    private void MemberChanged(object sender, SelectionChangedEventArgs e)
    {
        foreach (var tile in _members) DisplayMember(tile);
        if (_rendering || _active?.CanChoose != true) return;
        _pending = MemberList.SelectedItem as string;
        SelectionError.IsOpen = false;
        UpdateAction();
    }

    private void UpdateAction()
    {
        GroupSearch.IsEnabled = GroupList.IsEnabled = _switch is null;
        ParentGroup.IsEnabled = _switch is null;
        MemberList.IsEnabled = _switch is null && _active is not null;
        MemberSort.IsEnabled = AvailableOnly.IsEnabled = MemberLayout.IsEnabled =
            FindMember.IsEnabled = MemberSearch.IsEnabled =
            MemberList.IsEnabled && !_testingGroup && _testing.Count == 0;
        MemberTools.IsEnabled = MemberList.Items.Count > 0 && MemberSearch.IsEnabled;
        ApplyButton.Content = _switch != null ? L("应用中…") : _active?.CanPin == true ? L("固定节点") : L("切换节点");
        ApplyButton.IsEnabled = _switch is null && _active is { CanChoose: true } &&
            MemberList.SelectedItem is string name && name != _active.Confirmed;
        ApplyButton.Visibility = ApplyButton.IsEnabled || _switch != null ? Visibility.Visible : Visibility.Collapsed;
        MemberFooter.Visibility = ApplyButton.Visibility == Visibility.Visible || _active is { CanPin: true } or { CanChoose: false }
            || MemberSearch.Text.Trim().Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        SelectionHint.Text = _active is null ? "" : !_active.CanChoose ? L("此策略组不支持手动切换") :
            _active.CanPin ? L("固定节点不可用时，内核会自动选择其他可用节点。") :
            ApplyButton.IsEnabled ? LF($"已选  {MemberList.SelectedItem}") : "";
        SelectionHint.Visibility = SelectionHint.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ToolTipService.SetToolTip(SelectionHint, SelectionHint.Text);
    }

    private async void ApplyClicked(object sender, RoutedEventArgs e)
    {
        if (_switch is not null || _active is not { CanChoose: true } group ||
            MemberList.SelectedItem is not string member || member == group.Confirmed ||
            !group.Members.Contains(member)) return;

        // Invalidate any poll started before the change. Both paths confirm the
        // result with the core. A pin alone never implies a change of live node.
        ++_refresh;
        using var operation = new CancellationTokenSource();
        _switch = operation;
        SelectionError.IsOpen = false;
        UpdateAction();
        try
        {
            PolicyGroup updated;
            if (group.CanPin)
                updated = await Core.PinAsync(group.Name, member, operation.Token, _context);
            else
            {
                await Core.SelectAsync(group.Name, member, operation.Token, _context);
                updated = group with { Current = member };
            }
            if (operation.IsCancellationRequested) return;
            _groups[Array.IndexOf(_groups, group)] = updated;
            _byName[group.Name] = updated;
        }
        catch (Exception ex)
        {
            if (operation.IsCancellationRequested) return;
            _pending = null;
            if (!Drawer.IsPaneOpen) Ui.Window.Report(ex, LF($"切换 {group.Name} 到 {member} 失败"));
            SelectionError.Message = $"{group.Name} → {member}。{ex.Message}";
            SelectionError.IsOpen = true;
            SelectionError.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = Ui.Window.MotionEnabled });
        }
        finally
        {
            if (!operation.IsCancellationRequested)
            {
                _switch = null;
                Render();
            }
        }
    }
}
