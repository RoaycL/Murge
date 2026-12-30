using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Origin = Client.Views.LocalRulesPage.Origin;
using RuntimeSources = Client.Views.LocalRulesPage.RuntimeSources;

namespace Client;

public sealed partial class MainWindow
{
    private static void CheckSavedWindow()
    {
        var root = Directory.CreateTempSubdirectory("window-state-");
        try
        {
            var path = Path.Combine(root.FullName, "window-state.json");
            File.WriteAllText(path, """{"width":1024,"height":704,"maximized":true}""");
            var saved = SavedWindow.Read(root.FullName);
            var restored = saved.Capture(new(1536, 1056), 144, Microsoft.UI.Windowing.OverlappedPresenterState.Restored);
            var maximized = restored.Capture(new(3840, 2160), 144, Microsoft.UI.Windowing.OverlappedPresenterState.Maximized);
            var minimized = maximized.Capture(new(0, 0), 144, Microsoft.UI.Windowing.OverlappedPresenterState.Minimized);
            if (saved != new SavedWindow(1024, 704, true) || restored != new SavedWindow(1024, 704) ||
                maximized != saved || minimized != saved)
                throw new InvalidOperationException("DPI scaling or minimize/maximize lost the previous restored size.");
            restored.Write(root.FullName);
            if (SavedWindow.Read(root.FullName) != restored)
                throw new InvalidOperationException("Restored window size was not persisted.");
            File.WriteAllText(path, """{"width":-1,"height":2147483647}""");
            if (SavedWindow.Read(root.FullName) != new SavedWindow())
                throw new InvalidOperationException("An invalid window size should fall back to the default.");
        }
        finally { root.Delete(true); }
    }

    private static void CheckConnectionOrder()
    {
        static ConnectionRow RowAt(string time) => new("id", "", "", "", "", "", "", 0, 0, time);
        var whole = RowAt("2026-11-01T10:00:00Z");
        var newer = RowAt("2026-11-01T10:00:00.500Z");
        var local = RowAt("2026-11-01T17:59:59+08:00");
        var missing = RowAt("");
        if (!new[] { missing, local, whole, newer }.OrderByDescending(Views.ConnectionsPage.StartedAt)
                .SequenceEqual(new[] { newer, whole, local, missing }))
            throw new InvalidOperationException("Connection order must use instants, with unknown times last.");

        var rows = new Views.ConnectionRows();
        var first = whole with { Id = "old", Upload = long.MaxValue, Download = 1 };
        var second = local with { Id = "second", Upload = 10 };
        rows.Apply([second, first], 2, false, true);
        var selected = rows[0];
        if (selected.Id != first.Id) throw new InvalidOperationException("Connection traffic overflowed while sorting.");
        int notifications = 0;
        rows.CollectionChanged += (_, _) => notifications++;
        rows.Apply([first, second], 1, false, true);
        if (notifications != 0) throw new InvalidOperationException("An unchanged order reset the list.");
        rows.Apply([first, second], 4, false, true);
        rows.Apply([second, first], 4, false, true);
        if (rows[1] != selected || notifications != 1)
            throw new InvalidOperationException("A stable tie lost connection identity or emitted redundant changes.");
        rows.Apply([first with { Start = newer.Start }, second], 0, false, true);
        if (rows[0].Id != "second" || rows[1] == selected)
            throw new InvalidOperationException("A reused connection ID retained the previous lifetime.");
    }

    private async Task SmokeTestAsync(bool live)
    {
        try
        {
            if (!live)
            {
                CheckSavedWindow();
                CheckConnectionOrder();
            }
            Smoke.Record("Reading product name");
            Title = Core.ProductName();
            foreach (var id in new[] { "overview", "connections", "policies", "rules" })
            {
                Smoke.Record($"Loading {id}");
                var page = ShowPage(id);
                try
                {
                    await page.RefreshAsync(CancellationToken.None);
                    if (!live) throw new InvalidOperationException("An empty profile must report missing settings.");
                }
                catch (CoreException error) when (!live && error.Code == "NOT_FOUND")
                {
                    Report(error);
                }
                if (live) CheckFixture((Page)page);
                await Task.Yield();
                Surface.UpdateLayout();
                if (live)
                {
                    Smoke.Record($"Rendering {id}");
                    await CaptureAsync(Smoke.ScreenshotPath(id));
                }
            }
            Smoke.Record("ok");
        }
        catch (Exception error)
        {
            Environment.ExitCode = 1;
            Smoke.Record(error.ToString());
        }
        finally
        {
            Close();
        }
    }

