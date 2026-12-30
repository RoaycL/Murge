using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Client.Views.LocalForms;
using static Client.Views.SettingsLayout;

namespace Client.Views;

internal sealed partial class LocalNodesPage
{
    internal static Task Group(FrameworkElement owner, JsonElement state, JsonElement item) =>
        EditGroupAsync(owner, state, item, false);

    internal static Task GroupNameIcon(FrameworkElement owner, JsonElement state, JsonElement item) =>
        EditGroupAsync(owner, state, item, true);

    private static async Task EditGroupAsync(FrameworkElement owner, JsonElement state, JsonElement item, bool rename)
    {
        if (owner.XamlRoot == null) return;
        bool smart = item.Str("id").Length == 0 && (await Call("kernel-manager:get-state")).Bool("smartEnabled");
        JsonElement live = default;
        if ((await Call("kernel:get-status")).Str("phase") == "running")
        {
            try { live = (await Call("mihomo:get-proxies")).Get("proxies"); }
            catch (CoreException error) { Ui.Window.Report(error); }
        }
        if (!owner.IsLoaded) return;
        var editor = new GroupWizard(state, item, live, smart, rename);
        if (!await editor.Dialog.ShowAsync() || !editor.Saved) return;
        if (owner.IsLoaded) await Ui.Window.RefreshAsync();
        await LocalStore.Feedback(editor.Warning);
    }

    private sealed class GroupWizard
    {
        private static readonly string[] Builtins = ["DIRECT", "REJECT", "REJECT-DROP", "PASS", "COMPATIBLE", "GLOBAL"];
        private static readonly string[] StrategyKeys = ["consistent-hashing", "round-robin", "sticky-sessions"];
        private readonly JsonElement item, config;
        private readonly string profile, original;
        private readonly HashSet<string> taken;
        private readonly bool creating, rename;
        private readonly Border body = new();
        private readonly TextBlock error = Hint("");
        private readonly Button back;
        private readonly ScrollViewer[] pages;
        private readonly TextBox name, icon;
        private readonly List<string> selected;
        private readonly TextBox search = Input(L("搜索策略"), "", L("搜索"), 148);
        private readonly ListView policies = new() { SelectionMode = ListViewSelectionMode.Multiple, MinHeight = 0 };
        private readonly ToggleSwitch withProvider, autoUpdate, all, withGroups;
        private readonly TextBox provider, seconds, filter, testUrl, interval, tolerance, extra, moreProviders;
        private readonly ListView includes;
        private readonly ComboBox strategy = new()
        {
            Width = Locale.LanguageTag == "en-US" ? 340 : 260, MinWidth = 0, FontSize = Ui.Scale(12)
        };
        private readonly TextBlock kind = Hint("");
        private readonly Dictionary<string, RadioButton> types = [];
        private Border tests = null!;
        private Grid toleranceRow = null!, strategyRow = null!;
        private string type;
        private int step;

        internal AppDialog Dialog { get; }
        internal bool Saved { get; private set; }
        internal string Warning { get; private set; } = "";

