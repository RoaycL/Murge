using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Client.Views;

public sealed partial class ConnectionsPage : Page, IRefreshPage
{
    private readonly ObservableCollection<ConnectionItem> _visible = [];
    private readonly SemaphoreSlim _reader = new(1, 1);
    private readonly LocalIcon _processIcon;
    private readonly ContentControl? _bulkClose;
    private ConnectionRow[] _rows = [];
    private CancellationTokenSource? _closing;
    private int _revision;
    private bool _history;
    private int _sort;

    public ConnectionsPage()
    {
        InitializeComponent();
        _processIcon = new(ProcessIcon);
        ConnectionList.ItemsSource = _visible;
        Filter.TextChanged += (_, _) => ApplyFilter();
        if (Core.IsStandalone)
        {
            AddRule.Content = Row(
                ActionButton("添加本地规则", async () =>
                {
                    if (ConnectionList.SelectedItem is ConnectionItem item)
                        await LocalRulesPage.FromConnection(this, item.Host);
                }),
                ActionButton("网络诊断", DiagnoseAsync));
            var mode = new ComboBox { ItemsSource = new[] { "活动连接", "已关闭（最近 500 条）" }, SelectedIndex = 0 };
            var sort = new ComboBox { ItemsSource = new[] { "默认顺序", "开始时间", "流量最多", "进程名称", "目标地址" }, SelectedIndex = 0 };
            var closeMany = ActionButton("关闭筛选结果", async () =>
            {
                var items = _visible.ToArray();
                if (_history || _closing != null || items.Length == 0) return;
                if (await Confirm("关闭连接", $"关闭当前列表中的 {items.Length} 个活动连接？"))
                    await CloseItemsAsync(items);
            });
            // The action button resets itself after a click. Keep availability on
            // its parent so an empty refreshed list stays disabled after closing.
            _bulkClose = new ContentControl { Content = closeMany, IsEnabled = false };
            mode.SelectionChanged += async (_, _) =>
            {
                bool history = _history = mode.SelectedIndex == 1;
                _bulkClose.Visibility = CloseConnection.Visibility = _history ? Visibility.Collapsed : Visibility.Visible;
                _rows = [];
                ApplyFilter();
                ActionError.IsOpen = false;
                try { await RefreshAsync(default); }
                catch (Exception error)
                {
                    if (!IsLoaded || history != _history) return;
                    ActionError.Title = "无法读取连接";
                    ActionError.Message = error.Message;
                    ActionError.IsOpen = true;
                }
            };
            sort.SelectionChanged += (_, _) => { _sort = sort.SelectedIndex; ApplyFilter(); };
            ConnectionTools.Content = Row(mode, sort, _bulkClose);
            ConnectionTools.Margin = new Thickness(0, 0, 0, 8);
        }
    }

