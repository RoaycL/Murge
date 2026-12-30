using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Automation;
using static Client.Views.LocalForms;

namespace Client.Views;

internal sealed partial class ProfilesPage : NativePage
{
    private readonly TextBox search = new() { PlaceholderText = L("搜索配置"), Width = 150, CornerRadius = new CornerRadius(15) };
    private Action? _render;
    internal SplitView Details { get; } = new() { Visibility = Visibility.Collapsed };
    private Button? _origin;
    private readonly StackPanel contents = new() { Spacing = 0 };
    private readonly StackPanel actionsPanel = new() { Spacing = 8 };
    private readonly TextBlock drawerTitle = Dashboard.Heading("");
    private readonly TextBlock drawerSubtitle = Label("", true);
    private readonly ScrollViewer drawerScroll = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

    public ProfilesPage()
    {
        var close = Dashboard.Quiet(L("关闭"), () => { Details.IsPaneOpen = false; return Task.CompletedTask; }, "\uE711");
        close.Content = AppIcons.Create("PanelRightClose", 18);
        drawerTitle.FontSize = Ui.Scale(20);
        drawerTitle.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
        drawerSubtitle.Style = StyleFor("ColumnLabel");
        drawerTitle.MaxLines = 2;
        drawerTitle.TextTrimming = TextTrimming.CharacterEllipsis;
        drawerScroll.Content = contents;
        var heading = Stack(drawerTitle, drawerSubtitle);
        heading.Spacing = 4;
        var footer = new Border
        {
            Child = actionsPanel, Padding = new Thickness(0, 12, 0, 0),
            BorderThickness = new Thickness(0, 1, 0, 0), BorderBrush = BrushFor("DividerStrokeColorDefaultBrush")
        };
        var sheet = new Grid
        {
            RowSpacing = 14, RowDefinitions = { new() { Height = GridLength.Auto }, new(), new() { Height = GridLength.Auto } },
            Children = { Dashboard.Line(heading, close), drawerScroll, footer }
        };
        Grid.SetRow(drawerScroll, 1);
        Grid.SetRow(footer, 2);
        Details.Pane = new Border
        {
            Style = StyleFor("PanelCard"),
            Margin = new Thickness(0, 12, 12, 12), Padding = new Thickness(20, 28, 20, 18), TabFocusNavigation = Microsoft.UI.Xaml.Input.KeyboardNavigationMode.Cycle, Child = sheet
        };
        PrepareDrawer(this, null, Details, close);
        Details.PaneClosed += (_, _) =>
        {
            if (Details.IsPaneOpen) return;
            Details.Visibility = Visibility.Collapsed;
            if (IsLoaded && _origin is { IsLoaded: true }) _origin.Focus(FocusState.Programmatic);
            _origin = null;
        };
        var add = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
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
            panel.Children.Add(TileGrid(rows.Select(p => ProfileActions(p, airports.Contains(p.Str("id")), out _)),
                minWidth: Ui.Scale(200), gap: 14));
        }
        _render = Render;
        Render();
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

    private void Detail(string key, string value)
    {
        contents.Children.Add(new Border
        {
            Child = Dashboard.Line(Label(key, true), Label(value)), Padding = new Thickness(0, 7, 0, 7),
            BorderThickness = new Thickness(0, 0, 0, 1), BorderBrush = BrushFor("DividerStrokeColorDefaultBrush")
        });
    }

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