        internal GroupWizard(JsonElement state, JsonElement item, JsonElement live, bool smart, bool rename)
        {
            this.item = item;
            this.rename = rename;
            config = item.Get("config");
            profile = state.Get("profile").Str("id");
            original = config.Str("name");
            creating = item.Str("id").Length == 0;
            type = config.Str("type", "select");
            var settings = state.Get("settings");
            var groups = state.Get("groups").Rows().ToArray();
            var nodes = settings.Get(Nodes).Rows().ToArray();
            var targets = Strings(state.Get("targets"));
            var managed = Strings(state.Get("managedProxies"));
            var liveNames = live.ValueKind == JsonValueKind.Object ? live.EnumerateObject().Select(p => p.Name).ToArray() : [];
            taken = Builtins.Concat(targets).Concat(managed).Concat(liveNames).Concat(groups.Select(g => g.Str("name")))
                .Concat(nodes.Concat(settings.Get(Groups).Rows()).Select(n => n.Get("config").Str("name"))).ToHashSet();
            name = Input(L("名称"), original, L("必填"));
            icon = Input(L("图标"), config.Str("icon"), "https://…");
            selected = Strings(config.Get("proxies")).Distinct().ToList();

            var sources = item.Get("providers").Rows().ToArray();
            var first = sources.FirstOrDefault();
            withProvider = Switch(L("同时包含外部策略"), sources.Length > 0, false);
            provider = Input(L("外部策略地址"), first.Str("url"), "URL", 214);
            var refresh = first.Get("interval") is { ValueKind: JsonValueKind.Number } raw && raw.TryGetUInt64(out var value) ? value : 0;
            autoUpdate = Switch(L("自动更新"), sources.Length == 0 || refresh > 0, false);
            seconds = Number(L("自动更新间隔"), refresh > 0 ? refresh.ToString(CultureInfo.InvariantCulture) : "86400");
            all = Switch(L("同时包含所有代理策略"), config.Bool("include-all-proxies"), false);
            var included = Strings(item.Get("includeGroups")).Where(g => g != original).ToArray();
            withGroups = Switch(L("同时包含其他策略组的策略"), included.Length != 0, false);
            includes = PickMany(L("选择策略组"), groups.Where(g => !g.Bool("local")).Select(g => g.Str("name"))
                .Where(n => n != original), included);
            filter = Input(L("过滤正则"), config.Str("filter"), L("正则表达式（可选）"), 176);
            testUrl = Input(L("测试 URL"), config.Str("url"), "https://www.gstatic.com/generate_204");
            interval = Number(L("测试间隔"), Scalar("interval", "300"));
            tolerance = Number(L("容差"), Scalar("tolerance"));
            tolerance.PlaceholderText = "50";
            var labels = new[] { L("一致性哈希（同一目标走同一策略）"), L("轮询"), L("粘性会话") };
            strategy.ItemsSource = labels;
            strategy.SelectionChanged += (_, _) => ToolTipService.SetToolTip(strategy, strategy.SelectedItem);
            strategy.SelectedIndex = Array.IndexOf(StrategyKeys, config.Str("strategy", StrategyKeys[0]));
            if (strategy.SelectedIndex < 0) strategy.PlaceholderText = config.Str("strategy");
            AutomationProperties.SetName(strategy, L("分配方式"));
            var unbound = Extra(config, "name", "type", "icon", "proxies", "include-all-proxies", "filter");
            if (type != "select") { unbound.Remove("url"); unbound.Remove("interval"); }
            if (type == "url-test") unbound.Remove("tolerance");
            if (type == "load-balance" && strategy.SelectedIndex >= 0) unbound.Remove("strategy");
            extra = Field(L("其他 mihomo 参数（JSON 对象）"), unbound.ToJsonString(Pretty), 5);
            moreProviders = Field("", string.Join("\n", sources.Skip(1)
                .Select(p => $"{p.Str("url")} {p.Get("interval")}")), 3);
            AutomationProperties.SetName(moreProviders, L("其他外部代理集合"));

            error.Foreground = Brush("SystemFillColorCriticalBrush");
            error.MaxLines = 3;
            error.TextTrimming = TextTrimming.CharacterEllipsis;
            AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Assertive);
            back = ActionButton(L("返回"), () => { Show(step - 1); return Task.CompletedTask; });
            var title = rename ? LF($"编辑「{original}」") : creating ? L("策略组") : LF($"编辑策略组「{original}」");
            Dialog = Ui.Dialog(title, body, L("下一步"), 700);
            var preview = rename ? new Border { Width = 32, Height = 32 } : null;
            Dialog.CustomizeEditor(preview, "", footerNote: error, back: rename ? null : back);
            Dialog.Apply = Advance;
            if (rename)
            {
                pages = [RenamePage(preview!)];
                Show(0);
            }
            else
            {
                var choices = Builtins.Take(2).Concat(groups.Select(g => g.Str("name")))
                    .Concat(nodes.Where(n => n.Bool("enabled")).Select(n => n.Get("config").Str("name")))
                    .Concat(liveNames.Concat(targets).Except(Builtins)).Concat(selected).Except(managed)
                    .Where(n => n.Length > 0 && n != original).ToArray();
                pages = [TypePage(smart), MemberPage(choices), OptionsPage()];
                Show(creating ? 0 : 1);
            }
        }

        private string Scalar(string key, string fallback = "") =>
            config.Get(key) is { ValueKind: JsonValueKind.Number or JsonValueKind.String } value &&
            value.ToString().Length > 0 ? value.ToString() : fallback;

        private static Brush Brush(string key) => (Brush)Application.Current.Resources[key];

        private static TextBox Input(string title, string value, string hint, double width = 260)
        {
            var text = new TextBox
            {
                Width = width, MinWidth = 0, Text = value, PlaceholderText = hint, FontSize = Ui.Scale(12),
                Padding = new Thickness(8, 4, 8, 4), MinHeight = 28, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false
            };
            AutomationProperties.SetName(text, title);
            return text;
        }

        private static TextBox Number(string label, string value)
        {
            var box = Input(label, value, "", 78);
            box.TextAlignment = TextAlignment.Right;
            return box;
        }

