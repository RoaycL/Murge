using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using static Client.Views.LocalForms;

namespace Client.Views;

internal sealed partial class OverridesPage : NativePage
{
    private readonly TextBox search = new() { PlaceholderText = L("搜索名称、作用范围或类型") };
    private Action? _render;

    public OverridesPage()
    {
        EnableSearch(this, search, L("搜索覆写"));
        search.TextChanged += (_, _) => _render?.Invoke();
    }

    private static Brush BrushFor(string key) => (Brush)Application.Current.Resources[key];

    private static Border Badge(string text, string color, byte r, byte g, byte b)
    {
        var caption = new TextBlock
        {
            Text = text, FontSize = Ui.Scale(10), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis, Foreground = BrushFor(color)
        };
        return new Border
        {
            CornerRadius = new CornerRadius(6), Child = caption,
            Padding = new Thickness(5, 2, 5, 2), VerticalAlignment = VerticalAlignment.Center,
            Background = Ui.Window.ContrastEnabled ? BrushFor("ButtonBackground")
                : new SolidColorBrush(Windows.UI.Color.FromArgb(36, r, g, b))
        };
    }

    private static Button FooterAction(string text, Func<Task> action)
    {
        var button = ActionButton(text, action);
        button.FontSize = Ui.Scale(12);
        button.BorderBrush = BrushFor("DividerStrokeColorDefaultBrush");
        if (!Ui.Window.ContrastEnabled) button.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(13, 127, 127, 127));
        return button;
    }

    protected override async Task LoadAsync(CancellationToken token)
    {
        var snapshot = await Call("overrides:list");
        var profiles = (await Call("profiles:list")).Rows().ToArray();
        var last = await Call("overrides:last-known-good");
        token.ThrowIfCancellationRequested();

        string Scope(JsonElement item) => item.Str("scope") == "global" ? L("全局") :
            profiles.FirstOrDefault(p => p.Str("id") == item.Str("profileId")).Str("name", L("绑定配置已删除"));
        var items = snapshot.Get("items").Rows().OrderBy(o => o.Int("order")).ToArray();
        var validate = FooterAction(L("校验"), ValidateOverrides);
        var preview = FooterAction(L("预演"), Preview);
        _render = null;
        if (items.Length == 0) search.Text = "";
        var list = new StackPanel { Spacing = 6 };
        var count = SettingsLayout.Hint("");
        var enabled = items.Count(o => o.Bool("enabled"));

        Border Item(JsonElement item)
        {
            var id = item.Str("id");
            var name = item.Str("name");
            var index = item.Int("order");
            var active = item.Bool("enabled");
            var up = Dashboard.Quiet(L("上移"), () => Write("overrides:move", id, "up"), "\uE74A");
            var down = Dashboard.Quiet(L("下移"), () => Write("overrides:move", id, "down"), "\uE74B");
            up.IsEnabled = index > 0;
            down.IsEnabled = index < items.Length - 1;
            var toggle = new ToggleSwitch
            {
                IsOn = active, Width = 37, MinWidth = 0, OnContent = "", OffContent = "",
                RenderTransformOrigin = new(0.5, 0.5), RenderTransform = new ScaleTransform { ScaleX = 34d / 37 },
                VerticalAlignment = VerticalAlignment.Center
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(toggle, LF($"启用{name}"));
            ToolTipService.SetToolTip(toggle, active ? L("停用") : L("启用"));
            toggle.Toggled += async (_, _) =>
            {
                if (!toggle.IsEnabled || toggle.IsOn == active) return;
                toggle.IsEnabled = false;
                try { await Write("overrides:set-enabled", id, !active); }
                catch (Exception error)
                {
                    toggle.IsOn = active;
                    Ui.Window.Report(error, L("切换覆写失败"));
                }
                finally { toggle.IsEnabled = true; }
            };
            var edit = Dashboard.Quiet(L("编辑"), () => Editor(item, profiles), "\uE70F");
            var remove = Dashboard.Quiet(L("删除"), async () =>
            {
                if (await Confirm(L("删除覆写"), name)) await Write("overrides:remove", id);
            }, "\uE74D");
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            foreach (var button in new[] { up, down, edit, remove })
            {
                button.Width = button.Height = button.MinHeight = button.MinWidth = 26;
                button.Padding = new Thickness(0);
                if (button.Content is FontIcon glyph) glyph.FontSize = 14;
                actions.Children.Add(button);
            }
            actions.Children.Add(toggle);
            var kind = item.Str("kind") == "js" ? Badge("JS", "SectionBrush", 255, 179, 64)
                : Badge("YAML", "AccentFillColorDefaultBrush", 21, 135, 248);
            var title = new TextBlock
            {
                Text = name, FontSize = Ui.Scale(12), VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis, Opacity = active ? 1 : 0.6
            };
            ToolTipService.SetToolTip(title, name);
            string scopeName = Scope(item);
            var scope = item.Str("scope") == "global"
                ? Badge(scopeName, "TextFillColorSecondaryBrush", 127, 127, 127)
                : Badge(scopeName, "ProfileGreen", 49, 201, 90);
            scope.MaxWidth = Ui.Scale(135);
            ToolTipService.SetToolTip(scope, scopeName);
            var info = new Grid
            {
                ColumnSpacing = 10, ColumnDefinitions = { new() { Width = GridLength.Auto }, new(), new() { Width = GridLength.Auto } },
                Children = { kind, title, scope }
            };
            Grid.SetColumn(title, 1);
            Grid.SetColumn(scope, 2);
            var row = Dashboard.Line(info, actions, stackBelow: 440);
            return new Border
            {
                Child = row, Padding = new Thickness(12, 8, 12, 8), CornerRadius = new CornerRadius(10),
                BorderBrush = BrushFor("DividerStrokeColorDefaultBrush"), BorderThickness = new Thickness(1),
                Background = Ui.Window.ContrastEnabled ? BrushFor("ButtonBackground")
                    : new SolidColorBrush(Windows.UI.Color.FromArgb(13, 127, 127, 127))
            };
        }

        void Render()
        {
            var term = search.Text.Trim();
            count.Visibility = term.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            list.Children.Clear();
            foreach (var item in items)
            {
                var caption = $"{item.Int("order") + 1}. {item.Str("name")} {item.Str("kind")} {Scope(item)} {(item.Bool("enabled") ? L("已启用") : L("已停用"))}";
                if (caption.Contains(term, StringComparison.OrdinalIgnoreCase)) list.Children.Add(Item(item));
            }
            count.Text = term.Length == 0 ? LF($"共 {items.Length} 项，已启用 {enabled} 项") : LF($"匹配 {list.Children.Count} / {items.Length} 项");
            if (list.Children.Count == 0)
                list.Children.Add(Label(items.Length == 0 ? L("尚未添加覆写。可添加 YAML 或 JavaScript 来调整现有配置。") : L("没有匹配的覆写。"), true));
        }

        _render = Render;
        Render();
        Body.Children.Clear();
        Body.Spacing = 14;
        Body.Children.Add(SettingsLayout.Hint(L("按顺序在配置启动前应用 YAML、脚本与规则增强。")));
        var divider = SettingsLayout.Divider();
        divider.Margin = new Thickness(0, 32, 0, 4);
        Body.Children.Add(divider);
        var intro = SettingsLayout.SectionIntro(L("配置覆写"),
            L("在订阅配置之上叠加自定义规则、分组或 DNS，无需改动订阅文件；下次启动内核时生效。"));
        ToolTipService.SetToolTip(intro, LF($"共 {items.Length} 项，已启用 {enabled} 项"));
        var add = ActionButton(L("＋ 新增"), () => Editor(default, profiles), true);
        add.FontSize = Ui.Scale(12);
        Body.Children.Add(Dashboard.Line(intro, add));
        Body.Children.Add(search);
        Body.Children.Add(count);
        Body.Children.Add(list);
        Button restore;
        if (last.ValueKind == JsonValueKind.Object)
        {
            int savedCount = last.Get("snapshot").Rows().Count();
            restore = FooterAction(L("回滚到最后可用"), async () =>
            {
                if (!await Confirm(L("恢复上次可用的覆写"), L("当前覆写列表将由上一次校验通过的版本替换。"))) return;
                var current = await Call("overrides:last-known-good");
                if (current.Int("capturedAt") != last.Int("capturedAt"))
                    throw new InvalidOperationException(L("可恢复的版本已更改，请刷新后核对。"));
                await Write("overrides:reset-to-last-good");
            });
            restore.IsEnabled = items.Length > 0 || savedCount > 0;
            var hint = LF($"{Time(last.Int("capturedAt"))}   ·   {savedCount} 项");
            ToolTipService.SetToolTip(restore, LF($"上次可用的覆写   ·   {hint}"));
        }
        else
        {
            restore = FooterAction(L("回滚到最后可用"), () => Task.CompletedTask);
            restore.IsEnabled = false;
        }
        Body.Children.Add(ActionRow(restore, validate, preview));
    }

    private async Task Write(string channel, params object?[] args)
    {
        var result = await Call(channel, args);
        await LoadAsync(default);
        await LocalStore.Feedback(result.Str("reloadError"));
    }

    internal static bool AppliesTo(JsonElement item, JsonElement[] profiles, string profile) =>
        profile.Length > 0 && profiles.Any(p => p.Str("id") == profile && p.Bool("active")) &&
        item.Bool("enabled") && (item.Str("scope") == "global" ||
            (item.Str("scope") == "profile" && item.Str("profileId") == profile));

    internal static async Task EditById(FrameworkElement owner, string id, string profile, bool profileOnly = false)
    {
        var snapshot = await Call("overrides:list");
        var item = snapshot.Get("items").Rows().FirstOrDefault(o => o.Str("id") == id);
        if (id.Length == 0 || item.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException(L("这项覆写已不存在，请刷新规则列表。"));
        var profiles = (await Call("profiles:list")).Rows().ToArray();
        if (!AppliesTo(item, profiles, profile) || (profileOnly && item.Str("scope") != "profile"))
            throw new InvalidOperationException(L("当前配置或覆写范围已变更，请刷新后再选择规则。"));
        if (owner.IsLoaded) await EditDocument(owner, item, profiles, profile);
    }

    private async Task Editor(JsonElement item, JsonElement[] profiles)
    {
        if (!await EditDocument(this, item, profiles)) return;
        if (item.Str("id").Length == 0) search.Text = "";
        if (IsLoaded) await LoadAsync(default);
    }

    private static async Task<bool> EditDocument(FrameworkElement owner, JsonElement item, JsonElement[] profiles,
        string? activeProfile = null)
    {
        var id = item.Str("id");
        var name = Field(L("名称"), item.Str("name"));
        var kind = Choice(L("覆写类型"), new[] { "YAML", "JavaScript" }, item.Str("kind") == "js" ? "JavaScript" : "YAML");
        var scope = Choice(L("作用范围"), new[] { L("全局") }.Concat(profiles.Select((p, i) => $"{i + 1} · {p.Str("name")}")));
        if (item.Str("scope") == "profile")
        {
            int index = Array.FindIndex(profiles, p => p.Str("id") == item.Str("profileId"));
            scope.SelectedIndex = index < 0 ? -1 : index + 1;
            scope.PlaceholderText = L("原配置已删除，请选择配置");
        }
        var content = Field(L("覆写内容"), item.Str("content"), 11);
        string warning = "";
        if (!await Edit(owner, id.Length == 0 ? L("新增覆写") : L("编辑整项覆写"), L("保存"), async () =>
        {
            if (scope.SelectedIndex < 0) throw new InvalidOperationException(L("请选择作用范围。"));
            var input = new
            {
                name = Required(name.Text, L("名称")),
                scope = scope.SelectedIndex == 0 ? "global" : "profile",
                profileId = scope.SelectedIndex == 0 ? null : profiles[scope.SelectedIndex - 1].Str("id"),
                kind = kind.SelectedIndex == 0 ? "yaml" : "js",
                content = Document(content, item.Str("content"))
            };
            if (input.content.Trim().Length == 0) throw new InvalidOperationException(L("请填写覆写内容。"));
            if (id.Length > 0)
            {
                var current = (await Call("overrides:list")).Get("items").Rows().FirstOrDefault(o => o.Str("id") == id);
                if (current.ValueKind != JsonValueKind.Object || !JsonElement.DeepEquals(current, item))
                    throw new InvalidOperationException(L("这项覆写已被修改或删除，请重新打开后核对。"));
                if (activeProfile != null && !AppliesTo(current, (await Call("profiles:list")).Rows().ToArray(), activeProfile))
                    throw new InvalidOperationException(L("当前配置已变更，请重新打开规则列表。"));
            }
            var saved = id.Length == 0 ? await Call("overrides:create", input) : await Call("overrides:update", id, input);
            warning = saved.Str("reloadError");
        }, name, kind, scope, content, Label(L("YAML 使用 +rules 在原规则前插入，使用 rules+ 在末尾追加。JavaScript 需定义 main(config)。"), true))) return false;
        await LocalStore.Feedback(warning);
        return true;
    }

    private async Task ValidateOverrides()
    {
        var result = await Call("overrides:validate");
        var lines = result.Get("issues").Rows().Select(i => $"{i.Str("itemName")}  {i.Str("message")}".Trim()).ToArray();
        await Notice(result.Bool("valid") ? L("覆写校验通过") : L("覆写校验未通过"),
            lines.Length > 0 ? string.Join("\n", lines) : result.Bool("valid") ? L("当前配置的覆写未发现问题。") : L("未返回详细原因，请检查覆写内容。"));
        await LoadAsync(default);
    }

    private static string ValueLabel(string key, JsonElement value, string missing) => value.ValueKind switch
    {
        JsonValueKind.True => L("已启用"),
        JsonValueKind.False => L("已停用"),
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.Number when key == "rules" => LF($"{value} 条规则"),
        JsonValueKind.Number => value.ToString(),
        JsonValueKind.Object when value.Bool("masked") => L("已隐藏"),
        _ => missing
    };

    private static string StepChange(JsonElement field)
    {
        string key = field.Str("key");
        string before = ValueLabel(key, field.Get("before"), "—"), after = ValueLabel(key, field.Get("after"), "—");
        return field.Str("action") switch
        {
            "add" => after == "—" ? L("新增") : LF($"新增 {after}"),
            "remove" => before == "—" ? L("已删除") : LF($"已删除 {before}"),
            _ when before == after => before == "—" ? L("内容已变更") : LF($"{after}（内容已变更）"),
            _ => $"{before} → {after}"
        };
    }

    private static StackPanel PreviewSteps(JsonElement steps)
    {
        var list = Stack();
        int index = 0;
        foreach (var step in steps.Rows())
        {
            string scope = step.Str("scope") == "profile" ? L("当前配置") : L("全局");
            string kind = step.Str("kind") == "js" ? "JS" : "YAML";
            var title = Dashboard.Heading($"{++index}. {step.Str("name")}");
            title.TextWrapping = TextWrapping.Wrap;
            var item = Stack(Dashboard.Line(title, Label($"{scope} · {kind}", true)));
            item.Spacing = 5;
            foreach (var field in step.Get("fields").Rows())
            {
                var key = field.Str("key") switch
                {
                    "external-controller" => L("控制器端口"), var other => other
                };
                item.Children.Add(Dashboard.Line(Label(key, true), Label(StepChange(field)), 360));
                var delta = field.Get("delta");
                if (delta.Int("first") is > 0 and var first)
                {
                    var added = delta.Int("added");
                    var removed = delta.Int("removed");
                    item.Children.Add(Label(added == 0 && removed == 0
                        ? LF($"从第 {first} 条开始调整顺序")
                        : LF($"首处差异在第 {first} 条 · 新增 {added} 条 · 移除 {removed} 条"), true));
                }
            }
            if (step.Int("otherChanges") is > 0 and var count)
                item.Children.Add(Label(LF($"另有 {count} 个字段变更，详情见脱敏文档。"), true));
            if (step.Bool("skipped"))
                item.Children.Add(Label(kind == "JS" ? L("脚本执行失败，已跳过") : L("解析失败，已跳过")));
            else if (item.Children.Count == 1) item.Children.Add(Label(L("无字段变更"), true));
            list.Children.Add(new Border
            {
                Child = item, Padding = new Thickness(0, 4, 0, 12),
                BorderThickness = new Thickness(0, 0, 0, 1), BorderBrush = BrushFor("DividerStrokeColorDefaultBrush")
            });
        }
        if (index == 0) list.Children.Add(Label(L("没有可预演的覆写。"), true));
        return list;
    }

    private static StackPanel CompareRuntime(JsonElement result)
    {
        var summary = result.Get("summary");
        var live = result.Get("live");
        var lastWrite = new Dictionary<string, int>();
        int index = 0;
        foreach (var step in result.Get("steps").Rows())
        {
            ++index;
            if (step.Bool("skipped")) continue;
            foreach (var field in step.Get("fields").Rows()) lastWrite[field.Str("key")] = index;
        }
        var rows = Stack(Dashboard.Columns(Label(L("设置项"), true), Label(L("覆写结果"), true), Label(L("内核运行值"), true)));
        foreach (var (key, title) in new[] { ("mode", L("出站模式")), ("find-process-mode", L("进程识别")),
            ("tun.enable", L("TUN 模式")), ("tun.device", L("TUN 网卡")), ("rules", L("规则数量")) })
        {
            var value = summary.Get(key);
            var running = live.Get(key);
            var source = lastWrite.TryGetValue(key, out int step)
                ? LF($"第 {step} 步") : value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? "" : L("原配置");
            var field = Stack(Dashboard.Heading(title));
            field.Spacing = 2;
            if (source.Length > 0) field.Children.Add(Label(source, true));
            var actual = Stack(Label(ValueLabel(key, running, L("未确认"))));
            actual.Spacing = 2;
            if (value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined or JsonValueKind.Object)
                && running.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined or JsonValueKind.Object)
                && !JsonElement.DeepEquals(value, running))
                actual.Children.Add(Dashboard.Heading(L("与预演不同"), true));
            var expected = Label(ValueLabel(key, value, L("未指定")));
            expected.VerticalAlignment = VerticalAlignment.Top;
            rows.Children.Add(Dashboard.Columns(field, expected, actual));
        }
        return Stack(Card("", rows), Label(L("运行值取自打开预演时的内核。本地规则和内核设置也会影响结果，规则条数相同不代表内容或顺序相同。"), true));
    }

    private async Task Preview()
    {
        var result = await Call("overrides:preview");
        if (XamlRoot == null) return;
        if (result.Bool("unavailable"))
        {
            await Notice(L("无法预演"), string.Join("\n", Strings(result.Get("warnings"))));
            return;
        }
        await PreviewDialog(result).ShowAsync();
    }

    private static AppDialog PreviewDialog(JsonElement result)
    {
        var mode = Choice(L("查看文档"), [L("逐步对比"), L("运行对照"), L("应用覆写后"), L("应用覆写前")]);
        var steps = PreviewSteps(result.Get("steps"));
        var runtime = CompareRuntime(result);
        var content = Field("YAML", "", 13);
        content.IsReadOnly = true;
        var warnings = string.Join("\n", Strings(result.Get("warnings")));
        var view = new Border { Child = steps };
        var scroll = ScrollContent(warnings.Length == 0 ? view : Stack(Label(warnings), view), 440);
        mode.SelectionChanged += (_, _) =>
        {
            switch (mode.SelectedIndex)
            {
                case 0: view.Child = steps; break;
                case 1: view.Child = runtime; break;
                default:
                    content.Text = result.Str(mode.SelectedIndex == 2 ? "appliedText" : "baseText");
                    view.Child = content;
                    break;
            }
            scroll.ChangeView(null, 0, null, true);
        };
        var panel = new Grid
        {
            RowSpacing = 10,
            RowDefinitions = { new() { Height = GridLength.Auto }, new() },
            Children = { mode, scroll }
        };
        Grid.SetRow(scroll, 1);
        return Dialog(L("覆写预演（已脱敏）"), panel);
    }

    internal async Task CheckPreviewAsync(Func<Task> capture)
    {
        if (!Smoke.Enabled || !IsLoaded) throw new InvalidOperationException();
        var result = JsonSerializer.Deserialize<JsonElement>("""
            {
              "steps":[{"name":"Home","kind":"yaml","scope":"profile","fields":[
                {"key":"mode","before":"global","after":"rule"},
                {"key":"rules","before":17,"after":17,"delta":{"first":2,"added":0,"removed":0}}
              ]}],
              "summary":{"mode":"rule","find-process-mode":"strict","tun.enable":true,"tun.device":"Mihomo","rules":17},
              "live":{"mode":"global","tun.enable":true,"tun.device":"Mihomo","rules":19}
            }
            """);
        var dialog = PreviewDialog(result);
        var pending = dialog.ShowAsync();
        bool Has(string text) => MainWindow.Descendants<TextBlock>(dialog).Any(t => t.Text == text && t.IsLoaded && t.ActualWidth > 0);
        try
        {
            await Ui.Window.WaitForViewAsync(() => Has(LF($"从第 {2} 条开始调整顺序")), "A rule reorder lost its first changed position.");
            var mode = MainWindow.Descendants<ComboBox>(dialog).Single();
            mode.SelectedIndex = 1;
            await Ui.Window.WaitForViewAsync(() => Has(L("未确认")) && Has(L("与预演不同")) && Has(LF($"第 {1} 步")),
                "The comparison lost the source, unconfirmed readback or mismatch.");
            await capture();
            mode.SelectedIndex = 0;
            await Ui.Window.WaitForViewAsync(() => Has("global → rule"), "Cannot return to override steps.");
        }
        finally { dialog.Hide(); }
        await pending.WaitAsync(TimeSpan.FromSeconds(3));
    }
}
