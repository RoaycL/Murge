using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Origin = Client.Views.LocalRulesPage.Origin;

namespace Client.Views;

public sealed record InlineRule(JsonElement Source, bool CanMoveUp, bool CanMoveDown, Visibility Skipped)
{
    public string Line => Source.Str("rule");
    public bool Enabled => Source.Bool("enabled");
    public double LineOpacity => Enabled ? 1 : 0.5;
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

    private readonly TextBox Filter = new()
    {
        Width = 245, MinHeight = 28, CornerRadius = new CornerRadius(13),
        Padding = new Thickness(12, 3, 10, 4), PlaceholderText = "搜索规则", FontSize = 13,
        IsSpellCheckEnabled = false
    };
    private readonly HashSet<Button> _actions = [];
    private LocalRulesPage.RuntimeSources? _sources;
    private bool _editing;
    private static readonly string[] Columns = ["ID", "类型", "值", "策略", "使用计数"];
    private readonly SolidColorBrush _localTint = new(Windows.UI.Color.FromArgb(36, 21, 135, 248));
    private readonly SolidColorBrush _editedTint = new(Windows.UI.Color.FromArgb(255, 231, 154, 53));

    public RulesPage()
    {
        InitializeComponent();
        AutomationProperties.SetName(Filter, "搜索规则");
        Loaded += (_, _) =>
        {
            Ui.Window.SetHeaderAccessory(Filter);
            Ui.Window.AppearanceChanged += RefreshActions;
            RefreshActions();
        };
        Filter.TextChanged += (_, _) => ApplyFilter();
        if (Core.IsStandalone)
        {
            LocalHeading.Visibility = LocalCard.Visibility = Visibility.Visible;
            RuleList.SelectionMode = ListViewSelectionMode.Single;
        }
        else LocalDetails.Visibility = Providers.Visibility = Visibility.Collapsed;
    }

    private void ResizeSections(object sender, SizeChangedEventArgs args)
    {
        if (LocalCard == null) return;
        var height = args.NewSize.Height;
        LocalHeading.Margin = new Thickness(0, height >= 550 ? 42 : 0, 0, 0);
        Counters.Margin = new Thickness(0, Core.IsStandalone && height >= 480 ? 16 : 0, 0, 0);
        LocalCard.MaxHeight = Math.Clamp(height * 0.38, 56, 248);
        Filter.Width = Math.Clamp(args.NewSize.Width * 0.4, 160, 245);
    }

    private void SortColumn(object sender, RoutedEventArgs args)
    {
        int column = Grid.GetColumn((Button)sender);
        _descending = column == _sort && !_descending;
        _sort = column;
        foreach (var button in ColumnHeaders.Children.OfType<Button>())
        {
            int i = Grid.GetColumn(button);
            if (i >= Columns.Length) continue;
            var direction = i != column ? "" : _descending ? " ↓" : " ↑";
            button.Content = Columns[i] + direction;
            AutomationProperties.SetName(button, Columns[i] + (i != column ? "" : _descending ? "，降序" : "，升序"));
        }
        ApplyFilter();
        if (_visible.Count > 0) RuleList.ScrollIntoView(_visible[0]);
    }

    private async void RefreshRules(object sender, RoutedEventArgs args)
    {
        _nextLocalRead = 0;
        await Ui.Window.RefreshAsync();
    }

    private void ManageLocal(object sender, RoutedEventArgs args) => Ui.Navigate("/local-rules");
    private void ManageProviders(object sender, RoutedEventArgs args) => Ui.Navigate("/providers");

    private void ActionLoaded(object sender, RoutedEventArgs args)
    {
        var button = (Button)sender;
        _actions.Add(button);
        ShowAction(button);
    }

    private void ActionUnloaded(object sender, RoutedEventArgs args) => _actions.Remove((Button)sender);

    private void RefreshActions()
    {
        _editedTint.Color = ActualTheme == ElementTheme.Dark ? Windows.UI.Color.FromArgb(255, 231, 154, 53)
            : Windows.UI.Color.FromArgb(255, 153, 80, 11);
        foreach (var button in _actions) ShowAction(button);
    }