        private static Border Section(params Grid[] rows)
        {
            var content = new StackPanel();
            foreach (var row in rows)
            {
                if (content.Children.Count > 0)
                {
                    row.BorderBrush = Brush("DividerStrokeColorDefaultBrush");
                    row.BorderThickness = new Thickness(0, 1, 0, 0);
                }
                row.Padding = new Thickness(0, 8, 0, 8);
                content.Children.Add(row);
            }
            return new Border
            {
                Child = content, Background = Brush("FormPanelBrush"), CornerRadius = new CornerRadius(10),
                Padding = new Thickness(14, 0, 14, 0)
            };
        }

        private static Grid Line(string title, FrameworkElement input, string hint = "", TextBlock? note = null)
        {
            var labels = new StackPanel { Spacing = 3, Children = { Dashboard.Heading(title) } };
            if (note != null || hint.Length > 0) labels.Children.Add(note ?? Hint(hint));
            input.HorizontalAlignment = HorizontalAlignment.Right;
            return Dashboard.Line(labels, input, input is ComboBox ? 450 : input is TextBox { Width: > 140 } ? 350 : 0);
        }

        private ScrollViewer TypePage(bool smart)
        {
            var panel = new StackPanel { Spacing = 4 };
            AutomationProperties.SetName(panel, L("策略组类型"));
            void Option(string key, string title, string description)
            {
                var radio = new RadioButton
                {
                    GroupName = "GroupType", IsChecked = type == key, Padding = new Thickness(8, 6, 8, 6),
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Content = new StackPanel { Spacing = 3, Children = { Dashboard.Heading(title), Hint(description) } }
                };
                AutomationProperties.SetName(radio, title);
                radio.Checked += (_, _) => type = key;
                radio.DoubleTapped += async (_, e) =>
                {
                    e.Handled = true;
                    if (step != 0) return;
                    radio.IsChecked = true;
                    await Dialog.SubmitAsync();
                };
                panel.Children.Add(radio);
                types.Add(key, radio);
            }
            Option("select", L("手动选择策略组"), L("在策略视图或托盘菜单中选择将使用哪个策略。"));
            if (smart || type == "smart") Option("smart", L("Smart 策略组"), L("由 Smart 内核根据网络情况和历史表现，自动从子策略中选择合适的策略。"));
            Option("url-test", L("自动测试策略组"), L("通过对测试 URL 进行延迟测试来自动选择将使用哪个策略。"));
            Option("fallback", L("Fallback 策略组"), L("根据优先级自动选择可用策略。可用性通过访问测试 URL（类似自动测试组）进行测试。"));
            Option("load-balance", L("负载均衡策略组"), L("把连接分散到多个子策略，并测试子策略的可用性。"));
            return ScrollContent(panel, double.PositiveInfinity);
        }

