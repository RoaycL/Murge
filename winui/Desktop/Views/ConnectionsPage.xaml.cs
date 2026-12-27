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
    private ConnectionRow[] _rows = [];
    private CancellationTokenSource? _closing;
    private int _revision;

    public ConnectionsPage()
    {
        InitializeComponent();
        ConnectionList.ItemsSource = _visible;
        Filter.TextChanged += (_, _) => ApplyFilter();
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
            var rows = await Core.ConnectionsAsync(token);
            if (token.IsCancellationRequested || revision != _revision) return;
            _rows = rows;
            ApplyFilter();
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

        // Keep item identity and relative order even if the controller reorders a snapshot.
        // The ListView retains the selected connection and the scroll position.
        for (int i = _visible.Count - 1; i >= 0; --i)
        {
            var item = _visible[i];
            if (next.Remove(item.Id, out var row)) item.Update(row);
            else _visible.RemoveAt(i);
        }
        foreach (var row in next.Values) _visible.Add(new ConnectionItem(row));
        CountLabel.Text = query.Length == 0 ? $"{_visible.Count:N0} 个连接" : $"{_visible.Count:N0} / {_rows.Length:N0}";
        EmptyState.Text = query.Length == 0 ? "暂无活动连接" : "没有匹配的连接";
        EmptyState.Visibility = _visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        Details.DataContext = ConnectionList.SelectedItem;
        Details.Visibility = ConnectionList.SelectedItem is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void CollapseClicked(object sender, RoutedEventArgs args) => ConnectionList.SelectedItem = null;

    private async void CloseClicked(object sender, RoutedEventArgs args)
    {
        if (_closing is not null || ConnectionList.SelectedItem is not ConnectionItem item) return;
        using var request = new CancellationTokenSource();
        _closing = request;
        ++_revision;
        CloseConnection.IsEnabled = false;
        ActionError.IsOpen = false;
        bool closed = false;
        try
        {
            await Core.CloseAsync(item.Id, request.Token);
            if (request.IsCancellationRequested) return;
            closed = true;
            // CloseAsync has confirmed removal. Don't leave a stale target if the next read fails.
            _rows = _rows.Where(row => row.Id != item.Id).ToArray();
            ApplyFilter();
            await ReadAsync(request.Token);
        }
        catch (Exception error)
        {
            if (request.IsCancellationRequested) return;
            ActionError.Title = closed ? "连接已关闭，刷新列表失败" : "无法关闭连接";
            ActionError.Message = error.Message;
            ActionError.IsOpen = true;
        }
        finally
        {
            if (_closing == request)
            {
                _closing = null;
                CloseConnection.IsEnabled = true;
            }
        }
    }

    private void PageUnloaded(object sender, RoutedEventArgs args)
    {
        ++_revision;
        var request = _closing;
        _closing = null;
        request?.Cancel();
        CloseConnection.IsEnabled = true;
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
