using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Client.Views;

public sealed partial class PoliciesPage : Page, IRefreshPage
{
    private PolicyGroup[] _groups = [];
    private readonly LocalIcon _groupIcon;
    private readonly Dictionary<string, int> _order = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PolicyGroup> _byName = new(StringComparer.Ordinal);
    private readonly HashSet<Border> _tiles = [];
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

    public PoliciesPage()
    {
        InitializeComponent();
        _groupIcon = new(GroupIcon);
        if (Core.IsStandalone)
        {
            var progress = Label("", true);
            PolicyTools.Visibility = Visibility.Visible;
            Management.Children.Add(Dashboard.Quiet("本地节点与策略组", () => { Ui.Navigate("/local-nodes"); return Task.CompletedTask; }));
            Management.Children.Add(Dashboard.Quiet("代理集合", () => { Ui.Navigate("/providers"); return Task.CompletedTask; }));
            MemberTools.Children.Add(Row(
                ActionButton("节点测速", async () =>
                {
                    if (_active is not { } group || MemberList.SelectedItem is not string member)
                        throw new InvalidOperationException("请先选择要测试的节点。");
                    var text = await Probe(group.Name, member);
                    if (IsLoaded && _active?.Name == group.Name && MemberList.SelectedItem as string == member)
                        await Notice("节点测速", $"{member}\n{text}");
                }),
                ActionButton("整组测速", ProbeGroup), progress));

            async Task ProbeGroup()
            {
                if (_active is not { } group || group.Members.Length == 0)
                    throw new InvalidOperationException("请先选择含有节点的策略组。");
                // The controller's group-delay endpoint clears URLTest/Fallback pins.
                // Give each member its own timeout without flooding the controller.
                int revision = ++_probe, next = 0, completed = 0;
                var results = new string[group.Members.Length];
                async Task Worker()
                {
                    while (revision == _probe && next < results.Length)
                    {
                        int index = next++;
                        string member = group.Members[index];
                        string status;
                        try { status = await Probe(group.Name, member); }
                        catch (Exception error) { status = error.Message; }
                        if (revision != _probe) return;
                        results[index] = $"{member}    {status}";
                        progress.Text = $"测速 {++completed}/{results.Length}";
                    }
                }
                progress.Text = "测速中…";
                try
                {
                    await Task.WhenAll(Enumerable.Range(0, Math.Min(8, results.Length)).Select(_ => Worker()));
                    if (revision == _probe) await LocalForms.View(this, group.Name, string.Join("\n", results));
                }
                finally { progress.Text = ""; }
            }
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

    private void ResizeGroups(object sender, SizeChangedEventArgs args)
    {
        if (GroupList == null) return;
        var height = args.NewSize.Height;
        Sections.RowSpacing = height < 480 ? 5 : 12;
        GroupList.MaxHeight = height >= 550 ? 194 : 98;
        SizeMembers(height);
    }

    // Keep both lists virtualized while leaving room for the search and action
    // rows. Overflow from a wrapped toolbar or a long error remains scrollable.
    private void SizeMembers(double height) =>
        MemberList.MaxHeight = Math.Max(54, height - Math.Max(58, GroupList.ActualHeight) - (height < 480 ? 226 : 250));

    private void ResizeTiles(object sender, SizeChangedEventArgs args)
    {
        if (ReferenceEquals(sender, GroupList)) SizeMembers(Viewport.ActualHeight);
        if (sender is not ListView list || list.ItemsPanelRoot is not ItemsWrapGrid grid) return;
        double width = Math.Max(1, args.NewSize.Width - 12);
        int columns = Math.Max(1, (int)(width / (list == GroupList ? 160 : 168)));
        grid.ItemWidth = Math.Floor(width / columns);
    }

    private static string KindName(string type) => type switch
    {
        "Selector" => "手动选择", "URLTest" => "自动测速", "Fallback" => "故障转移",
        "LoadBalance" => "负载均衡", "Relay" => "链式代理", _ => type
    };

    // Keep string items for native selection and only update the realized tiles.
    private void TileLoaded(object sender, RoutedEventArgs args)
    {
        var tile = (Border)sender;
        _tiles.Add(tile);
        DisplayTile(tile);
    }

    private void TileUnloaded(object sender, RoutedEventArgs args) => _tiles.Remove((Border)sender);

    private void TileChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is Border { IsLoaded: true } tile) DisplayTile(tile);
    }