        private ScrollViewer MemberPage(string[] choices)
        {
            var count = Hint("");
            var empty = Hint(choices.Length > 0 ? L("没有匹配的策略") : L("启动内核后可以选择策略"));
            empty.Margin = new Thickness(10);
            var tableHead = Dashboard.Line(Hint(L("策略")), count);
            tableHead.Padding = new Thickness(36, 4, 10, 4);
            tableHead.Background = Brush("FormPanelBrush");
            var list = new Grid
            {
                RowDefinitions = { new() { Height = GridLength.Auto }, new() },
                Children = { tableHead, policies, empty },
                BorderBrush = Brush("DividerStrokeColorDefaultBrush"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6), Background = Brush("FormPanelBrush")
            };
            Grid.SetRow(policies, 1);
            Grid.SetRow(empty, 1);
            AutomationProperties.SetName(policies, L("子策略"));
            policies.ContainerContentChanging += (_, args) =>
            {
                if (args.InRecycleQueue) return;
                args.ItemContainer.MinHeight = 28;
                args.ItemContainer.FontSize = Ui.Scale(12);
                ToolTipService.SetToolTip(args.ItemContainer, args.Item);
            };
            // Filtering changes the visible selection, never the ordered policy list.
            bool filtering = false;
            void UpdateCount() => count.Text = selected.Count == 0 ? "" : LF($"已选 {selected.Count}");
            void Filter()
            {
                filtering = true;
                try
                {
                    string query = search.Text.Trim();
                    var visible = choices.Where(n => n.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
                    policies.SelectedItems.Clear();
                    policies.ItemsSource = visible;
                    var picked = selected.ToHashSet();
                    foreach (var entry in visible)
                        if (picked.Contains(entry)) policies.SelectedItems.Add(entry);
                    empty.Visibility = visible.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                    UpdateCount();
                }
                finally { filtering = false; }
            }
            policies.SelectionChanged += (_, args) =>
            {
                if (filtering) return;
                foreach (string removed in args.RemovedItems) selected.Remove(removed);
                foreach (string added in args.AddedItems) if (!selected.Contains(added)) selected.Add(added);
                UpdateCount();
            };
            search.TextChanged += (_, _) => Filter();
            Filter();
            var left = new Grid
            {
                Height = 230, // Bound the first measure before the viewport is known.
                RowDefinitions = { new() { Height = GridLength.Auto }, new() }, RowSpacing = 8,
                Children = { Dashboard.Line(Dashboard.Heading(L("选择子策略")), search), list }
            };
            Grid.SetRow(list, 1);

            var url = Line(L("路径"), provider);
            // The taller switch must not stretch the number field in the same row.
            seconds.VerticalAlignment = VerticalAlignment.Center;
            var refresh = Line(L("自动更新间隔（秒）"), Row(seconds, autoUpdate));
            var otherSources = new Expander
            {
                Header = L("其他外部代理集合"), HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = Stack(Hint(L("外部代理集合每行一个 URL，空格后填写刷新间隔秒数。")), moreProviders)
            };
            void ProviderChanged()
            {
                provider.IsEnabled = autoUpdate.IsEnabled = withProvider.IsOn;
                otherSources.Visibility = withProvider.IsOn ? Visibility.Visible : Visibility.Collapsed;
                seconds.IsEnabled = withProvider.IsOn && autoUpdate.IsOn;
                url.Opacity = refresh.Opacity = withProvider.IsOn ? 1 : 0.6;
            }
            withProvider.Toggled += (_, _) => ProviderChanged();
            autoUpdate.Toggled += (_, _) => ProviderChanged();
            ProviderChanged();
            includes.MaxHeight = 260;
            includes.Width = 246;
            if (includes.Items.Count == 0) includes.Header = L("没有可选的策略组");
            var choose = new Button
            {
                Content = L("选择策略组…"), Style = StyleFor("SecondaryAction"), FontSize = Ui.Scale(12),
                MinHeight = 28, Padding = new Thickness(8, 3, 8, 3),
                Flyout = new Flyout { Content = includes, Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft }
            };
            var groupHint = Hint("");
            void IncludedChanged()
            {
                choose.IsEnabled = withGroups.IsOn;
                var names = string.Join(Locale.LanguageTag == "en-US" ? ", " : "、", includes.SelectedItems.Cast<string>());
                groupHint.Text = withGroups.IsOn && names.Length != 0
                    ? LF($"已选：{names}") : L("将其他策略组中的子策略复制到该策略组。");
            }
            includes.SelectionChanged += (_, _) => IncludedChanged();
            withGroups.Toggled += (_, _) => IncludedChanged();
            IncludedChanged();

            var options = Stack(
                Section(Line(L("同时包含外部策略"), withProvider, L("使用由代理服务商提供的代理列表（mihomo proxy-provider 格式），按下面的间隔自动更新。")),
                    url, refresh),
                Section(Line(L("同时包含所有代理策略"), all, L("订阅和本地的全部节点，不含策略组。")),
                    Line(L("同时包含其他策略组的策略"), Row(choose, withGroups), note: groupHint)),
                Section(Line(L("包含过滤"), filter, L("使用正则表达式进行过滤，仅包含部分子策略，该选项对上面三个选项均有效。"))),
                otherSources);
            options.Spacing = 14;
            var right = ScrollContent(options, double.PositiveInfinity);
            var columns = Dashboard.Pair(left, right);
            var content = ScrollContent(columns, double.PositiveInfinity);
            content.SizeChanged += (_, e) =>
            {
                bool narrow = e.NewSize.Width < 660;
                left.Height = narrow ? Math.Min(230, e.NewSize.Height * .72) : e.NewSize.Height;
                right.MaxHeight = narrow ? double.PositiveInfinity : e.NewSize.Height;
                left.BorderThickness = new Thickness(0, 0, narrow ? 0 : 1, 0);
                left.BorderBrush = Brush("DividerStrokeColorDefaultBrush");
                left.Padding = new Thickness(0, 0, narrow ? 0 : 16, 0);
            };
            return content;
        }

        private ScrollViewer OptionsPage()
        {
            toleranceRow = Line(L("容差（毫秒）"), tolerance, L("延迟差小于它时不切换"));
            strategyRow = Line(L("分配方式"), strategy);
            tests = Section(Line(L("测试 URL"), testUrl, L("留空使用内核默认")), Line(L("测试间隔（秒）"), interval),
                toleranceRow, strategyRow);
            var options = Stack(
                Section(Line(L("名称"), name), Line(L("类型"), kind), Line(L("图标"), icon, L("可选，图片地址"))),
                tests,
                new Expander
                {
                    Header = L("其他 mihomo 参数（JSON 对象）"), HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = extra
                });
            options.Spacing = 14;
            // Center the viewport itself. A narrower child inside a wide
            // ScrollViewer can be offset again when focus enters the name field.
            var scroll = ScrollContent(options, double.PositiveInfinity);
            scroll.MaxWidth = 560;
            scroll.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            return scroll;
        }

        private ScrollViewer RenamePage(Border slot)
        {
            name.Width = icon.Width = 244;
            var image = new Image { Width = 32, Height = 32 };
            var fallback = AppIcons.Create("Layers", 22);
            slot.Child = new Grid { Children = { fallback, image } };
            var preview = new LocalIcon(image, fallback);
            var note = Hint(L("改名后，本地规则、其他本地策略组、加入它的本地节点和规则修改都会改用新名称。"));
            note.Visibility = Visibility.Collapsed;
            name.TextChanged += (_, _) =>
            {
                note.Visibility = name.Text.Trim() == original ? Visibility.Collapsed : Visibility.Visible;
                error.Text = "";
            };
            icon.TextChanged += (_, _) => error.Text = "";
            name.Loaded += (_, _) => name.SelectAll();
            void Refresh()
            {
                var src = icon.Text.Trim();
                preview.Show(ValidIcon(src) ? src : "", src == config.Str("icon") ? original : "preview:" + src);
            }
            icon.LostFocus += (_, _) => Refresh();
            image.Loaded += (_, _) => Refresh();
            return ScrollContent(Stack(Section(Line(L("名称"), name),
                Line(L("图标"), icon, L("可选，图片地址"))), note), double.PositiveInfinity);
        }

        private void Show(int next)
        {
            step = next;
            error.Text = "";
            ToolTipService.SetToolTip(error, null);
            bool members = !rename && step == 1;
            Dialog.Panel.MaxWidth = rename ? 460 : members ? 860 : 700;
            Dialog.Panel.MaxHeight = members ? 620 : double.PositiveInfinity;
            Dialog.Panel.VerticalAlignment = members ? VerticalAlignment.Stretch : VerticalAlignment.Center;
            body.Child = pages[step];
            Dialog.Subtitle.Text = rename ? L("本地策略组的名称与图标") : step switch
            {
                0 => L("选择策略组类型"), 1 => L("选择包含的策略"), _ => L("设置名称和选项")
            };
            back.Visibility = !rename && step > (creating ? 0 : 1) ? Visibility.Visible : Visibility.Collapsed;
            Dialog.Accept.Content = rename ? L("保存") : step == 2 ? L("完成") : L("下一步");
            if (step == 2)
            {
                kind.Text = type switch
                {
                    "select" => L("手动选择"), "url-test" => L("自动测试"), "load-balance" => L("负载均衡"),
                    "fallback" => "Fallback", "smart" => "Smart", _ => type
                };
                tests.Visibility = type == "select" ? Visibility.Collapsed : Visibility.Visible;
                toleranceRow.Visibility = type == "url-test" ? Visibility.Visible : Visibility.Collapsed;
                strategyRow.Visibility = type == "load-balance" ? Visibility.Visible : Visibility.Collapsed;
            }
            Control focus = rename || step == 2 ? name : members ? search : types[type];
            Dialog.InitialFocus = focus;
            if (Dialog.IsLoaded) Dialog.DispatcherQueue.TryEnqueue(() =>
            {
                if (focus.IsLoaded && Dialog.InitialFocus == focus) focus.Focus(FocusState.Programmatic);
            });
        }


        private static bool Http(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
            uri.Scheme is "http" or "https" && uri.Host.Length != 0;

        private static bool ValidIcon(string value) => Http(value) || value.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase);

        private static ulong NonNegative(string value, string label, ulong fallback = 0)
        {
            value = value.Trim();
            if (value.Length == 0) return fallback;
            if (!ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                throw new InvalidOperationException(LF($"{label}必须是非负整数"));
            return number;
        }

        private JsonArray Providers()
        {
            var result = new JsonArray();
            if (!withProvider.IsOn) return result;
            var url = provider.Text.Trim();
            if (!Http(url)) throw new InvalidOperationException(L("外部策略需要 http(s) 地址"));
            ulong value = autoUpdate.IsOn ? NonNegative(seconds.Text, L("自动更新间隔")) : 0;
            result.Add(new JsonObject { ["url"] = url, ["interval"] = autoUpdate.IsOn && value == 0 ? 86400UL : value });
            foreach (var line in Document(moreProviders).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var pair = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (pair.Length is < 1 or > 2 || !Http(pair[0]))
                    throw new InvalidOperationException(L("请检查代理集合 URL 和刷新间隔。"));
                result.Add(new JsonObject { ["url"] = pair[0], ["interval"] = NonNegative(pair.ElementAtOrDefault(1) ?? "", L("自动更新间隔")) });
            }
            return result;
        }

        private JsonArray ValidateMembers()
        {
            var sources = Providers();
            var pattern = filter.Text.Trim();
            if (pattern.Length != 0)
            {
                try { _ = new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200)); }
                catch (ArgumentException) { throw new InvalidOperationException(L("过滤正则无效")); }
            }
            if (selected.Count == 0 && sources.Count == 0 && !all.IsOn &&
                !(withGroups.IsOn && includes.SelectedItems.Count != 0) &&
                !config.Bool("include-all") && Strings(config.Get("use")).Length == 0)
                throw new InvalidOperationException(L("至少选择一个策略，或勾选右侧的包含方式"));
            return sources;
        }

