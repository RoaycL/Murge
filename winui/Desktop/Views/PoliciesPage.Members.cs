using System.IO.Compression;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Client.Views;

public sealed partial class PoliciesPage
{
    private enum NodeSort { Original, Name, Latency }
    private sealed record Layout(bool Rows = false, NodeSort Sort = NodeSort.Original);
    private sealed class Preferences
    {
        public Dictionary<string, Layout> Views { get; init; } = [];
        public Dictionary<string, HashSet<string>> Pins { get; init; } = [];
    }

    private Layout _layout = new();
    private Layout? _legacyLayout;
    private Preferences _preferences = new();
    private PolicyContext _context = new("", 0);
    private string ProfileId => _context.Id;
    private Dictionary<string, long[]> _history = [];
    private readonly Dictionary<string, long[]> _manual = [];
    private static string LayoutFile => Path.Combine(Ui.DataDirectory, "winui-policy-layout.json");

    private void LoadLayout()
    {
        try
        {
            if (!Smoke.Enabled && File.Exists(LayoutFile))
            {
                using var file = JsonDocument.Parse(File.ReadAllBytes(LayoutFile));
                var preferences = file.RootElement.Deserialize<Preferences>();
                if (preferences?.Pins == null || preferences.Pins.Values.Any(v => v == null) ||
                    preferences.Views == null || preferences.Views.Values.Any(v => v == null || !Enum.IsDefined(v.Sort)))
                    throw new JsonException();
                // Migrate the old global choice only to the first active subscription.
                if (!file.RootElement.TryGetProperty(nameof(Preferences.Views), out _))
                {
                    var legacy = file.RootElement.Deserialize<Layout>();
                    if (legacy == null || !Enum.IsDefined(legacy.Sort)) throw new JsonException();
                    _legacyLayout = legacy;
                }
                _preferences = preferences;
            }
        }
        catch (Exception error) { Ui.Window.Report(error, L("无法读取节点显示设置")); }
        SortCaption.FontSize = AvailableOnly.FontSize = Ui.Scale(12);
        ConfigureLayout();
    }

    private void SaveLayout()
    {
        _preferences.Views[ProfileId] = _layout;
        WritePreferences();
        ConfigureLayout();
        Render();
    }

    private void WritePreferences()
    {
        if (!Smoke.Enabled)
        {
            try
            {
                Directory.CreateDirectory(Ui.DataDirectory);
                File.WriteAllText(LayoutFile + ".tmp", JsonSerializer.Serialize(_preferences));
                File.Move(LayoutFile + ".tmp", LayoutFile, true);
            }
            catch (Exception error) { Ui.Window.Report(error, L("无法保存节点显示设置")); }
        }
    }

    private bool Pinned(string name) => _preferences.Pins.GetValueOrDefault(ProfileId)?.Contains(name) == true;

    private async Task TogglePin(string name, PolicyContext source)
    {
        if (source != _context || !(await Call("profiles:list")).Rows().Any(p => p.Bool("active") && p.Str("id") == source.Id))
            throw new InvalidOperationException(L("当前配置已切换，请刷新后重试。"));
        if (!IsLoaded || source != _context || !_byName.ContainsKey(name)) return;
        var profile = source.Id;
        if (!_preferences.Pins.TryGetValue(profile, out var pins)) _preferences.Pins[profile] = pins = [];
        if (!pins.Add(name)) pins.Remove(name);
        if (pins.Count == 0) _preferences.Pins.Remove(profile);
        SaveLayout();
    }

    private void ChangeProfile(PolicyContext profile)
    {
        ResetProbes();
        _pending = null;
        _active = null;
        _parents.Clear();
        ParentGroup.Visibility = Visibility.Collapsed;
        SelectionError.IsOpen = false;
        MemberSearch.Text = "";
        MemberSearch.Visibility = Visibility.Collapsed;
        AvailableOnly.IsChecked = false;
        _context = profile;
        if (ProfileId.Length > 0 && _legacyLayout != null)
        {
            _preferences.Views.TryAdd(ProfileId, _legacyLayout);
            _legacyLayout = null;
            WritePreferences();
        }
        _layout = _preferences.Views.GetValueOrDefault(ProfileId) ?? new();
        ConfigureLayout();
    }

    private void ConfigureLayout()
    {
        SortCaption.Text = _layout.Sort switch
        {
            NodeSort.Name => L("按名称排序"), NodeSort.Latency => L("按延迟排序"), _ => L("原始顺序")
        };
        ToolTipService.SetToolTip(MemberSort, SortCaption.Text);
        var label = _layout.Rows ? L("切换到卡片视图") : L("切换到列表视图");
        AutomationProperties.SetName(MemberLayout, label);
        ToolTipService.SetToolTip(MemberLayout, label);
        LayoutIcon.UriSource = new Uri("ms-appx:///Assets/Icons/" + (_layout.Rows ? "LayoutDashboard.png" : "Logs.png"));
        MemberList.ItemsPanel = (ItemsPanelTemplate)Resources[_layout.Rows ? "MemberRows" : "MemberCards"];
    }

    private void SwitchMemberLayout(object sender, RoutedEventArgs args)
    {
        _layout = _layout with { Rows = !_layout.Rows };
        SaveLayout();
    }

