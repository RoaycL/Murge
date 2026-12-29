using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace Client.Views;

public sealed partial class ConnectionsPage : Page, IRefreshPage
{
    private readonly ConnectionRows _visible = [];
    private readonly SemaphoreSlim _reader = new(1, 1);
    private readonly LocalIcon _processIcon;
    internal SplitView ConnectionDrawer => Drawer;
    internal Button? SaveRuleButton { get; private set; }
    private int _selection;
    private bool _rendering;
    private bool _saving;
    private ConnectionRow[] _rows = [];
    private CancellationTokenSource? _closing;
    private int _revision;
    private bool _history;
    private int _sort = 1;
    private ConnectionSnapshot? _live;
    private Action<IEnumerable<ConnectionRow>>? _observe;
    private readonly TextBlock _totals = new() { Style = StyleFor("ColumnLabel"), FontSize = Ui.Scale(12) };
    private readonly Button _topology;

    public ConnectionsPage()
    {
        InitializeComponent();
        Dismiss.Content = AppIcons.Create("PanelRightClose", 18);
        _topology = ActionButton(L("路由拓扑"), OpenTopology);
        _topology.IsEnabled = false;
        _topology.Padding = new Thickness(10, 2, 10, 2);
        _topology.MinHeight = 28;
        _topology.Background = null;
        _topology.BorderBrush = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"];
        _topology.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 5,
            Children = { AppIcons.Create("Network", 14), new TextBlock { Text = L("路由拓扑"), FontSize = Ui.Scale(11) } }
        };
        var header = Row(_topology, _totals);
        Loaded += (_, _) => Ui.Window.SetHeaderAccessory(header);
        PrepareDrawer(this, PageRoot, Drawer, Dismiss);
        ConnectionList.ItemContainerTransitions = new TransitionCollection();
        _processIcon = new(ProcessIcon);
        ConnectionList.ItemsSource = _visible;
        Filter.TextChanged += (_, _) => ApplyFilter();
        Order.ItemsSource = new[] { L("默认顺序"), L("开始时间"), L("流量最多"), L("进程名称"), L("目标地址") };
        Order.SelectedIndex = _sort;
        Order.SelectionChanged += (_, _) => { _sort = Order.SelectedIndex; ApplyFilter(); };
        Mode.SelectedItem = Active;
        SetTabColors();
        if (Core.IsStandalone)
        {
            var inspect = ActionButton(L("查看规则"), () =>
            {
                if (Details.DataContext is ConnectionItem item && item.Snapshot is { RuleType.Length: > 0 } row)
                    Ui.Window.Navigate("rules", RuleUsage.Query(row.RuleType, row.RulePayload));
                return Task.CompletedTask;
            });
            Details.DataContextChanged += (_, e) =>
                inspect.IsEnabled = e.NewValue is ConnectionItem { Snapshot.RuleType.Length: > 0 };
            Diagnose.Content = ActionRow(inspect, SheetAction(L("检查当前网络"), DiagnoseAsync));
            Mode.SelectionChanged += async (_, _) =>
            {
                if (Mode.SelectedItem == null || _history == (Mode.SelectedItem == Closed)) return;
                bool history = _history = Mode.SelectedItem == Closed;
                SetTabColors();
                BulkClose.Visibility = _history ? Visibility.Collapsed : Visibility.Visible;
                _rows = [];
                ApplyFilter();
                ActionError.IsOpen = false;
                try { await RefreshAsync(default); }
                catch (Exception error)
                {
                    if (!IsLoaded || history != _history) return;
                    ActionError.Title = L("无法读取连接");
                    ActionError.Message = error.Message;
                    ActionError.IsOpen = true;
                }
            };
        }
        else Closed.Visibility = Visibility.Collapsed;
        Drawer.PaneClosed += (_, _) =>
        {
            if (Drawer.IsPaneOpen) return;
            Drawer.Visibility = Visibility.Collapsed;
            SaveRuleButton = null;
            _observe = null;
            ++_selection;
            var selected = Details.DataContext as ConnectionItem;
            bool topology = TopologyScroll.Visibility == Visibility.Visible;
            TopologyPanel.Children.Clear();
            TopologyScroll.Visibility = Visibility.Collapsed;
            DetailScroll.Visibility = Visibility.Visible;
            ConnectionList.SelectedItem = null;
            Details.DataContext = null;
            AddRule.Content = null;
            _processIcon.Clear();
            if (!IsLoaded) return;
            if (topology) _topology.Focus(FocusState.Programmatic);
            else if (selected != null && ConnectionList.ContainerFromItem(selected) is ListViewItem row)
                row.Focus(FocusState.Programmatic);
            else if (_visible.Count > 0) ConnectionList.Focus(FocusState.Programmatic);
            else Filter.Focus(FocusState.Programmatic);
        };
    }

    private Task OpenTopology()
    {
        if (_live == null) return Task.CompletedTask;
        SheetTitle.Text = L("路由拓扑");
        SheetSubtitle.Visibility = DetailScroll.Visibility = Visibility.Collapsed;
        Drawer.Visibility = TopologyScroll.Visibility = Visibility.Visible;
        RenderTopology(_live.Rows);
        TopologyScroll.ChangeView(null, 0, null, true);
        Drawer.IsPaneOpen = true;
        return Task.CompletedTask;
    }

    // Like the connection list, this is derived from one controller snapshot.
    // Use raw hops: a policy name may itself contain the displayed arrow.
    internal static long AddBytes(long total, ConnectionRow row) =>
        row.Upload > long.MaxValue - total || row.Download > long.MaxValue - total - row.Upload
            ? long.MaxValue : total + row.Upload + row.Download;

    private void RenderTopology(ConnectionRow[] rows)
    {
        var children = TopologyPanel.Children;
        children.Clear();
        if (rows.Length == 0) { children.Add(Label(L("暂无活动连接"), true)); return; }
        int direct = 0, unknown = 0;
        var nodes = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (row.Hops is not { Length: > 0 } hops) { ++unknown; continue; }
            if (hops.Contains("DIRECT")) ++direct;
            foreach (var hop in hops) nodes[hop] = AddBytes(nodes.GetValueOrDefault(hop), row);
        }
        children.Add(Label(LF($"代理 {rows.Length - direct - unknown} · 直连 {direct} · 链路未知 {unknown}"), true));
        var paths = rows.GroupBy(c => string.Join("\0", c.Hops ?? []))
            .Select(g => (Row: g.First(), Bytes: g.Aggregate(0L, AddBytes), Count: g.Count()))
            .OrderByDescending(p => p.Bytes).Take(6);
        var routes = Stack();
        foreach (var path in paths)
        {
            var name = Label(path.Row.Chain.Length == 0 ? L("链路未知") : path.Row.Chain);
            name.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            var meta = Label(LF($"{path.Count} 个连接 · {Format.Bytes(path.Bytes)}"), true);
            meta.FontSize = Ui.Scale(11);
            routes.Children.Add(new StackPanel { Spacing = 2, Children = { name, meta } });
        }
        children.Add(Card(L("主要链路"), routes));
        if (nodes.Count == 0) return;
        var rankings = Stack();
        var maximum = Math.Max(1, nodes.Values.Max());
        foreach (var (name, bytes) in nodes.OrderByDescending(pair => pair.Value).Take(8))
        {
            var caption = Label($"{name}   ·   {Format.Bytes(bytes)}");
            caption.FontSize = Ui.Scale(12);
            var bar = new ProgressBar { Minimum = 0, Maximum = maximum, Value = bytes };
            rankings.Children.Add(new StackPanel { Spacing = 3, Children = { caption, bar } });
        }
        children.Add(Card(L("节点流量"), rankings));
    }

    private void SetTabColors()
    {
        var selected = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"];
        var muted = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        Active.Foreground = _history ? muted : selected;
        Closed.Foreground = _history ? selected : muted;
    }

    private static Button SheetAction(string title, Func<Task> action)
    {
        var button = ActionButton(title, action, true);
        button.MinHeight = 32;
        button.Padding = new Thickness(11, 6, 11, 6);
        return button;
    }

    private async void BulkClicked(object sender, RoutedEventArgs e)
    {
        var items = _visible.ToArray();
        if (_history || _closing != null || items.Length == 0) return;
        try
        {
            if (await Confirm(L("关闭连接"), LF($"关闭当前列表中的 {items.Length} 个活动连接？应用可能会自动重连。")))
                await CloseItemsAsync(items);
        }
        catch (Exception error) { if (IsLoaded) Ui.Window.Report(error, L("无法关闭连接")); }
    }

    private void IconLoaded(object sender, RoutedEventArgs e)
    {
        var grid = (Grid)sender;
        grid.Tag ??= new LocalIcon((Image)grid.Children[2], grid.Children[1]);
        ((LocalIcon)grid.Tag).Show((grid.DataContext as ConnectionItem)?.ProcessPath ?? "");
    }

    private void IconChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender.IsLoaded && sender.Tag is LocalIcon icon)
            icon.Show((args.NewValue as ConnectionItem)?.ProcessPath ?? "");
    }

    private void IconUnloaded(object sender, RoutedEventArgs e) => (((Grid)sender).Tag as LocalIcon)?.Clear();

    private async Task LoadRuleAsync(string host, int revision)
    {
        try
        {
            SaveRuleButton = null;
            AddRule.Content = Label(L("正在读取可用策略…"), true);
            var state = await Call("local:get-state");
            if (revision != _selection || !Drawer.IsPaneOpen) return;
            if (!RuleUsage.ValidField(host))
                throw new InvalidOperationException(L("这条连接没有可用的域名或 IP 地址。"));
            string normalized = host.Trim().TrimEnd('.');
            string type;
            if (IPAddress.TryParse(normalized, out var ip))
            {
                bool v6 = ip.AddressFamily == AddressFamily.InterNetworkV6;
                type = v6 ? "IP-CIDR6" : "IP-CIDR";
                normalized = $"{ip}/{(v6 ? 128 : 32)}";
            }
            else
            {
                if (Uri.CheckHostName(normalized) != UriHostNameType.Dns)
                    throw new InvalidOperationException(L("这条连接没有可用的域名或 IP 地址。"));
                normalized = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(normalized).ToLowerInvariant();
                type = "DOMAIN";
            }
            var scope = LocalForms.Choice("", type == "DOMAIN" ? new[] { L("仅此域名"), L("包含子域名") } : new[] { L("仅此 IP 地址") });
            var targets = LocalStore.Targets(state);
            if (targets.Length == 0) throw new InvalidOperationException(L("没有可用的出站策略。请检查当前配置，再重新打开连接详情。"));
            // Display a friendly caption without aliasing a user-defined group or changing the saved rule.
            string direct = targets.Contains(L("直连 · DIRECT")) ? "DIRECT" : L("直连 · DIRECT");
            var target = new ComboBox
            {
                ItemsSource = targets.Select(t => t == "DIRECT" ? direct : t).ToArray(),
                SelectedIndex = Math.Max(0, Array.IndexOf(targets, "DIRECT")),
                PlaceholderText = L("请选择策略")
            };
            var preview = Label("");
            preview.FontFamily = new FontFamily("Consolas");
            preview.FontSize = 12;
            var message = new InfoBar { IsClosable = false };
            string profile = state.Get("profile").Str("id");
            var destination = LocalForms.Choice("", profile.Length == 0 ? [L("全局本地规则")] : [L("全局本地规则"), L("仅当前配置")]);
            destination.Header = null;
            destination.FontSize = 13;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(destination, L("作用范围"));
            var note = new TextBlock { Style = (Style)Resources["SheetCaption"] };
            var followup = Stack();
            JsonElement existingRule = default;
            var edit = ActionButton(L("编辑已有规则"), async () =>
            {
                if (_saving || revision != _selection || !Drawer.IsPaneOpen) return;
                if (existingRule.Str("kind") == "override")
                    await OverridesPage.EditById(this, existingRule.Str("id"), profile, profileOnly: true);
                else if (!await LocalRulesPage.WriteRule(this, existingRule)) return;
                if (revision == _selection && Drawer.IsPaneOpen) await LoadRuleAsync(host, ++_selection);
            });
            edit.FontSize = 11;
            edit.MinHeight = 22;
            edit.Padding = new Thickness(6, 0, 6, 0);
            string RuleType() => scope.SelectedIndex == 1 ? "DOMAIN-SUFFIX" : type;
            string Rule() => target.SelectedIndex < 0 ? L("请选择出站策略") :
                $"{RuleType()},{normalized},{targets[target.SelectedIndex]}{(type == "DOMAIN" ? "" : ",no-resolve")}";
            void RefreshExisting()
            {
                existingRule = RuleUsage.Existing(state, RuleType(), normalized, destination.SelectedIndex == 1);
                edit.Visibility = existingRule.ValueKind == JsonValueKind.Object ? Visibility.Visible : Visibility.Collapsed;
                edit.Content = existingRule.Str("kind") == "override" ? L("编辑已有覆写") : L("编辑已有规则");
                ToolTipService.SetToolTip(edit, existingRule.Str("rule"));
            }
            void RefreshPreview()
            {
                _observe = null;
                followup.Children.Clear();
                RefreshExisting();
                note.Text = RuleUsage.Preview(state, type == "DOMAIN" ? normalized : host, destination.SelectedIndex == 1);
                preview.Text = Rule();
                ToolTipService.SetToolTip(target, target.SelectedItem);
                message.IsOpen = false;
            }
            scope.SelectionChanged += (_, _) => RefreshPreview();
            target.SelectionChanged += (_, _) => RefreshPreview();
            destination.SelectionChanged += (_, _) => RefreshPreview();
            RefreshPreview();
            Grid Field(string title, ComboBox input)
            {
                var grid = new Grid { ColumnSpacing = 10 };
                grid.ColumnDefinitions.Add(new ColumnDefinition());
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(132) });
                grid.Children.Add(new TextBlock { Text = title, FontSize = 13, VerticalAlignment = VerticalAlignment.Center,
                    TextWrapping = TextWrapping.Wrap });
                input.Header = null;
                input.FontSize = 13;
                input.HorizontalAlignment = HorizontalAlignment.Stretch;
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(input, title);
                Grid.SetColumn(input, 1);
                grid.Children.Add(input);
                return grid;
            }
            var save = SheetAction(L("保存规则"), async () =>
            {
                if (revision != _selection || !Drawer.IsPaneOpen) return;
                if (_saving)
                {
                    message.Severity = InfoBarSeverity.Informational;
                    message.Message = L("上一条规则还在保存，请稍后重试。");
                    message.IsOpen = true;
                    return;
                }
                string line = Rule();
                bool profileOnly = destination.SelectedIndex == 1;
                // Never close a new arrival, a hidden row, or a sibling domain.
                var existing = _visible.Where(item => !item.IsClosed && item.Host.Equals(host, StringComparison.OrdinalIgnoreCase)).ToArray();
                _observe = null;
                followup.Children.Clear();
                _saving = true;
                edit.IsEnabled = destination.IsEnabled = scope.IsEnabled = target.IsEnabled = false;
                message.IsOpen = false;
                try
                {
                    if (target.SelectedIndex < 0 || !RuleUsage.ValidField(targets[target.SelectedIndex]))
                        throw new InvalidOperationException(L("请选择出站策略。"));
                    string policy = targets[target.SelectedIndex];
                    if (!profileOnly && policy is not ("DIRECT" or "REJECT" or "REJECT-DROP" or "PASS" or "COMPATIBLE" or "GLOBAL"))
                    {
                        var missing = LocalForms.Strings(await Call("local:missing-rule-target", policy));
                        if (revision != _selection || !Drawer.IsPaneOpen) return;
                        if (missing.Length > 0 && !await Confirm(L("部分配置将跳过此规则"),
                            LF($"以下配置缺少策略「{policy}」，可以改为仅当前配置。仍要全局保存吗？\n{string.Join("、", missing)}"))) return;
                        if (revision != _selection || !Drawer.IsPaneOpen) return;
                    }
                    JsonElement saved = default;
                    string? overrideId = null;
                    string warning;
                    if (profileOnly) (overrideId, warning) = await LocalRulesPage.SaveProfileRule(profile, line);
                    else warning = await LocalRulesPage.SaveLine(default, line, snapshot => saved = snapshot);
                    if (warning.Length > 0)
                    {
                        message.Severity = InfoBarSeverity.Warning;
                        message.Message = warning;
                    }
                    else
                    {
                        string result;
                        RuleRow? observed = null;
                        try
                        {
                            if (overrideId != null) saved = await Call("local:get-state");
                            if (revision != _selection || !Drawer.IsPaneOpen) return;
                            if (saved.Get("profile").Str("id") == profile)
                            {
                                state = saved;
                                RefreshExisting();
                            }
                            result = await LocalRulesPage.CheckRuntime(line, saved, overrideId, row => observed = row);
                        }
                        catch (Exception error) { result = LF($"尚未确认内核是否加载。{error.Message}"); }
                        if (revision != _selection || !Drawer.IsPaneOpen) return;
                        message.Severity = InfoBarSeverity.Informational;
                        message.Message = profileOnly ? LF($"当前配置覆写已保存。{result}") :
                            LF($"本地规则已保存。{result} 可在“规则 → 本地与覆写规则”调整顺序。");
                        if (observed != null) WatchRule(observed, host, existing, revision, followup);
                    }
                }
                catch (Exception error)
                {
                    message.Severity = InfoBarSeverity.Error;
                    message.Message = error.Message;
                }
                finally
                {
                    _saving = false;
                    edit.IsEnabled = destination.IsEnabled = scope.IsEnabled = target.IsEnabled = true;
                }
                if (revision != _selection || !Drawer.IsPaneOpen) return;
                message.IsOpen = true;
                message.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = Ui.Window.MotionEnabled });
            });
            SaveRuleButton = save;
            var heading = new TextBlock
            {
                Text = type == "DOMAIN" ? L("为此域名创建分流规则") : L("为此 IP 地址创建分流规则"),
                FontWeight = Microsoft.UI.Text.FontWeights.Bold, FontSize = 16, TextWrapping = TextWrapping.Wrap
            };
            var caption = Label(L("保存前预览"), true);
            caption.FontSize = 11;
            var code = new Border
            {
                Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
                Padding = new Thickness(9), CornerRadius = new CornerRadius(7),
                Child = new StackPanel { Spacing = 4, Children = { Dashboard.Line(caption, edit), preview } }
            };
            AddRule.Content = new Border
            {
                Style = (Style)Resources["SheetCard"],
                Child = Stack(heading, note, Field(L("匹配范围"), scope), Field(L("出站策略"), target),
                    code, new StackPanel { Children = { Dashboard.Line(destination, save), message, followup } })
            };
        }
        catch (Exception error)
        {
            if (revision == _selection && Drawer.IsPaneOpen)
                AddRule.Content = Card(L("添加本地规则"), Label(error.Message));
        }
    }

    private void WatchRule(RuleRow rule, string host, ConnectionItem[] existing, int revision, StackPanel followup)
    {
        var since = DateTimeOffset.UtcNow;
        var status = Label(L("等待同一目标的新连接。请重新访问以核对命中。"), true);
        followup.Children.Add(status);
        _observe = rows =>
        {
            if (revision != _selection) return;
            var latest = rows.Where(row => RuleUsage.NewTarget(row, host, since)).MaxBy(StartedAt);
            if (latest == null) return;
            since = StartedAt(latest);
            if (RuleUsage.Observed(rule, latest))
            {
                status.Text = LF($"已观察到新连接命中 {latest.Rule} → {latest.Chain}");
                _observe = null;
            }
            else status.Text = LF($"新连接未确认命中此规则。实际记录为 {latest.Rule} → {latest.Chain}");
        };
        if (existing.Length == 0) return;
        var close = ActionButton(L("关闭此目标的旧连接"), async () =>
        {
            if (revision != _selection || !Drawer.IsPaneOpen || _closing != null || _history) return;
            if (!await Confirm(L("关闭连接"), LF($"仅关闭保存前列表中访问 {host} 的 {existing.Length} 条连接？新连接和其他目标将保留。"))) return;
            if (revision != _selection || !Drawer.IsPaneOpen) return;
            await CloseItemsAsync(existing);
            if (revision != _selection || !Drawer.IsPaneOpen) return;
            if (ActionError.IsOpen) await Notice(ActionError.Title, ActionError.Message);
            else if (followup.Children.Count > 1) followup.Children.RemoveAt(1);
        });
        followup.Children.Add(ActionRow(close));
    }

    private async Task DiagnoseAsync()
    {
        if (Details.DataContext is not ConnectionItem item) return;
        static string Latency(JsonElement row, string key) =>
            row.Get(key).ValueKind == JsonValueKind.Number ? LF($"{row.Get(key)} 毫秒") : L("未测得");
        static async Task<string> Probe(string title, Task<JsonElement> operation, Func<JsonElement, string> display)
        {
            try { return $"{title}    {display(await operation)}"; }
            catch (Exception error) { return $"{title}    {error.Message}"; }
        }
        var probes = new List<Task<string>>
        {
            Probe(L("网关"), Call("mihomo:internet-latency"), result =>
                LF($"{Latency(result, "gatewayMs")}\nDNS    {Latency(result, "dnsMs")}\n默认节点    {result.Str("proxyNode")}  {Latency(result, "proxyMs")}")),
            Probe(L("直连"), Call("mihomo:delay-test", "DIRECT", new { timeout = 5000 }), result => Latency(result, "delay")),
            Probe("TUN", Call("tun:get-status"), result => result.Str("phase") == "active" ? L("已启用") : L("未启用或未就绪")),
            Probe(L("系统代理"), Call("system-proxy:get-status"), result => result.Str("phase") == "enabled" ? L("已启用") : L("未启用或未就绪"))
        };
        if (Uri.CheckHostName(item.Host) == UriHostNameType.Dns)
            foreach (string type in new[] { "A", "AAAA" })
                probes.Add(Probe(type, Call("mihomo:dns-query", item.Host, type), result =>
                    string.Join("、", result.Get("Answer").Rows().Select(a => a.Str("data")).DefaultIfEmpty(L("没有应答")))));
        string text = string.Join("\n", await Task.WhenAll(probes));
        if (IsLoaded && Drawer.IsPaneOpen && Details.DataContext == item)
            await Notice(L("网络诊断"), LF($"{item.Host}\n{item.Rule}\n{item.Chain}\n\n{text}\n\n检测结果反映当前网络状态，不能还原建立连接时的网络环境。"));
    }

    public Task RefreshAsync(CancellationToken cancellationToken) =>
        _closing is null ? ReadAsync(cancellationToken) : Task.CompletedTask;

    private async Task ReadAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int revision = ++_revision;
        await _reader.WaitAsync(token);
        try
        {
            if (revision != _revision) return;
            bool history = _history;
            ConnectionSnapshot? live = null;
            async Task<ConnectionRow[]?> Read(bool closed)
            {
                if (closed && !Core.IsStandalone) return null;
                try
                {
                    if (closed) return await Core.ClosedConnectionsAsync(token);
                    live = await Core.ConnectionSnapshotAsync(token);
                    return live.Rows;
                }
                catch (CoreException) when (closed != history) { return null; }
            }
            var snapshots = await Task.WhenAll(Read(false), Read(true));
            if (token.IsCancellationRequested || revision != _revision) return;
            _live = live;
            if (live != null && Drawer.IsPaneOpen) _observe?.Invoke(live.Rows.Concat(snapshots[1] ?? []));
            _topology.IsEnabled = live != null;
            _totals.Text = live == null ? "—" : $"↑ {Format.Bytes(live.Upload)}    ↓ {Format.Bytes(live.Download)}";
            if (Drawer.IsPaneOpen && TopologyScroll.Visibility == Visibility.Visible)
            {
                if (live != null) RenderTopology(live.Rows);
                else Drawer.IsPaneOpen = false;
            }
            _rows = snapshots[history ? 1 : 0]!;
            Active.Text = LF($"活动中   {snapshots[0]?.Length.ToString("N0") ?? "—"}");
            Closed.Text = LF($"已关闭   {snapshots[1]?.Length.ToString("N0") ?? "—"}");
            ApplyFilter();
            ShowProcessIcon();
        }
        finally
        {
            _reader.Release();
        }
    }

    // RFC 3339 timestamps can carry different offsets and fractional precision.
    internal static DateTimeOffset StartedAt(ConnectionRow row) =>
        DateTimeOffset.TryParse(row.Start, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var start) ? start : DateTimeOffset.MinValue;

    internal void SetFilter(string value) => Filter.Text = value;

    private async void FilterClicked(object sender, RoutedEventArgs args)
    {
        try { await ConnectionQuery.EditAsync(this, Filter); }
        catch (Exception error) { if (IsLoaded) Ui.Window.Report(error); }
    }

    private void ApplyFilter()
    {
        var query = Filter.Text.Trim();
        var matches = query.Length == 0 ? _rows : _rows.Where(ConnectionQuery.Parse(query)).ToArray();
        _rendering = true;
        try
        {
            _visible.Apply(matches, _sort, _history, _closing == null);
            if (Drawer.IsPaneOpen && Details.DataContext is ConnectionItem selected)
            {
                var live = _visible.FirstOrDefault(item => item.Key == selected.Key);
                if (live == null)
                {
                    // Keep the drawer and its draft available when the connection ends.
                    if (!_rows.Any(row => (row.Id, row.Start) == selected.Key)) selected.MarkClosed();
                }
                else if (ConnectionList.SelectedItem != live || Details.DataContext != live)
                {
                    ConnectionList.SelectedItem = live;
                    Details.DataContext = live;
                }
            }
        }
        finally { _rendering = false; }
        CountLabel.Text = query.Length == 0 ? "" : LF($"匹配 {_visible.Count:N0} / {_rows.Length:N0}");
        EmptyState.Text = query.Length != 0 ? L("没有匹配的连接") : _history ? L("暂无已关闭连接") : L("暂无活动连接");
        EmptyHint.Text = query.Length != 0 ? L("请调整筛选条件。") : _history ? L("这里保留最近关闭的 500 条连接。") : L("应用产生网络请求后，连接会实时显示在这里。");
        Empty.Visibility = _visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        BulkClose.IsEnabled = !_history && _visible.Count > 0 && _closing == null;
        CloseLabel.Text = _closing != null ? L("关闭中…") : query.Length == 0 ? L("关闭全部") : L("关闭筛选结果");
    }

    private void SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        foreach (var previous in args.RemovedItems.OfType<ConnectionItem>()) previous.SetSelected(false);
        foreach (var current in args.AddedItems.OfType<ConnectionItem>()) current.SetSelected(true);
        if (_rendering || ConnectionList.SelectedItem is not ConnectionItem item) return;
        _observe = null;
        SheetTitle.Text = L("连接详情");
        SheetSubtitle.Visibility = DetailScroll.Visibility = Visibility.Visible;
        TopologyScroll.Visibility = Visibility.Collapsed;
        Details.DataContext = item;
        Drawer.Visibility = Visibility.Visible;
        Drawer.IsPaneOpen = true;
        DetailScroll.ChangeView(null, 0, null, true);
        DetailError.IsOpen = false;
        ShowProcessIcon();
        if (Core.IsStandalone) _ = LoadRuleAsync(item.Host, ++_selection);
    }

    private void ShowProcessIcon()
    {
        string path = (Details.DataContext as ConnectionItem)?.ProcessPath ?? "";
        _processIcon.Show(path);
        ToolTipService.SetToolTip(ProcessIcon, path);
    }

    private void CollapseClicked(object sender, RoutedEventArgs args) => Drawer.IsPaneOpen = false;

    private async void CloseClicked(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: ConnectionItem item } && !item.IsClosed)
        {
            await CloseItemsAsync(new[] { item });
            if (Drawer.IsPaneOpen && Details.DataContext == item)
            {
                if (item.IsClosed) Drawer.IsPaneOpen = false;
                else if (ActionError.IsOpen)
                {
                    DetailError.Message = ActionError.Message;
                    DetailError.IsOpen = true;
                    DetailError.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = Ui.Window.MotionEnabled });
                }
            }
        }
    }

    private async Task CloseItemsAsync(ConnectionItem[] items)
    {
        if (_history || _closing is not null || !IsLoaded) return;
        using var request = new CancellationTokenSource();
        _closing = request;
        foreach (var item in _visible) item.CanClose = false;
        ++_revision;
        CloseConnection.IsEnabled = false;
        Mode.IsEnabled = BulkClose.IsEnabled = false;
        CloseLabel.Text = L("关闭中…");
        ActionError.IsOpen = false;
        int closed = 0;
        string? firstError = null;
        try
        {
            // Re-read after confirmation. A new connection can reuse the old ID.
            var current = (await Core.ConnectionsAsync(request.Token))
                .Select(row => (row.Id, row.Start)).ToHashSet();
            var targets = items.Where(item => current.Contains(item.Key)).ToArray();
            foreach (var item in targets)
                if (!Guid.TryParseExact(item.Id, "D", out var id) || id.ToString() != item.Id)
                    throw new InvalidOperationException(L("连接标识无效，请刷新连接列表。"));
            foreach (var batch in targets.Chunk(4))
            {
                request.Token.ThrowIfCancellationRequested();
                try
                {
                    if (Core.IsStandalone)
                        await Task.WhenAll(batch.Select(item => Call("mihomo:close-connection", item.Id)));
                    else
                        await Task.WhenAll(batch.Select(item => Core.CloseAsync(item.Id, request.Token)));
                }
                catch (Exception error) { firstError ??= error.Message; }
            }

            // Confirm the entire batch in one snapshot, even after a partial failure.
            // Do not optimistically delete rows on a 204 response.
            await ReadAsync(request.Token);
            if (request.IsCancellationRequested) return;
            var remaining = _rows.Select(row => (row.Id, row.Start)).ToHashSet();
            closed = items.Count(item => !remaining.Contains(item.Key));
            if (closed != items.Length)
            {
                ActionError.Title = LF($"已关闭 {closed} 个连接，{items.Length - closed} 个未能确认");
                ActionError.Message = firstError ?? L("连接仍然存在，请稍后刷新。");
                ActionError.IsOpen = true;
            }
        }
        catch (Exception error)
        {
            if (request.IsCancellationRequested) return;
            ActionError.Title = LF($"已确认关闭 {closed} / {items.Length} 个连接，刷新列表失败");
            ActionError.Message = error.Message;
            ActionError.IsOpen = true;
        }
        finally
        {
            if (_closing == request)
            {
                _closing = null;
                foreach (var item in _visible) item.CanClose = true;
                CloseConnection.IsEnabled = true;
                Mode.IsEnabled = true;
                BulkClose.IsEnabled = !_history && _visible.Count > 0;
                CloseLabel.Text = Filter.Text.Trim().Length == 0 ? L("关闭全部") : L("关闭筛选结果");
            }
        }
    }

    private void PageUnloaded(object sender, RoutedEventArgs args)
    {
        ++_revision;
        _observe = null;
        _processIcon.Clear();
        var request = _closing;
        _closing = null;
        request?.Cancel();
        CloseConnection.IsEnabled = true;
        ++_selection;
        Mode.IsEnabled = true;
    }
}

