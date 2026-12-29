using Client.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using System.Runtime.InteropServices;

namespace Client;

public sealed partial class MainWindow
{
    // Machine-local only. A network key is a hint for a confirmation, never a trust decision.
    private sealed record Scene(string Label, string Profile);
    private sealed record DesktopActions(Dictionary<string, string> Keys, Dictionary<string, Scene> Scenes);
    private DesktopActions actions = new([], []);
    private string ActionsPath => Path.Combine(Ui.DataDirectory, "desktop-actions.json");
    private bool executingShortcut;
    private int sceneRequest;
    private bool pendingScene;
    private string? lastNetwork;

    private static Dictionary<string, string> Shortcuts() => new()
    {
        ["show"] = L("显示主窗口"), ["system-proxy"] = L("系统代理"), ["tun"] = L("TUN 模式"),
        ["rule"] = L("规则判定"), ["global"] = L("全局代理"), ["direct"] = L("直接连接")
    };

    private void StartActions()
    {
        try
        {
            if (!File.Exists(ActionsPath)) return;
            var file = new FileInfo(ActionsPath);
            var loaded = file.Length <= 256 * 1024
                ? JsonSerializer.Deserialize<DesktopActions>(File.ReadAllText(file.FullName)) : null;
            if (loaded is not { Keys: not null, Scenes: not null } ||
                loaded.Scenes.Any(p => p.Key.Length != 64 || p.Value is not { Profile.Length: > 0, Label.Length: > 0 }))
                throw new InvalidDataException(L("本机快捷设置无效，请重新保存。"));
            actions = loaded;
            ScheduleScene();
            RegisterShortcuts(loaded.Keys, () => { });
        }
        catch (Exception error) { Report(error, L("无法加载本机快捷设置")); }
    }

    private void SaveActions(DesktopActions next)
    {
        Directory.CreateDirectory(Ui.DataDirectory);
        var pending = ActionsPath + ".tmp";
        try
        {
            File.WriteAllText(pending, JsonSerializer.Serialize(next));
            if (new FileInfo(pending).Length > 256 * 1024) throw new InvalidDataException(L("请先移除不用的网络场景。"));
            File.Move(pending, ActionsPath, true);
            actions = next;
        }
        finally { File.Delete(pending); }
    }

    internal Task EditShortcuts()
    {
        var inputs = new Dictionary<string, TextBox>();
        var error = Label("");
        var body = Stack(Label(L("输入一个英文字母或数字，留空停用。快捷键仅在应用运行时有效。"), true));
        foreach (var (id, title) in Shortcuts())
        {
            var input = new TextBox { MaxLength = 1, Width = 64, Text = actions.Keys.GetValueOrDefault(id, "") };
            AutomationProperties.SetName(input, title + " Ctrl + Shift");
            inputs.Add(id, input);
            body.Children.Add(Dashboard.Line(Label(title), Row(Label("Ctrl + Shift +", true), input), 320));
        }
        body.Children.Add(error);
        var dialog = Dialog(L("全局快捷键"), ScrollContent(body, 450), L("保存"), 460);
        dialog.Apply = () =>
        {
            try
            {
                var keys = inputs.Where(i => i.Value.Text.Trim().Length != 0)
                    .ToDictionary(i => i.Key, i => i.Value.Text.Trim().ToUpperInvariant());
                RegisterShortcuts(keys, () => SaveActions(actions with { Keys = keys }));
                return Task.FromResult(true);
            }
            catch (Exception e) { error.Text = e.Message; return Task.FromResult(false); }
        };
        return dialog.ShowAsync();
    }