    private void SortMembers(object sender, RoutedEventArgs args)
    {
        _layout = _layout with { Sort = Enum.Parse<NodeSort>((string)((MenuFlyoutItem)sender).Tag) };
        SaveLayout();
    }

    private void FilterMembers(object sender, RoutedEventArgs args) => Render();

    private void FindMemberClicked(object sender, RoutedEventArgs args)
    {
        MemberSearch.Visibility = Visibility.Visible;
        MemberSearch.Focus(FocusState.Keyboard);
        MemberSearch.SelectAll();
    }

    // A group can resolve a provider-specific node with the same name as another
    // provider's. Never mix that probe series with the controller-wide history.
    private long[] Samples(string name) => _manual.GetValueOrDefault(name) ?? _history.GetValueOrDefault(name) ?? [];
    private long Delay(string name) => Samples(name).LastOrDefault();

    private string[] Filtered(string[] members)
    {
        var search = MemberSearch.Text.Trim();
        bool available = AvailableOnly.IsChecked == true;
        var matches = members.Where(m => (search.Length == 0 || Matches(m, search)) && (!available || Delay(m) > 0));
        var sorted = _layout.Sort switch
        {
            NodeSort.Name => matches.OrderBy(m => m, StringComparer.CurrentCultureIgnoreCase),
            NodeSort.Latency => matches.OrderBy(m => Delay(m) is > 0 and var ms ? ms : long.MaxValue),
            _ => matches
        };
        var shown = sorted.ToArray();
        if (!_testingGroup)
        {
            int ready = members.Count(m => Delay(m) > 0);
            int unknown = members.Count(m => Samples(m).Length == 0);
            GroupProgress.Text = LF($"可用 {ready}/{members.Length}");
            ToolTipService.SetToolTip(GroupProgress, LF($"未测速 {unknown} · 已显示 {shown.Length}"));
        }
        MemberTools.Content = search.Length == 0 && !available ? L("测试当前组") : L("测试筛选项");
        return shown;
    }

    private static string HistorySummary(long[] samples)
    {
        if (samples.Length == 0) return "";
        int failed = samples.Count(ms => ms <= 0);
        var failure = Math.Round(100d * failed / samples.Length);
        return LF($"最近 {samples.Length} 次，失败率 {failure}%");
    }

    private string HistoryDetail(string name, string detail)
    {
        var samples = Samples(name);
        if (samples.Length == 0) return detail;
        var source = _manual.ContainsKey(name) ? L("本组测速") : L("内核历史");
        var values = string.Join(" · ", samples.Select(ms => ms > 0 ? $"{ms} ms" : "×"));
        return $"{detail}\n{source} · {HistorySummary(samples)}\n{values}";
    }

    // The ZIP index is also the allowlist. Only bundled artwork is decoded.
    private static readonly Lazy<ZipArchive> Flags = new(() => new ZipArchive(new MemoryStream(
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Assets", "Icons", "CountryFlags.zip")))));
    private static readonly Dictionary<string, Task<SvgImageSource?>> FlagImages = [];

    private static async Task<SvgImageSource?> FlagAsync(string code)
    {
        try
        {
            if (Flags.Value.GetEntry(code + ".svg") is not { Length: > 0 and < 64_000 } entry) return null;
            using var bytes = new MemoryStream();
            using (var input = entry.Open()) input.CopyTo(bytes);
            bytes.Position = 0;
            using var stream = bytes.AsRandomAccessStream();
            var svg = new SvgImageSource { RasterizePixelWidth = 63, RasterizePixelHeight = 42 };
            if (await svg.SetSourceAsync(stream) == SvgImageSourceLoadStatus.Success) return svg;
        }
        catch (Exception) { /* Keep the exact node label when artwork is unavailable. */ }
        return null;
    }

    private async void ShowName(Border tile, string name, TextBlock title, Image flag)
    {
        title.FontSize = Ui.Scale(_layout.Rows ? 14 : 16);
        title.TextWrapping = _layout.Rows ? TextWrapping.Wrap : TextWrapping.NoWrap;
        title.TextTrimming = _layout.Rows ? TextTrimming.None : TextTrimming.CharacterEllipsis;
        tile.Margin = new Thickness(7, _layout.Rows ? 3 : 7, 7, _layout.Rows ? 3 : 7);
        if (flag.Tag as string == name) return;
        flag.Tag = name;
        flag.Visibility = Visibility.Collapsed;
        flag.Source = null;
        title.Text = name;
        AutomationProperties.SetName(title, name);
        for (int i = 0; i + 3 < name.Length; i++)
        {
            // Regional indicators U+1F1E6..U+1F1FF. Plain "US", "IN", etc. are not location evidence.
            if (name[i] != '\uD83C' || name[i + 2] != '\uD83C' ||
                name[i + 1] is < '\uDDE6' or > '\uDDFF' || name[i + 3] is < '\uDDE6' or > '\uDDFF') continue;
            string code = new([(char)('A' + name[i + 1] - '\uDDE6'), (char)('A' + name[i + 3] - '\uDDE6')]);
            if (!FlagImages.TryGetValue(code, out var load)) FlagImages[code] = load = FlagAsync(code);
            var source = await load;
            if (flag.Tag as string != name || tile.DataContext as string != name) return;
            if (source == null) continue;
            flag.Source = source;
            flag.Visibility = Visibility.Visible;
            title.Text = name.Remove(i, 4).Trim();
            return;
        }
    }
}