public sealed partial class ConnectionItem : INotifyPropertyChanged
{
    private ConnectionRow _row;
    internal ConnectionRow Snapshot => _row;
    internal ConnectionItem(ConnectionRow row, bool closed)
    {
        _row = row;
        IsClosed = closed;
    }
    public bool IsClosed { get; private set; }
    public string Status => IsClosed ? L("已关闭") : L("活动中");
    public Visibility CloseVisibility => IsClosed ? Visibility.Collapsed : Visibility.Visible;
    internal void MarkClosed()
    {
        if (IsClosed) return;
        IsClosed = true;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }
    private static string Display(string? value) => string.IsNullOrWhiteSpace(value) ? "—" : value;
    internal (string Id, string Start) Key => (_row.Id, _row.Start);
    public string Id => _row.Id;
    public string Host => Display(_row.Host);
    public string Address => Display(_row.Address);
    public string Process => string.IsNullOrWhiteSpace(_row.Process) ? L("未知进程") : _row.Process;
    public string Identity => $"{Process}  →  {Host}";
    public string Subtitle => $"{Process} · {Host}";
    public Visibility SelectionVisibility { get; private set; } = Visibility.Collapsed;

    internal void SetSelected(bool selected)
    {
        SelectionVisibility = selected ? Visibility.Visible : Visibility.Collapsed;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectionVisibility)));
    }

    public string CloseDescription => LF($"关闭连接，{Identity}");
    private bool _canClose = true;
    public bool CanClose
    {
        get => _canClose && !IsClosed;
        internal set
        {
            if (_canClose == value) return;
            _canClose = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanClose)));
        }
    }
    internal string ProcessPath => _row.ProcessPath;
    public string Network => Display(_row.Network);
    public string ProcessInfo => $"{Process} · {Network}";
    public string Rule => Display(_row.Rule);
    public string Chain => Display(_row.Chain);
    public string Upload => $"↑ {Format.Bytes(_row.Upload)}";
    public string Download => $"↓ {Format.Bytes(_row.Download)}";
    public string Traffic => $"{Upload}   {Download}";
    public string Start => DateTimeOffset.TryParse(_row.Start, out var date) ? date.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff") : Display(_row.Start);
    public string Elapsed
    {
        get
        {
            if (!DateTimeOffset.TryParse(_row.Start, out var start)) return "";
            if (IsClosed) return start.ToLocalTime().ToString("MM-dd HH:mm");
            var age = DateTimeOffset.Now - start;
            return age.TotalHours >= 1 ? LF($"{(int)age.TotalHours} 小时前") :
                age.TotalMinutes >= 1 ? LF($"{(int)age.TotalMinutes} 分钟前") : LF($"{Math.Max(1, age.Seconds)} 秒前");
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Update(ConnectionRow row)
    {
        // Hops are allocated anew on each read. The list only displays Chain.
        if (_row == row || (_row.Hops != row.Hops && (_row with { Hops = row.Hops }) == row))
        {
            if (!IsClosed) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Elapsed)));
            return;
        }
        _row = row;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }
}