        private JsonObject Draft(JsonArray sources)
        {
            var target = name.Text.Trim();
            if (target.Length == 0) throw new InvalidOperationException(L("请填写名称"));
            if (target.Contains(',')) throw new InvalidOperationException(L("名称不能包含英文逗号（规则用逗号分隔）"));
            if (target != original && taken.Contains(target)) throw new InvalidOperationException(LF($"「{target}」已被节点或策略组使用"));
            var address = icon.Text.Trim();
            if (address != "" && address != config.Str("icon") && !ValidIcon(address))
                throw new InvalidOperationException(L("图标需要是 http(s) 图片地址"));

            var result = creating ? new JsonObject() : LocalStore.Object(item);
            var next = rename ? result["config"]!.AsObject() : Parse(extra);
            next["name"] = target;
            next.Remove("icon");
            if (address != "") next["icon"] = address;
            if (rename) return result;

            next["type"] = type;
            next.Remove("proxies");
            next.Remove("filter");
            next.Remove("include-all-proxies");
            if (selected.Count != 0) next["proxies"] = Values(selected);
            if (all.IsOn) next["include-all-proxies"] = true;
            if (filter.Text.Trim() is { Length: > 0 } pattern) next["filter"] = pattern;
            if (type != "select")
            {
                var url = testUrl.Text.Trim();
                next.Remove("url");
                if (url != "")
                {
                    if (!Http(url)) throw new InvalidOperationException(L("测试地址需要 http(s) 开头"));
                    next["url"] = url;
                }
                next["interval"] = NonNegative(interval.Text, L("测试间隔"), 300);
                if (type == "url-test")
                {
                    next.Remove("tolerance");
                    if (tolerance.Text.Trim().Length > 0)
                        next["tolerance"] = NonNegative(tolerance.Text, L("容差"));
                }
                if (type == "load-balance" && strategy.SelectedIndex >= 0)
                    next["strategy"] = StrategyKeys[strategy.SelectedIndex];
            }
            result["config"] = next;
            result["providers"] = sources;
            result["includeGroups"] = withGroups.IsOn ? Values(includes.SelectedItems.Cast<string>()) : new JsonArray();
            return result;
        }