    private void ActionChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is Button { IsLoaded: true } button) ShowAction(button);
    }

    private static void UpdateActionVisibility(Button button)
    {
        bool hidden = button.Tag is true && button.FocusState == FocusState.Unfocused
            && button.Parent is Grid { Tag: not true } && !Ui.Window.ContrastEnabled;
        button.Opacity = hidden ? 0 : 1;
    }

    private void RevealAction(object sender, PointerRoutedEventArgs args) => Hover((Grid)sender, true);
    private void HideAction(object sender, PointerRoutedEventArgs args) => Hover((Grid)sender, false);
    private void ActionFocus(object sender, RoutedEventArgs args) => UpdateActionVisibility((Button)sender);

    private static void Hover(Grid row, bool over)
    {
        row.Tag = over;
        if (row.FindName("RowAction") is Button button) UpdateActionVisibility(button);
    }

    private void ShowAction(Button button)
    {
        if (_sources == null || button.DataContext is not RuleRow row)
        {
            button.Visibility = Visibility.Collapsed;
            return;
        }
        var origin = _sources.Find(row, out _);
        button.Visibility = origin == Origin.Fixed ? Visibility.Collapsed : Visibility.Visible;
        button.Content = origin switch
        {
            Origin.Managed => "自动", Origin.Local or Origin.Tailnet => "本地", Origin.Edited => "已修改",
            Origin.Ambiguous => "管理", _ => "修改"
        };
        button.Tag = origin == Origin.Subscription;
        UpdateActionVisibility(button);
        button.IsEnabled = origin != Origin.Managed;
        bool local = origin is Origin.Local or Origin.Tailnet;
        if (local && !Ui.Window.ContrastEnabled) button.Background = _localTint;
        else button.ClearValue(Control.BackgroundProperty);
        button.Foreground = origin == Origin.Edited && !Ui.Window.ContrastEnabled
            ? _editedTint : (Brush)Application.Current.Resources[local ? "AccentTextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush"];
        string hint = origin switch
        {
            Origin.Managed => "应用自动管理", Origin.Local => "编辑本地规则", Origin.Tailnet => "在本地节点中管理 Tailscale 规则",
            Origin.Edited => "编辑已修改的规则", Origin.Ambiguous => "多条规则相同，请在本地规则页选择要修改的条目",
            _ => "修改订阅规则"
        };
        ToolTipService.SetToolTip(button, hint);
        AutomationProperties.SetName(button, $"{hint}，第 {row.Index} 条");
    }

    private async void EditRuntime(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: RuleRow row }) await EditRow(row);
    }

    private async void RuleKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.F2 || RuleList.SelectedItem is not RuleRow row) return;
        args.Handled = true;
        await EditRow(row);
    }

    private async Task EditRow(RuleRow row)
    {
        if (_changing || _editing || !Core.IsStandalone) return;
        _editing = true;
        try
        {
            await LocalRulesPage.EditRuntime(this, row, _local.Get("profile").Str("id"));
            _nextLocalRead = 0;
            if (IsLoaded) await RefreshAsync(default);
        }
        catch (Exception error) { if (IsLoaded) Ui.Window.Report(error, "规则修改未完成"); }
        finally { _editing = false; }
    }

    private void DisplayLocal(JsonElement state, string? focus = null)
    {
        _local = state;
        _nextLocalRead = Environment.TickCount64 + 60_000;
        var skipped = LocalForms.Strings(state.Get("skippedRules")).ToHashSet();
        var settings = state.Get("settings");
        var edits = settings.Get("profileEdits").Get(state.Get("profile").Str("id")).Rows().Count();
        LocalDetails.Text = edits > 0 ? $"管理本地规则 · 订阅修改 {edits}" : "管理本地规则";
        _sources = new LocalRulesPage.RuntimeSources(state);
        RefreshActions();
        var rules = settings.Get("rules").Rows().ToArray();
        var items = rules.Select((row, i) => new InlineRule(row, i > 0, i + 1 < rules.Length,
            row.Bool("enabled") && skipped.Contains(row.Str("id")) ? Visibility.Visible : Visibility.Collapsed)).ToArray();
        LocalEmpty.Visibility = items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        RuleSurface.Visibility = items.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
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
        if (_changing || _editing) return;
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
        MatchOrder.Text = _sort == 0 && !_descending && query.Length == 0
            ? "规则将按照从上至下的顺序进行测试。" : "仅改变显示顺序，内核仍按 ID 从小到大匹配。";
        CountLabel.Text = query.Length == 0
            ? $"共 {_rows.Length:N0} 条规则" + (_hits.HasValue ? $" · 命中 {_hits:N0} 次" : "")
            : $"{matches.Length:N0} / {_rows.Length:N0} 条规则";
        EmptyState.Text = query.Length == 0 ? "内核当前没有加载规则" : "没有匹配的规则";
        EmptyState.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PageUnloaded(object sender, RoutedEventArgs args)
    {
        ++_revision;
        Ui.Window.AppearanceChanged -= RefreshActions;
    }
}
