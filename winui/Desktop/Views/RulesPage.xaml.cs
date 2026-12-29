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

public sealed record InlineRule(JsonElement Source, int? Position, bool Skipped = false)
{
    public bool IsOverride => Source.Str("kind") == "override";
    public string SourceName => IsOverride ? Source.Str("name", L("覆写")) : L("本地");
    public string Line => Source.Str("rule");
    public bool Enabled => IsOverride || Source.Bool("enabled");
    public bool AfterMatch { get; init; }
    public RuleRow? CoveredBy { get; init; }
    public string? UpId { get; init; }
    public string? DownId { get; init; }
    public bool CanMoveUp => UpId != null;
    public bool CanMoveDown => DownId != null;
    public string Explanation => CoveredBy == null ? Caption :
        LF($"{Caption}\n第 {CoveredBy.Index} 条 {CoveredBy.Type} {CoveredBy.Payload} → {CoveredBy.Proxy} 已覆盖此域名范围。");
    public string Caption
    {
        get
        {
            string label = IsOverride ? LF($"覆写 · {SourceName}") : SourceName;
            if (Source.Str("editId").Length > 0) label += L(" · 已修改");
            if (Position.HasValue)
            {
                string hint = AfterMatch ? L(" · 排在 MATCH 之后") :
                    CoveredBy != null ? LF($" · 已被 #{CoveredBy.Index} 覆盖 · {CoveredBy.Proxy}") : "";
                return $"#{Position}  {label}{hint}";
            }
            return label + " · " + (!Enabled ? L("已停用") : Skipped ? L("策略不可用，已跳过") : L("内核未确认"));
        }
    }
    public double LineOpacity => Enabled && !Skipped ? 1 : 0.5;
    public Visibility LocalControls => IsOverride ? Visibility.Collapsed : Visibility.Visible;
    public Visibility OverrideControls => IsOverride ? Visibility.Visible : Visibility.Collapsed;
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
    private bool _binding;
    private decimal? _hits;

    private readonly TextBox Filter = new()
    {
        Width = 245, MinHeight = 28, CornerRadius = new CornerRadius(13),
        Padding = new Thickness(12, 3, 10, 4), PlaceholderText = L("搜索规则"), FontSize = 13,
        IsSpellCheckEnabled = false
    };
    private readonly HashSet<Button> _actions = [];
    private LocalRulesPage.RuntimeSources? _sources;
    private bool _editing;
    private readonly SolidColorBrush _editedTint = new();
    private readonly SolidColorBrush _localTint = new();
    private readonly string[] Columns = ["ID", L("类型"), L("值"), L("策略"), L("命中 · 活动")];

    internal void SetFilter(string value) => Filter.Text = value;

