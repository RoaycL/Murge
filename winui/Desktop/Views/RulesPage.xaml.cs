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
    private int _sort;
    private bool _descending;

    public RulesPage()
    {
        InitializeComponent();
        Filter.TextChanged += (_, _) => ApplyFilter();
        if (Core.IsStandalone)
        {
            RuleList.SelectionMode = ListViewSelectionMode.Single;
            var order = new ComboBox { ItemsSource = new[] { "内核顺序", "类型", "内容", "策略", "命中次数" }, SelectedIndex = 0 };
            var direction = new Button { Content = "升序" };
            order.SelectionChanged += (_, _) =>
            {
                _sort = order.SelectedIndex;
                _descending = _sort == 4;
                direction.Content = _descending ? "降序" : "升序";
                ApplyFilter();
            };
            direction.Click += (_, _) =>
            {
                _descending = !_descending;
                direction.Content = _descending ? "降序" : "升序";
                ApplyFilter();
            };
            RuleTools.Children.Add(Row(
                ActionButton("本地规则", () => { Ui.Navigate("/local-rules"); return Task.CompletedTask; }, true),
                ActionButton("修改规则", async () =>
                {
                    if (RuleList.SelectedItem is not RuleRow row)
                        throw new InvalidOperationException("请先在列表中选择规则。");
                    await LocalRulesPage.EditRuntime(this, row);
                    if (IsLoaded) await RefreshAsync(default);
                }),
                ActionButton("规则集合", () => { Ui.Navigate("/providers"); return Task.CompletedTask; }), order, direction));
        }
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
        var selected = RuleList.SelectedItem as RuleRow;
        var query = Filter.Text.Trim();
        bool Match(string? value) => value?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
        var matches = query.Length == 0 ? _rows : _rows.Where(row =>
            Match(row.Type) || Match(row.Payload) || Match(row.Proxy)).ToArray();
        RuleRow[] Ordered<T>(Func<RuleRow, T> key) =>
            (_descending ? matches.OrderByDescending(key) : matches.OrderBy(key)).ToArray();
        matches = _sort switch
        {
            1 => Ordered(r => r.Type),
            2 => Ordered(r => r.Payload),
            3 => Ordered(r => r.Proxy),
            4 => Ordered(r => r.Hits ?? -1),
            _ => _descending ? matches.AsEnumerable().Reverse().ToArray() : matches
        };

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

        if (selected != null)
            RuleList.SelectedIndex = Array.FindIndex(matches, r => r.Index == selected.Index &&
                r.Type == selected.Type && r.Payload == selected.Payload && r.Proxy == selected.Proxy);
        CountLabel.Text = query.Length == 0 ? $"{matches.Length:N0} 条规则" : $"{matches.Length:N0} / {_rows.Length:N0}";
        EmptyState.Text = query.Length == 0 ? "内核当前没有加载规则" : "没有匹配的规则";
        EmptyState.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PageUnloaded(object sender, RoutedEventArgs args) => ++_revision;
}