    private void DisplayTile(Border tile)
    {
        if (tile.DataContext is not string name || !_byName.TryGetValue(name, out var group)) return;
        tile.BorderBrush = (Brush)Application.Current.Resources[
            _active?.Name == name ? "AccentFillColorDefaultBrush" : "CardStrokeColorDefaultBrush"];
        if (tile.FindName("Kind") is TextBlock kind) kind.Text = KindName(group.Type);
        if (tile.FindName("Using") is TextBlock current)
        {
            current.Text = string.IsNullOrEmpty(group.Current) ? $"{group.Members.Length} 个节点" : group.Current;
            ToolTipService.SetToolTip(current, current.Text);
        }
    }

    private void ShowMode(string value)
    {
        if (_mode == value) return;
        _mode = value;
        Modes.Children.Clear();
        foreach (var (mode, label) in new[] { ("rule", "规则"), ("global", "全局"), ("direct", "直连") })
        {
            var button = ActionButton(label, () => ChangeMode(mode), mode == value);
            if (mode != value) button.Style = StyleFor("SubtleButtonStyle");
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.CornerRadius = new CornerRadius(15);
            button.Padding = new Thickness(6, 3, 6, 3);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, mode == value ? $"{label}，当前模式" : $"切换到{label}模式");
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
            if (actual != mode) throw new InvalidOperationException("内核未应用所选出站模式，请刷新确认。");
        }
        finally { _changingMode = false; }
    }

    private static async Task<string> Probe(string group, string member)
    {
        var result = await Call("mihomo:group-member-delay-test", group, member, new { timeout = 10000 });
        long delay = result.Int("delay");
        return delay > 0 ? $"{delay} 毫秒" : "未测得有效延迟。";
    }

    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_switch is not null || _changingMode) return;
        var request = ++_refresh;
        var groups = await Core.PoliciesAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (request != _refresh) return;
        if (Core.IsStandalone)
        {
            var config = await Call("mihomo:get-config");
            cancellationToken.ThrowIfCancellationRequested();
            if (request != _refresh) return;
            ShowMode(config.Str("mode").ToLowerInvariant());
        }

        if (Core.IsStandalone && (Environment.TickCount64 >= _nextOrderRead ||
            !_groups.Select(g => g.Name).ToHashSet().SetEquals(groups.Select(g => g.Name))))
        {
            // The order is parsed from the profile document, not the controller.
            // Avoid reparsing a large subscription on every five-second poll.
            string[] names;
            try { names = LocalForms.Strings(await Call("profiles:get-active-group-order")); }
            catch (CoreException) { names = []; }
            cancellationToken.ThrowIfCancellationRequested();
            if (request != _refresh) return;
            _order.Clear();
            foreach (var name in names) _order.TryAdd(name, _order.Count);
            _nextOrderRead = Environment.TickCount64 + 60_000;
        }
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

    private void Render()
    {
        _rendering = true;
        try
        {
            var query = GroupSearch.Text.Trim();
            var groups = query.Length == 0 ? _groups : _groups.Where(g => Matches(g.Name, query)).ToArray();
            var group = groups.FirstOrDefault(g => g.Name == _preferredGroup) ?? groups.FirstOrDefault();
            _preferredGroup ??= group?.Name;
            bool sameGroup = _active?.Name == group?.Name && _active?.Type == group?.Type;
            if (!sameGroup)
            {
                ++_probe;
                SelectionError.IsOpen = false;
            }
            if (_pending is not null && (group is null || !sameGroup || !group.CanChoose ||
                _pending == group.Highlight || !group.Members.Contains(_pending))) _pending = null;
            _active = group;
            _groupIcon.Show(group?.Icon ?? "", group?.Name ?? "");
            GroupHeading.Text = $"策略组  {groups.Length}";
            ShowList(GroupList, groups.Select(g => g.Name).ToArray(), group?.Name);
            foreach (var tile in _tiles) DisplayTile(tile);
            EmptyGroups.Text = _groups.Length == 0 ? "暂无策略组" : "无匹配的策略组";
            EmptyGroups.Visibility = group is null ? Visibility.Visible : Visibility.Collapsed;

            var selectable = group?.CanChoose == true;
            var testable = Core.IsStandalone && group != null;
            MemberList.SelectionMode = selectable || testable ? ListViewSelectionMode.Single : ListViewSelectionMode.None;
            var search = MemberSearch.Text.Trim();
            var members = group?.Members ?? [];
            if (search.Length != 0) members = members.Where(m => Matches(m, search)).ToArray();
            ShowList(MemberList, members, selectable ? _pending ?? group?.Highlight :
                testable ? (sameGroup ? MemberList.SelectedItem as string : null) ?? group?.Current : null);
            MemberHeading.Text = group == null ? "节点" : $"{group.Name} · {members.Length} 个节点";
            ToolTipService.SetToolTip(MemberHeading, MemberHeading.Text);
            GroupType.Text = group == null ? "" : KindName(group.Type);
            CurrentMember.Text = group is null ? "" : string.IsNullOrEmpty(group.Current)
                ? "暂无当前节点" : $"当前使用  {group.Current}";
            FixedMember.Visibility = group is { CanPin: true } ? Visibility.Visible : Visibility.Collapsed;
            FixedMember.Text = group is { Fixed.Length: > 0 } ? $"固定节点  {group.Fixed}" : "未固定节点";
            ToolTipService.SetToolTip(FixedMember, FixedMember.Text);
            ToolTipService.SetToolTip(CurrentMember, CurrentMember.Text);
            EmptyMembers.Text = group is null ? "请选择策略组" :
                group.Members.Length == 0 ? "当前策略组没有节点" : "无匹配的节点";
            EmptyMembers.Visibility = members.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            ApplyButton.Visibility = selectable ? Visibility.Visible : Visibility.Collapsed;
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

    private void GroupChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_rendering) return;
        if (GroupList.SelectedItem is not string name) { Render(); return; }
        _preferredGroup = name;
        MemberSearch.Text = "";
        SelectionError.IsOpen = false;
        Render();
    }

    private void MemberChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_rendering || _active?.CanChoose != true) return;
        _pending = MemberList.SelectedItem as string;
        SelectionError.IsOpen = false;
        UpdateAction();
    }

    private void UpdateAction()
    {
        GroupSearch.IsEnabled = GroupList.IsEnabled = _switch is null;
        MemberSearch.IsEnabled = MemberList.IsEnabled = _switch is null && _active is not null;
        ApplyButton.Content = _switch != null ? "应用中…" : _active?.CanPin == true ? "固定节点" : "切换节点";
        ApplyButton.IsEnabled = _switch is null && _active is { CanChoose: true } &&
            MemberList.SelectedItem is string name && name != _active.Confirmed;
        SelectionHint.Text = _active is null ? "" : !_active.CanChoose ? "此策略组不支持手动切换" :
            _active.CanPin ? "固定节点不可用时，内核会自动选择其他可用节点。" :
            ApplyButton.IsEnabled ? $"已选  {MemberList.SelectedItem}" : "";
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
                updated = await Core.PinAsync(group.Name, member, operation.Token);
            else
            {
                await Core.SelectAsync(group.Name, member, operation.Token);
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
