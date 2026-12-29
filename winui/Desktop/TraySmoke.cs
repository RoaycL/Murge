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

        // Exercise the standalone window with inert commands, even on runners
        // that lack Explorer. Never toggle the runner's actual proxy or TUN.
        string? command = null;
        var popup = new TrayPopup(error => throw error, id => command = id);
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        AppWindow.Hide();
        try
        {
            var model = TraySample(suffix.Length == 0 ? "light" : "dark");
            popup.Toggle(new PointInt32(area.X + area.Width, area.Y + area.Height), model);
            var menu = popup.Menu;
            await WaitForViewAsync(() => menu.IsLoaded && menu.ActualWidth > 0 && menu.ActualHeight > 0,
                "Tray panel did not load.");
            menu.UpdateLayout();
            if (AppWindow.IsVisible || !popup.AppWindow.IsVisible || popup.AppWindow.IsShownInSwitchers ||
                Math.Abs(menu.ActualWidth - TrayPanel.PanelWidth) > 2 || Math.Abs(menu.ActualHeight - 499) > 2)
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
            await CaptureAsync(Smoke.ScreenshotPath($"tray{suffix}-popup"), menu);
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
            await Click("group:Example");
            foreach (var name in new[] { "Oracle", "Tokyo" })
            {
                var option = Find("group:Example␀" + name);
                if (option.Content is not Grid row || row.Children.FirstOrDefault() is not TextBlock caption ||
                    caption.Text != name || (AutomationProperties.GetItemStatus(option) == L("已选择")) != (name == "Oracle"))
                    throw new InvalidOperationException("Tray choices must start with the label and expose selection through UI Automation.");
            }
            await Click("group:Example␀Tokyo");
            if (command != "group:Example\0Tokyo") throw new InvalidOperationException("Tray lost the group/member separator.");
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

    private static JsonElement TraySample(string theme, bool enabled = true)
    {
        static object Item(string id, string label, string kind = "normal", bool check = false,
            bool enabled = true, params object[] children) => new { id, label, kind, @checked = check, enabled, children };
        object line = Item("", "", "separator", enabled: false);
        return JsonSerializer.SerializeToElement(new
        {
            title = "Murge", status = "运行中", accent = "proxy", theme,
            items = new[]
            {
                Item("show", "显示主窗口"), line,
                Item("system-proxy", "系统代理", "checkbox", true), Item("tun", "TUN 模式", "checkbox"),
                Item("copy-terminal-proxy", "复制终端代理"), line,
                Item("outbound-mode", "出站模式 · 规则", "submenu", children: [
                    Item("outbound-mode:rule", "规则", "radio", true), Item("outbound-mode:global", "全局", "radio"),
                    Item("outbound-mode:direct", "直连", "radio")]),
                Item("group:Example", "全球选择 · Oracle", "submenu", children: [
                    Item("group:Example\0Tokyo", "Tokyo", "radio"), Item("group:Example\0Oracle", "Oracle", "radio", true)]), line,
                Item("network-quality", "网络质量 · 92 ms", enabled: false),
                Item("processes", "进程 · 3", "submenu", children: [Item("process:0", "Example", enabled: false)]), line,
                Item("configuration", "配置", "submenu", children: [Item("reload-config", "重新加载配置")]),
                Item("modules", enabled ? "模块 · 2/3" : "模块 · 1/3", "submenu", children: [
                    Item("module:sample", "BoxJS", "checkbox", enabled), Item("module:2", "Script Hub", "checkbox", true),
                    Item("module:3", "Example", "checkbox")]),
                Item("open-directory", "打开目录", "submenu", children: [Item("open-directory:logs", "日志")]),
                Item("check-update", "检查更新"), line, Item("quit", "退出 Murge")
            }
        });
    }
}
