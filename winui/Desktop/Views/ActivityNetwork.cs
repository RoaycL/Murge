using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Client.Views;

internal sealed partial class ActivityPage
{
    private Action? networkReset;
    private Action? refreshNetworkLatency;

    private static TextBlock NetworkCell(string value, bool muted = false)
    {
        var text = Caption(value);
        text.FontSize = Ui.Scale(muted ? 10 : 12);
        text.TextTrimming = TextTrimming.CharacterEllipsis;
        text.TextWrapping = TextWrapping.NoWrap;
        if (!muted) text.Foreground = Color("TextFillColorPrimaryBrush");
        ToolTipService.SetToolTip(text, value);
        return text;
    }

    private static Grid NetworkRow(string tag, params (double Width, FrameworkElement Cell)[] cells)
    {
        var grid = new Grid
        {
            Tag = tag, ColumnSpacing = 7, MinHeight = tag == "network-head" ? 24 : 34,
            BorderThickness = new Thickness(0, 1, 0, 0), BorderBrush = Color("DividerStrokeColorDefaultBrush")
        };
        foreach (var (width, cell) in cells)
        {
            Grid.SetColumn(cell, grid.Children.Count);
            cell.VerticalAlignment = VerticalAlignment.Center;
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width > 0 ? new GridLength(width, GridUnitType.Star) : GridLength.Auto });
            grid.Children.Add(cell);
        }
        return grid;
    }

    private static Grid ProviderRow(string tag, TextBlock name, TextBlock ip, TextBlock location, TextBlock asn)
    {
        var row = NetworkRow(tag, (1, name), (1.35, ip), (1.2, location), (.9, asn));
        // Keep the source identifiable at the largest app text size. Apply
        // the same minimum to the heading and each independently laid-out row.
        row.ColumnDefinitions[0].MinWidth = Ui.Scale(68);
        return row;
    }

    private static Button NetworkAction(string label) => new()
    {
        Style = StyleFor("SubtleButtonStyle"), Content = label, MinWidth = 0, MinHeight = 28,
        Padding = new Thickness(10, 3, 10, 3), FontSize = Ui.Scale(11), CornerRadius = new CornerRadius(7),
        BorderBrush = Color("DividerStrokeColorDefaultBrush"), BorderThickness = new Thickness(1)
    };

    internal Task ShowNetwork() => ShowNetwork(Ui.Window.Activity.AutoIp,
        ids => Call("network-metadata:resolve-all", true, ids),
        name => name == null ? Call("network:unlock-test-all") : Call("network:unlock-test-one", name));

    internal async Task ShowNetwork(bool automatic, Func<string[], Task<JsonElement>> readRows,
        Func<string?, Task<JsonElement>> testServices)
    {
        int current = ++reportId;
        bool Active() => IsLoaded && reportId == current;
        // Only this route's session can supply addresses. The backend's provider
        // cache can outlive a network change, so force each missing measurement.
        var providers = (await Call("network-metadata:get-providers")).Rows().ToArray();
        var state = await Call("network-metadata:get-state");
        if (!Active()) return;
        if (providers.Length == 0) throw new InvalidOperationException(L("当前没有可用的网络信息服务。"));
        var session = Ui.Window.Activity;
        var picker = new ComboBox { Header = L("信息服务"), ItemsSource = providers.Select(row => row.Str("label")).ToArray(),
            SelectedIndex = Math.Max(0, Array.FindIndex(providers, p => p.Str("id") == state.Str("provider"))),
            HorizontalAlignment = HorizontalAlignment.Stretch };
        var summary = Caption("");
        var error = Caption("");
        error.Foreground = Color("SystemFillColorCriticalBrush");
        error.Visibility = Visibility.Collapsed;
        void Error(string message)
        {
            error.Text = message;
            error.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        var table = new StackPanel();
        AutomationProperties.SetName(table, L("出口网络信息（全部数据源）"));
        bool revealed = false;
        var reveal = NetworkAction(L("显示"));
        var refresh = NetworkAction(L("刷新全部"));
        var auto = SettingsLayout.Switch(L("自动查询外部 IP"), automatic);
        string[] checking = [];
        var choose = NetworkAction(L("选择服务"));
        var query = NetworkAction(L("选择并查询"));
        reveal.Click += (_, _) => { revealed = !revealed; Render(); };
        refresh.Click += async (_, _) => await Resolve(true, true);
        choose.Click += async (_, _) => await Resolve(false, false);
        query.Click += async (_, _) => await Resolve(false, true);

        void Render()
        {
            var lookup = session.Exit;
            refresh.IsEnabled = choose.IsEnabled = query.IsEnabled = picker.IsEnabled && !lookup.Busy;
            reveal.Content = revealed ? L("隐藏") : L("显示");
            AutomationProperties.SetName(reveal, revealed ? L("隐藏出口 IP") : L("显示完整 IP"));
            bool available = false;
            table.Children.Clear();
            table.Children.Add(ProviderRow("network-head", NetworkCell(L("数据源"), true), NetworkCell(L("出口 IP"), true),
                NetworkCell(L("地区 · 城市"), true), NetworkCell("ASN", true)));
            foreach (var provider in providers)
            {
                var id = provider.Str("id");
                var item = lookup.State(id);
                var meta = lookup.Metadata(id);
                bool loading = checking.Contains(id) || (lookup.Busy && checking.Length == 0 && id == state.Str("provider"));
                bool failed = !loading && item.Str("phase") == "error";
                var address = meta.Str("ip");
                available |= address.Length != 0;
                // Use the same mask as the header so the two views cannot reveal complementary octets.
                var ipCell = NetworkCell(address.Length != 0 ? revealed ? address : Mask(address)
                    : loading ? L("查询中…") : failed ? L("查询失败") : L("待查询"));
                ipCell.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
                var name = NetworkCell(provider.Str("label"));
                name.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                if (meta.Int("fetchedAt") > 0)
                    ToolTipService.SetToolTip(name, $"{name.Text}\n{LocalForms.Time(meta.Int("fetchedAt"))}");
                string geo = string.Join(" · ", new[] { meta.Str("country"), meta.Str("city") }.Where(x => x.Length != 0));
                if (failed) geo = address.Length == 0 ? L(item.Str("error", "查询失败，请重试")) : L("刷新失败，显示上次结果");
                var location = NetworkCell(geo.Length == 0 ? "—" : geo);
                if (failed) location.Foreground = Color("SystemFillColorCriticalBrush");
                table.Children.Add(ProviderRow("network-provider", name, ipCell, location, NetworkCell(meta.Str("asn", "—"))));
            }
            reveal.IsEnabled = available && picker.IsEnabled;
        }

        void Describe()
        {
            if (picker.SelectedIndex < 0) return;
            var provider = providers[picker.SelectedIndex];
            summary.Text = $"{provider.Str("description")}   {provider.Str("endpoint")}";
        }

        async Task Resolve(bool all, bool fetch, bool missingOnly = false)
        {
            var lookup = session.Exit;
            if (missingOnly)
            {
                // A header lookup may still be running when the drawer opens.
                // Join it before calculating the subset, including after a reopen.
                await lookup.Pending;
                if (!Active() || !drawer.IsPaneOpen || session.Exit != lookup || !auto.IsOn) return;
                Render();
            }
            if (lookup.Busy || !picker.IsEnabled || picker.SelectedIndex < 0) return;
            string provider = providers[picker.SelectedIndex].Str("id");
            checking = all ? providers.Select(p => p.Str("id")).Where(id => !missingOnly || lookup.NeedsLookup(id)).ToArray()
                : fetch ? [provider] : [];
            if (missingOnly && checking.Length == 0) return;
            await HideIp();
            revealed = false;
            picker.IsEnabled = false;
            refresh.Content = L("查询中…");
            Error("");
            Render();
            if (all)
            {
                var requested = checking;
                await lookup.ResolveRows(requested, state.Str("provider"), () => readRows(requested));
            }
            else
            {
                await lookup.Resolve(async () =>
                {
                    var selected = await Call("network-metadata:select-provider", provider);
                    if (selected.Str("provider") != provider) throw new InvalidOperationException(L("信息服务切换未生效。"));
                    state = selected;
                    if (fetch && session.Exit == lookup) return await Call("network-metadata:resolve", true);
                    var result = lookup.State(provider);
                    return result.ValueKind != JsonValueKind.Undefined ? result :
                        JsonSerializer.SerializeToElement(new { provider, phase = "idle" });
                });
            }
            if (lookup != session.Exit || !IsLoaded) return;
            checking = [];
            picker.IsEnabled = true;
            refresh.Content = L("刷新全部");
            PresentExit(lookup);
            if (Active()) Error(lookup.Error ?? "");
        }

        picker.SelectionChanged += (_, _) => Describe();
        Describe();
        Render();
        var tests = ServiceTable(Active, testServices, out var clearTests);
        var delay = Caption("");
        AutomationProperties.SetAutomationId(delay, "NetworkLatency");
        void RenderLatency()
        {
            delay.Text = $"{L("路由")} {gateway.Text}   ·   DNS {dnsDelay.Text}\n{node.Text} {proxyDelay.Text}   ·   {L("直连延迟")} {directLatency.Text}";
        }
        var measure = NetworkAction(L("重新检测"));
        async Task WatchLatency()
        {
            measure.IsEnabled = false;
            measure.Content = L("检测中…");
            try
            {
                if (latencyInFlight != null) await latencyInFlight;
            }
            catch (Exception ex) { if (Active()) Error(ex.Message); }
            finally
            {
                if (Active()) RenderLatency();
                measure.Content = L("重新检测");
                measure.IsEnabled = true;
            }
        }
        measure.Click += async (_, _) =>
        {
            _ = RefreshLatency();
            await WatchLatency();
        };
        RenderLatency();
        void Reset()
        {
            delay.Text = "—";
            checking = [];
            refresh.Content = L("刷新全部");
            picker.IsEnabled = true;
            revealed = false;
            clearTests();
            Render();
            Error(L("网络状态已变化，请重新查询。"));
        }
        networkReset = Reset;
        refreshNetworkLatency = RenderLatency;
        refreshIpTable = Render;
        table.Unloaded += (_, _) =>
        {
            if (networkReset == (Action)Reset) networkReset = null;
            if (refreshNetworkLatency == (Action)RenderLatency) refreshNetworkLatency = null;
            if (refreshIpTable == (Action)Render) refreshIpTable = null;
        };
        // The expander may not have been realized on the previous opening.
        countersPanel?.Children.Clear();
        countersPanel = Row(directCount, memory, upRate.Total, downRate.Total);
        var more = new Expander { Header = L("更多选项"), HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = Stack(picker, summary, ActionRow(choose, query), Dashboard.Heading(L("网络延迟")), delay, countersPanel) };
        var body = Stack(Dashboard.Line(Caption(L("出口网络信息")), Row(refresh, reveal)), table, error,
            new Border { Height = 1, Background = Color("DividerStrokeColorDefaultBrush") }, tests);
        auto.Toggled += async (_, _) =>
        {
            if (auto.IsOn == session.AutoIp) return;
            try { session.SetAutoIp(auto.IsOn); }
            catch (Exception ex) { auto.IsOn = session.AutoIp; Error(ex.Message); return; }
            if (session.AutoIp) await Resolve(true, true, missingOnly: true);
        };
        OpenReport(L("网络信息"), [Card("", body), auto,
            Caption(L("开启后，首页查询所选服务，打开详情时补查其他来源。ip-api.com 使用明文 HTTP。服务解锁仅在点击测试时检测。")), more], headerAction: measure);
        var fill = automatic ? Resolve(true, true, missingOnly: true) : Task.CompletedTask;
        if (latencyInFlight != null) await WatchLatency();
        await fill;
    }

    private StackPanel ServiceTable(Func<bool> activeReport, Func<string?, Task<JsonElement>> testServices, out Action clear)
    {
        var grid = new StackPanel();
        AutomationProperties.SetName(grid, L("服务解锁测试结果"));
        var cells = new Dictionary<string, (TextBlock Label, Border Badge, TextBlock Region, Button Retry)>();
        var error = Caption("");
        error.Foreground = Color("SystemFillColorCriticalBrush");
        error.Visibility = Visibility.Collapsed;
        var busy = new HashSet<string>();
        var all = NetworkAction(L("测试全部"));
        all.Click += async (_, _) => await Run(null);

        void Status(string name, string status, string region = "")
        {
            var cell = cells[name];
            bool pending = status is "" or "busy";
            cell.Label.Text = status switch
            {
                "" => L("待检测"), "busy" => L("检测中…"), "supported" => L("支持"),
                "unsupported" => L("不支持"), _ => L("测试失败")
            };
            cell.Label.Foreground = Color(pending ? "TextFillColorSecondaryBrush" :
                status == "supported" ? "SystemFillColorSuccessBrush" : "SystemFillColorCriticalBrush");
            cell.Badge.Background = Ui.Window.ContrastEnabled ? Color("ButtonBackground") :
                pending ? Ink(133, 139, 149, 36) : status == "supported" ? Ink(49, 201, 90, 36) : Ink(214, 79, 79, 33);
            cell.Region.Text = region;
            ToolTipService.SetToolTip(cell.Region, region);
        }

        async Task Run(string? name)
        {
            if (name == null ? busy.Count != 0 : busy.Contains(name)) return;
            int version = probeVersion;
            string[] names = name == null ? ServiceNames : [name];
            all.IsEnabled = false;
            if (name == null) all.Content = L("检测中…");
            error.Visibility = Visibility.Collapsed;
            foreach (var item in names)
            {
                busy.Add(item);
                cells[item].Retry.IsEnabled = false;
                Status(item, "busy");
            }
            try
            {
                var result = await testServices(name);
                if (!activeReport() || version != probeVersion) return;
                foreach (var item in names)
                {
                    var row = result.Rows().FirstOrDefault(entry => entry.Str("name") == item);
                    Status(item, row.Str("status", "error"), row.Str("region"));
                }
            }
            catch (Exception ex)
            {
                if (!activeReport() || version != probeVersion) return;
                foreach (var item in names) Status(item, "error");
                error.Text = ex.Message;
                error.Visibility = Visibility.Visible;
            }
            finally
            {
                foreach (var item in names)
                {
                    busy.Remove(item);
                    cells[item].Retry.IsEnabled = true;
                }
                all.Content = L("测试全部");
                all.IsEnabled = busy.Count == 0;
            }
        }

        foreach (var name in ServiceNames)
        {
            var label = NetworkCell(name);
            label.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            var verdict = NetworkCell("", true);
            verdict.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            var badge = new Border { CornerRadius = new CornerRadius(12), Padding = new Thickness(8, 1, 8, 1), Child = verdict };
            var region = NetworkCell("", true);
            var retry = Dashboard.Quiet(LF($"重新测试 {name}"), () => Run(name), "\uE72C");
            retry.Content = AppIcons.Create("RotateCw", 14);
            retry.Width = retry.Height = 28;
            retry.MinWidth = retry.MinHeight = 0;
            retry.Padding = new Thickness(0);
            cells.Add(name, (verdict, badge, region, retry));
            grid.Children.Add(NetworkRow("network-service", (1.2, label), (0, badge), (.75, region), (0, retry)));
        }
        clear = () =>
        {
            foreach (var name in ServiceNames) Status(name, "");
            error.Visibility = Visibility.Collapsed;
        };
        clear();
        return Stack(Dashboard.Line(Caption(L("服务解锁测试")), all), grid, error);
    }
}
