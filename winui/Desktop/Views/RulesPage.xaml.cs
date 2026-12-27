using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Client.Views;

public sealed partial class RulesPage : Page, IRefreshPage
{
    private readonly SemaphoreSlim _reader = new(1, 1);
    private RuleRow[] _rows = [];
    private ObservableCollection<RuleRow> _visible = [];
    private int _revision;

    public RulesPage()
    {
        InitializeComponent();
        Filter.TextChanged += (_, _) => ApplyFilter();
    }

    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int revision = ++_revision;
        await _reader.WaitAsync(cancellationToken);
        try
        {
            if (revision != _revision) return;
            var rows = await Core.RulesAsync(cancellationToken);
            if (cancellationToken.IsCancellationRequested || revision != _revision) return;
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
        var matches = query.Length == 0 ? _rows : _rows.Where(row =>
            Match(row.Type) || Match(row.Payload) || Match(row.Proxy)).ToArray();

        // Populate a large list in one step. A hit counter change should only
        // replace the affected row, without resetting the user's scroll position.
        if (_visible.Count != matches.Length)
        {
            _visible = new ObservableCollection<RuleRow>(matches);
            RuleList.ItemsSource = _visible;
        }
        else
        {
            for (int i = 0; i < matches.Length; i++)
                if (_visible[i] != matches[i]) _visible[i] = matches[i];
        }

        CountLabel.Text = query.Length == 0 ? $"{matches.Length:N0} 条规则" : $"{matches.Length:N0} / {_rows.Length:N0}";
        EmptyState.Text = query.Length == 0 ? "内核当前没有加载规则" : "没有匹配的规则";
        EmptyState.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PageUnloaded(object sender, RoutedEventArgs args) => ++_revision;
}