    private async void InspectRule(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: RuleRow row }) return;
        try
        {
            var details = Stack(Label($"#{row.Index}  {row.Type} {row.Payload} → {row.Proxy}"), Label(row.UsageTip),
                Label(L("按命中条件查看连接。已有连接可能仍使用之前的策略。"), true));
            if (await Dialog(L("规则命中详情"), ScrollContent(details), L("查看连接")).ShowAsync() && IsLoaded)
                Ui.Window.Navigate("connections", RuleUsage.Query(row.Type, row.Payload));
        }
        catch (Exception error) { if (IsLoaded) Ui.Window.Report(error); }
    }

    public RulesPage()
    {
        InitializeComponent();
        AutomationProperties.SetName(Filter, L("搜索规则"));
        Loaded += (_, _) =>
        {
            Ui.Window.SetHeaderAccessory(Filter);
            Ui.Window.AppearanceChanged += RefreshActions;
            RefreshActions();
        };
        Filter.TextChanged += (_, _) => ApplyFilter();
        UpdateSortHeaders();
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
        LocalHeading.Margin = new Thickness(0, height >= 550 ? 24 : 0, 0, 0);
        Counters.Margin = new Thickness(0, Core.IsStandalone && height >= 480 ? 16 : 0, 0, 0);
        LocalCard.MaxHeight = Math.Clamp(height * 0.38, 56, 248);
        Filter.Width = Math.Clamp(args.NewSize.Width * 0.4, 160, 245);
    }

    private void SortColumn(object sender, RoutedEventArgs args)
    {
        int column = Grid.GetColumn((Button)sender);
        _descending = column == _sort && !_descending;
        _sort = column;
        UpdateSortHeaders();
        ApplyFilter();
        if (_visible.Count > 0) RuleList.ScrollIntoView(_visible[0]);
    }

    private void UpdateSortHeaders()
    {
        foreach (var button in ColumnHeaders.Children.OfType<Button>())
        {
            int i = Grid.GetColumn(button);
            if (i >= Columns.Length) continue;
            string direction = i != _sort ? "" : _descending ? " ↓" : " ↑";
            button.Content = Columns[i] + direction;
            button.Foreground = (Brush)Application.Current.Resources[i == _sort
                ? "AccentTextFillColorPrimaryBrush" : "TextFillColorPrimaryBrush"];
            AutomationProperties.SetName(button, Columns[i] + (i != _sort ? "" : _descending ? L("，降序") : L("，升序")));
        }
    }

    internal void InvalidateSources() => _nextLocalRead = 0;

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
        var accent = ((SolidColorBrush)Application.Current.Resources["AccentFillColorDefaultBrush"]).Color;
        _localTint.Color = Windows.UI.Color.FromArgb(36, accent.R, accent.G, accent.B);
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
        var origin = _sources.Find(row, out var source);
        button.Visibility = origin == Origin.Fixed ? Visibility.Collapsed : Visibility.Visible;
        button.Content = origin switch
        {
            Origin.Managed => L("自动"), Origin.Local or Origin.Tailnet => L("本地"), Origin.Edited => L("已修改"),
            Origin.Override => L("覆写"), Origin.Unconfirmed => L("待核对"), _ => L("修改")
        };
        button.Tag = origin == Origin.Subscription;
        UpdateActionVisibility(button);
        button.IsEnabled = origin is not (Origin.Managed or Origin.Unconfirmed);
        bool local = origin is Origin.Local or Origin.Tailnet;
        var resources = Application.Current.Resources;
        if (!Ui.Window.ContrastEnabled && origin is not Origin.Subscription)
            button.Background = local ? _localTint : (Brush)resources["ButtonBackground"];
        else button.ClearValue(Control.BackgroundProperty);
        button.Foreground = origin is (Origin.Edited or Origin.Override) && !Ui.Window.ContrastEnabled
            ? _editedTint : (Brush)resources[local ? "AccentTextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush"];
        string hint = origin switch
        {
            Origin.Managed => L("应用自动管理"), Origin.Local => L("编辑本地规则"), Origin.Tailnet => L("在本地节点中管理 Tailscale 规则"),
            Origin.Edited => L("编辑已修改的规则"),
            Origin.Override => source.Str("editId").Length > 0 ? LF($"编辑对覆写「{source.Str("name")}」的修改")
                : LF($"编辑整项覆写「{source.Str("name")}」"),
            Origin.Unconfirmed => L("当前配置与内核规则不一致，重载后可编辑"),
            _ => L("修改订阅规则")
        };
        ToolTipService.SetToolTip(button, hint);
        AutomationProperties.SetName(button, LF($"{hint}，第 {row.Index} 条"));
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

    private Task EditRow(RuleRow row) => _sources is { } sources
        ? RunEditor(() => LocalRulesPage.EditRuntime(this, row, _local.Get("profile").Str("id"), sources))
        : Task.CompletedTask;

    private async void EditOverride(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: InlineRule { IsOverride: true } row })
            await RunEditor(() => OverridesPage.EditById(this, row.Source.Str("id"), _local.Get("profile").Str("id")));
    }

    private async Task RunEditor(Func<Task> edit)
    {
        if (_changing || _editing || !Core.IsStandalone) return;
        _editing = true;
        try
        {
            await edit();
            _nextLocalRead = 0;
            if (IsLoaded) await RefreshAsync(default);
        }
        catch (Exception error) { if (IsLoaded) Ui.Window.Report(error, L("规则修改未完成")); }
        finally { _editing = false; }
    }

    private void StoreState(JsonElement state)
    {
        _local = state;
        _nextLocalRead = state.Str("reloadError").Length == 0 ? Environment.TickCount64 + 60_000 : 0;
        var edits = state.Get("settings").Get("profileEdits").Get(state.Get("profile").Str("id")).Rows().Count();
        LocalDetails.Text = edits > 0 ? LF($"管理本地规则 · 订阅修改 {edits}") : L("管理本地规则");
    }

    private void DisplayInline(string query)
    {
        if (_sources == null) return;
        var items = VisibleRules(_sources.Inline, query);
        LocalEmpty.Text = query.Length == 0 ? L("暂无本地规则或适用于当前配置的覆写规则。") : L("没有匹配的本地或覆写规则");
        LocalEmpty.Visibility = items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        RuleSurface.Visibility = items.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (LocalList.ItemsSource is InlineRule[] previous && items.SequenceEqual(previous, InlineComparer.Instance)) return;
        _binding = true;
        try { LocalList.ItemsSource = items; }
        finally { _binding = false; }
    }

    // Move targets follow the visible order, not the positions in the saved
    // array. Filtered, disabled and skipped entries keep their original slots.
    internal static InlineRule[] VisibleRules(InlineRule[] all, string query)
    {
        var items = new List<InlineRule>();
        var previous = new Dictionary<(bool, bool, bool), int>();
        foreach (var rule in all)
        {
            if (query.StartsWith("rule=", StringComparison.Ordinal))
            {
                var (fields, target) = LocalRulesPage.SplitRule(rule.Line);
                if (fields.Length <= target || !RuleUsage.MatchesQuery(query, fields[0], fields[1])) continue;
            }
            else if (query.Length > 0 && !rule.Line.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !rule.Caption.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !rule.Line.Split(',', 2)[0].Replace("-", "").Contains(query, StringComparison.OrdinalIgnoreCase))
                continue;
            var visible = rule;
            if (!rule.IsOverride)
            {
                var group = (rule.Enabled, rule.Skipped, rule.Position.HasValue);
                if (previous.TryGetValue(group, out int index))
                {
                    var above = items[index];
                    items[index] = above with { DownId = rule.Source.Str("id") };
                    visible = rule with { UpId = above.Source.Str("id") };
                }
                previous[group] = items.Count;
            }
            items.Add(visible);
        }
        return items.ToArray();
    }

    private sealed class InlineComparer : IEqualityComparer<InlineRule>
    {
        public static readonly InlineComparer Instance = new();
        public bool Equals(InlineRule? a, InlineRule? b) => a != null && b != null &&
            a.Source.Str("id") == b.Source.Str("id") && a.Line == b.Line && a.Caption == b.Caption &&
            a.IsOverride == b.IsOverride && a.Enabled == b.Enabled && a.Skipped == b.Skipped &&
            a.UpId == b.UpId && a.DownId == b.DownId && a.Explanation == b.Explanation;
        public int GetHashCode(InlineRule row) => row.Source.Str("id").GetHashCode();
    }

    private async void AddLocal(object sender, RoutedEventArgs args) => await ChangeLocal("edit", default);

    private async void LocalAction(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: InlineRule { IsOverride: false } row, Tag: string action })
        {
            var target = action switch { "up" => row.UpId, "down" => row.DownId, _ => null };
            if (action is "up" or "down" && target == null) return;
            await ChangeLocal(action, row.Source, target);
        }
    }

    private async void LocalToggled(object sender, RoutedEventArgs args)
    {
        // Realizing or recycling a list item also sets IsOn from its one-way binding.
        if (sender is not ToggleSwitch { IsLoaded: true, DataContext: InlineRule { IsOverride: false } row } toggle ||
            toggle.IsOn == row.Enabled || _changing || _binding) return;
        await ChangeLocal("toggle", row.Source);
        if (ReferenceEquals(toggle.DataContext, row) && toggle.IsOn != row.Enabled) toggle.IsOn = row.Enabled;
    }

    private async Task ChangeLocal(string action, JsonElement source, string? target = null)
    {
        if (_changing || _editing || source.Str("kind") == "override") return;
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
                var warning = await LocalRulesPage.MutateRule(source, action, Capture, target);
                if (warning == null) return;
                await LocalStore.Feedback(warning);
            }
            if (!IsLoaded) return;
            // LocalStore already verified the saved document. Reuse that snapshot.
            if (saved.ValueKind != JsonValueKind.Object) saved = await Call("local:get-state");
            if (!IsLoaded) return;
            var focus = source.Str("id");
            if (focus.Length == 0) focus = saved.Get("settings").Get("rules").Rows().FirstOrDefault().Str("id");
            StoreState(saved);
            await ReadRules(default, savedLocally: true);
            if (IsLoaded && LocalList.Items.OfType<InlineRule>()
                .FirstOrDefault(r => !r.IsOverride && r.Source.Str("id") == focus) is { } item)
                LocalList.ScrollIntoView(item);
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

    public Task RefreshAsync(CancellationToken token) =>
        _changing ? Task.CompletedTask : ReadRules(token, savedLocally: false);

    private async Task<bool> ReadSources(int revision, CancellationToken token)
    {
        JsonElement state;
        try { state = await Call("local:get-state"); }
        catch when (revision == _revision && !token.IsCancellationRequested)
        {
            // Without a fresh snapshot, an old profile's buttons must not survive.
            _local = default;
            _sources = null;
            _rows = [];
            _hits = null;
            _nextLocalRead = 0;
            RefreshActions();
            RuleSurface.Visibility = Visibility.Collapsed;
            LocalEmpty.Text = L("无法读取本地规则与覆写，请刷新后重试。");
            LocalEmpty.Visibility = Visibility.Visible;
            ApplyFilter();
            throw;
        }
        if (revision != _revision || token.IsCancellationRequested) return false;
        StoreState(state);
        return true;
    }

    private async Task ReadRules(CancellationToken cancellationToken, bool savedLocally)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int revision = ++_revision;
        await _reader.WaitAsync(cancellationToken);
        try
        {
            if (revision != _revision) return;
            // A hit-count change needs no configuration read or source remapping.
            RuleRow[] rows;
            try { rows = await Core.RulesAsync(cancellationToken); }
            catch when (Core.IsStandalone && !cancellationToken.IsCancellationRequested && revision == _revision)
            {
                // Keep the local controls available, but never retain stale priorities.
                _rows = [];
                _hits = null;
                if (!savedLocally && !await ReadSources(revision, cancellationToken)) return;
                BindSources();
                throw;
            }
            if (cancellationToken.IsCancellationRequested || revision != _revision) return;
            var refresh = Core.IsStandalone && (savedLocally || _sources == null || Environment.TickCount64 >= _nextLocalRead ||
                rows.Length != _rows.Length || rows.Where((r, i) => !LocalRulesPage.SameRule(r, _rows[i])).Any());
            if (refresh && !savedLocally && !await ReadSources(revision, cancellationToken)) return;
            ConnectionRow[]? live = null;
            try { live = await Core.ConnectionsAsync(cancellationToken); }
            catch (CoreException) when (!cancellationToken.IsCancellationRequested) { /* Keep the rule counters available. */ }
            if (cancellationToken.IsCancellationRequested || revision != _revision) return;
            RuleUsage.Attach(rows, live);
            _rows = rows;
            _hits = rows.Length > 0 && rows.All(r => r.Hits is >= 0)
                ? rows.Sum(r => (decimal)r.Hits.GetValueOrDefault()) : null;
            if (refresh) BindSources();
            else ApplyFilter();
        }
        finally
        {
            _reader.Release();
        }
    }

    private void BindSources()
    {
        _sources = new LocalRulesPage.RuntimeSources(_local, _rows);
        RefreshActions();
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var selected = RuleList.SelectedItem as RuleRow;
        var query = Filter.Text.Trim();
        DisplayInline(query);
        bool Match(string? value) => value?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
        var matches = query.Length == 0 ? _rows : query.StartsWith("rule=", StringComparison.Ordinal)
            ? _rows.Where(row => RuleUsage.MatchesQuery(query, row.Type, row.Payload)).ToArray() : _rows.Where(row =>
            Match(row.Type) || Match(row.Payload) || Match(row.Proxy) || _sources?.MatchesSource(row, query) == true).ToArray();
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
            ? L("规则将按照从上至下的顺序进行测试。") : L("仅改变显示顺序，内核仍按 ID 从小到大匹配。");
        CountLabel.Text = query.Length == 0
            ? LF($"共 {_rows.Length:N0} 条规则") + (_hits.HasValue ? LF($" · 命中 {_hits:N0} 次") : "")
            : LF($"{matches.Length:N0} / {_rows.Length:N0} 条规则");
        EmptyState.Text = query.Length == 0 ? L("内核当前没有加载规则") : L("没有匹配的规则");
        EmptyState.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PageUnloaded(object sender, RoutedEventArgs args)
    {
        ++_revision;
        Ui.Window.AppearanceChanged -= RefreshActions;
    }
}