    private delegate nint SubclassProc(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint data);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(nint window, SubclassProc callback, nuint id, nuint data);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(nint window, SubclassProc callback, nuint id);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint window, uint message, nuint wParam, nint lParam);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(nint window, int id);
    private SubclassProc? shortcutHandler;
    private nint shortcutWindow;
    private Dictionary<int, string> registered = [];

    internal static Dictionary<int, string> ShortcutMap(Dictionary<string, string> keys)
    {
        var result = new Dictionary<int, string>();
        var valid = Shortcuts();
        foreach (var (command, key) in keys)
        {
            if (!valid.ContainsKey(command) || key is not { Length: 1 } || !char.IsAsciiLetterOrDigit(key[0]))
                throw new InvalidOperationException(L("快捷键只能使用英文字母或数字。"));
            if (!result.TryAdd(0x5300 + char.ToUpperInvariant(key[0]), command))
                throw new InvalidOperationException(LF($"快捷键 Ctrl + Shift + {key} 重复。"));
        }
        return result;
    }

    private void RegisterShortcuts(Dictionary<string, string> keys, Action persist)
    {
        var next = ShortcutMap(keys);
        if (next.Count > 0 && shortcutHandler == null)
        {
            shortcutWindow = WinRT.Interop.WindowNative.GetWindowHandle(this);
            SubclassProc callback = OnShortcut;
            if (!SetWindowSubclass(shortcutWindow, callback, 0x5300, 0))
                throw new InvalidOperationException(L("无法监听全局快捷键。"));
            shortcutHandler = callback;
        }
        // Keep the old registrations alive until every new chord and the disk write succeed.
        List<int> added = [];
        try
        {
            foreach (int id in next.Keys.Except(registered.Keys))
            {
                var key = (char)(id - 0x5300);
                if (!RegisterHotKey(shortcutWindow, id, 0x4006, key)) // MOD_NOREPEAT | CONTROL | SHIFT
                    throw new InvalidOperationException(LF($"无法注册 Ctrl + Shift + {key}，请检查快捷键冲突。"));
                added.Add(id);
            }
            persist();
        }
        catch
        {
            foreach (int id in added) UnregisterHotKey(shortcutWindow, id);
            throw;
        }
        foreach (int id in registered.Keys.Except(next.Keys)) UnregisterHotKey(shortcutWindow, id);
        registered = next;
    }

    private void StopShortcuts()
    {
        if (shortcutHandler == null) return;
        foreach (var key in registered.Keys) UnregisterHotKey(shortcutWindow, key);
        registered.Clear();
        if (RemoveWindowSubclass(shortcutWindow, shortcutHandler, 0x5300)) shortcutHandler = null;
    }

    private nint OnShortcut(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        if (message != 0x0312 || !registered.TryGetValue((int)wParam, out var command))
            return DefSubclassProc(window, message, wParam, lParam);
        if (!_closed) DispatcherQueue.TryEnqueue(() => _ = RunShortcut(command));
        return 0;
    }

    private async Task RunShortcut(string command)
    {
        if (_closed || _closing || executingShortcut) return;
        executingShortcut = true;
        try
        {
            if (command == "show") { Reveal(); return; }
            if (HasEdits || ActiveDialog != null) throw new InvalidOperationException(L("请先完成当前编辑或关闭对话框。"));
            if (command is "system-proxy" or "tun") await Call("winui:tray-activate", command);
            else if ((await Call("mihomo:get-config")).Str("mode") != command)
                await Call("mihomo:patch-config", new { mode = command });
            Activity.Reset();
            if (_page is not NativePage { AutoRefresh: false }) await RefreshAsync();
        }
        catch (Exception error) { if (!_closed) { Reveal(); Report(error, L("快捷键操作失败")); } }
        finally { executingShortcut = false; }
    }

    private static async Task<string?> NetworkKey() =>
        (await Call("network:identity")) is { ValueKind: JsonValueKind.String } key ? key.GetString() : null;

    internal async Task EditScenes()
    {
        var key = await NetworkKey();
        var profiles = (await Call("profiles:list")).Rows().ToArray();
        var scenes = new Dictionary<string, Scene>(actions.Scenes);
        var rows = Stack();
        var error = Label("");
        var name = new TextBox { Header = L("场景名称"), MaxLength = 40, Text = key == null ? "" : scenes.GetValueOrDefault(key)?.Label ?? "" };
        var profile = new ComboBox { Header = L("配置"), HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var p in profiles)
        {
            profile.Items.Add(p.Str("name"));
            if (key != null && scenes.GetValueOrDefault(key)?.Profile == p.Str("id"))
                profile.SelectedIndex = profile.Items.Count - 1;
        }
        void Display()
        {
            rows.Children.Clear();
            foreach (var (id, scene) in scenes)
            {
                var target = profiles.FirstOrDefault(p => p.Str("id") == scene.Profile);
                var title = scene.Label + (id == key ? L("（当前网络）") : "");
                rows.Children.Add(Dashboard.Line(Stack(Label(title), Label(target.Str("name", L("配置已移除")), true)),
                    ActionButton(L("移除"), () =>
                    {
                        scenes.Remove(id);
                        if (id == key) { name.Text = ""; profile.SelectedIndex = -1; }
                        Display();
                        return Task.CompletedTask;
                    })));
            }
        }
        Display();
        UIElement editor = key == null ? Label(L("无法识别当前网络，请检查连接或 Wi-Fi 名称读取权限。"), true)
            : Stack(Label(L("绑定当前网络"), true), name, profile);
        var dialog = Dialog(L("网络场景"), ScrollContent(Stack(
            Label(L("连接到已绑定的网络时提示切换配置，经确认后生效。场景仅保存在本机。"), true),
            rows, editor, error), 480), L("保存"), 480);
        dialog.Apply = async () =>
        {
            if (key != null && (name.Text.Trim().Length != 0 || profile.SelectedIndex >= 0))
            {
                if (name.Text.Trim().Length == 0 || profile.SelectedIndex < 0)
                { error.Text = L("请填写场景名称并选择配置。"); return false; }
                if (await NetworkKey() != key) { error.Text = L("网络已改变，请重新打开场景设置。"); return false; }
                scenes[key] = new Scene(name.Text.Trim(), profiles[profile.SelectedIndex].Str("id"));
            }
            SaveActions(actions with { Scenes = scenes });
            ++sceneRequest;
            pendingScene = false;
            lastNetwork = key;
            return true;
        };
        await dialog.ShowAsync();
    }

    internal void ResumePendingScene()
    {
        if (pendingScene && IsPresenting && !HasEdits && ActiveDialog == null) ScheduleScene();
    }

    private void ScheduleScene()
    {
        if (actions.Scenes.Count == 0 || _closed || _closing) return;
        pendingScene = true;
        if (IsPresenting) _ = SuggestScene(++sceneRequest);
    }

    private async Task SuggestScene(int request)
    {
        try
        {
            await Task.Delay(1500);
            if (!Ready()) return;
            var key = await NetworkKey();
            if (!Ready()) return;
            if (key == null || lastNetwork == key) { pendingScene = false; return; }
            if (!actions.Scenes.TryGetValue(key, out var scene))
            {
                pendingScene = false;
                lastNetwork = key;
                return;
            }
            var profiles = (await Call("profiles:list")).Rows().ToArray();
            var profile = profiles.FirstOrDefault(p => p.Str("id") == scene.Profile);
            if (!Ready()) return;
            pendingScene = false;
            lastNetwork = key;
            if (profile.Bool("active") || profile.ValueKind != JsonValueKind.Object) return;
            var active = profiles.FirstOrDefault(p => p.Bool("active")).Str("id");
            var target = profile.Str("name");
            if (!await Confirm(L("网络场景"), LF($"已连接到「{scene.Label}」。切换到配置「{target}」？现有连接可能中断。"))) return;
            if (!Ready() || await NetworkKey() != key || !Ready())
                throw new InvalidOperationException(L("当前网络或配置已改变，已取消切换。"));
            var current = (await Call("profiles:list")).Rows().FirstOrDefault(p => p.Bool("active")).Str("id");
            if (!Ready() || current != active)
                throw new InvalidOperationException(L("当前网络或配置已改变，已取消切换。"));
            await Call("profiles:activate", scene.Profile);
            Activity.Reset();
            if (!HasEdits && ActiveDialog == null) await RefreshAsync();
        }
        catch (Exception error) { if (!_closed) Report(error, L("无法应用网络场景")); }

        bool Ready() => request == sceneRequest && IsPresenting && !_closing && !HasEdits && ActiveDialog == null;
    }
}
