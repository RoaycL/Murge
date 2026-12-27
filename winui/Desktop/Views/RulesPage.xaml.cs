using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Client.Views;

public sealed record InlineRule(JsonElement Source, bool CanMoveUp, bool CanMoveDown, Visibility Skipped)
{
    public string Line => Source.Str("rule");
    public bool Enabled => Source.Bool("enabled");
}

public sealed partial class RulesPage : Page, IRefreshPage
{
    private readonly SemaphoreSlim _reader = new(1, 1);
    private RuleRow[] _rows = [];
    private ObservableCollection<RuleRow> _visible = [];
    private int _revision;
    private int _sort;
    private bool _descending;
    private JsonElement _local;
    private long _nextLocalRead;
    private bool _changing;
    private long? _hits;

    public RulesPage()
    {
        InitializeComponent();
        Filter.TextChanged += (_, _) => ApplyFilter();
        if (Core.IsStandalone)
        {
            LocalHeading.Visibility = LocalCard.Visibility = Visibility.Visible;
            RuleList.SelectionMode = ListViewSelectionMode.Single;
            var order = new ComboBox { ItemsSource = new[] { "内核顺序", "类型", "内容", "策略", "命中次数" }, SelectedIndex = 0 };
            var direction = new Button { Content = "升序" };
            AutomationProperties.SetName(order, "规则排序方式");
            ToolTipService.SetToolTip(direction, "切换升序或降序，仅改变显示顺序");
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
            ToolTipService.SetToolTip(order, "排序仅改变显示，顺序列始终为实际匹配顺序。");
            var edit = new ContentControl { IsEnabled = false, Content = ActionButton("修改规则", async () =>
            {
                if (RuleList.SelectedItem is not RuleRow row) return;
                await LocalRulesPage.EditRuntime(this, row);
                _nextLocalRead = 0;
                if (IsLoaded) await RefreshAsync(default);
            }) };
            RuleList.SelectionChanged += (_, _) => edit.IsEnabled = RuleList.SelectedItem is RuleRow;
            RuleTools.Children.Add(Row(edit,
                ActionButton("规则集合", () => { Ui.Navigate("/providers"); return Task.CompletedTask; }), order, direction));
        }
    }

    private void ResizeSections(object sender, SizeChangedEventArgs args)
    {
        if (LocalCard == null || !Core.IsStandalone) return;
        bool compact = args.NewSize.Width < 560;
        Grid.SetColumnSpan(Filter, compact ? 2 : 1);
        Grid.SetRow(RuleTools, compact ? 1 : 0);
        Grid.SetColumn(RuleTools, compact ? 0 : 1);
        Grid.SetColumnSpan(RuleTools, compact ? 2 : 1);
        RuleTools.Margin = new Thickness(0, compact ? 6 : 0, 0, 0);
        LocalCard.MaxHeight = Math.Clamp(args.NewSize.Height * 0.36 - (compact ? 38 : 0), 68, 248);
    }

    private void ManageLocal(object sender, RoutedEventArgs args) => Ui.Navigate("/local-rules");

    private void DisplayLocal(JsonElement state, string? focus = null)
    {
        _local = state;
        _nextLocalRead = Environment.TickCount64 + 60_000;
        var skipped = LocalForms.Strings(state.Get("skippedRules")).ToHashSet();
        var settings = state.Get("settings");
        var edits = settings.Get("profileEdits").Get(state.Get("profile").Str("id")).Rows().Count();
        LocalDetails.Content = edits > 0 ? $"管理全部 · 订阅修改 {edits}" : "管理全部";
        var rules = settings.Get("rules").Rows().ToArray();
        var items = rules.Select((row, i) => new InlineRule(row, i > 0, i + 1 < rules.Length,
            row.Bool("enabled") && skipped.Contains(row.Str("id")) ? Visibility.Visible : Visibility.Collapsed)).ToArray();
        LocalEmpty.Visibility = items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        LocalList.Visibility = items.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (LocalList.ItemsSource is not InlineRule[] previous || !items.SequenceEqual(previous, InlineComparer.Instance))
            LocalList.ItemsSource = items;
        if (focus != null && items.FirstOrDefault(r => r.Source.Str("id") == focus) is { } item)
            LocalList.ScrollIntoView(item);
    }

