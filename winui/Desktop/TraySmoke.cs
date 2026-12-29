using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;

namespace Client;

public sealed partial class MainWindow
{
    private static async Task CheckTrayBridgeAsync()
    {
        Smoke.Record("Verify the Rust tray bridge");
        await Call("winui:tray-ready");
        var menu = await Call("winui:tray-model");
        var items = menu.Get("items").Rows().ToArray();
        if (!items.Any(row => row.Str("id") == "show" && row.Bool("enabled")) ||
            !items.Any(row => row.Str("id") == "system-proxy" && row.Str("kind") == "checkbox") ||
            !items.Any(row => row.Str("id") == "quit"))
            throw new InvalidOperationException("Incomplete tray snapshot.");
        try
        {
            await Call("winui:tray-activate", "outbound-mode");
            throw new InvalidOperationException("Tray accepted a parent as a command.");
        }
        catch (CoreException error) when (error.Code == "INVALID_ARGUMENT") { }
    }

    // Exercise group and member names containing the very separator used for summaries.
    private const string SampleGroup = "全球 · 选择";
    private const string SampleGroupId = "group:" + SampleGroup;

    private async Task CheckTrayAsync(string suffix)
    {
        var secondary = TrayPopup.Place(new PointInt32(-8, 998), new RectInt32(-1440, 0, 1440, 1000), 1.5, 900);
        if (secondary.X != -444 || secondary.Y != 88 || secondary.Width != 432 || secondary.Height != 900)
            throw new InvalidOperationException($"Tray placement on a secondary display: {secondary}.");
        var framed = TrayPopup.Place(new PointInt32(-8, 998), new RectInt32(-1440, 0, 1440, 1000), 1.5, 300, 8, 10);
        if (framed.X != -452 || framed.Y != 528 || framed.Width != 440 || framed.Height != 460)
            throw new InvalidOperationException("Tray frame must be measured in physical pixels.");
        var small = TrayPopup.Place(new PointInt32(0, 0), new RectInt32(0, 0, 360, 500), 2, 900, 12, 12);
        if (small.X != 16 || small.Y != 16 || small.Width != 328 || small.Height != 468)
            throw new InvalidOperationException("Tray must fit the work area at 200% scale.");
        var side = new PointInt32(-800, 250);
        var work = new RectInt32(-800, 0, 800, 1000);
        var root = TrayPopup.Place(side, work, 1.25, 499);
        var sub = TrayPopup.Place(side, work, 1.25, 154);
        if (root.X != -790 || root.Y != side.Y || sub.X != root.X || sub.Y != root.Y)
            throw new InvalidOperationException("A shorter submenu jumped above a side taskbar click.");

        // Exercise the standalone window with inert commands, even on runners
        // that lack Explorer. Never toggle the runner's actual proxy or TUN.
        string? command = null;
        var popup = new TrayPopup(error => throw error, id => command = id);
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        AppWindow.Hide();
        try
        {
            bool english = suffix == "-english";
            var model = TraySample(suffix == "-dark" ? "dark" : "light");
            popup.Toggle(new PointInt32(area.X + area.Width, area.Y + area.Height), model);
            var menu = popup.Menu;
            await WaitForViewAsync(() => menu.IsLoaded && menu.ActualWidth > 0 && menu.ActualHeight > 0,
                "Tray panel did not load.");
            menu.UpdateLayout();
            if (AppWindow.IsVisible || !popup.AppWindow.IsVisible || popup.AppWindow.IsShownInSwitchers ||
                Math.Abs(menu.ActualWidth - menu.PreferredWidth) > 2 || Math.Abs(menu.ActualHeight - 529) > 2)
                throw new InvalidOperationException($"Bad tray window: panel={menu.ActualWidth}×{menu.ActualHeight}, " +
                    $"outer={popup.AppWindow.Size}, client={popup.AppWindow.ClientSize}, main={AppWindow.IsVisible}, " +
                    $"popup={popup.AppWindow.IsVisible}, switchers={popup.AppWindow.IsShownInSwitchers}.");
            Button Find(string id) => Descendants<Button>(menu).First(b => AutomationProperties.GetAutomationId(b) == id);
            async Task Click(string id)
            {
                var peer = new ButtonAutomationPeer(Find(id));
                ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
                await Task.Delay(90);
                menu.UpdateLayout();
            }
            if (!Find("system-proxy").IsEnabled || Find("network-quality").IsEnabled)
                throw new InvalidOperationException("Tray controls lost their enabled state.");
            foreach (var id in new[] { "show", "system-proxy", SampleGroupId, "processes", "configuration" })
            {
                var row = (Grid)Find(id).Content;
                bool leading = id == SampleGroupId
                    ? row.Children[0] is Grid { ActualWidth: > 0, Children.Count: 1 } slot &&
                        slot.Children[0] is Grid { Children.Count: 3, Visibility: Visibility.Visible }
                    : row.Children[0] is FontIcon { ActualWidth: > 0 };
                if (!leading ||
                    (id is SampleGroupId or "processes" or "configuration" &&
                        row.Children.Last() is not FontIcon { ActualWidth: > 0 }) ||
                    row.Children.OfType<TextBlock>().Any(t => t.IsTextTrimmed))
                    throw new InvalidOperationException($"Tray command {id} has missing glyphs or clipped text on first paint.");
            }
            await CaptureAsync(Smoke.ScreenshotPath($"tray{suffix}-popup"), menu);
            if (english) return;
            async Task CheckIconsAsync()
            {
                // No remote calls. Swap a real image and corrupt input for the
                // same group, then ensure the label and submenu stay in place.
                var initial = (Grid)Find(SampleGroupId).Content;
                var labelX = initial.Children[1].TransformToVisual(menu).TransformPoint(new(0, 0)).X;
                var svg = "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 24 24'><circle cx='12' cy='12' r='12' fill='#0589eb'/><path d='M5 11L19 5L13 19L11 13Z' fill='white'/></svg>";
                var data = "data:image/svg+xml;base64," + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(svg));
                menu.UpdateModel(TraySample(model.Str("theme"), groupIcon: data), false);
                Grid Row() => (Grid)Find(SampleGroupId).Content;
                Grid Slot() => (Grid)Row().Children[0];
                await WaitForViewAsync(() => Slot().Children[0].Visibility == Visibility.Collapsed &&
                    Slot().Children[1] is Image { Source: not null, Visibility: Visibility.Visible, ActualWidth: > 0 },
                    "The group artwork did not replace the default tray glyph.");
                if (!Row().Children.OfType<TextBlock>().Select(t => t.Text).SequenceEqual([SampleGroup, "Oracle"]))
                    throw new InvalidOperationException("Group artwork changed the tray caption or selected member.");
                if (Math.Abs(Row().Children[1].TransformToVisual(menu).TransformPoint(new(0, 0)).X - labelX) > 1)
                    throw new InvalidOperationException("Group icon shifted its tray label.");
                var fallback = (Grid)Find("group:GLOBAL").Content;
                if (fallback.Children[0] is not Grid { Children.Count: 1 } ||
                    Math.Abs(fallback.Children[1].TransformToVisual(menu).TransformPoint(new(0, 0)).X - labelX) > 1)
                    throw new InvalidOperationException("A neighboring group inherited the wrong icon or label offset.");
                await CaptureAsync(Smoke.ScreenshotPath($"tray-group{suffix}-popup"), menu);
                menu.UpdateModel(TraySample(model.Str("theme"), groupIcon: "data:image/png;base64,invalid"), false);
                await Task.Delay(300);
                if (Slot().Children[0].Visibility != Visibility.Visible || Slot().Children[1].Visibility != Visibility.Collapsed)
                    throw new InvalidOperationException("Invalid group artwork hid the fallback glyph.");
                menu.UpdateModel(model, false);
                menu.UpdateLayout();
            }
            await CheckIconsAsync();
            await Click("outbound-mode:global");
            if (command != "outbound-mode:global") throw new InvalidOperationException("Inline tray mode did not dispatch.");
            await Click("modules");
            await Click("module:sample");
            if (command != "module:sample") throw new InvalidOperationException("Tray toggle did not dispatch.");
            menu.UpdateModel(TraySample(model.Str("theme"), false), false);
            await Task.Delay(90);
            if (!Find("module:sample").IsEnabled || !popup.AppWindow.IsVisible)
                throw new InvalidOperationException("Lost the modules page after a tray update.");
            await CaptureAsync(Smoke.ScreenshotPath($"tray-modules{suffix}-popup"), menu);
            await Click("tray-back");
            await Click(SampleGroupId);
            if (((Grid)Find("tray-back").Content).Children.OfType<TextBlock>().Single().Text != SampleGroup)
                throw new InvalidOperationException("A separator in a group name truncated the tray submenu title.");
            foreach (var name in new[] { "Oracle", "Tokyo · 01" })
            {
                var option = Find(SampleGroupId + "␀" + name);
                if (option.Content is not Grid row || row.Children.FirstOrDefault() is not TextBlock caption ||
                    caption.Text != name || (AutomationProperties.GetItemStatus(option) == L("已选择")) != (name == "Oracle"))
                    throw new InvalidOperationException("Tray choices must start with the label and expose selection through UI Automation.");
            }
            await Click(SampleGroupId + "␀Tokyo · 01");
            if (command != SampleGroupId + "\0Tokyo · 01") throw new InvalidOperationException("Tray lost the group/member separator.");
            popup.Dismiss();
            if (popup.AppWindow.IsVisible) throw new InvalidOperationException("Could not dismiss the tray.");
        }
        finally
        {
            popup.DisposeWindow();
            AppWindow.Show();
            Activate();
        }
    }

    private static JsonElement TraySample(string theme, bool enabled = true, string? groupIcon = null)
    {
        string T(string zh, string en) => Locale.LanguageTag == "en-US" ? en : zh;
        object Item(string id, string label, string kind = "normal", bool check = false,
            bool enabled = true, params object[] children) => new { id, label, kind, @checked = check, enabled, children,
                icon = id == SampleGroupId ? groupIcon : null };
        object line = Item("", "", "separator", enabled: false);
        return JsonSerializer.SerializeToElement(new
        {
            title = "Murge", status = T("运行中", "Running"), accent = "proxy", theme,
            items = new[]
            {
                Item("show", T("显示主窗口", "Show main window")), line,
                Item("system-proxy", T("系统代理", "System proxy"), "checkbox", true), Item("tun", T("TUN 模式", "TUN mode"), "checkbox"),
                Item("copy-terminal-proxy", T("复制终端代理", "Copy terminal proxy command")), line,
                Item("outbound-mode", T("出站模式 · 规则", "Outbound mode · Rule"), "submenu", children: [
                    Item("outbound-mode:rule", T("规则", "Rule"), "radio", true), Item("outbound-mode:global", T("全局", "Global"), "radio"),
                    Item("outbound-mode:direct", T("直连", "Direct"), "radio")]),
                Item(SampleGroupId, SampleGroup + " · Oracle", "submenu", children: [
                    Item(SampleGroupId + "\0Tokyo · 01", "Tokyo · 01", "radio"), Item(SampleGroupId + "\0Oracle", "Oracle", "radio", true)]),
                Item("group:GLOBAL", "GLOBAL · DIRECT", "submenu", children: [Item("group:GLOBAL\0DIRECT", "DIRECT", "radio", true)]), line,
                Item("network-quality", T("网络质量 · 92 ms", "Network quality · 92 ms"), enabled: false),
                Item("processes", T("进程 · 3", "Processes and clients · 1024 connections"), "submenu", children: [Item("process:0", "Example", enabled: false)]), line,
                Item("configuration", T("配置", "Profiles"), "submenu", children: [Item("reload-config", T("重新加载配置", "Reload current profile"))]),
                Item("modules", enabled ? T("模块 · 2/3", "Modules · 2/3 enabled") : T("模块 · 1/3", "Modules · 1/3 enabled"), "submenu", children: [
                    Item("module:sample", "BoxJS", "checkbox", enabled), Item("module:2", "Script Hub", "checkbox", true),
                    Item("module:3", "Example", "checkbox")]),
                Item("open-directory", T("打开目录", "Open folder"), "submenu", children: [Item("open-directory:logs", T("日志", "Log folder"))]),
                Item("check-update", T("检查更新", "Check for updates")), line, Item("quit", T("退出 Murge", "Quit Murge"))
            }
        });
    }
}