    private async Task DiagnoseAsync()
    {
        if (ConnectionList.SelectedItem is not ConnectionItem item) return;
        static string Latency(JsonElement row, string key) =>
            row.Get(key).ValueKind == JsonValueKind.Number ? $"{row.Get(key)} 毫秒" : "未测得";
        static async Task<string> Probe(string title, Task<JsonElement> operation, Func<JsonElement, string> display)
        {
            try { return $"{title}    {display(await operation)}"; }
            catch (Exception error) { return $"{title}    {error.Message}"; }
        }
        var probes = new List<Task<string>>
        {
            Probe("网关", Call("mihomo:internet-latency"), result =>
                $"{Latency(result, "gatewayMs")}\nDNS    {Latency(result, "dnsMs")}\n默认节点    {result.Str("proxyNode")}  {Latency(result, "proxyMs")}"),
            Probe("直连", Call("mihomo:delay-test", "DIRECT", new { timeout = 5000 }), result => Latency(result, "delay")),
            Probe("TUN", Call("tun:get-status"), result => result.Str("phase") == "active" ? "已启用" : "未启用或未就绪"),
            Probe("系统代理", Call("system-proxy:get-status"), result => result.Str("phase") == "enabled" ? "已启用" : "未启用或未就绪")
        };
        if (Uri.CheckHostName(item.Host) == UriHostNameType.Dns)
            foreach (string type in new[] { "A", "AAAA" })
                probes.Add(Probe(type, Call("mihomo:dns-query", item.Host, type), result =>
                    string.Join("、", result.Get("Answer").Rows().Select(a => a.Str("data")).DefaultIfEmpty("没有应答"))));
        string text = string.Join("\n", await Task.WhenAll(probes));
        if (IsLoaded && ConnectionList.SelectedItem == item)
            await Notice($"网络诊断 · {item.Host}", $"{item.Rule}\n{item.Chain}\n\n{text}\n\n检测结果反映当前网络状态，不能还原建立连接时的网络环境。");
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
            var rows = _history ? await Core.ClosedConnectionsAsync(token) : await Core.ConnectionsAsync(token);
            if (token.IsCancellationRequested || revision != _revision) return;
            _rows = rows;
            ApplyFilter();
            ShowProcessIcon();
        }
        finally
        {
            _reader.Release();
        }
    }

    private void ApplyFilter()
    {
        var query = Filter.Text.Trim();
        bool Match(string? value) => value?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
        var next = new Dictionary<string, ConnectionRow>(StringComparer.Ordinal);
        foreach (var row in _rows)
        {
            if (query.Length == 0 || Match(row.Host) || Match(row.Address) || Match(row.Process)
                || Match(row.Network) || Match(row.Rule) || Match(row.Chain))
                next[row.Id] = row;
        }

        // Keep item identity so selections survive a snapshot or a filter change.
        var ordered = _sort switch
        {
            1 => next.Values.OrderByDescending(r => r.Start, StringComparer.Ordinal),
            2 => next.Values.OrderByDescending(r => r.Download + r.Upload),
            3 => next.Values.OrderBy(r => r.Process, StringComparer.OrdinalIgnoreCase),
            4 => next.Values.OrderBy(r => r.Host, StringComparer.OrdinalIgnoreCase),
            _ => null
        };
        var order = ordered?.ToArray() ?? (_history ? next.Values.ToArray() : null);
        for (int i = _visible.Count - 1; i >= 0; --i)
        {
            var item = _visible[i];
            if (next.Remove(item.Id, out var row)) item.Update(row);
            else _visible.RemoveAt(i);
        }
        foreach (var row in next.Values) _visible.Add(new ConnectionItem(row));
        if (order != null)
        {
            for (int index = 0; index < order.Length; index++)
            {
                if (_visible[index].Id == order[index].Id) continue;
                int position = index + 1;
                while (position < _visible.Count && _visible[position].Id != order[index].Id) position++;
                if (position < _visible.Count) _visible.Move(position, index);
            }
        }
        CountLabel.Text = query.Length == 0 ? $"{_visible.Count:N0} 个连接" : $"{_visible.Count:N0} / {_rows.Length:N0}";
        EmptyState.Text = query.Length != 0 ? "没有匹配的连接" : _history ? "暂无已关闭连接" : "暂无活动连接";
        EmptyState.Visibility = _visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_bulkClose != null) _bulkClose.IsEnabled = !_history && _visible.Count > 0;
    }

    private void SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        Details.DataContext = ConnectionList.SelectedItem;
        Details.Visibility = ConnectionList.SelectedItem is null ? Visibility.Collapsed : Visibility.Visible;
        ShowProcessIcon();
    }

    private void ShowProcessIcon()
    {
        string path = (ConnectionList.SelectedItem as ConnectionItem)?.ProcessPath ?? "";
        _processIcon.Show(path);
        ToolTipService.SetToolTip(ProcessIcon, path);
    }

    private void CollapseClicked(object sender, RoutedEventArgs args) => ConnectionList.SelectedItem = null;

    private async void CloseClicked(object sender, RoutedEventArgs args)
    {
        if (ConnectionList.SelectedItem is ConnectionItem item) await CloseItemsAsync(new[] { item });
    }

    private async Task CloseItemsAsync(ConnectionItem[] items)
    {
        if (_history || _closing is not null || !IsLoaded) return;
        using var request = new CancellationTokenSource();
        _closing = request;
        ++_revision;
        CloseConnection.IsEnabled = false;
        ConnectionTools.IsEnabled = false;
        ActionError.IsOpen = false;
        var closed = new HashSet<string>();
        var errors = new List<string>();
        try
        {
            foreach (var item in items)
            {
                if (request.IsCancellationRequested) return;
                try
                {
                    await Core.CloseAsync(item.Id, request.Token);
                    closed.Add(item.Id);
                }
                catch (Exception error) { errors.Add(error.Message); }
            }
            if (request.IsCancellationRequested) return;
            _rows = _rows.Where(row => !closed.Contains(row.Id)).ToArray();
            ApplyFilter();
            await ReadAsync(request.Token);
            if (!request.IsCancellationRequested && errors.Count > 0)
            {
                ActionError.Title = $"已关闭 {closed.Count} 个连接，{errors.Count} 个未能确认";
                ActionError.Message = errors[0];
                ActionError.IsOpen = true;
            }
        }
        catch (Exception error)
        {
            if (request.IsCancellationRequested) return;
            ActionError.Title = $"已确认关闭 {closed.Count} / {items.Length} 个连接，刷新列表失败";
            ActionError.Message = error.Message;
            ActionError.IsOpen = true;
        }
        finally
        {
            if (_closing == request)
            {
                _closing = null;
                CloseConnection.IsEnabled = true;
                ConnectionTools.IsEnabled = true;
            }
        }
    }

    private void PageUnloaded(object sender, RoutedEventArgs args)
    {
        ++_revision;
        _processIcon.Clear();
        var request = _closing;
        _closing = null;
        request?.Cancel();
        CloseConnection.IsEnabled = true;
        ConnectionTools.IsEnabled = true;
    }
}

public sealed partial class ConnectionItem : INotifyPropertyChanged
{
    private ConnectionRow _row;
    internal ConnectionItem(ConnectionRow row) => _row = row;
    private static string Display(string? value) => string.IsNullOrWhiteSpace(value) ? "—" : value;
    public string Id => _row.Id;
    public string Host => Display(_row.Host);
    public string Address => Display(_row.Address);
    public string Process => Display(_row.Process);
    internal string ProcessPath => _row.ProcessPath;
    public string Network => Display(_row.Network);
    public string ProcessInfo => $"{Process} · {Network}";
    public string Rule => Display(_row.Rule);
    public string Chain => Display(_row.Chain);
    public string Upload => $"↑ {Format.Bytes(_row.Upload)}";
    public string Download => $"↓ {Format.Bytes(_row.Download)}";
    public string Start => Display(_row.Start);

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Update(ConnectionRow row)
    {
        if (_row == row) return;
        _row = row;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }
}