        private async Task<bool> Advance()
        {
            try
            {
                if (!rename && step == 0) { Show(1); return false; }
                var sources = rename ? new JsonArray() : ValidateMembers();
                if (!rename && step == 1) { Show(2); return false; }
                var draft = Draft(sources);
                if (!creating && JsonNode.DeepEquals(draft, LocalStore.Object(item))) return true;
                pages[step].IsEnabled = back.IsEnabled = false;
                var target = name.Text.Trim();
                PolicyGroup[] restore = [];
                if (!creating && target != original && (await Call("kernel:get-status")).Str("phase") == "running")
                    restore = (await Core.PoliciesAsync(default)).Where(g => g.CanChoose && g.Confirmed.Length != 0 &&
                        (g.Name == original || g.Confirmed == original)).ToArray();
                Warning = await Upsert(Groups, item, draft, profile);
                Saved = true;
                // A failure after the write must never invite a second save.
                if (Warning.Length == 0 && restore.Length != 0)
                {
                    try { await RestoreSelections(restore, target); }
                    catch (Exception ex) { Warning = LF($"已保存，但恢复策略选择失败：{ex.Message}"); }
                }
                return true;
            }
            catch (Exception ex)
            {
                error.Text = ex.Message;
                ToolTipService.SetToolTip(error, ex.Message);
                return false;
            }
            finally { pages[step].IsEnabled = back.IsEnabled = true; }
        }