    private sealed class InlineComparer : IEqualityComparer<InlineRule>
    {
        public static readonly InlineComparer Instance = new();
        public bool Equals(InlineRule? a, InlineRule? b) => a != null && b != null &&
            a.Source.Str("id") == b.Source.Str("id") && a.Line == b.Line && a.Enabled == b.Enabled && a.Skipped == b.Skipped;
        public int GetHashCode(InlineRule row) => row.Source.Str("id").GetHashCode();
    }

    private async void AddLocal(object sender, RoutedEventArgs args) => await ChangeLocal("edit", default);

    private async void LocalAction(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: InlineRule row, Tag: string action })
            await ChangeLocal(action, row.Source);
    }

    private async void LocalToggled(object sender, RoutedEventArgs args)
    {
        // Realizing or recycling a list item also sets IsOn from its one-way binding.
        if (sender is not ToggleSwitch { IsLoaded: true, DataContext: InlineRule row } toggle ||
            toggle.IsOn == row.Enabled || _changing) return;
        await ChangeLocal("toggle", row.Source);
        if (ReferenceEquals(toggle.DataContext, row) && toggle.IsOn != row.Enabled) toggle.IsOn = row.Enabled;
    }

    private async Task ChangeLocal(string action, JsonElement source)
    {
        if (_changing) return;
        _changing = true;
        ++_revision;
        LocalList.IsEnabled = LocalDetails.IsEnabled = LocalAdd.IsEnabled = false;
        try
        {
            JsonElement saved = default;
            void Capture(JsonElement snapshot) => saved = snapshot;
            if (action == "edit")
            {
                if (!await LocalRulesPage.WriteRule(this, source, _local, Capture)) return;
            }
            else
            {
                var warning = await LocalRulesPage.MutateRule(source, action, Capture);
                if (warning == null) return;
                await LocalStore.Feedback(warning);
            }
            if (!IsLoaded) return;
            // LocalStore already verified the saved document. Reuse that snapshot.
            if (saved.ValueKind != JsonValueKind.Object) saved = await Call("local:get-state");
            if (!IsLoaded) return;
            var focus = source.Str("id");
            if (focus.Length == 0) focus = saved.Get("settings").Get("rules").Rows().FirstOrDefault().Str("id");
            DisplayLocal(saved, focus);
            await RefreshAsync(default);
        }
        catch (Exception error)
        {
            _nextLocalRead = 0;
            if (IsLoaded) Ui.Window.Report(error);
        }
        finally
        {
            LocalList.IsEnabled = LocalDetails.IsEnabled = LocalAdd.IsEnabled = true;
            _changing = false;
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
            // The full local state includes subscription targets and nodes. Keep
            // the frequent hit-count poll independent from document parsing.
            if (Core.IsStandalone && Environment.TickCount64 >= _nextLocalRead && !_changing)
            {
                var state = await Call("local:get-state");
                if (cancellationToken.IsCancellationRequested || revision != _revision) return;
                DisplayLocal(state);
            }
            var rows = await Core.RulesAsync(cancellationToken);
            if (cancellationToken.IsCancellationRequested || revision != _revision) return;
            _rows = rows;
            _hits = rows.Any(r => r.Hits.HasValue) ? rows.Sum(r => r.Hits ?? 0) : null;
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
        MatchOrder.Text = _sort == 0 && !_descending ? "内核按顺序列从小到大匹配" : "仅改变显示顺序，内核仍按顺序列匹配";
        CountLabel.Text = query.Length == 0
            ? $"共 {_rows.Length:N0} 条规则" + (_hits.HasValue ? $" · 命中 {_hits:N0} 次" : "")
            : $"{matches.Length:N0} / {_rows.Length:N0} 条规则";
        EmptyState.Text = query.Length == 0 ? "内核当前没有加载规则" : "没有匹配的规则";
        EmptyState.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PageUnloaded(object sender, RoutedEventArgs args) => ++_revision;
}