    private async Task HostTestAsync()
    {
        string stage = "kernel startup";
        try
        {
            Reload.IsEnabled = true;
            Progress.IsActive = false;
            Smoke.Record(stage);
            var status = await Ui.Call("kernel:get-status");
            for (int i = 0; i < 80 && status.Str("phase") != "running"; ++i)
            {
                await Task.Delay(500);
                status = await Ui.Call("kernel:get-status");
                if (i == 30 && status.Str("phase") is "stopped" or "failed")
                    status = await Ui.Call("kernel:start");
            }
            if (status.Str("phase") != "running")
                throw new InvalidOperationException($"Kernel {status.Str("phase")}: {status.Str("lastError")}");
            stage = "import and activate a local configuration";
            Smoke.Record(stage);
            await Ui.Call("profiles:import", new
            {
                name = "WinUI",
                source = new { type = "manual" }, activate = true,
                document = """
                    mode: rule
                    hosts:
                      app.example.test: 127.0.0.1
                      other.example.test: 127.0.0.1
                    proxy-groups:
                      - name: Smoke
                        type: select
                        proxies: [DIRECT, REJECT]
                      - {name: Work, type: select, proxies: [DIRECT, REJECT]}
                      - {name: Media, type: select, proxies: [DIRECT, REJECT]}
                      - {name: Downloads, type: select, proxies: [DIRECT, REJECT]}
                      - {name: Personal, type: select, proxies: [DIRECT, REJECT]}
                      - {name: Home, type: select, proxies: [DIRECT, REJECT]}
                    rules:
                      - DOMAIN-SUFFIX,example.test,DIRECT
                      - MATCH,REJECT
                    """
            });
            // Inactive profiles exercise the tile grid and expose unwanted inline activation controls.
            foreach (var name in new[] { "Home", "Work", "Travel" })
                await Ui.Call("profiles:import", new
                {
                    name, source = new { type = "manual" }, activate = false,
                    document = "mode: rule\nrules:\n  - MATCH,DIRECT\n"
                });
            stage = "apply a global override before the suffix and after MATCH";
            Smoke.Record(stage);
            const string overrideName = "全局分流";
            const string localLine = "DOMAIN,app.example.test,Smoke";
            const string prependedLine = "DOMAIN,app.example.test,REJECT";
            const string appendedLine = "DOMAIN,other.example.test,REJECT";
            var created = await Ui.Call("overrides:create", new
            {
                name = overrideName, scope = "global", kind = "yaml",
                content = $"""
                    +rules:
                      - {prependedLine}
                    rules+:
                      - {appendedLine}
                    """
            });
            if (created.Str("reloadError") is { Length: > 0 } error)
                throw new InvalidOperationException($"Global override was saved but not applied: {error}");
            stage = "verify local, prepended, subscription, MATCH and appended rule order";
            Smoke.Record(stage);
            var warning = await Views.LocalRulesPage.SaveLine(default, localLine);
            if (warning != "") throw new InvalidOperationException(warning);
            var rules = await Core.RulesAsync(default);
            int exact = Array.FindIndex(rules, r => r.Payload == "app.example.test" && r.Proxy == "Smoke");
            int prepended = Array.FindIndex(rules, r => r.Payload == "app.example.test" && r.Proxy == "REJECT");
            int suffix = Array.FindIndex(rules, r => r.Payload == "example.test" && r.Proxy == "DIRECT");
            int fallback = Array.FindIndex(rules, r => r.Type.Equals("Match", StringComparison.OrdinalIgnoreCase) && r.Proxy == "REJECT");
            int appended = Array.FindIndex(rules, r => r.Payload == "other.example.test" && r.Proxy == "REJECT");
            if (exact < 0 || prepended <= exact || suffix <= prepended || fallback <= suffix || appended <= fallback)
                throw new InvalidOperationException("Rule priority mismatch: " + string.Join(", ",
                    rules.Select(r => $"{r.Index} {r.Type} {r.Payload} → {r.Proxy}")));
            // The panel omits subscription rows but must retain their positions in the live order.
            (string Line, bool IsOverride, string SourceName, int? Position, bool Enabled)[] expectedPanel =
            [
                (localLine, false, "本地", rules[exact].Index, true),
                (prependedLine, true, overrideName, rules[prepended].Index, true),
                (appendedLine, true, overrideName, rules[appended].Index, true)
            ];
            stage = "select and confirm a policy";
            Smoke.Record(stage);
            await Core.SelectAsync("Smoke", "REJECT", default);
            await Core.SelectAsync("Smoke", "DIRECT", default);
            stage = "verify both domain routes with live loopback connections";
            Smoke.Record(stage);
            await Ui.Call("mihomo:patch-config", new { mode = "rule" });
            var overview = await Core.OverviewAsync(default);
            if (!overview.Mode.Equals("rule", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Unexpected mode: {overview.Mode}");
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var exactClient = new TcpClient();
            using var exactPeer = await ConnectAsync(listener, exactClient, overview.MixedPort, "app.example.test");
            using var suffixClient = new TcpClient();
            using var suffixPeer = await ConnectAsync(listener, suffixClient, overview.MixedPort, "other.example.test");
            var rows = await Core.ConnectionsAsync(default);
            for (int i = 0; i < 20 && rows.Count(r => r.Host.EndsWith(".example.test")) < 2; ++i)
            {
                await Task.Delay(100);
                rows = await Core.ConnectionsAsync(default);
            }
            if (!rows.Any(r => r.Host == "app.example.test" && r.Rule == "Domain app.example.test" && r.Chain == "Smoke → DIRECT")
                || !rows.Any(r => r.Host == "other.example.test" && r.Rule == "DomainSuffix example.test" && r.Chain == "DIRECT"))
                throw new InvalidOperationException("Unexpected live routes: " + string.Join(", ", rows
                    .Where(r => r.Host.EndsWith(".example.test")).Select(r => $"{r.Host} / {r.Rule} / {r.Chain}")));
            stage = "verify rule badges and inline edit targets";
            Smoke.Record(stage);
            CheckRuleSources();
            stage = "verify native appearance preferences and opaque fallback";
            Smoke.Record(stage);
            CheckAppearance();
            await Views.ActivitySession.CheckAsync();
            await Views.ProfileYamlEditor.CheckAsync();
            Views.NodeImports.Check();
            Views.WireGuardFile.Check();
            Views.LocalRulesPage.CheckRuleOptions();
            Views.MitmPage.CheckRecentRequest();
            Views.RewritePage.CheckSections();
            await CheckWindowPollingAsync();
            foreach (var compact in new[] { false, true })
            {
                if (compact)
                {
                    stage = "minimum window, large text, long errors and dialog dismissal";
                    Smoke.Record(stage);
                    AppWindow.Resize(new Windows.Graphics.SizeInt32(720, 540));
                    ApplyStyle(await Ui.Call("ui-style:set", new { fontScale = "larger" }));
                    for (int i = 0; i < 40 && Surface.ActualWidth >= 832; i++) await Task.Delay(50);
                    await CheckCompactLayoutAsync();
                }
                foreach (var theme in new[] { "light", "dark" })
                {
                    SetAppearance(Appearance with { Theme = theme });
                    var suffixName = (compact ? "-compact" : "") + (theme == "dark" ? "-dark" : "");
                    foreach (var route in Route.All)
                    {
                        stage = $"render {route.Id} ({theme}, {Surface.ActualWidth} × {Surface.ActualHeight})";
                        Smoke.Record(stage);
                        _history.Clear();
                        if (!_items.ContainsKey(route.Id)) _history.Push(route.Id == "sidebar" ? "appearance" : "more");
                        var page = ShowPage(route.Id);
                        await page.RefreshAsync(default);
                        if (page is Views.ActivityPage)
                        {
                            // Let the live traffic stream deliver a sample even on a cold start.
                            for (int i = 0; i < 40 && !(await Call("winui:activity")).Get("rates").Rows().Any(); ++i)
                                await Task.Delay(100);
                            await page.RefreshAsync(default);
                        }
                        ShowLastUpdate();
                        if (page is Views.ConnectionsPage connections)
                        {
                            var list = (ListView)connections.FindName("ConnectionList");
                            list.SelectedItem = list.Items.OfType<Views.ConnectionItem>().Single(r => r.Host == "app.example.test");
                            for (int i = 0; i < 50 && connections.SaveRuleButton is not { IsLoaded: true }; i++)
                                await Task.Delay(100);
                        }
                        await Task.Delay(page is Views.ConnectionsPage ? 500 : 150);
                        Surface.UpdateLayout();
                        CheckButtonRows(Surface, route.Id);
                        if (page is Views.EditorPage { HasUnsavedChanges: true })
                            throw new InvalidOperationException($"{route.Id} reports unsaved changes before editing.");
                        if (page is Views.ConnectionsPage detail)
                        {
                            if (!detail.ConnectionDrawer.IsPaneOpen || detail.ConnectionDrawer.Pane is not
                                Border { DataContext: Views.ConnectionItem { Host: "app.example.test" } })
                                throw new InvalidOperationException("The native connection drawer is missing or bound to the wrong destination.");
                            if (detail.SaveRuleButton is not { IsLoaded: true, ActualHeight: > 0 } save)
                                throw new InvalidOperationException("Save Rule was not rendered.");
                            if (compact)
                            {
                                save.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
                                await Task.Delay(250);
                            }
                            var position = save.TransformToVisual(Surface).TransformPoint(new(0, 0));
                            if (position.Y < 0 || position.Y + save.ActualHeight > Surface.ActualHeight - 12)
                                throw new InvalidOperationException($"Save Rule at y={position.Y} is unreachable (compact={compact}).");
                            await CheckDrawerAsync(detail.ConnectionDrawer);
                            await CaptureAsync(Smoke.ScreenshotPath(route.Id + suffixName + "-drawer"));
                            detail.ConnectionDrawer.IsPaneOpen = false;
                            for (int i = 0; i < 40 && detail.SaveRuleButton != null; i++) await Task.Delay(50);
                            if (detail.SaveRuleButton != null || ((ListView)detail.FindName("ConnectionList")).SelectedIndex != -1)
                                throw new InvalidOperationException("Dismissing the drawer left a stale selection.");
                        }
                        else if (page is Views.PoliciesPage policies)
                        {
                            if (policies.MemberDrawer.IsPaneOpen || Overlays.Children.Count != 1 ||
                                Overlays.Children[0] != policies.MemberDrawer)
                                throw new InvalidOperationException("The policy shelf must start with only its own drawer, closed.");
                        }
                        else if (page is Views.ProcessesPage or Views.ProfilesPage or Views.DevicesPage)
                        {
                            if (Overlays.Children.Count != 1 || Overlays.Children[0] is not SplitView { IsPaneOpen: false } sheet ||
                                (page is Views.ProfilesPage profiles && sheet != profiles.Details))
                                throw new InvalidOperationException("Expected only the current page's closed detail drawer.");
                        }
                        else if (Overlays.Children.Count != 0)
                            throw new InvalidOperationException("A previous page left its drawer attached.");
                        if (page is Views.OverviewPage overviewPage)
                        {
                            var switches = Descendants<ToggleSwitch>(overviewPage).ToArray();
                            if (switches.Length != 6 || switches.Any(t => t.ActualWidth < 40 || t.ActualHeight < 40))
                                throw new InvalidOperationException("An overview switch is missing or clipped by its layout.");
                        }
                        if (page is Views.LogsPage logs)
                        {
                            var list = logs.LogList;
                            if (list.Items.Count == 0 || list.Items[0] is not Views.LogEntry entry ||
                                string.IsNullOrWhiteSpace(entry.Message) ||
                                list.ContainerFromIndex(0) is not ListViewItem first ||
                                !Descendants<TextBlock>(first).Any(t => t.Text == entry.Message &&
                                    t.IsLoaded && t.ActualWidth > 0 && t.ActualHeight > 0))
                                throw new InvalidOperationException($"Log list has {list.Items.Count} items but no visible first message.");
                        }
                        if (page is Views.RulesPage rulesPage)
                        {
                            var list = (ListView)rulesPage.FindName("LocalList");
                            var panel = list.Items.Cast<Views.InlineRule>()
                                .Select(r => (r.Line, r.IsOverride, r.SourceName, r.Position, r.Enabled)).ToArray();
                            if (!list.IsLoaded || list.ActualHeight <= 0 || !panel.SequenceEqual(expectedPanel))
                                throw new InvalidOperationException($"Rule panel height {list.ActualHeight}, " +
                                    $"expected {string.Join(" / ", expectedPanel)}, found {string.Join(" / ", panel)}.");
                            if (list.Items[0] is not Views.InlineRule { CoveredBy: null, AfterMatch: false } ||
                                list.Items[1] is not Views.InlineRule { CoveredBy: { } winner, AfterMatch: false } ||
                                !Views.LocalRulesPage.SameRule(winner, rules[exact]) ||
                                list.Items[2] is not Views.InlineRule { AfterMatch: true, CoveredBy: null })
                                throw new InvalidOperationException("Rule coverage disagrees with the live Smoke route or MATCH boundary.");
                            if (HeaderAccessory.Child is not TextBox { IsLoaded: true, ActualWidth: >= 160 } filter ||
                                filter.TransformToVisual(Surface).TransformPoint(new(0, 0)).Y >=
                                Host.TransformToVisual(Surface).TransformPoint(new(0, 0)).Y)
                                throw new InvalidOperationException("Rules search is missing from the page header.");
                        }
                        else if (page is Views.ProcessesPage or Views.DevicesPage)
                        {
                            if (HeaderAccessory.Child is not Panel { IsLoaded: true, ActualWidth: > 0 } tools ||
                                !tools.Children.OfType<ComboBox>().Any())
                                throw new InvalidOperationException("The sort controls are missing from the header.");
                        }
                        else if (page is Views.ProfilesPage or Views.ConnectionsPage or Views.LogsPage or Views.SubStorePage)
                        {
                            if (HeaderAccessory.Child is not Panel { IsLoaded: true, ActualWidth: > 0 })
                                throw new InvalidOperationException("Page actions are missing from the header.");
                        }
                        else if (route.Id is "overrides" or "network" or "kernel-settings" or "dns-sniffer")
                        {
                            if (HeaderAccessory.Child is not BitmapIcon { IsLoaded: true, ActualWidth: > 0 } icon ||
                                Math.Abs(icon.TransformToVisual(Heading).TransformPoint(new(0, icon.ActualHeight / 2)).Y
                                    - Heading.ActualHeight / 2) > 1)
                                throw new InvalidOperationException($"{route.Id} header icon is missing or off center.");
                        }
                        else if (HeaderAccessory.Child != null)
                            throw new InvalidOperationException("Header action remained after navigation.");
                        if (page is Views.MitmStatusPage)
                        {
                            if (TitleSwitch.Child is not ToggleSwitch { IsLoaded: true, ActualWidth: > 0 })
                                throw new InvalidOperationException("The page switch is missing from its title.");
                        }
                        else if (TitleSwitch.Child != null)
                            throw new InvalidOperationException("A previous page left its switch in the title.");
                        if (Surface.ActualTheme.ToString().ToLowerInvariant() != theme || Heading.Text != route.PageTitle)
                            throw new InvalidOperationException("The current theme or page header was not applied.");
                        var expectedBack = _items.ContainsKey(route.Id) ? Visibility.Collapsed : Visibility.Visible;
                        if (Back.Visibility != expectedBack)
                            throw new InvalidOperationException("Back control does not match page history.");
                        if (expectedBack == Visibility.Visible &&
                            Back.TransformToVisual(Surface).TransformPoint(new(0, Back.ActualHeight)).Y >
                            Heading.TransformToVisual(Surface).TransformPoint(new(0, 0)).Y)
                            throw new InvalidOperationException("The back button overlaps the title.");
                        if (page is Views.SubStorePage local) await local.CaptureLocalAsync(suffixName);
                        await CaptureAsync(Smoke.ScreenshotPath(route.Id + suffixName));
                        if (page is Views.AboutPage) await CheckUpdateDialogAsync(suffixName);
                        if (page is Views.GeneralPage) await CheckShortcutsAsync(suffixName);
                        if (page is Views.OverridesPage overrides)
                            await overrides.CheckPreviewAsync(() => CaptureAsync(Smoke.ScreenshotPath($"overrides{suffixName}-comparison-modal")));
                        if (page is Views.OverviewPage) await CheckDiagnosticsAsync(overview, suffixName);
                        if (page is Views.LocalNodesPage nodes) await CheckNestedEditorsAsync(nodes, suffixName);
                        if (page is Views.DevicesPage or Views.ProcessesPage)
                            await CheckGroupDrawerAsync((Page)page, suffixName);
                        if (page is Views.SubStorePage store && suffixName.Length == 0)
                            await store.CheckLocalPageAsync();
                        if (page is Views.NetworkPage or Views.DnsSnifferPage or Views.KernelSettingsPage or Views.ResourcesPage)
                            await CheckFormFooterAsync((NativePage)page, route.Id + suffixName);
                        if (page is MorePage more && Descendants<Button>(more).Any(b => b.Content as string == "退出应用"))
                            throw new InvalidOperationException("More still contains its redundant exit button.");
                        if (page is Views.ActivityPage activity)
                            await CheckActivityAsync(activity, suffixName);
                        if (page is Views.ResourcesPage resources)
                            await CheckResourceHealthAsync(resources, suffixName, compact);
                        if (page is Views.ProfileProxyPage editor)
                        {
                            var port = Descendants<TextBox>(editor).Single(b => b.PlaceholderText == L("mixed-port，例如 7890"));
                            var previous = port.Text;
                            port.Text = "65536";
                            if (!editor.HasUnsavedChanges)
                                throw new InvalidOperationException("An invalid profile port must still trigger the unsaved changes prompt.");
                            port.Text = previous;
                            if (editor.HasUnsavedChanges || !Descendants<Button>(editor).Any(b =>
                                b.Tag is "rule" && AutomationProperties.GetName(b) == LF($"{L("规则判定")}，当前模式")))
                                throw new InvalidOperationException("Expected the active profile's mode and no pending changes after reverting the port.");
                        }
                        if (page is Views.ProfilesPage library)
                        {
                            var buttons = Descendants<Button>(library).Where(b => b.IsLoaded && b.ActualWidth > 0).ToArray();
                            if (buttons.Count(b => AutomationProperties.GetName(b) == L("重新应用")) != 1 ||
                                buttons.Any(b => b.Content as string == L("使用此配置")))
                                throw new InvalidOperationException("Expected one reapply icon and no inline activation button.");
                            // Opening an inactive tile must only show details. It must not switch the active profile.
                            var home = buttons.Single(b => AutomationProperties.GetName(b)?.StartsWith("Home · ", StringComparison.Ordinal) == true);
                            var peer = new ButtonAutomationPeer(home);
                            ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
                            for (int i = 0; i < 25 && !library.Details.IsPaneOpen; i++) await Task.Delay(50);
                            await Task.Delay(300);
                            var footer = Descendants<Button>(library.Details.Pane)
                                .Where(b => b.IsLoaded && b.ActualWidth > 0 && b.ActualHeight > 0)
                                .Select(b => b.Content as string).ToHashSet();
                            if (!library.Details.IsPaneOpen ||
                                !footer.IsSupersetOf(new[] { L("使用此配置"), L("编辑配置"), L("打开文件"), L("删除") }) ||
                                !Descendants<ToggleSwitch>(library.Details.Pane).Any(t => t.IsLoaded && AutomationProperties.GetName(t) == L("用作机场")) ||
                                !(await Ui.Call("profiles:list")).Rows().Any(row => row.Bool("active") && row.Str("name") == "WinUI"))
                                throw new InvalidOperationException("The inactive profile drawer lost its activation action or changed the active profile.");
                            await CheckDrawerAsync(library.Details);
                            await CaptureAsync(Smoke.ScreenshotPath(route.Id + suffixName + "-drawer"));
                            library.Details.IsPaneOpen = false;
                            for (int i = 0; i < 40 && library.Details.Visibility != Visibility.Collapsed; i++) await Task.Delay(50);
                            if (library.Details.Visibility != Visibility.Collapsed)
                                throw new InvalidOperationException("The profile drawer did not dismiss.");
                            await CheckRenameAsync(library, suffixName);
                            await library.CheckEditorAsync(kind => CaptureAsync(Smoke.ScreenshotPath($"profiles{suffixName}-{kind}")));
                        }
                        if (!compact && theme == "light" && page is Views.RulesPage testedRules)
                        {
                            stage = "filter and restore local and override rows without mutating settings";
                            Smoke.Record(stage);
                            var list = (ListView)testedRules.FindName("LocalList");
                            var live = (ListView)testedRules.FindName("RuleList");
                            if (HeaderAccessory.Child is not TextBox search)
                                throw new InvalidOperationException("Rules search disappeared before the filter test.");
                            async Task Search(string text, int expected)
                            {
                                search.Text = text;
                                for (int i = 0; i < 20 && list.Items.Count != expected; i++) await Task.Delay(50);
                                Surface.UpdateLayout();
                            }
                            var before = (await Ui.Call("local:get-state")).Get("settings").Get("rules");
                            await Search(overrideName, 2);
                            if (list.Items.Count != 2 || live.Items.Count != 2 ||
                                list.Items.Cast<Views.InlineRule>().Any(r => !r.IsOverride))
                                throw new InvalidOperationException("The override name must filter both rule lists.");
                            await Search("OTHER.EXAMPLE.TEST", 1);
                            if (list.Items.Count != 1 || list.Items[0] is not Views.InlineRule
                                { IsOverride: true, Line: appendedLine, AfterMatch: true } result ||
                                result.Position != rules[appended].Index ||
                                live.Items.Count != 1 || live.Items[0] is not RuleRow found ||
                                !Views.LocalRulesPage.SameRule(found, rules[appended]))
                                throw new InvalidOperationException("Filtering renumbered the appended override or exposed an unrelated rule.");
                            await Search("", expectedPanel.Length);
                            var after = (await Ui.Call("local:get-state")).Get("settings").Get("rules");
                            if (!JsonElement.DeepEquals(before, after) || live.Items.Count != rules.Length ||
                                !list.Items.Cast<Views.InlineRule>().Select(r => (r.Line, r.IsOverride, r.SourceName, r.Position, r.Enabled))
                                    .SequenceEqual(expectedPanel))
                                throw new InvalidOperationException("Clearing rule search changed the saved rules or failed to restore their order.");
                        }
                        if (page is Views.PoliciesPage policy)
                        {
                            policy.OpenMembers("Smoke");
                            await Task.Delay(400);
                            if (!policy.MemberDrawer.IsPaneOpen ||
                                policy.MemberDrawer.Pane is not Border { IsLoaded: true, ActualWidth: > 0 } ||
                                policy.SelectedMember != "DIRECT")
                                throw new InvalidOperationException("The Smoke drawer failed to show the active DIRECT member.");
                            await CheckDrawerAsync(policy.MemberDrawer);
                            await CaptureAsync(Smoke.ScreenshotPath(route.Id + suffixName + "-drawer"));
                            await CheckPolicyLatencyAsync(policy, suffixName);
                            policy.MemberDrawer.IsPaneOpen = false;
                            for (int i = 0; i < 40 && policy.MemberDrawer.Visibility != Visibility.Collapsed; i++)
                                await Task.Delay(50);
                            if (policy.MemberDrawer.Visibility != Visibility.Collapsed)
                                throw new InvalidOperationException("The policy drawer did not dismiss.");
                            if (suffixName.Length == 0) await CheckPolicyChoiceAsync(policy);
                        }
                        if (compact && page is NativePage native && DocumentScroll(native) is { ScrollableHeight: > 1 } scroll)
                        {
                            scroll.ChangeView(null, scroll.ScrollableHeight, null, disableAnimation: true);
                            await Task.Delay(100);
                            for (int i = 0; i < 20 && scroll.VerticalOffset < scroll.ScrollableHeight - 1; i++)
                                await Task.Delay(50);
                            if (scroll.VerticalOffset < scroll.ScrollableHeight - 1)
                                throw new InvalidOperationException($"Cannot reach the bottom of {route.Id} at {scroll.VerticalOffset}/{scroll.ScrollableHeight}.");
                            Surface.UpdateLayout();
                            await CaptureAsync(Smoke.ScreenshotPath(route.Id + suffixName + "-bottom"));
                        }
                    }
                    if (!compact)
                    {
                        stage = $"tray and module menus ({theme})";
                        Smoke.Record(stage);
                        await CheckTrayAsync(suffixName);
                    }
                }
            }
            stage = "cancel a manual refresh with unsaved DNS edits";
            Smoke.Record(stage);
            await CheckUnsavedEditsAsync();
            stage = "switch the running window to English and back without translating user content";
            Smoke.Record(stage);
            if (ResolveLanguage("system", 0x0404) != "zh-CN" || ResolveLanguage("system", 0x0407) != "en-US" ||
                ResolveLanguage("en", 0x0804) != "en-US" || ResolveLanguage("zh-CN", 0x0409) != "zh-CN")
                throw new InvalidOperationException("System language resolution failed.");
            // Exercise the same navigation path as saving preferences, without changing the host's settings.
            await NavigateAsync("general");
            await ChangeLanguageAsync("en");
            Surface.UpdateLayout();
            if (Problem.IsOpen || Heading.Text != "General" || _items["rules"].Content is not "Rules" ||
                !Descendants<TextBlock>(Host).Any(t => t.Text == "Interface, tray and notification language"))
                throw new InvalidOperationException("General settings or navigation did not switch to English.");
            // English labels frequently need more room. Keep the smallest
            // window and large type from the last pass for this check.
            foreach (var route in Route.All)
            {
                stage = $"render {route.Id} (English, compact)";
                Smoke.Record(stage);
                _history.Clear();
                if (!_items.ContainsKey(route.Id)) _history.Push("more");
                await NavigateAsync(route.Id);
                _timer.Stop();
                await Task.Delay(120);
                Surface.UpdateLayout();
                CheckButtonRows(Surface, route.Id);
                await CaptureAsync(Smoke.ScreenshotPath(route.Id + "-compact-en"));
                if (_page is Views.LocalNodesPage nodes) await CheckNestedEditorsAsync(nodes, "-compact-en");
                if (route.Id == "activity") await CheckEnglishMenusAsync();
                if (_page is Views.ProfilesPage profiles)
                    await profiles.CheckEditorAsync(kind => CaptureAsync(Smoke.ScreenshotPath($"profiles-compact-en-{kind}")));
            }
            _history.Clear();
            await NavigateAsync("rules");
            Surface.UpdateLayout();
            if (Problem.IsOpen || Heading.Text != "Rules" || _page is not Views.RulesPage english ||
                english.FindName("LocalAdd") is not Button { Content: "Add rule" } ||
                english.FindName("LocalList") is not ListView englishList ||
                !englishList.Items.OfType<Views.InlineRule>().Any(r => r.Line == prependedLine &&
                    r.Caption.Contains($"Override · {overrideName}", StringComparison.Ordinal)))
                throw new InvalidOperationException("English XAML, dynamic rule caption or original override name was lost.");
            await ChangeLanguageAsync("zh-CN");
            _timer.Stop();
            if (Problem.IsOpen || Heading.Text != "规则" || _items["rules"].Content is not "规则" ||
                _page is not Views.RulesPage chinese || chinese.FindName("LocalAdd") is not Button { Content: "添加规则" })
                throw new InvalidOperationException("The current page did not switch back to Chinese.");
            Smoke.Record("ok");
        }
        catch (Exception error)
        {
            Smoke.Record($"{stage}: {error}");
        }
        finally
        {
            // Use normal shutdown to exercise service teardown and network restoration.
            await Ui.Call("winui:quit");
        }
    }

    internal static void InvokeSmokeButton(Button button)
    {
        if (!button.IsLoaded || !button.IsEnabled || button.ActualWidth <= 0)
            throw new InvalidOperationException($"Cannot activate '{AutomationProperties.GetName(button)}' loaded={button.IsLoaded} enabled={button.IsEnabled} width={button.ActualWidth}.");
        var peer = new ButtonAutomationPeer(button);
        ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
    }

    // Let dispatched UI Automation invocations and layout finish without delaying every screenshot.
    internal async Task WaitForViewAsync(Func<bool> ready, string failure)
    {
        for (int i = 0; i < 60; i++)
        {
            Surface.UpdateLayout();
            if (ready()) return;
            await Task.Delay(30);
        }
        throw new InvalidOperationException(failure);
    }

    private sealed class PollProbe : IRefreshPage
    {
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal CancellationToken First;
        internal int Calls;

        public Task RefreshAsync(CancellationToken token)
        {
            if (++Calls != 1) return Task.CompletedTask;
            First = token;
            return Release.Task;
        }
    }

    private async Task CheckNestedEditorsAsync(Views.LocalNodesPage page, string suffix)
    {
        var state = await Ui.Call("local:get-state");
        Task Shot(string id) => CaptureAsync(Smoke.ScreenshotPath($"local-nodes{suffix}-{id}-modal"));
        await Views.LocalNodesPage.CheckNodeAsync(page, state, Shot);
        await Views.LocalNodesPage.CheckGroupAsync(page, state, Shot);
        if (ActiveDialog != null || !JsonElement.DeepEquals(state.Get("settings"), (await Ui.Call("local:get-state")).Get("settings")))
            throw new InvalidOperationException("Cancelling the node or group editor changed local settings or left a dialog open.");
    }

    private async Task CheckWindowPollingAsync()
    {
        var probe = new PollProbe();
        var previous = _page;
        try
        {
            SyncPresentation();
            _page = probe;
            var pending = RefreshAsync();
            HideToTray();
            if (IsPresenting || !probe.First.IsCancellationRequested || _timer.IsEnabled)
                throw new InvalidOperationException("Hidden window kept an active dashboard poll.");
            Reveal();
            probe.Release.TrySetResult();
            await pending;
            await WaitForViewAsync(() => _timer.IsEnabled && probe.Calls == 2,
                "A delayed dashboard response prevented the first visible refresh.");
            if (AppWindow.Presenter is not Microsoft.UI.Windowing.OverlappedPresenter presenter)
                throw new InvalidOperationException("Expected an overlapped window for minimize test.");
            presenter.Minimize();
            await WaitForViewAsync(() => !IsPresenting && !_timer.IsEnabled,
                "Minimizing did not stop the dashboard timer.");
            await RefreshAsync();
            if (probe.Calls != 2) throw new InvalidOperationException("Minimized window started another request.");
            presenter.Restore();
            await WaitForViewAsync(() => IsPresenting && _timer.IsEnabled && probe.Calls == 3,
                "Restoring the window did not refresh exactly once.");
        }
        finally
        {
            probe.Release.TrySetResult();
            _timer.Stop();
            _page = previous;
            _refreshOnReturn = false;
            Reveal();
        }
    }

    private Task CheckCardLayoutAsync(Views.ActivityPage page, string suffix) =>
        page.CheckCardEditorAsync((state, target) =>
        {
            CheckButtonRows(page, "activity cards");
            return CaptureAsync(Smoke.ScreenshotPath($"activity{suffix}-cards-{state}"), target);
        });

    private async Task CheckActivityAsync(Views.ActivityPage page, string suffix)
    {
        await CheckActivityMenusAsync(page);
        var badge = Descendants<Grid>(page).First(g => (g.Tag is "rank-process" or "rank-device") && g.ActualWidth > 0);
        static bool HasIcon(Grid badge) => Descendants<BitmapIcon>(badge).Any(i => i.UriSource != null && i.ActualWidth > 0) ||
            Descendants<Image>(badge).Any(i => i.Source != null && i.Visibility == Visibility.Visible && i.ActualWidth > 0);
        await page.RefreshAsync(default);
        Surface.UpdateLayout();
        if (!badge.IsLoaded || !HasIcon(badge) || page.IsBreathing != MotionEnabled)
            throw new InvalidOperationException("Refreshing the activity cards replaced a ranking icon or lost motion preferences.");
        var original = Appearance;
        try
        {
            SetAppearance(original with { ReduceMotion = true });
            if (page.IsBreathing) throw new InvalidOperationException("Reduced motion left the connection indicator running.");
        }
        finally { SetAppearance(original); }
        if (page.IsBreathing != MotionEnabled)
            throw new InvalidOperationException("The connection indicator did not restore its motion state.");
        foreach (var (label, tag) in new[] { (L("域名"), "rank-host"), (L("策略"), "rank-policy"), (L("进程与设备"), "") })
        {
            InvokeSmokeButton(Descendants<Button>(page).Single(b => b.Content is TextBlock t && t.Text == label));
            await WaitForViewAsync(() => (tag.Length == 0 ? badge.Tag is "rank-process" or "rank-device" : badge.Tag as string == tag)
                && HasIcon(badge), $"Missing local icon for ranking tab {label}.");
        }

        await CheckCardLayoutAsync(page, suffix);
        await CheckTrafficHistoryAsync(page, suffix);
        int sources = (await Ui.Call("network-metadata:get-providers")).Rows().Count();
        await page.ShowNetwork();
        var drawer = page.ReportDrawer;
        await CheckDrawerAsync(drawer);
        var grids = Descendants<Grid>(drawer.Pane).ToArray();
        var providers = grids.Where(row => row.Tag is "network-provider").ToArray();
        var services = grids.Where(row => row.Tag is "network-service").ToArray();
        if (providers.Any(row => ((TextBlock)row.Children[0]).IsTextTrimmed))
            throw new InvalidOperationException("An exit source name was truncated in the network drawer.");
        if (sources == 0 || providers.Length != sources || providers.Any(row => ((TextBlock)row.Children[1]).Text != L("待查询")) ||
            services.Length != 10 || services.Any(row => !Descendants<TextBlock>(row).Any(t => t.Text == L("待检测"))) ||
            (await Ui.Call("network-metadata:get-state")).Str("phase") != "idle")
            throw new InvalidOperationException("Opening network details should list all sources and services without starting external checks.");
        await CaptureAsync(Smoke.ScreenshotPath($"activity{suffix}-drawer"));
        drawer.IsPaneOpen = false;
        await WaitForViewAsync(() => !Overlays.Children.Contains(drawer), "The network information drawer did not detach.");
        if (suffix.Length == 0)
        {
            await CheckNetworkActionsAsync(page);
            await CheckActivityResumeAsync(page);
        }
    }

    private async Task CheckDrawerAsync(SplitView drawer)
    {
        // Activity reuses the same SplitView. The previous pane may still
        // have a size before the new report's actual controls have loaded.
        Button? Dismiss() => Descendants<Button>(drawer.Pane).FirstOrDefault(b =>
            AutomationProperties.GetAutomationId(b) == "DrawerDismiss");
        await WaitForViewAsync(() => drawer.IsPaneOpen &&
            Dismiss() is { IsLoaded: true, IsEnabled: true, ActualWidth: > 0, ActualHeight: > 0 },
            "The current drawer's dismiss button never became interactive.");
        var boundary = drawer.ActualWidth - drawer.OpenPaneLength;
        if (drawer.DisplayMode != SplitViewDisplayMode.Inline || drawer.Background == null ||
            drawer.Content is not DrawerShade { IsHitTestVisible: false } ||
            boundary <= 0 || !OutsideDrawer(drawer, boundary - 1) || OutsideDrawer(drawer, boundary) ||
            OutsideDrawer(drawer, drawer.ActualWidth - 1))
            throw new InvalidOperationException("A detail drawer can dismiss taps in the pane or pass taps through the shade.");
        CheckButtonHit(Dismiss()!);
        if (drawer.Pane is not Border { Background: DrawerBrush brush } ||
            brush.FallbackColor != PopoverColor || brush.FilterActive != BlurBehindDrawers)
            throw new InvalidOperationException($"Drawer failed to apply the current theme and effects (blur={BlurBehindDrawers}).");
    }

    private async Task CheckActivityResumeAsync(Views.ActivityPage original)
    {
        Smoke.Record("Verify activity history and IP continuity during navigation");
        var sample = (await Call("winui:activity")).Get("rates").Rows().LastOrDefault().Int("timestamp");
        if (sample <= 0) throw new InvalidOperationException("No live samples received from the loopback core.");
        var lookup = Activity.Exit;
        var response = new TaskCompletionSource<JsonElement>();
        var first = lookup.Resolve(() => response.Task);
        if (lookup.Resolve(() => throw new InvalidOperationException("Duplicate lookup")) != first)
            throw new InvalidOperationException("An in-flight IP request was not shared.");
        ShowPage("overview");
        await WaitForViewAsync(() => !original.IsLoaded, "Activity view was retained after navigation.");
        Activity.SeedLatency();
        var page = (Views.ActivityPage)ShowPage("activity");
        await page.RefreshAsync(default);
        await WaitForViewAsync(() => page.IsLoaded, "Cannot return to the activity page.");
        if (Activity.Exit != lookup || !page.HasRateSample(sample))
            throw new InvalidOperationException("Navigation discarded the exit lookup or live speed history.");
        var button = Descendants<Button>(page).Single(b => AutomationProperties.GetAutomationId(b) == "ActivityIp");
        var address = (TextBlock)button.Content;
        response.SetResult(JsonSerializer.SerializeToElement(new
        {
            phase = "ready", provider = "ipwhois", metadata = new { ip = "203.0.113.42" }
        }));
        await first;
        await WaitForViewAsync(() => address.Text == "203.•••.•••.42", "Returning during lookup lost the masked IP.");
        InvokeSmokeButton(button);
        await WaitForViewAsync(() => address.Text == "203.0.113.42", "Failed to reveal a known address.");
        ShowPage("overview");
        await WaitForViewAsync(() => !page.IsLoaded, "Leaving activity did not unload the page.");
        var next = (Views.ActivityPage)ShowPage("activity");
        await next.RefreshAsync(default);
        await WaitForViewAsync(() => Descendants<Button>(next).Any(b => AutomationProperties.GetAutomationId(b) == "ActivityIp" &&
            b.Content is TextBlock { Text: "203.•••.•••.42" }), "Returning leaked or discarded the previous address.");
        await CaptureAsync(Smoke.ScreenshotPath("activity-resume"));
        await lookup.Resolve(() => Task.FromException<JsonElement>(new TimeoutException("Offline")));
        if (lookup.Due || lookup.Error == null || lookup.Current.Get("metadata").Str("ip") != "203.0.113.42")
            throw new InvalidOperationException("A timeout erased the previous IP or triggered a retry loop.");
        await next.CheckHiddenRefreshAsync();
        await next.ShowNetwork();
        var drawer = next.ReportDrawer;
        await WaitForViewAsync(() => drawer.IsPaneOpen && Descendants<Expander>(drawer.Pane).Any(),
            "Missing report after returning to activity.");
        var more = Descendants<Expander>(drawer.Pane).Single();
        more.IsExpanded = true;
        TextBlock? Reading() => Descendants<TextBlock>(drawer.Pane).FirstOrDefault(t =>
            AutomationProperties.GetAutomationId(t) == "NetworkLatency");
        await WaitForViewAsync(() => Reading()?.Text.Contains("Smoke 37 ms") == true,
            "The drawer did not inherit the last measured latency.");
        var late = new TaskCompletionSource<JsonElement>();
        var stale = lookup.Resolve(() => late.Task);
        Activity.Reset();
        await next.RefreshAsync(default);
        await WaitForViewAsync(() => Reading() is { } reading && reading.Text.Contains("DNS") &&
            !reading.Text.Contains("Smoke"), "An open drawer still shows the previous route's delay.");
        drawer.IsPaneOpen = false;
        await WaitForViewAsync(() => !Overlays.Children.Contains(drawer), "The resumed report did not detach.");
        late.SetResult(await response.Task);
        await stale;
        if (Activity.Exit.Current.ValueKind != JsonValueKind.Undefined)
            throw new InvalidOperationException("An old network lookup overwrote the next network's state.");
    }

    private async Task CheckRenameAsync(Views.ProfilesPage page, string suffix)
    {
        const string original = "Home";
        var more = Descendants<Button>(page).Single(b => AutomationProperties.GetName(b) == LF($"{original} 的更多操作"));
        if (more.Flyout is not MenuFlyout menu || !menu.Items.OfType<MenuFlyoutItem>().Any(item => item.Text == L("重命名")))
            throw new InvalidOperationException("The local profile has no rename command.");
        var pending = Ui.Prompt(L("重命名配置"), L("配置名称"), original);
        await WaitForViewAsync(() => ActiveDialog is { IsLoaded: true, Panel.ActualWidth: > 0 }, "Rename prompt did not open.");
        var dialog = ActiveDialog!;
        var box = Descendants<TextBox>(dialog).Single();
        var cancel = Descendants<Button>(dialog).Single(b => b.Content as string == L("取消"));
        if (box.Text != original || box.AcceptsReturn || box.ActualHeight is <= 0 or > 60 ||
            dialog.Panel.ActualWidth is < 300 or > 381 || dialog.Panel.ActualHeight > 250 ||
            !dialog.Accept.IsEnabled || dialog.Accept.Content as string != L("保存") ||
            AutomationProperties.GetName(dialog.Panel) != L("重命名配置"))
            throw new InvalidOperationException($"Unexpected rename panel {dialog.Panel.ActualWidth} × {dialog.Panel.ActualHeight}.");
        CheckButtonHit(dialog.Accept);
        var line = Descendants<ScrollViewer>(box).Single(part => part.Name == "ContentElement");
        var center = line.TransformToVisual(box).TransformPoint(new(0, line.ActualHeight / 2)).Y;
        if (Math.Abs(center - box.ActualHeight / 2) > 1)
            throw new InvalidOperationException($"Text is off center at {center} in a {box.ActualHeight} px field.");
        if (cancel.BackgroundSizing != dialog.Accept.BackgroundSizing || Math.Abs(cancel.ActualHeight - dialog.Accept.ActualHeight) > .5 ||
            Math.Abs(cancel.TransformToVisual(dialog.Accept).TransformPoint(new(cancel.ActualWidth, 0)).X + 8) > 1)
            throw new InvalidOperationException("Dialog actions differ in height or spacing.");
        await CaptureAsync(Smoke.ScreenshotPath($"profiles{suffix}-modal"));
        box.Text = " ";
        await WaitForViewAsync(() => !dialog.Accept.IsEnabled, "Rename prompt accepted a blank name.");
        box.Text = "Do not save";
        await WaitForViewAsync(() => dialog.Accept.IsEnabled, "Rename prompt did not re-enable Save.");
        InvokeSmokeButton(cancel);
        if (await pending.WaitAsync(TimeSpan.FromSeconds(3)) != null || ActiveDialog != null || !page.IsLoaded)
            throw new InvalidOperationException("Canceling rename returned an edit or left the dialog attached.");
    }

    private void CheckLatencyInk(TextBlock text, string expected, int rgb)
    {
        if (!text.IsLoaded || text.ActualWidth <= 0 || text.Text != expected || ActiveDialog != null || ActionProblem.IsOpen)
            throw new InvalidOperationException($"Expected inline '{expected}' without a popup, found '{text.Text}'.");
        if (!ContrastEnabled && (text.Foreground is not SolidColorBrush brush ||
            ((brush.Color.R << 16) | (brush.Color.G << 8) | brush.Color.B) != rgb))
            throw new InvalidOperationException($"Wrong foreground for '{expected}', expected #{rgb:X6}.");
    }

    // One click applies a node, and the last of several quick clicks wins.
    private static async Task CheckPolicyChoiceAsync(Views.PoliciesPage policy)
    {
        async Task Expect(string member)
        {
            var live = (await Core.PoliciesAsync(default)).Single(group => group.Name == "Work").Current;
            if (policy.SelectedMember != member || live != member)
                throw new InvalidOperationException($"Expected {member}, showed {policy.SelectedMember} with {live} in the core.");
        }
        policy.OpenMembers("Work");
        await policy.ChooseAsync("REJECT");
        await Expect("REJECT");
        await policy.ChooseAsync("DIRECT");
        await Expect("DIRECT");
        var first = policy.ChooseAsync("REJECT");
        await policy.ChooseAsync("DIRECT");
        await first;
        await Expect("DIRECT");
        policy.MemberDrawer.IsPaneOpen = false;
        for (int i = 0; i < 40 && policy.MemberDrawer.Visibility != Visibility.Collapsed; i++) await Task.Delay(50);
    }

    private async Task CheckPolicyLatencyAsync(Views.PoliciesPage policy, string suffix)
    {
        await CheckPolicyDrawerAsync(policy, suffix);
        var card = Descendants<Button>(policy).Single(b => AutomationProperties.GetName(b) == "Smoke");
        var overlay = Descendants<Border>(card).Single(border => border.Name == "HoverFill");
        var background = card.Background;
        foreach (var (state, opacity) in new[] { ("PointerOver", .07), ("Normal", 0d) })
        {
            if (!VisualStateManager.GoToState(card, state, false)) throw new InvalidOperationException($"Missing {state} state.");
            await WaitForViewAsync(() => Math.Abs(overlay.Opacity - opacity) < .001 && card.Background == background,
                $"Policy card did not restore its hover overlay in {state}.");
        }
        TextBlock Result(string member) => (TextBlock)Descendants<Button>(policy.MemberDrawer.Pane)
            .Single(button => button.Name == "TestNode" && button.DataContext as string == member).Content;
        const int green = 0x68D21D, amber = 0xD8881E, red = 0xD64F4F;
        foreach (var (delay, color) in new[] { (199, green), (200, amber), (499, amber), (500, red) })
        {
            await policy.SmokeProbeAsync(_ => Task.FromResult((long)delay), "DIRECT");
            Surface.UpdateLayout();
            CheckLatencyInk(Result("DIRECT"), $"{delay} ms", color);
        }
        await policy.SmokeProbeAsync(name => name == "DIRECT" ? Task.FromResult(151L) :
            Task.FromException<long>(new TimeoutException("Smoke timeout")));
        Surface.UpdateLayout();
        CheckLatencyInk(Result("DIRECT"), "151 ms", green);
        CheckLatencyInk(Result("REJECT"), L("超时"), red);
        if (!policy.MemberDrawer.IsPaneOpen || policy.SelectedMember != "DIRECT")
            throw new InvalidOperationException("Group probes changed the selected policy or dismissed the drawer.");
        await CaptureAsync(Smoke.ScreenshotPath($"policies{suffix}-latency"));
    }

    private async Task CheckResourceHealthAsync(Views.ResourcesPage page, string suffix, bool compact)
    {
        // Feed only the local catalog reader. Fixture mode disables network updates and health probes.
        var fixture = JsonSerializer.Deserialize<JsonElement>("""
            {
              "profiles:get-active-provider-catalog": {
                "proxy": [
                  {"name": "Edge", "url": "https://subscriptions.invalid/path/private-fixture.yaml?key=fixture-only"},
                  {"name": "Long Provider Name for Truncation", "url": "https://subscriptions.invalid/a/b"}
                ],
                "rule": [
                  {"name": "Direct", "url": "https://assets.invalid/rules/Direct.yaml"},
                  {"name": "Media services", "url": "https://assets.invalid/rules/Media%20services.mrs"}
                ]
              },
              "mihomo:get-proxy-providers": {"providers": {
                "Edge": {"vehicleType":"HTTP","updatedAt":"2026-12-25T01:12:00Z","proxies":[{"name":"Alpha","history":[{"delay":568,"time":"2026-12-25T01:12:00Z"},{"delay":29,"time":"2026-12-25T01:15:00Z"}]},{"name":"Beta","history":[]}]},
                "Long Provider Name for Truncation":{"vehicleType":"HTTP","updatedAt":"2026-12-28T00:10:00Z","proxies":[]}
              }},
              "mihomo:get-rule-providers": {"providers": {
                "Direct":{"vehicleType":"HTTP","updatedAt":"2026-12-15T12:40:00Z","ruleCount":10339},
                "Media services":{"vehicleType":"HTTP","updatedAt":"2026-12-26T00:50:00Z","ruleCount":55}
              }},
              "mitm:get-state": {
                "modules":[{"id":"module-1","name":"Headers","url":"https://assets.invalid/Headers.sgmodule","ruleCount":2,"updatedAt":1798420000000}],
                "scriptResources":[{"name":"Parser","url":"https://assets.invalid/Parser.js","sources":["Headers"],"cached":true,"updatedAt":1798420000000}]
              }
            }
            """);
        page.ReadCatalog = key => Task.FromResult(fixture.GetProperty(key));
        try
        {
            await page.RefreshAsync(default);
            Surface.UpdateLayout();
            T Find<T>(string id) where T : FrameworkElement =>
                Descendants<T>(page).Single(item => AutomationProperties.GetAutomationId(item) == id);
            await WaitForViewAsync(() => Descendants<Grid>(page).Any(g => AutomationProperties.GetAutomationId(g) == "ResourceToolbar" && g.IsLoaded && g.ActualWidth > 0),
                "The resource toolbar did not load.");
            var toolbar = Find<Grid>("ResourceToolbar");
            var tabs = Find<Panel>("ResourceTabs");
            var actions = Find<Panel>("ResourceActions");
            var table = Find<StackPanel>("ResourceTable");
            if (tabs.Children.Count != 5 || table.Children.Count != 7 || Find<Button>("ResourceUpdate").IsEnabled ||
                Descendants<TextBlock>(table).Any(t => t.Text.Contains("fixture-only") || t.Text.Contains("private-fixture")))
                throw new InvalidOperationException("Resource catalog did not retain its categories, test isolation or URL masking.");
            var tabOrigin = tabs.TransformToVisual(toolbar).TransformPoint(new(0, 0));
            var actionOrigin = actions.TransformToVisual(toolbar).TransformPoint(new(0, 0));
            bool split = Grid.GetRow(actions) == 1;
            var buttons = tabs.Children.Concat(actions.Children).OfType<FrameworkElement>()
                .Where(c => c.Visibility == Visibility.Visible)
                .Select(c => (Y: c.TransformToVisual(toolbar).TransformPoint(new(0, 0)).Y, H: c.ActualHeight)).ToArray();
            bool singleLine = buttons.Length > 0 && buttons.Max(c => c.Y) < buttons.Min(c => c.Y + c.H);
            if (toolbar.ActualWidth <= 0 || actionOrigin.X + actions.ActualWidth > toolbar.ActualWidth + 1 ||
                (!compact && (split || !singleLine)) || (split ? actionOrigin.Y < tabOrigin.Y + tabs.ActualHeight - 1 :
                    actionOrigin.X < tabOrigin.X + tabs.ActualWidth - 1))
                throw new InvalidOperationException($"Resource toolbar layout failed: width {toolbar.ActualWidth}, split={split}, singleLine={singleLine}.");
            Button? Health() => Descendants<Button>(table).FirstOrDefault(button =>
                AutomationProperties.GetAutomationId(button) == "ResourceHealthButton" &&
                AutomationProperties.GetName(button) == $"{L("健康检查")} · Edge");
            // A SizeChanged or pending filter callback may replace the row
            // between insertion and Loaded. Always query the live table.
            await WaitForViewAsync(() => Health() is { IsLoaded: true, IsEnabled: true, ActualWidth: > 0 },
                "The health button was not ready after the catalog loaded.");
            InvokeSmokeButton(Health()!);
            await WaitForViewAsync(() => Descendants<TextBlock>(table).Any(t => t is {Text: "29 ms", IsLoaded: true, ActualWidth: > 0}),
                "The resource health action did not show the latest measurement.");
            var details = Find<ContentControl>("ResourceHealth");
            var values = Descendants<TextBlock>(details).ToArray();
            if (!values.Any(t => t.Text == "Alpha") || !values.Any(t => t.Text == L("未测得")) ||
                values.Any(t => t.Text == "568 ms"))
                throw new InvalidOperationException("Provider health mixed previous results with a missing sample.");
            CheckLatencyInk(values.Single(t => t.Text == "29 ms"), "29 ms", 0x68D21D);
            await CaptureAsync(Smoke.ScreenshotPath($"resources{suffix}-health"));
            var toggle = Find<ToggleSwitch>("ResourcePending");
            var update = Find<Button>("ResourceUpdate");
            var original = update.TransformToVisual(toolbar).TransformPoint(new(0, 0));
            var switchX = toggle.TransformToVisual(toolbar).TransformPoint(new(0, 0)).X;
            void CheckFilter(int rows)
            {
                Surface.UpdateLayout();
                var position = update.TransformToVisual(toolbar).TransformPoint(new(0, 0));
                var current = Find<StackPanel>("ResourceTable");
                if (current.Children.Count != rows || Math.Abs(original.X - position.X) > 1 ||
                    Math.Abs(original.Y - position.Y) > 1 ||
                    Math.Abs(switchX - toggle.TransformToVisual(toolbar).TransformPoint(new(0, 0)).X) > 1 ||
                    Math.Abs(position.X + update.ActualWidth - toolbar.ActualWidth) > 1 ||
                    position.Y + update.ActualHeight > current.TransformToVisual(toolbar).TransformPoint(new(0, 0)).Y)
                    throw new InvalidOperationException($"Update shifted or overlapped the table at {position}, previously {original}, rows={current.Children.Count}.");
                CheckButtonRows(toolbar, "resource filter");
            }
            toggle.IsOn = true;
            await WaitForViewAsync(() => update.IsLoaded && AutomationProperties.GetName(update) == LF($"更新所选范围（{0}）"),
                "The empty resource filter did not update the count.");
            CheckFilter(2); // Header and empty-state text.
            await CaptureAsync(Smoke.ScreenshotPath($"resources{suffix}-pending"));
            toggle.IsOn = false;
            CheckFilter(7);
        }
        finally
        {
            page.ReadCatalog = null;
            await page.RefreshAsync(default);
            Surface.UpdateLayout();
        }
    }

    private async Task CheckUnsavedEditsAsync()
    {
        await NavigateAsync("dns-sniffer");
        Surface.UpdateLayout();
        var field = Descendants<TextBox>(Host).First(box => box.AcceptsReturn && !box.IsReadOnly);
        var original = field.Text;
        field.Text = "unsaved.example.test";
        var refresh = RefreshAsync(manual: true);
        if (_discardPrompt is not { } dialog)
            throw new InvalidOperationException("A manual refresh skipped the unsaved changes prompt.");
        for (int i = 0; i < 50 && !dialog.IsLoaded; ++i) await Task.Delay(50);
        dialog.Hide();
        await refresh.WaitAsync(TimeSpan.FromSeconds(5));
        if (!field.IsLoaded || field.Text != "unsaved.example.test" || !HasEdits)
            throw new InvalidOperationException("Canceling refresh lost a pending DNS edit.");
        field.Text = original;
        if (HasEdits) throw new InvalidOperationException("Reverting a DNS field left the page marked as changed.");
    }

    internal static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; ++i)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    private async Task CheckCompactLayoutAsync()
    {
        if (Surface.ActualWidth >= 832 || !Navigation.IsPaneToggleButtonVisible)
            throw new InvalidOperationException("Compact navigation is missing its pane toggle.");
        var detail = string.Join("\n", Enumerable.Repeat("这是一条用于检查长错误信息的测试消息。", 24));
        Report(new InvalidOperationException(detail), "测试操作失败");
        Surface.UpdateLayout();
        await Task.Delay(150);
        if (Messages.ActualHeight <= 0 || Messages.ActualHeight > 141 || Host.ActualHeight < 120)
            throw new InvalidOperationException($"Error panel {Messages.ActualHeight} obscured page {Host.ActualHeight}.");
        ActionProblem.IsOpen = false;

        var input = Views.LocalForms.Field("保留编辑内容", detail, 12);
        var dialog = Ui.Dialog("检查多行编辑器", ScrollContent(input), "保存");
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dialog.Loaded += (_, _) => opened.TrySetResult();
        var operation = dialog.ShowAsync();
        try
        {
            await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (!input.IsLoaded || input.ActualWidth <= 0 || input.ActualHeight <= 0)
                throw new InvalidOperationException("The editor is not accessible in the compact dialog.");
        }
        finally { dialog.Hide(); }
        if (await operation)
            throw new InvalidOperationException("Dismissing the editor must not commit its content.");
    }

    private async Task CheckShortcutsAsync(string suffix)
    {
        CheckSceneBindings();
        await CheckSceneDialogAsync(() => CaptureAsync(Smoke.ScreenshotPath($"scenes{suffix}-modal")));
        var bindings = ShortcutMap(new() { ["show"] = "a", ["diagnostics"] = "Ctrl+Alt+A" });
        if (bindings.Count != 2 || !bindings.TryGetValue(0x5300 + 'A', out var old) || old != "show" ||
            Chord(bindings.Single(p => p.Value == "diagnostics").Key) != "Ctrl + Alt + A")
            throw new InvalidOperationException("Shortcut modifiers collided or a legacy binding moved.");
        var open = EditShortcuts();
        var dialog = ActiveDialog ?? throw new InvalidOperationException("No shortcut dialog.");
        try
        {
            await WaitForViewAsync(() => dialog.Accept is { IsLoaded: true, ActualWidth: > 0 }, "Shortcut editor did not open.");
            var fields = Descendants<TextBox>(dialog).Where(t =>
                AutomationProperties.GetAutomationId(t)?.StartsWith("ShortcutKey-", StringComparison.Ordinal) == true).ToList();
            if (fields.Count != Shortcuts().Count) throw new InvalidOperationException("Missing shortcut field.");
            fields[0].Text = "a";
            fields[1].Text = "A";
            await dialog.SubmitAsync();
            if (open.IsCompleted || registered.Count != 0 || actions.Keys.Count != 0)
                throw new InvalidOperationException("A duplicate shortcut was committed.");
            dialog.UpdateLayout();
            CheckButtonRows(dialog, "shortcut editor");
            await CaptureAsync(Smoke.ScreenshotPath($"shortcuts{suffix}-modal"));
        }
        finally { dialog.Hide(); }
        await open;
        if (suffix.Length != 0) return;
        // Real Windows registration, without writing preferences or generating keyboard input.
        var binding = new Dictionary<string, string> { ["show"] = "9", ["diagnostics"] = "Ctrl+Alt+9" };
        RegisterShortcuts(binding, () => { });
        try
        {
            try
            {
                RegisterShortcuts(new() { ["show"] = "8" }, () => throw new IOException("Simulated settings write failure"));
                throw new InvalidOperationException("Shortcut settings write unexpectedly succeeded.");
            }
            catch (IOException) { }
            if (!registered.SequenceEqual(ShortcutMap(binding)))
                throw new InvalidOperationException("A failed settings write discarded the original shortcut.");
            RegisterShortcuts(new() { ["show"] = "8" }, () => { });
        }
        finally { StopShortcuts(); }
    }

    private async Task CheckDiagnosticsAsync(Overview overview, string suffix)
    {
        static string[] Destinations(bool localOverride = false, bool owned = true, int? proxy = 7890, bool? adapter = true,
            string tunPhase = "active", string proxyPhase = "enabled", bool desired = true, int savedPort = 7890)
        {
            var report = JsonSerializer.SerializeToElement(new
            {
                runtime = new
                {
                    kernel = new { phase = "running" },
                    ports = new { mixed = 7890 },
                    saved = new { enabled = localOverride, mixedPort = savedPort },
                    systemProxy = new { phase = proxyPhase, desired }, tun = new { phase = tunPhase, desired }
                },
                host = new
                {
                    ports = new[] { new { label = "mixed", port = 7890, ownedByKernel = owned, ownerPids = new[] { 123 } } },
                    systemProxyRegistry = new { target = proxy.HasValue ? "loopback" : "unavailable", port = proxy },
                    tunAdapterPresent = adapter
                }
            });
            return Views.NetworkHealth.Findings(report).Select(f => f.Destination).ToArray();
        }
        if (Destinations(adapter: null).Length != 0 || !Destinations(true, savedPort: 8888).SequenceEqual(["kernel-settings"]) ||
            !Destinations(savedPort: 8888).SequenceEqual(["kernel-settings"]) ||
            !Destinations(owned: false).SequenceEqual(["logs"]) ||
            !Destinations(proxy: 7891, adapter: false).SequenceEqual(["overview", "network"]) ||
            !Destinations(proxy: null).SequenceEqual(["network"]) ||
            !Destinations(tunPhase: "configured").SequenceEqual(["network"]) ||
            Destinations(tunPhase: "configured", desired: false).Length != 0 ||
            !Destinations(tunPhase: "conflict", proxyPhase: "restore-failed", desired: false).SequenceEqual(["network", "network"]))
            throw new InvalidOperationException("Diagnostics missed a listener or network state mismatch, or treated missing evidence as a conflict.");
        if (Views.NetworkHealth.Port(-1) == Views.NetworkHealth.Port(0) || overview.MixedPort <= 0)
            throw new InvalidOperationException("The live port must distinguish unavailable, disabled and active.");
        var open = Views.NetworkHealth.ShowAsync();
        var sheet = Views.NetworkHealth.Drawer ?? throw new InvalidOperationException("No network diagnostics drawer.");
        try
        {
            var pane = (FrameworkElement)sheet.Pane;
            if (ActiveDialog != null || !Overlays.Children.Contains(sheet))
                throw new InvalidOperationException("Network diagnostics must open as a drawer, not a dialog.");
            var ready = LF($"运行值 {overview.MixedPort}");
            for (int i = 0; i < 140 && !Descendants<TextBlock>(pane).Any(t => t.Text.Contains(ready)); ++i)
                await Task.Delay(100);
            var mixed = Descendants<TextBlock>(pane).FirstOrDefault(t => t.Text.Contains(ready));
            if (mixed == null || (!mixed.Text.Contains(L("内核正在监听")) &&
                !mixed.Text.Contains("PID ")))
                throw new InvalidOperationException($"Missing running mixed port or Windows listener: {mixed?.Text}");
            pane.UpdateLayout();
            CheckButtonRows(pane, "network diagnostics");
            await CaptureAsync(Smoke.ScreenshotPath($"network-diagnostics{suffix}-drawer"));
        }
        finally { Views.NetworkHealth.Close(); }
        await open;
    }

    private static void CheckRuleSources()
    {
        Views.RuleUsage.Check();
        const string domain = "DOMAIN,EXAMPLE.test,DIRECT";
        const string ip = "IP-CIDR6,2001:0DB8::/32,DIRECT,no-resolve";
        var state = JsonSerializer.SerializeToElement(new
        {
            ruleCount = 8, runtimeRulePrefix = 1,
            skippedRules = new[] { "skipped" },
            settings = new
            {
                rules = new[]
                {
                    new { id = "disabled", enabled = false, rule = domain },
                    new { id = "ip", enabled = true, rule = ip },
                    new { id = "a", enabled = true, rule = domain },
                    new { id = "skipped", enabled = true, rule = "DOMAIN,other.test,Missing" }
                }
            },
            ruleSources = new[]
            {
                new { position = 1, kind = "local", id = "ip", name = "", rule = ip },
                new { position = 2, kind = "local", id = "a", name = "", rule = domain },
                new { position = 3, kind = "override", id = "x", name = "前置", rule = domain },
                new { position = 5, kind = "edited", id = "B", name = "", rule = "RULE-SET,demo,DIRECT" },
                new { position = 6, kind = "override", id = "stale", name = "旧版", rule = "RULE-SET,Demo,DIRECT" },
                new { position = 8, kind = "override", id = "y", name = "追加", rule = "DOMAIN,end.test,REJECT" }
            }
        });
        RuleRow[] rows = [
            new(1, "DomainSuffix", "ts.net", "Smoke", 0),
            new(2, "IPCIDR", "2001:db8::/32", "DIRECT", 0),
            new(3, "Domain", "example.test", "DIRECT", 0),
            new(4, "Domain", "example.test", "DIRECT", 0),
            new(5, "Domain", "example.test", "DIRECT", 0),
            new(6, "RuleSet", "demo", "DIRECT", 0),
            new(7, "RuleSet", "demo", "DIRECT", 0),
            new(8, "Match", "", "DIRECT", 0),
            new(9, "Domain", "end.test", "REJECT", 0)
        ];
        var sources = new RuntimeSources(state, rows);
        if (sources.Find(rows[0], out _) != Origin.Managed ||
            sources.Find(rows[5], out var edit) != Origin.Edited || edit.Str("id") != "B" ||
            sources.Find(rows[1], out var ipRule) != Origin.Local || ipRule.Str("id") != "ip" ||
            sources.Find(rows[2], out var local) != Origin.Local || local.Str("id") != "a" ||
            sources.Find(rows[3], out var item) != Origin.Override || item.Str("id") != "x" ||
            sources.Find(rows[4], out _) != Origin.Unconfirmed || sources.Find(rows[6], out _) != Origin.Unconfirmed ||
            !sources.Inline.Select(r => r.Position).SequenceEqual(new int?[] { 2, 3, 4, 9, null, null, null }) ||
            !sources.Inline[3].AfterMatch || sources.Inline[3].CoveredBy != null ||
            sources.Inline[4].Enabled || !sources.Inline[5].Skipped ||
            new RuntimeSources(state, []).Inline.Any(r => r.Position.HasValue))
            throw new InvalidOperationException("Rule source, runtime position or inactive status is incorrect.");
        rows[6] = rows[6] with { Payload = "Demo" };
        sources = new RuntimeSources(state, rows);
        if (sources.Find(rows[4], out _) != Origin.Subscription || sources.Find(rows[6], out _) != Origin.Override)
            throw new InvalidOperationException("A synchronized subscription duplicate or case-sensitive rule set has the wrong owner.");
        CheckRuleCoverage();
        CheckStaleRules();
        CheckRuleActions();
    }

    private static void CheckRuleActions()
    {
        var settings = JsonSerializer.SerializeToElement(new[]
        {
            new { id = "first", rule = "DOMAIN,first.test,DIRECT", enabled = true },
            new { id = "off", rule = "DOMAIN,off.test,DIRECT", enabled = false },
            new { id = "hidden", rule = "DOMAIN,hidden.org,DIRECT", enabled = true },
            new { id = "last", rule = "DOMAIN,last.test,REJECT", enabled = true }
        });
        var all = settings.EnumerateArray().Select((r, i) => new Views.InlineRule(r, r.Bool("enabled") ? i + 1 : null)).ToArray();
        var filtered = Views.RulesPage.VisibleRules(all, ".test");
        if (filtered.Length != 3 || filtered[0].DownId != "last" || filtered[2].UpId != "first" ||
            filtered[1].CanMoveDown || filtered[1].CanMoveUp)
            throw new InvalidOperationException("A filtered rule would move through a hidden or disabled neighbour.");
        var rules = System.Text.Json.Nodes.JsonNode.Parse(settings.GetRawText())!.AsArray();
        Views.LocalRulesPage.SwapRules(rules, 0, 3);
        if (!rules.Select(r => r!["id"]!.ToString()).SequenceEqual(new[] { "last", "off", "hidden", "first" }))
            throw new InvalidOperationException("Moving a rule changed the hidden entries.");

        var item = JsonSerializer.SerializeToElement(new { enabled = true, scope = "profile", profileId = "a" });
        var a = JsonSerializer.SerializeToElement(new { active = true, id = "a" });
        var b = JsonSerializer.SerializeToElement(new { active = true, id = "b" });
        if (!Views.OverridesPage.AppliesTo(item, [a], "a") || Views.OverridesPage.AppliesTo(item, [b], "a") ||
            Views.OverridesPage.AppliesTo(item, [b], "b"))
            throw new InvalidOperationException("An override could be edited from the wrong profile.");
    }

    private static void CheckRuleCoverage()
    {
        RuleRow[] rows = [
            new(1, "Match", "", "REJECT", 0, Disabled: true),
            new(2, "DomainSuffix", "example.test", "DIRECT", 0, Disabled: true),
            new(3, "Domain", "example.test", "DIRECT", 0),
            new(4, "DomainSuffix", "child.example.test", "DIRECT", 0),
            new(5, "DomainSuffix", "EXAMPLE.test", "REJECT", 0),
            new(6, "Domain", "badexample.test", "DIRECT", 0),
            new(7, "DomainSuffix", "badexample.test", "REJECT", 0),
            new(8, "Domain", "app.Example.TEST", "DIRECT", 0),
            new(9, "DomainSuffix", "branch.example.test", "DIRECT", 0),
            new(10, "Domain", "APP.EXAMPLE.TEST", "REJECT", 0),
            new(11, "Domain", "BadExample.TEST", "REJECT", 0)
        ];
        var snapshot = JsonSerializer.SerializeToElement(new
        {
            runtimeRulePrefix = 0, ruleCount = rows.Length,
            ruleSources = rows.Skip(4).Select(r => new
            {
                position = r.Index, kind = "override", id = "domains", name = "域名",
                rule = $"{(r.Type == "Domain" ? "DOMAIN" : "DOMAIN-SUFFIX")},{r.Payload},{r.Proxy}"
            })
        });
        // Exact hosts and narrower suffixes cannot cover an entire parent suffix.
        // For overlapping candidates the first active match wins, not the most specific one.
        var panel = new RuntimeSources(snapshot, rows).Inline;
        int?[] expected = [null, null, null, 5, 5, 5, 6];
        if (panel.Length != expected.Length) throw new InvalidOperationException("A domain override is missing.");
        for (int i = 0; i < panel.Length; i++)
            if (panel[i].Position != i + 5 || panel[i].AfterMatch || panel[i].CoveredBy?.Index != expected[i])
                throw new InvalidOperationException($"Rule #{i + 5}: expected earlier match {expected[i] ?? 0}, " +
                    $"got {panel[i].CoveredBy?.Index ?? 0}; after MATCH = {panel[i].AfterMatch}.");
    }

    private static void CheckStaleRules()
    {
        const string line = "DOMAIN,app.test,DIRECT";
        var source = new { position = 1, kind = "override", id = "x", name = "前置", rule = line };
        RuleRow[] rows = [new(1, "Domain", "app.test", "DIRECT", 0), new(2, "Domain", "app.test", "DIRECT", 0)];
        void Check(string scenario, object snapshot)
        {
            var state = JsonSerializer.SerializeToElement(snapshot);
            var sources = new RuntimeSources(state, rows);
            if (sources.Inline.Length != state.Get("ruleSources").Rows().Count() ||
                sources.Inline.Any(r => r.Position.HasValue) || rows.Any(r => sources.Find(r, out _) != Origin.Unconfirmed))
                throw new InvalidOperationException($"{scenario}: an unverified row received a position or an editable owner.");
        }
        Check("Reload failed despite identical rules", new
        {
            runtimeRulePrefix = 0, ruleCount = 2, ruleSources = new[] { source }, reloadError = "reload failed"
        });
        Check("Override removed but still loaded", new { runtimeRulePrefix = 0, ruleCount = 1 });
        rows[0] = rows[0] with { Proxy = "REJECT" };
        Check("Old first row cannot be inferred as a managed prefix", new
        {
            runtimeRulePrefix = 0, ruleCount = 1, ruleSources = new[] { source }
        });
        var unknown = new RuntimeSources(JsonSerializer.SerializeToElement(new
        {
            runtimeRulePrefix = 0, ruleCount = 2,
            ruleSources = new[] { new { position = 2, kind = "unconfirmed", rule = line } }
        }), rows);
        if (unknown.Find(rows[1], out _) != Origin.Unconfirmed)
            throw new InvalidOperationException("An explicitly unconfirmed source was editable.");
    }

    private void CheckAppearance()
    {
        if (ParseAccent("#abc") != ParseAccent("#aabbcc") || ParseAccent("#aabbcc77") != null ||
            AccentInk(Microsoft.UI.Colors.Red) != Microsoft.UI.Colors.Black ||
            AccentInk(Microsoft.UI.Colors.MidnightBlue) != Microsoft.UI.Colors.White)
            throw new InvalidOperationException("Accent input or foreground contrast changed.");
        var original = Appearance;
        var reduced = new DesktopAppearance("dark", HighContrast: true, ReduceMotion: true);
        reduced.Save();
        SetAppearance(DesktopAppearance.Read());
        var popup = (AcrylicBrush)Microsoft.UI.Xaml.Application.Current.Resources["DesktopPopoverBrush"];
        if (Appearance != reduced || MotionEnabled || SystemBackdrop != null || !popup.AlwaysUseFallback ||
            Surface.Background is not SolidColorBrush { Color.A: 255 })
            throw new InvalidOperationException("High contrast must keep content opaque and reduced motion must disable transitions.");
        SetAppearance(original with { Translucent = false });
        if (SystemBackdrop != null || !popup.AlwaysUseFallback)
            throw new InvalidOperationException("Disabling transparency left a window or popup material active.");
        original.Save();
        SetAppearance(DesktopAppearance.Read());
        if (Appearance != original) throw new InvalidOperationException("Failed to restore original appearance.");
    }

    private static async Task<TcpClient> ConnectAsync(TcpListener listener, TcpClient client, int port, string host)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        string target = $"{host}:{((IPEndPoint)listener.LocalEndpoint).Port}";
        await client.ConnectAsync(IPAddress.Loopback, port, limit.Token);
        await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
            $"CONNECT {target} HTTP/1.1\r\nHost: {target}\r\n\r\nprobe"), limit.Token);
        return await listener.AcceptTcpClientAsync(limit.Token);
    }

    private static void CheckFixture(Page page)
    {
        // Verify what actually reached the controls, including selector and detail binding.
        switch (page)
        {
            case Views.OverviewPage:
                if (((TextBlock)page.FindName("ConnectionsValue")).Text != "1")
                    throw new InvalidOperationException("Expected one active loopback connection.");
                break;
            case Views.ConnectionsPage connections:
                var list = (ListView)page.FindName("ConnectionList");
                list.SelectedIndex = 0;
                if (list.SelectedItem is not Views.ConnectionItem row ||
                    ((Border)connections.ConnectionDrawer.Pane).DataContext != row)
                    throw new InvalidOperationException("Selecting the test connection did not open its details.");
                if (row.Host != "127.0.0.1" || !row.Rule.Contains("127.0.0.1") || row.Chain != "Smoke → DIRECT")
                    throw new InvalidOperationException($"Unexpected test route: {row.Host} / {row.Rule} / {row.Chain}.");
                break;
            case Views.PoliciesPage policy:
                policy.OpenMembers("Smoke");
                if (!policy.MemberDrawer.IsPaneOpen || policy.SelectedMember != "DIRECT")
                    throw new InvalidOperationException("Missing live selector or current member.");
                break;
            case Views.RulesPage:
                var rules = (ListView)page.FindName("RuleList");
                if (rules.Items.Count != 3 || rules.Items[0] is not RuleRow { Payload: "example.test", Proxy: "Smoke" })
                    throw new InvalidOperationException("Expected the domain rule first.");
                break;
        }
    }

    private async Task CaptureAsync(string path, UIElement? target = null)
    {
        if (Smoke.Command == "--smoke-host" && (target ?? Surface) is FrameworkElement root)
            RecordLayout(path, root);
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(target ?? Surface);
        if (bitmap.PixelWidth < 1 || bitmap.PixelHeight < 1)
            throw new InvalidOperationException("Empty WinUI render.");
        var buffer = await bitmap.GetPixelsAsync();
        using var reader = DataReader.FromBuffer(buffer);
        var pixels = new byte[buffer.Length];
        reader.ReadBytes(pixels);
        using var file = File.Create(path);
        using var stream = file.AsRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels);
        await encoder.FlushAsync();
    }
}