        private async Task RestoreSelections(PolicyGroup[] previous, string target)
        {
            var state = await Call("local:get-state");
            if (state.Get("profile").Str("id") != profile)
                throw new InvalidOperationException(L("使用中的配置已更改，请刷新后重试。"));
            var current = (await Core.PoliciesAsync(default)).ToDictionary(g => g.Name);
            foreach (var before in previous)
            {
                var group = before.Name == original ? target : before.Name;
                var member = before.Confirmed == original ? target : before.Confirmed;
                if (!current.TryGetValue(group, out var after) || after.Type != before.Type ||
                    !after.Members.Contains(member) || after.Confirmed == member) continue;
                if (after.CanPin) await Core.PinAsync(group, member, default);
                else await Core.SelectAsync(group, member, default);
            }
        }

        internal static async Task Check(FrameworkElement owner, JsonElement state, Func<string, Task> capture)
        {
            var window = Ui.Window;
            async Task Shot(GroupWizard form, string suffix)
            {
                var scroll = form.pages[form.step];
                await window.WaitForViewAsync(() => window.ActiveDialog == form.Dialog &&
                    form.Dialog.InitialFocus is { IsLoaded: true, ActualWidth: > 0 } && form.body.ActualHeight > 0 &&
                    scroll.IsLoaded && scroll.ViewportWidth > 0 && scroll.ViewportHeight > 0 &&
                    form.Dialog.Accept.ActualWidth > 0 && form.Dialog.Accept.IsEnabled, $"Group {suffix} did not mount.");
                var accept = form.Dialog.Accept;
                var panel = form.Dialog.Panel;
                var edge = accept.TransformToVisual(panel).TransformPoint(new(accept.ActualWidth, accept.ActualHeight));
                if (!owner.IsLoaded || !panel.IsLoaded || form.body.ActualHeight <= 0 || !accept.IsEnabled ||
                    edge.X > panel.ActualWidth || edge.Y > panel.ActualHeight || panel.ActualHeight > form.Dialog.ActualHeight)
                    throw new InvalidOperationException($"Group wizard has clipped actions on {suffix}.");
                if (suffix == "options")
                {
                    // SubmitAsync can switch steps synchronously, before queued
                    // focus and the first rendered frame of the new viewport.
                    var frame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    void OnFrame(object? sender, object args) => frame.TrySetResult();
                    CompositionTarget.Rendering += OnFrame;
                    try { await frame.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
                    finally { CompositionTarget.Rendering -= OnFrame; }
                    panel.UpdateLayout();
                    var origin = scroll.TransformToVisual(panel).TransformPoint(new(0, 0));
                    if (Math.Abs(origin.X * 2 + scroll.ActualWidth - panel.ActualWidth) > 2)
                        throw new InvalidOperationException($"Group options not centered at {origin.X} + {scroll.ActualWidth} in {panel.ActualWidth}.");
                    foreach (var field in new[] { form.name, form.icon, form.testUrl, form.interval, form.tolerance })
                    {
                        double left = field.TransformToVisual(panel).TransformPoint(new(0, 0)).X;
                        if (!field.IsLoaded || field.ActualWidth <= 0 || left < origin.X - 1 ||
                            left + field.ActualWidth > origin.X + scroll.ViewportWidth + 1)
                            throw new InvalidOperationException($"Clipped group field at {left} + {field.ActualWidth} in viewport {origin.X} + {scroll.ViewportWidth}.");
                    }
                }
                await capture(suffix);
                if (suffix == "members" && scroll.ScrollableHeight > 1)
                {
                    scroll.ChangeView(null, scroll.ScrollableHeight, null, true);
                    await window.WaitForViewAsync(() => scroll.VerticalOffset >= scroll.ScrollableHeight - 1,
                        "Cannot reach member filters in a narrow group editor.");
                    await capture("members-bottom");
                }
            }
            var form = new GroupWizard(state, default, default, smart: true, rename: false);
            form.Dialog.Apply = () => form.step < 2 ? form.Advance() : throw new InvalidOperationException("Unexpected save in group smoke.");
            var pending = form.Dialog.ShowAsync();
            JsonObject draft;
            try
            {
                await Shot(form, "type");
                form.types["url-test"].IsChecked = true;
                MainWindow.InvokeSmokeButton(form.Dialog.Accept);
                await window.WaitForViewAsync(() => form.step == 1 && form.policies.IsLoaded && form.policies.ActualHeight > 0,
                    "The group member selector did not open.");
                await form.Dialog.SubmitAsync();
                if (form.step != 1 || form.error.Text.Length == 0)
                    throw new InvalidOperationException("Accepted a group with no members.");
                form.policies.SelectedItems.Add("DIRECT");
                form.search.Text = "REJECT";
                await window.WaitForViewAsync(() => !form.policies.Items.Contains("DIRECT"), "Group search did not filter the list.");
                if (!form.selected.SequenceEqual(["DIRECT"]))
                    throw new InvalidOperationException("Filtering the member list changed its selection.");
                form.search.Text = "";
                await window.WaitForViewAsync(() => form.policies.SelectedItems.Contains("DIRECT"), "Search lost a checked member.");
                form.withProvider.IsOn = true;
                form.provider.Text = "https://example.com/policies.yaml";
                form.filter.Text = "[";
                await form.Dialog.SubmitAsync();
                if (form.step != 1 || form.error.Text != L("过滤正则无效"))
                    throw new InvalidOperationException("Accepted an invalid policy filter.");
                form.filter.Text = "(?i)direct";
                form.error.Text = "";
                await Shot(form, "members");
                await form.Dialog.SubmitAsync();
                form.name.Text = "Example policy group";
                form.tolerance.Text = "50";
                if (form.step != 2 || !form.selected.SequenceEqual(["DIRECT"]) ||
                    form.strategyRow.Visibility != Visibility.Collapsed || form.toleranceRow.Visibility != Visibility.Visible)
                    throw new InvalidOperationException("Group search changed selection or showed the wrong controls.");
                draft = form.Draft(form.ValidateMembers());
                if (draft["config"]?["interval"]?.ToString() != "300" || draft["providers"]?[0]?["interval"]?.ToString() != "86400")
                    throw new InvalidOperationException("Group test or provider interval lost its default.");
                await Shot(form, "options");
                MainWindow.InvokeSmokeButton(form.back);
                await window.WaitForViewAsync(() => form.step == 1 && form.policies.IsLoaded, "Could not revisit group members.");
                MainWindow.InvokeSmokeButton(form.back);
                await window.WaitForViewAsync(() => form.step == 0 && form.types["load-balance"].IsLoaded,
                    "Could not revisit the group type.");
                form.types["load-balance"].IsChecked = true;
                await form.Dialog.SubmitAsync();
                await form.Dialog.SubmitAsync();
                await window.WaitForViewAsync(() => form.strategy.IsLoaded && form.strategy.ActualWidth > 0,
                    "Load balancing did not show its selector.");
                form.strategy.SelectedIndex = 1;
                var balance = form.Draft(form.ValidateMembers())["config"]!;
                if (form.strategyRow.Visibility != Visibility.Visible || form.toleranceRow.Visibility != Visibility.Collapsed ||
                    balance["strategy"]?.ToString() != "round-robin" || balance["tolerance"] != null ||
                    balance["name"]?.ToString() != "Example policy group")
                    throw new InvalidOperationException("Changing the group type lost the draft or retained incompatible fields.");
            }
            finally { form.Dialog.Hide(); await pending; }

            draft["id"] = "smoke-group";
            draft["enabled"] = false;
            draft["config"]!["lazy"] = false;
            draft["providers"]!.AsArray().Add(new JsonObject { ["url"] = "https://example.com/second.yaml", ["interval"] = 0UL });
            var existing = JsonSerializer.SerializeToElement(draft);
            var edit = new GroupWizard(state, existing, default, false, false);
            if (edit.step != 1 || edit.back.Visibility != Visibility.Collapsed ||
                !JsonNode.DeepEquals(edit.Draft(edit.ValidateMembers()), draft))
                throw new InvalidOperationException("Editing a local group lost settings or reset its type.");
            var quick = new GroupWizard(state, existing, default, false, true);
            pending = quick.Dialog.ShowAsync();
            try
            {
                quick.name.Text = "Renamed policy group";
                await Shot(quick, "rename");
                var renamed = quick.Draft(new JsonArray());
                draft["config"]!["name"] = quick.name.Text;
                if (!JsonNode.DeepEquals(renamed, draft))
                    throw new InvalidOperationException("Renaming a group without an icon changed other settings.");
            }
            finally { quick.Dialog.Hide(); await pending; }
        }
    }

    internal static Task CheckGroupAsync(FrameworkElement owner, JsonElement state, Func<string, Task> capture) =>
        GroupWizard.Check(owner, state, capture);
}
