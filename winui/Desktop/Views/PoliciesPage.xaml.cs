using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Client.Views;

public sealed partial class PoliciesPage : Page, IRefreshPage
{
    private PolicyGroup[] _groups = [];
    private readonly LocalIcon _groupIcon;
    private readonly Dictionary<string, int> _order = new(StringComparer.Ordinal);
    private long _nextOrderRead;
    private PolicyGroup? _active;
    private string? _preferredGroup;
    private string? _pending;
    private int _refresh;
    private bool _rendering;
    private CancellationTokenSource? _switch;

    public PoliciesPage()
    {
        InitializeComponent();
        _groupIcon = new(GroupIcon);
        if (Core.IsStandalone)
        {
            PolicyTools.Children.Add(Row(
                ActionButton("本地节点与策略组", () => { Ui.Navigate("/local-nodes"); return Task.CompletedTask; }, true),
                ActionButton("节点测速", async () =>
                {
                    if (_active is not { } group || MemberList.SelectedItem is not string member)
                        throw new InvalidOperationException("请先选择要测试的节点。");
                    var result = await Call("mihomo:group-member-delay-test", group.Name, member);
                    if (!IsLoaded || _active?.Name != group.Name) return;
                    long delay = result.Int("delay");
                    await Notice(member, delay > 0 ? $"{delay} 毫秒" : "未测得有效延迟。");
                }),
                ActionButton("整组测速", async () =>
                {
                    if (_active is not { } group) throw new InvalidOperationException("请先选择策略组。");
                    var result = await Call("mihomo:group-delay-test", group.Name);
                    string Describe(string name) => result.Int(name) is > 0 and var delay ? $"{delay} 毫秒" : "未测得";
                    await LocalForms.View(this, group.Name, string.Join("\n", group.Members.Select(name => $"{name}    {Describe(name)}")));
                }),
                ActionButton("代理集合", () => { Ui.Navigate("/providers"); return Task.CompletedTask; })));
        }
        Unloaded += (_, _) =>
        {
            ++_refresh;
            _groupIcon.Clear();
            var operation = _switch;
            _switch = null;
            operation?.Cancel();
        };
    }

    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_switch is not null) return;
        var request = ++_refresh;
        var groups = await Core.PoliciesAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (request != _refresh) return;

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
            if (_pending is not null && (group is null || group.Name != _active?.Name ||
                group.Type != "Selector" || _pending == group.Current || !group.Members.Contains(_pending)))
                _pending = null;
            bool sameGroup = _active?.Name == group?.Name;
            _active = group;
            _groupIcon.Show(group?.Icon ?? "", group?.Name ?? "");
            GroupHeading.Text = $"策略组  {groups.Length}";
            ShowList(GroupList, groups.Select(g => g.Name).ToArray(), group?.Name);
            EmptyGroups.Text = _groups.Length == 0 ? "暂无策略组" : "无匹配的策略组";
            EmptyGroups.Visibility = group is null ? Visibility.Visible : Visibility.Collapsed;

            var selectable = group?.Type == "Selector";
            var testable = Core.IsStandalone && group != null;
            MemberList.SelectionMode = selectable || testable ? ListViewSelectionMode.Single : ListViewSelectionMode.None;
            var search = MemberSearch.Text.Trim();
            var members = group?.Members ?? [];
            if (search.Length != 0) members = members.Where(m => Matches(m, search)).ToArray();
            ShowList(MemberList, members, selectable ? _pending ?? group?.Current :
                testable ? (sameGroup ? MemberList.SelectedItem as string : null) ?? group?.Current : null);
            MemberHeading.Text = $"节点  {members.Length}";
            GroupType.Text = group?.Type switch
            {
                "Selector" => "手动选择",
                "URLTest" => "自动测速",
                "Fallback" => "故障转移",
                "LoadBalance" => "负载均衡",
                "Relay" => "链式代理",
                _ => group?.Type ?? ""
            };
            CurrentMember.Text = group is null ? "" : string.IsNullOrEmpty(group.Current)
                ? "暂无当前节点" : $"当前使用  {group.Current}";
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
        if (_rendering || GroupList.SelectedItem is not string name) return;
        _preferredGroup = name;
        MemberSearch.Text = "";
        SelectionError.IsOpen = false;
        Render();
    }

    private void MemberChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_rendering || _active?.Type != "Selector") return;
        _pending = MemberList.SelectedItem as string;
        SelectionError.IsOpen = false;
        UpdateAction();
    }

    private void UpdateAction()
    {
        GroupSearch.IsEnabled = GroupList.IsEnabled = _switch is null;
        MemberSearch.IsEnabled = MemberList.IsEnabled = _switch is null && _active is not null;
        ApplyButton.Content = _switch is null ? "切换节点" : "切换中…";
        ApplyButton.IsEnabled = _switch is null && _active?.Type == "Selector" &&
            MemberList.SelectedItem is string name && name != _active.Current;
        SelectionHint.Text = _active is null ? "" : _active.Type != "Selector"
            ? "此策略组不支持手动切换" : ApplyButton.IsEnabled ? $"已选  {MemberList.SelectedItem}" : "";
    }

    private async void ApplyClicked(object sender, RoutedEventArgs e)
    {
        if (_switch is not null || _active is not { Type: "Selector" } group ||
            MemberList.SelectedItem is not string member || member == group.Current ||
            !group.Members.Contains(member)) return;

        // Invalidate any poll started before the change. SelectAsync verifies the
        // live selection with the core before returning.
        ++_refresh;
        using var operation = new CancellationTokenSource();
        _switch = operation;
        SelectionError.IsOpen = false;
        UpdateAction();
        try
        {
            await Core.SelectAsync(group.Name, member, operation.Token);
            if (operation.IsCancellationRequested) return;
            _groups[Array.IndexOf(_groups, group)] = group with { Current = member };
        }
        catch (Exception ex)
        {
            if (operation.IsCancellationRequested) return;
            SelectionError.Message = $"{group.Name} → {member}。{ex.Message}";
            SelectionError.IsOpen = true;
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