    private Border ProfileActions(JsonElement profile, bool airport, out MenuFlyout menu)
    {
        var source = profile.Get("source");
        string id = profile.Str("id"), name = profile.Str("name");
        var active = profile.Bool("active");
        var remote = source.Str("type") == "url";
        var quota = Quota.Read(source);
        var failure = RefreshFailure(profile);
        async Task Refresh()
        {
            try { await Call("profiles:update-from-source", id); }
            finally { if (IsLoaded) await LoadAsync(default); }
        }
        menu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        var actions = menu.Items;
        var kind = Kind(profile);
        var updated = Updated(profile.Int("updatedAt"));
        var details = LF($"更新时间  {updated.Local}\n文件大小  {Format.Bytes(profile.Int("size"))}");
        Task Activate() => Mutate("profiles:activate", id);
        async Task EditProfile() => await DocumentEditor(await Call("profiles:get", id));
        async Task Remove()
        {
            if (!active && await Confirm(L("删除配置"), LF($"确定删除“{name}”？")))
                await Mutate("profiles:delete", id);
        }
        async Task OpenFile()
        {
            var opened = await Call("profiles:open-file", id);
            await Notice(L("编辑工作副本"), (opened.Bool("keptUnapplied") ? L("保留了此前尚未应用的工作副本。\n") : "") +
                L("在外部编辑器中保存后，点击“读取工作副本”核对并应用更改。"));
        }
        async Task ViewProfile() => await ViewDocument(await Call("profiles:get", id));
        async Task SaveCopy()
        {
            var document = (await Call("profiles:get", id)).Str("document");
            var copy = await Call("profiles:import", new
            {
                name = LF($"{name} 副本"), document, source = new { type = "manual" }, activate = false
            });
            await FinishImport(copy, false);
        }
        async Task ToggleAirport()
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
        }
        Button? open = null;
        Task ShowDetails()
        {
            _origin = open;
            drawerTitle.Text = name;
            ToolTipService.SetToolTip(drawerTitle, name);
            drawerSubtitle.Text = $"{kind.Badge} · {updated.Relative}";
            contents.Children.Clear();
            Detail(L("来源"), kind.Badge);
            Detail(L("更新时间"), updated.Relative);
            ToolTipService.SetToolTip(contents.Children.Last(), details);
            Detail(L("状态"), active ? L("使用中") : L("未启用"));
            if (remote) SubscriptionDetails(profile, quota, failure, Refresh);
            var share = SettingsLayout.Switch(L("用作机场"), airport, false);
            share.Toggled += async (_, _) =>
            {
                if (!share.IsEnabled || share.IsOn == airport) return;
                share.IsEnabled = false;
                try { await ToggleAirport(); }
                catch (Exception error) { Ui.Window.Report(error, L("用作机场")); }
                finally { share.IsOn = airport; share.IsEnabled = true; }
            };
            var help = Label(LF($"每次生成配置时，这个订阅的节点会作为外部策略「{name}」加入。策略组写 use: [{name}] 就能引用，再用 filter 按地区筛选。订阅照常在这里更新。"), true);
            var description = Stack(Dashboard.Heading(L("用作机场")), help);
            description.Spacing = 4;
            var sharing = Dashboard.Line(description, share);
            sharing.Margin = new Thickness(0, 12, 0, 10);
            contents.Children.Add(sharing);
            if (active) contents.Children.Add(Label(L("正在使用的订阅还能用 use: [当前订阅] 引用，切换订阅后自动指向新的那个。"), true));
            var use = ActionButton(active ? L("正在使用") : L("使用此配置"), Activate, true);
            use.HorizontalAlignment = HorizontalAlignment.Stretch;
            var edit = remote ? ActionButton(L("查看配置"), ViewProfile) : ActionButton(L("编辑配置"), EditProfile);
            var file = remote ? ActionButton(L("另存为本地副本"), SaveCopy) : ActionButton(L("打开文件"), OpenFile);
            var delete = ActionButton(L("删除"), Remove);
            delete.Foreground = BrushFor("SystemFillColorCriticalBrush");
            use.IsEnabled = delete.IsEnabled = !active;
            var commands = Dashboard.Columns(edit, file, delete);
            commands.ColumnSpacing = 8;
            if (remote) commands.ColumnDefinitions[1].Width = GridLength.Auto;
            foreach (var button in new[] { edit, file, delete })
            {
                button.HorizontalAlignment = HorizontalAlignment.Stretch;
                button.Padding = new Thickness(6, 3, 6, 3);
                button.FontSize = Ui.Scale(12);
            }
            actionsPanel.Children.Clear();
            actionsPanel.Children.Add(use);
            actionsPanel.Children.Add(commands);
            Details.Visibility = Visibility.Visible;
            Details.IsPaneOpen = true;
            drawerScroll.ChangeView(null, 0, null, true);
            return Task.CompletedTask;
        }
        if (!active) actions.Add(Option(L("使用此配置"), Activate));
        actions.Add(Option(L("配置详情"), ShowDetails));
        if (remote)
        {
            actions.Add(Option(L("查看配置"), ViewProfile));
            actions.Add(Option(L("另存为本地副本"), SaveCopy));
        }
        else
        {
            actions.Add(Option(L("编辑 YAML"), EditProfile));
            if (active) actions.Add(Option(L("模式与端口"), () => { Ui.Navigate("/profile-proxy"); return Task.CompletedTask; }));
            actions.Add(Option(L("外部编辑"), OpenFile));
            actions.Add(Option(L("读取工作副本"), async () =>
            {
                var temporary = await Call("profiles:read-external", id);
                if (temporary.ValueKind != JsonValueKind.String) throw new InvalidOperationException(L("该配置没有工作副本。"));
                await DocumentEditor(await Call("profiles:get", id), temporary.GetString());
            }));
        }
        actions.Add(Option(L("重命名"), async () =>
        {
            if (await Prompt(L("重命名配置"), L("配置名称"), name) is { } text)
                await Mutate("profiles:rename", id, Required(text, L("名称")));
        }));
        if (remote)
        {
            actions.Add(Option(L("订阅更新"), () => EditRefresh(profile)));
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
        actions.Add(Option(airport ? L("取消作为机场") : L("用作机场"), ToggleAirport));
        if (!active) actions.Add(Option(L("删除"), Remove));
        var more = new Button
        {
            Content = AppIcons.Create("Ellipsis", 16), Flyout = menu,
            Style = StyleFor("SubtleButtonStyle")
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(more, LF($"{name} 的更多操作"));
        ToolTipService.SetToolTip(more, LF($"{name} 的更多操作"));
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var primary = remote
            ? Dashboard.Quiet(failure.Length == 0 ? L("更新订阅") : L("重试"), Refresh)
            : Dashboard.Quiet(active ? L("重新应用") : L("使用此配置"), Activate);
        var help = (string)primary.Content;
        AutomationProperties.SetName(primary, help);
        ToolTipService.SetToolTip(primary, help);
        primary.Content = AppIcons.Create("RotateCw", 15);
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
        var age = new TextBlock
        {
            Text = updated.Relative, Style = StyleFor("ColumnLabel"), FontSize = Ui.Scale(11),
            MaxWidth = Ui.Scale(96), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Right
        };
        ToolTipService.SetToolTip(age, details);
        var footer = Dashboard.Line(status, age);
        footer.ColumnSpacing = 6;
        var info = Stack(header, footer);
        info.Spacing = 14;
        if (remote)
        {
            var summary = quota.Summary(DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                profile.Get("refresh").Bool("remind", true), out var warning);
            void AddNote(string text, string? brush)
            {
                if (text.Length == 0) return;
                var note = Label(text, true);
                note.IsHitTestVisible = false;
                note.FontSize = Ui.Scale(11);
                if (brush != null) note.Foreground = BrushFor(brush);
                info.Children.Add(note);
                details += $"\n{text}";
            }
            AddNote(summary, warning ? "SystemFillColorCautionBrush" : null);
            AddNote(failure, "SystemFillColorCriticalBrush");
        }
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
        var label = new TextBlock
        {
            Text = text, Style = StyleFor("ColumnLabel"), FontSize = Ui.Scale(11), TextWrapping = TextWrapping.Wrap
        };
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

    internal static async Task ConfirmWebImportAsync(SubscriptionLink link)
    {
        var name = Field(L("名称（可选）"), link.Name);
        var origin = Stack(Label(L("订阅来源"), true), Label(link.Origin));
        origin.Spacing = 4;
        var note = Label(L("只导入你信任的订阅。确认后才会下载并校验，当前配置保持不变。"), true);
        if (!await Edit(Ui.Window.Overlays, L("网页订阅导入"), L("导入"), async () =>
        {
            if (!SubscriptionLinks.Enabled) throw new InvalidOperationException(L("网页订阅导入未启用。"));
            try { await Call("profiles:import-from-url", name.Text.Trim(), link.Url, false); }
            catch (CoreException error)
            {
                throw new InvalidOperationException(LF($"导入失败（{error.Code}），请检查订阅来源、名称和网络。"));
            }
        }, origin, name, note)) return;
        var page = MainWindow.Descendants<ProfilesPage>(Ui.Window.Content).FirstOrDefault(p => p.IsLoaded);
        if (page != null)
        {
            page.search.Text = "";
            await page.LoadAsync(default);
        }
        else Ui.Navigate("/profiles");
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

    private static async Task ViewDocument(JsonElement profile)
    {
        var meta = profile.Get("meta");
        var viewer = new ProfileYamlEditor(profile.Str("document"), meta.Str("id"), readOnly: true);
        var dialog = Dialog(meta.Str("name"), viewer, width: 1480);
        dialog.Panel.VerticalAlignment = VerticalAlignment.Stretch;
        await dialog.ShowAsync();
    }

    internal async Task CheckEditorAsync(Func<string, Task> capture)
    {
        var id = (await Call("profiles:list")).Rows().Single(p => p.Str("name") == "WinUI").Str("id");
        var profile = await Call("profiles:get", id);
        var quota = Quota.Read(JsonSerializer.SerializeToElement(new { usage = new { upload = 11, download = 80, total = 100 }, expire = 1000 }));
        if (quota.Remaining != 9 || quota.Summary(999, true, out var warn).Length == 0 || !warn ||
            new Quota(-1, 80, 100, 0).Remaining != -1 || new Quota(long.MaxValue, 1, 100, 0).Remaining != -1)
            throw new InvalidOperationException("Incorrect subscription quota or expiry warning.");
        quota.Summary(1001, false, out warn);
        if (warn) throw new InvalidOperationException("Subscription reminders should be off.");
        const string prefix = "murge://install-config?url=";
        var link = SubscriptionLink.Parse(prefix + "https%3A%2F%2Fexample.com%2Fsub%3Ftoken%3Dx%252By%26a%3D1&name=My+Profile");
        if (link is not { Name: "My Profile", Origin: "https://example.com", Url: "https://example.com/sub?token=x%2By&a=1" } ||
            SubscriptionLink.Parse(prefix + "https://example.com/&activate=1") != null ||
            SubscriptionLink.Parse(prefix + "https://example.com/&url=https://other.example/") != null ||
            SubscriptionLink.Parse(prefix + "https://example.com/&name=%0A--hidden") != null ||
            SubscriptionLink.Parse(prefix + "file:///invalid") != null ||
            SubscriptionLink.Parse(prefix + "https://user@example.com") != null)
            throw new InvalidOperationException("Subscription activation accepted an unsafe link or changed a token.");
        var subscription = JsonSerializer.SerializeToElement(new { id, name = "Fixture", source = new { type = "url" }, active = true });
        ProfileActions(subscription, false, out var menu);
        var commands = menu.Items.OfType<MenuFlyoutItem>().Select(entry => entry.Text).ToHashSet();
        if (!commands.IsSupersetOf([L("查看配置"), L("另存为本地副本"), L("订阅地址"), L("订阅更新")]) ||
            commands.Overlaps([L("编辑 YAML"), L("外部编辑"), L("读取工作副本"), L("模式与端口")]))
            throw new InvalidOperationException("A subscription exposes a document write or lacks its read-only actions.");
        var window = Ui.Window;
        foreach (bool readOnly in new[] { false, true })
        {
            var pending = readOnly ? ViewDocument(profile) : DocumentEditor(profile);
            await window.WaitForViewAsync(() => window.ActiveDialog is { IsLoaded: true, Panel.ActualWidth: > 0 },
                "The profile document dialog did not open.");
            var dialog = window.ActiveDialog!;
            var editor = MainWindow.Descendants<ProfileYamlEditor>(dialog).Single();
            await editor.CheckMountedAsync(dialog, readOnly, profile.Str("document"), capture);
            await pending.WaitAsync(TimeSpan.FromSeconds(3));
            if (window.ActiveDialog != null || !IsLoaded || (await Call("profiles:get", id)).Str("document") != profile.Str("document"))
                throw new InvalidOperationException("Closing the profile dialog changed the source or left the dialog attached.");
        }
    }

    private async Task DocumentEditor(JsonElement profile, string? initial = null, string? file = null)
    {
        var meta = profile.Get("meta");
        if (meta.Get("source").Str("type") == "url")
        {
            await ViewDocument(profile);
            return;
        }
        string id = meta.Str("id"), original = profile.Str("document");
        bool create = id.Length == 0;
        var name = Field(L("配置名称"), file == null ? meta.Str("name") : System.IO.Path.GetFileNameWithoutExtension(file));
        var editor = new ProfileYamlEditor(initial ?? original, id);
        var activate = new CheckBox { Content = L("导入后立即使用") };
        var fields = new List<UIElement>();
        if (create) fields.Add(name);
        fields.Add(editor);
        if (create) fields.Add(activate);
        JsonElement imported = default;
        if (await Edit(this, create ? L("导入配置") : LF($"编辑 · {name.Text}"), create ? L("导入") : L("保存"), async () =>
        {
            string document = editor.Document;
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
