using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Automation;
using static Client.Views.LocalForms;

namespace Client.Views;

internal sealed partial class ProfilesPage : NativePage
{
    private readonly TextBox search = new() { PlaceholderText = L("搜索配置"), Width = 150, CornerRadius = new CornerRadius(15) };
    private Action? _render;
    internal SplitView Details { get; } = new()
    {
        DisplayMode = SplitViewDisplayMode.Overlay, PanePlacement = SplitViewPanePlacement.Right,
        OpenPaneLength = 384, Visibility = Visibility.Collapsed,
        PaneBackground = new SolidColorBrush(Microsoft.UI.Colors.Transparent)
    };
    private Button? _origin;
    private readonly StackPanel contents = new() { Spacing = 14 };
    private readonly TextBlock drawerTitle = Dashboard.Heading("");
    private readonly ScrollViewer drawerScroll = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

    public ProfilesPage()
    {
        var close = Dashboard.Quiet(L("关闭"), () => { Details.IsPaneOpen = false; return Task.CompletedTask; }, "\uE711");
        close.Content = AppIcons.Create("PanelRightClose", 18);
        drawerTitle.FontSize = Ui.Scale(20);
        drawerScroll.Content = contents;
        var sheet = new Grid
        {
            RowSpacing = 14, RowDefinitions = { new() { Height = GridLength.Auto }, new() },
            Children = { Dashboard.Line(drawerTitle, close), drawerScroll }
        };
        Grid.SetRow(drawerScroll, 1);
        Details.Pane = new Border
        {
            Style = StyleFor("PanelCard"), Background = BrushFor("DesktopPopoverBrush"),
            Margin = new Thickness(0, 12, 12, 12), Padding = new Thickness(18, 28, 18, 18), TabFocusNavigation = Microsoft.UI.Xaml.Input.KeyboardNavigationMode.Cycle, Child = sheet
        };
        PrepareDrawer(this, null, Details, close);
        Details.PaneClosed += (_, _) =>
        {
            if (Details.IsPaneOpen) return;
            Details.Visibility = Visibility.Collapsed;
            if (IsLoaded && _origin is { IsLoaded: true }) _origin.Focus(FocusState.Programmatic);
            _origin = null;
        };
        var add = new MenuFlyout();
        add.Items.Add(Option(L("订阅链接"), ImportUrl));
        add.Items.Add(Option(L("选择文件"), ImportFile));
        add.Items.Add(Option(L("编写 YAML"), () => DocumentEditor(default)));
        add.Items.Add(new MenuFlyoutSeparator());
        add.Items.Add(Option("Sub-Store", () => { Ui.Navigate("/substore"); return Task.CompletedTask; }));
        var import = new Button
        {
            Content = Row(AppIcons.Create("FilePlus2", 16), new TextBlock { Text = L("添加配置") }),
            Style = StyleFor("AccentButtonStyle"), Flyout = add, MinHeight = 30, Padding = new Thickness(12, 3, 12, 3)
        };
        AutomationProperties.SetName(import, L("添加配置"));
        EnableSearch(this, search, L("搜索配置"));
        search.TextChanged += (_, _) => _render?.Invoke();
        var toolbar = Row(search, import);
        Loaded += (_, _) => Ui.Window.SetHeaderAccessory(toolbar);
    }