internal static class Smoke
{
    public static readonly string? Command = Environment.GetCommandLineArgs().ElementAtOrDefault(1);
    private static readonly string? Result = GetResultFile();
    public static bool Enabled => Result != null;

    private static string? GetResultFile()
    {
        if (Command is not ("--smoke-test" or "--smoke-live" or "--smoke-host")) return null;
        if (Command == "--smoke-host" && (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")) return null;
        var data = Environment.GetEnvironmentVariable("APPDATA");
        var path = Environment.GetEnvironmentVariable("DESKTOP_SMOKE_RESULT");
        if (Command == "--smoke-host" && (data == null || !Directory.Exists(data) ||
            Directory.EnumerateFileSystemEntries(data).Any() ||
            !Path.GetFullPath(data).StartsWith(Path.Combine(Path.GetTempPath(), "winui smoke "), StringComparison.OrdinalIgnoreCase))) return null;
        return data != null && Path.IsPathFullyQualified(data) && path == Path.Combine(data, "smoke-result.txt")
            ? path : null;
    }

    public static string ScreenshotPath(string page) =>
        Path.Combine(Path.GetDirectoryName(Result!)!, $"{page}.png");

    public static void Record(string text)
    {
        if (Result != null) File.WriteAllText(Result, text);
    }
}