    protected override async Task LoadAsync(CancellationToken token)
    {
        var profiles = await Call("profiles:list");
        var local = await Call("local:get-state");
        token.ThrowIfCancellationRequested();
        var airports = Strings(local.Get("settings").Get("airports")).ToHashSet();
        Details.IsPaneOpen = false;
        Body.Children.Clear();
        var ordered = profiles.Rows().OrderByDescending(p => p.Bool("active")).ThenBy(p => p.Int("createdAt")).ToArray();
        var panel = new StackPanel { Spacing = 14 };
        Body.Children.Add(panel);
        void Render()
        {
            panel.Children.Clear();
            var term = search.Text.Trim();
            var rows = ordered.Where(p =>
                $"{(p.Bool("active") ? L("正在使用 使用中") : "")} {p.Str("name")} {Kind(p).Description} {Format.Bytes(p.Int("size"))} {Time(p.Int("updatedAt"))}"
                    .Contains(term, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (rows.Length == 0)
            {
                panel.Children.Add(Card(L("我的配置"), Label(ordered.Length == 0
                    ? L("还没有配置。点击“添加配置”导入订阅、选择本地文件或编写 YAML。")
                    : L("没有匹配的配置，请调整搜索条件。"), true)));
                return;
            }
            panel.Children.Add(TileGrid(rows.Select(p => ProfileActions(p, airports.Contains(p.Str("id")))),
                minWidth: Ui.Scale(200), gap: 14));
        }
        _render = Render;
        Render();
    }

    private static MenuFlyoutItem Option(string title, Func<Task> action)
    {
        var option = new MenuFlyoutItem { Text = title };
        option.Click += async (_, _) =>
        {
            option.IsEnabled = false;
            try { await action(); }
            catch (Exception error) { Ui.Window.Report(error, LF($"{title}失败")); }
            finally { option.IsEnabled = true; }
        };
        return option;
    }

    private static (string Badge, string Description) Kind(JsonElement profile) => profile.Get("source").Str("type") switch
    {
        "url" => (L("远程"), L("远程订阅")), "file" => (L("本地"), L("本地文件")), _ => (L("手动"), L("手动配置"))
    };

    private static (string Relative, string Local) Updated(long millis)
    {
        if (millis is <= 0 or > 253402300799999) return ("—", "—");
        var timestamp = DateTimeOffset.FromUnixTimeMilliseconds(millis);
        var elapsed = DateTimeOffset.UtcNow - timestamp;
        var relative = elapsed.TotalMinutes switch
        {
            < -1 => timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
            < 1 => L("刚刚"),
            < 60 => LF($"{elapsed.Minutes} 分钟前"),
            < 1440 => LF($"{elapsed.Hours} 小时前"),
            _ when elapsed.Days < 30 => LF($"{elapsed.Days} 天前"),
            _ when elapsed.Days < 365 => LF($"{elapsed.Days / 30} 个月前"),
            _ => LF($"{elapsed.Days / 365} 年前")
        };
        return (relative, timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz", System.Globalization.CultureInfo.InvariantCulture));
    }

    private static Brush BrushFor(string key) => (Brush)Application.Current.Resources[key];

    private static Brush ProfileColor(string id)
    {
        // Same unsigned UTF-16 hash as the original profile picker.
        uint hash = 0;
        foreach (char c in id) hash = unchecked(hash * 31 + c);
        return BrushFor((hash % 5) switch
        {
            0 => "AccentFillColorDefaultBrush", 1 => "SectionBrush", 2 => "ProfileGreen",
            3 => "DownloadBrush", _ => "UploadBrush"
        });
    }

    private Border ProfileActions(JsonElement profile, bool airport)
    {
        var source = profile.Get("source");
        string id = profile.Str("id"), name = profile.Str("name");
        var active = profile.Bool("active");
        var menu = new MenuFlyout();
        var actions = menu.Items;
        var kind = Kind(profile);
        var updated = Updated(profile.Int("updatedAt"));
        var details = LF($"更新时间  {updated.Local}\n文件大小  {Format.Bytes(profile.Int("size"))}");
        Task Activate() => Mutate("profiles:activate", id);
        Button? open = null;
        Task ShowDetails()
        {
            _origin = open;
            drawerTitle.Text = name;
            contents.Children.Clear();
            contents.Children.Add(Label($"{kind.Description} · {updated.Relative}", true));
            contents.Children.Add(Label(details));
            if (active) contents.Children.Add(Badge(L("使用中"), BrushFor("UploadBrush")));
            if (airport) contents.Children.Add(Badge(L("机场")));
            var usage = source.Get("usage");
            if (usage.ValueKind == JsonValueKind.Object)
            {
                var used = usage.Int("download") + usage.Int("upload");
                var total = usage.Int("total");
                if (total > 0) contents.Children.Add(new ProgressBar { Maximum = total, Value = Math.Min(used, total) });
                contents.Children.Add(Label(total > 0 ? LF($"已用 {Format.Bytes(used)} / {Format.Bytes(total)}")
                    : LF($"已用 {Format.Bytes(used)}，总量未知"), true));
            }
            var expires = source.Int("expire");
            if (expires > 0) contents.Children.Add(Label(LF($"到期时间 {(expires <= 253402300799 ? Time(expires * 1000) : "—")}"), true));
            var commands = Row();
            if (!active) commands.Children.Add(ActionButton(L("使用此配置"), Activate, true));
            commands.Children.Add(ActionButton(L("编辑 YAML"), async () => await DocumentEditor(await Call("profiles:get", id))));
            commands.Children.Add(new Button { Content = L("更多"), Flyout = menu, Style = StyleFor("SecondaryAction") });
            contents.Children.Add(commands);
            Details.Visibility = Visibility.Visible;
            Details.IsPaneOpen = true;
            drawerScroll.ChangeView(null, 0, null, true);
            return Task.CompletedTask;
        }
        if (!active) actions.Add(Option(L("使用此配置"), Activate));
        actions.Add(Option(L("配置详情"), ShowDetails));
        if (source.Str("type") == "url") actions.Add(Option(L("编辑 YAML"), async () => await DocumentEditor(await Call("profiles:get", id))));
        if (active) actions.Add(Option(L("模式与端口"), () => EditScalars(id, name)));
        actions.Add(Option(L("重命名"), async () =>
        {
            if (await Prompt(L("重命名配置"), L("配置名称"), name) is { } text)
                await Mutate("profiles:rename", id, Required(text, L("名称")));
        }));
        if (source.Str("type") == "url")
        {
            actions.Add(Option(L("订阅地址"), async () =>
            {
                var old = await Call("profiles:get-source-url", id);
                var input = new PasswordBox { Header = L("订阅地址"), Password = old.ValueKind == JsonValueKind.String ? old.GetString()! : "" };
                if (await Edit(this, L("编辑订阅地址"), L("保存"), async () =>
                {
                    await Call("profiles:set-source-url", id, Required(input.Password, L("地址")));
                }, input, Label(L("保存后可点击“更新订阅”获取新配置。"), true))) await LoadAsync(default);
            }));
        }
        actions.Add(Option(airport ? L("取消作为机场") : L("用作机场"), async () =>
        {
            if (!await Confirm(airport ? L("取消作为机场") : L("用作机场"),
                airport ? L("移除该订阅为其他配置提供的节点？") : L("将这份配置的节点作为同名代理集合，供其他配置中的策略组使用？"))) return;
            string warning = await LocalStore.Change(settings =>
            {
                var ids = LocalStore.Array(settings, "airports");
                var current = ids.FirstOrDefault(v => v?.ToString() == id);
                if (airport && current != null) ids.Remove(current);
                else if (!airport && current == null) ids.Add(id);
            });
            await LoadAsync(default);
            await LocalStore.Feedback(warning);
        }));
        actions.Add(Option(L("外部编辑"), async () =>
        {
            var opened = await Call("profiles:open-file", id);
            await Notice(L("编辑工作副本"), (opened.Bool("keptUnapplied") ? L("保留了此前尚未应用的工作副本。\n") : "") +
                L("在外部编辑器中保存后，点击“读取工作副本”核对并应用更改。"));
        }));
        actions.Add(Option(L("读取工作副本"), async () =>
        {
            var temporary = await Call("profiles:read-external", id);
            if (temporary.ValueKind != JsonValueKind.String) throw new InvalidOperationException(L("该配置没有工作副本。"));
            await DocumentEditor(await Call("profiles:get", id), temporary.GetString());
        }));
        if (!profile.Bool("active"))
            actions.Add(Option(L("删除"), async () =>
            {
                if (await Confirm(L("删除配置"), LF($"确定删除“{name}”？"))) await Mutate("profiles:delete", id);
            }));
        var more = new Button
        {
            Content = AppIcons.Create("Ellipsis", 16), Flyout = menu,
            Style = StyleFor("SubtleButtonStyle")
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(more, LF($"{name} 的更多操作"));
        ToolTipService.SetToolTip(more, LF($"{name} 的更多操作"));
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var remote = source.Str("type") == "url";
        var primary = remote
            ? Dashboard.Quiet(L("更新订阅"), () => Mutate("profiles:update-from-source", id))
            : Dashboard.Quiet(L("编辑 YAML"), async () => await DocumentEditor(await Call("profiles:get", id)));
        var help = (string)primary.Content;
        AutomationProperties.SetName(primary, help);
        ToolTipService.SetToolTip(primary, help);
        primary.Content = AppIcons.Create(remote ? "RotateCw" : "Pencil", 15);
        foreach (var button in new[] { primary, more })
        {
            button.Width = button.Height = button.MinWidth = button.MinHeight = 26;
            button.Padding = new Thickness(0);
            button.Foreground = BrushFor("TextFillColorSecondaryBrush");
            button.BorderBrush = BrushFor("DividerStrokeColorDefaultBrush");
            buttons.Children.Add(button);
        }
        var title = Dashboard.Heading(name);
        title.FontSize = Ui.Scale(14);
        title.Foreground = ProfileColor(id);
        title.TextWrapping = TextWrapping.NoWrap;
        title.MaxLines = 1;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        ToolTipService.SetToolTip(title, name);
        var header = Dashboard.Line(title, buttons);
        title.VerticalAlignment = VerticalAlignment.Top;
        var selection = BrushFor("UploadBrush");
        var status = Row(Badge(kind.Badge));
        if (active) status.Children.Add(Badge(L("使用中"), selection));
        if (airport) status.Children.Add(Badge(L("机场")));
        var age = new TextBlock { Text = updated.Relative, Style = StyleFor("ColumnLabel"), FontSize = Ui.Scale(11) };
        ToolTipService.SetToolTip(age, details);
        var footer = Dashboard.Line(status, age);
        footer.ColumnSpacing = 6;
        var info = Stack(header, footer);
        info.Spacing = 14;
        title.IsHitTestVisible = footer.IsHitTestVisible = false;
        open = Dashboard.Quiet(L("配置详情"), ShowDetails);
        open.Content = null;
        open.HorizontalAlignment = HorizontalAlignment.Stretch;
        open.VerticalAlignment = VerticalAlignment.Stretch;
        open.CornerRadius = new CornerRadius(18);
        AutomationProperties.SetName(open, $"{name} · {kind.Description} · {updated.Relative}");
        ToolTipService.SetToolTip(open, $"{name} · {kind.Description}\n{details}");
        info.Margin = new Thickness(14);
        var card = new Border
        {
            Style = StyleFor("PanelCard"), Padding = new Thickness(0),
            Child = new Grid { Children = { open, info } }
        };
        Elevate(card);
        if (active) card.BorderBrush = selection;
        return card;
    }

    private static Border Badge(string text, Brush? accent = null)
    {
        var label = new TextBlock { Text = text, Style = StyleFor("ColumnLabel"), FontSize = Ui.Scale(11) };
        if (accent != null) label.Foreground = accent;
        return new Border
        {
            Child = label, Padding = new Thickness(9, 0, 9, 0), MinHeight = 20, CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            BorderBrush = accent ?? (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"]
        };
    }

    private async Task Mutate(string channel, params object?[] args)
    {
        await Call(channel, args);
        await LoadAsync(default);
    }

    private async Task EditScalars(string id, string name)
    {
        var original = await Call("profiles:get", id);
        var document = original.Str("document");
        // Match the top-level scalar lines supported by profiles:edit-document.
        string Scalar(string key)
        {
            var line = document.Split('\n').FirstOrDefault(s => s.StartsWith(key + ":", StringComparison.Ordinal));
            return line == null ? "" : line[(key.Length + 1)..].Split('#', 2)[0].Trim().Trim('\'', '"');
        }
        string[] values = ["", "rule", "global", "direct"];
        var mode = Choice(L("配置模式"), new[] { L("保持原值"), L("规则"), L("全局"), L("直连") });
        mode.SelectedIndex = Math.Max(0, Array.IndexOf(values, Scalar("mode").ToLowerInvariant()));
        var port = Field(L("混合端口（留空保持原值）"), Scalar("mixed-port"));
        var initial = (mode.SelectedIndex, port.Text);
        if (await Edit(this, LF($"模式与端口 · {name}"), L("保存"), async () =>
        {
            var edits = new List<object>();
            if (mode.SelectedIndex > 0 && mode.SelectedIndex != initial.SelectedIndex)
                edits.Add(new { key = "mode", value = values[mode.SelectedIndex] });
            if (!string.IsNullOrWhiteSpace(port.Text) && port.Text.Trim() != initial.Text)
            {
                if (!ushort.TryParse(port.Text, out var number))
                    throw new InvalidOperationException(L("混合端口应为 0 至 65535 之间的整数。"));
                edits.Add(new { key = "mixed-port", value = number.ToString() });
            }
            if (edits.Count == 0) return;
            var current = await Call("profiles:get", id);
            if (!current.Get("meta").Bool("active") || current.Str("document") != document)
                throw new InvalidOperationException(L("使用中的配置已更改，请刷新后重试。"));
            await Call("profiles:edit-document", id, edits);
        }, Label(L("只修改当前配置文档中的相应字段，保留其他内容与注释。运行端口由“内核设置”接管。"), true),
            mode, port)) await LoadAsync(default);
    }

    private async Task ImportUrl()
    {
        var name = Field(L("名称（可选）"));
        var url = new PasswordBox { Header = L("订阅地址"), PlaceholderText = "https://" };
        var activate = new CheckBox { Content = L("导入后立即使用") };
        JsonElement imported = default;
        if (await Edit(this, L("从订阅链接导入"), L("导入"), async () =>
        {
            imported = await Call("profiles:import-from-url", name.Text.Trim(), Required(url.Password, L("订阅地址")), false);
        }, name, url, activate)) await FinishImport(imported, activate.IsChecked == true);
    }

    // A failed kernel reload restores the active pointer but keeps the new profile.
    // Close the import dialog before activation so a retry cannot duplicate it.
    private async Task FinishImport(JsonElement imported, bool activate)
    {
        if (imported.ValueKind == JsonValueKind.Object) search.Text = "";
        if (activate)
        {
            try { await Call("profiles:activate", imported.Str("id")); }
            catch (Exception error)
            {
                await Notice(L("已导入，未能启用"), LF($"配置已保存在“我的配置”。请修正问题后点击“使用此配置”，无需重复导入。\n{error.Message}"));
            }
        }
        if (IsLoaded) await LoadAsync(default);
    }

    private async Task ImportFile()
    {
        var file = await PickConfigFile();
        if (file != null) await DocumentEditor(default, await Windows.Storage.FileIO.ReadTextAsync(file), file.Path);
    }

    private async Task DocumentEditor(JsonElement profile, string? initial = null, string? file = null)
    {
        var meta = profile.Get("meta");
        string id = meta.Str("id"), original = profile.Str("document");
        bool create = id.Length == 0;
        var name = Field(L("配置名称"), file == null ? meta.Str("name") : System.IO.Path.GetFileNameWithoutExtension(file));
        var editor = Field(L("YAML 文档"), initial ?? original, 12);
        var activate = new CheckBox { Content = L("导入后立即使用") };
        var status = Label("", true);
        var validate = new Button { Content = L("检查配置") };
        validate.Click += async (_, _) =>
        {
            validate.IsEnabled = false;
            var text = editor.Text;
            try
            {
                var report = await Call("profiles:validate", Document(editor, initial ?? original));
                var issues = report.Get("issues").Rows().Select(i =>
                    (i.Int("line") > 0 ? LF($"第 {i.Int("line")} 行  ") : "") + i.Str("message"));
                if (text == editor.Text)
                    status.Text = (report.Bool("ok") ? L("校验通过") : L("校验未通过")) + "\n" + string.Join("\n", issues);
            }
            catch (Exception error) { if (text == editor.Text) status.Text = error.Message; }
            finally { validate.IsEnabled = true; }
            if (status.IsLoaded && status.Text.Length > 0) status.StartBringIntoView();
        };
        editor.TextChanged += (_, _) => status.Text = "";
        var fields = new List<UIElement>();
        if (create) fields.Add(name);
        fields.AddRange(new UIElement[] { editor, validate, status });
        if (create) fields.Add(activate);
        JsonElement imported = default;
        if (await Edit(this, create ? L("导入配置") : LF($"编辑 · {name.Text}"), create ? L("导入") : L("保存"), async () =>
        {
            string document = Document(editor, initial ?? original);
            if (create)
            {
                object source = file == null ? new { type = "manual" } : new { type = "file", path = file };
                imported = await Call("profiles:import", new { name = Required(name.Text, L("配置名称")), document, source, activate = false });
            }
            else
            {
                if ((await Call("profiles:get", id)).Str("document") != original)
                    throw new InvalidOperationException(L("配置已更改。请保留本次修改并重新打开文档核对。"));
                await Call("profiles:replace-document", id, document);
            }
        }, fields.ToArray())) await FinishImport(imported, create && activate.IsChecked == true);
    }
}
