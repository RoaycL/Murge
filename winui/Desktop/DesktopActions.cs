using Client.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using System.Runtime.InteropServices;

namespace Client;

public sealed partial class MainWindow
{
    private sealed record Scene(string Label, string Profile, bool Automatic = false);
    private sealed record DesktopActions(Dictionary<string, string> Keys, Dictionary<string, Scene> Scenes);
    private DesktopActions actions = new([], []);
    private string ActionsPath => Path.Combine(Ui.DataDirectory, "desktop-actions.json");
    private bool executingShortcut;
    private int sceneRequest;
    private SceneNetwork? pendingScene;
    private SceneNetwork? lastNetwork;

    private static Dictionary<string, string> Shortcuts() => new()
    {
        ["show"] = L("显示主窗口"), ["system-proxy"] = L("系统代理"), ["tun"] = L("TUN 模式"),
        ["rule"] = L("规则判定"), ["global"] = L("全局代理"), ["direct"] = L("直接连接"),
        ["diagnostics"] = L("网络诊断"), ["connections"] = L("连接"), ["policies"] = L("策略")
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
            RegisterShortcuts(loaded.Keys);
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
        var inputs = new Dictionary<string, (ComboBox Modifiers, TextBox Key)>();
        var error = Label("");
        error.Foreground = LogsPage.Ink("SystemFillColorCriticalBrush");
        error.Visibility = Visibility.Collapsed;
        var body = Stack(Label(L("输入一个英文字母或数字，留空停用。快捷键仅在应用运行时有效。"), true), error);
        foreach (var (id, title) in Shortcuts())
        {
            var saved = actions.Keys.GetValueOrDefault(id) ?? "";
            bool alt = saved.StartsWith("Ctrl+Alt+", StringComparison.Ordinal);
            var modifiers = new ComboBox
            {
                ItemsSource = new[] { "Ctrl + Shift", "Ctrl + Alt" }, SelectedIndex = alt ? 1 : 0,
                Width = Ui.Scale(134)
            };
            var input = new TextBox { MaxLength = 1, Width = 58, Text = alt ? saved["Ctrl+Alt+".Length..] : saved };
            AutomationProperties.SetAutomationId(input, "ShortcutKey-" + id);
            AutomationProperties.SetName(modifiers, title + " · " + L("组合键"));
            AutomationProperties.SetName(input, title);
            inputs.Add(id, (modifiers, input));
            body.Children.Add(Dashboard.Line(Label(title), Row(modifiers, Label("+", true), input), 340));
        }
        var dialog = Dialog(L("全局快捷键"), ScrollContent(body, 500), L("保存"), 490);
        dialog.Apply = () =>
        {
            try
            {
                var keys = inputs.Where(i => i.Value.Key.Text.Trim().Length != 0)
                    .ToDictionary(i => i.Key, i => (i.Value.Modifiers.SelectedIndex == 1 ? "Ctrl+Alt+" : "") +
                        i.Value.Key.Text.Trim().ToUpperInvariant());
                RegisterShortcuts(keys, () => SaveActions(actions with { Keys = keys }));
                return Task.FromResult(true);
            }
            catch (Exception e)
            {
                error.Text = e.Message;
                error.Visibility = Visibility.Visible;
                error.StartBringIntoView();
                return Task.FromResult(false);
            }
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

    // The low byte is the virtual key. One-letter preferences from earlier
    // builds keep their Ctrl+Shift binding and original registration ID.
    private const int CtrlShift = 0x5300;
    private const int CtrlAlt = 0x5400;
    private static string Chord(int id) =>
        ((id & 0xff00) == CtrlAlt ? "Ctrl + Alt + " : "Ctrl + Shift + ") + (char)(id & 0xff);

    internal static Dictionary<int, string> ShortcutMap(Dictionary<string, string> keys)
    {
        var result = new Dictionary<int, string>();
        var valid = Shortcuts();
        foreach (var (command, saved) in keys)
        {
            bool alt = saved?.StartsWith("Ctrl+Alt+", StringComparison.Ordinal) == true;
            var key = alt ? saved!["Ctrl+Alt+".Length..] : saved;
            if (!valid.ContainsKey(command) || key is not { Length: 1 } || !char.IsAsciiLetterOrDigit(key[0]))
                throw new InvalidOperationException(L("快捷键只能使用英文字母或数字。"));
            var id = (alt ? CtrlAlt : CtrlShift) + char.ToUpperInvariant(key[0]);
            if (!result.TryAdd(id, command))
                throw new InvalidOperationException(LF($"快捷键 {Chord(id)} 重复。"));
        }
        return result;
    }

    private void RegisterShortcuts(Dictionary<string, string> keys, Action? persist = null)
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
        // A startup conflict must not disable unrelated saved shortcuts.
        // Edits still commit only when every new chord and the disk write succeed.
        List<int> added = [];
        List<int> conflicts = [];
        try
        {
            foreach (int id in next.Keys.Except(registered.Keys))
            {
                // MOD_NOREPEAT | CONTROL | (ALT or SHIFT)
                uint modifiers = (id & 0xff00) == CtrlAlt ? 0x4003u : 0x4006u;
                if (RegisterHotKey(shortcutWindow, id, modifiers, (uint)(id & 0xff)))
                    added.Add(id);
                else if (persist == null)
                    conflicts.Add(id);
                else
                    throw new InvalidOperationException(LF($"无法注册 {Chord(id)}，请检查快捷键冲突。"));
            }
            persist?.Invoke();
        }
        catch
        {
            foreach (int id in added) UnregisterHotKey(shortcutWindow, id);
            throw;
        }
        foreach (int id in registered.Keys.Except(next.Keys)) UnregisterHotKey(shortcutWindow, id);
        foreach (int id in conflicts) next.Remove(id);
        registered = next;
        if (conflicts.Count > 0)
            throw new InvalidOperationException(LF($"无法注册 {string.Join(", ", conflicts.Select(Chord))}，请检查快捷键冲突。"));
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
        if (_closed || _closing) return;
        if (command == "show") { Reveal(); return; }
        if (executingShortcut) return;
        executingShortcut = true;
        try
        {
            if (HasEdits || ActiveDialog != null) throw new InvalidOperationException(L("请先完成当前编辑或关闭对话框。"));
            if (command is "diagnostics" or "connections" or "policies")
            {
                Reveal();
                if (command == "diagnostics") await NetworkHealth.ShowAsync();
                else Navigate(command);
                return;
            }
            if (command is "system-proxy" or "tun") await Call("winui:tray-activate", command);
            else if ((await Call("mihomo:get-config")).Str("mode") != command)
                await Call("mihomo:patch-config", new { mode = command });
            Activity.Reset();
            if (_page is not NativePage { AutoRefresh: false }) await RefreshAsync();
        }
        catch (Exception error) { if (!_closed) { Reveal(); Report(error, L("快捷键操作失败")); } }
        finally { executingShortcut = false; }
    }

    // A remembered network name can only suggest a profile. Background activation
    // requires a separate, explicitly saved access point or router binding.
    private sealed record SceneNetwork(string Key, string? Binding, long Revision)
    {
        public string Id => Binding ?? Key;
        public bool Offline => Key.Length == 0;

        // Retain the legacy network-wide prompt until automatic switching is explicitly enabled.
        public string SaveId(string current, bool automatic) => automatic ? Id : current;

        // A router entry aging out of the local OS cache is not a disconnect.
        public bool AlreadyHandled(SceneNetwork? last) =>
            last != null && last.Key == Key && (Binding == null || Binding == last.Binding);

        public (string Id, Scene? Match) Resolve(Dictionary<string, Scene> entries)
        {
            if (Binding != null && entries.TryGetValue(Binding, out var known)) return (Binding, known);
            // Before automatic switching, entries used only the adapter/gateway/SSID hash.
            return entries.GetValueOrDefault(Key) is { Automatic: false } legacy
                ? (Key, legacy) : (Id, null);
        }
    }

    private static async Task<SceneNetwork?> CurrentSceneNetwork(bool includeOffline = false)
    {
        var network = await Call("network:identity", "scene");
        var key = network.Str("key");
        var binding = network.Str("binding");
        var revision = network.Int("revision", -1);
        if (includeOffline && network.Bool("offline")) return new("", null, revision);
        return key.Length == 64 && revision >= 0
            ? new(key, binding.Length == 64 ? binding : null, revision) : null;
    }

    internal async Task EditScenes()
    {
        var network = await CurrentSceneNetwork();
        var profiles = (await Call("profiles:list")).Rows().ToArray();
        await SceneEditor(network, profiles, new(actions.Scenes)).ShowAsync();
    }

    private AppDialog SceneEditor(SceneNetwork? network, JsonElement[] profiles, Dictionary<string, Scene> scenes)
    {
        var (current, saved) = network?.Resolve(scenes) ?? ("", null);
        var rows = Stack();
        var error = Label("");
        error.Foreground = LogsPage.Ink("SystemFillColorCriticalBrush");
        error.Visibility = Visibility.Collapsed;
        var name = new TextBox { Header = L("场景名称"), MaxLength = 40, Text = saved?.Label ?? "" };
        var profile = new ComboBox { Header = L("配置"), HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var p in profiles)
        {
            profile.Items.Add(p.Str("name"));
            if (saved?.Profile == p.Str("id")) profile.SelectedIndex = profile.Items.Count - 1;
        }
        var automatic = GeneralPage.Switch(saved?.Automatic == true);
        automatic.IsEnabled = network?.Binding != null;

        void Display()
        {
            rows.Children.Clear();
            rows.Visibility = scenes.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (scenes.Count == 0) return;
            var items = new List<Border>();
            foreach (var (id, scene) in scenes)
            {
                var target = profiles.FirstOrDefault(p => p.Str("id") == scene.Profile);
                var title = scene.Label + (id == current ? L("（当前网络）") : "");
                var mode = scene.Automatic ? L("自动切换") : L("切换前确认");
                var remove = ActionButton(L("移除"), () =>
                {
                    scenes.Remove(id);
                    if (id == current) { name.Text = ""; profile.SelectedIndex = -1; automatic.IsOn = false; }
                    Display();
                    return Task.CompletedTask;
                });
                var row = GeneralPage.Setting(title, remove, target.Str("name", L("配置已移除")) + " · " + mode);
                AutomationProperties.SetName(remove, L("移除") + " " + title);
                items.Add(row);
            }
            rows.Children.Add(GeneralPage.PreferencesList(L("已绑定的网络"), items.ToArray()));
        }
        Display();
        UIElement editor = network == null ? Label(L("无法识别当前网络，请检查连接或 Wi-Fi 名称读取权限。"), true)
            : Stack(Dashboard.Heading(L("绑定当前网络"), true), name, profile,
                GeneralPage.Setting(L("自动切换"), automatic, automatic.IsEnabled
                    ? L("连接此网络或启动应用时自动切换配置，托盘运行时也会生效。现有连接可能中断。")
                    : L("无法确认接入点或网关，切换前需要确认。")));
        var dialog = Dialog(L("网络场景"), ScrollContent(Stack(
            Label(L("默认在切换前询问。场景仅保存在本机。"), true), editor, error, rows), 480), L("保存"), 480);

        bool Fail(string message)
        {
            error.Text = message;
            error.Visibility = Visibility.Visible;
            error.StartBringIntoView();
            return false;
        }
        dialog.Apply = async () =>
        {
            if (network != null && (name.Text.Trim().Length != 0 || profile.SelectedIndex >= 0 || automatic.IsOn))
            {
                if (name.Text.Trim().Length == 0 || profile.SelectedIndex < 0)
                    return Fail(L("请填写场景名称并选择配置。"));
                if (await CurrentSceneNetwork() != network || (automatic.IsOn && network.Binding == null))
                    return Fail(L("网络已改变，请重新打开场景设置。"));
                scenes.Remove(current);
                scenes[network.SaveId(current, automatic.IsOn)] = new Scene(name.Text.Trim(), profiles[profile.SelectedIndex].Str("id"), automatic.IsOn);
            }
            SaveActions(actions with { Scenes = scenes });
            ++sceneRequest;
            pendingScene = null;
            lastNetwork = network;
            return true;
        };
        return dialog;
    }

    internal void ResumePendingScene()
    {
        if (pendingScene is not { } prior || HasEdits || ActiveDialog != null || _closed || _closing) return;
        pendingScene = null;
        _ = SuggestScene(sceneRequest, prior);
    }

    private void ScheduleScene()
    {
        if (actions.Scenes.Count == 0 || _closed || _closing) return;
        pendingScene = null;
        _ = SuggestScene(++sceneRequest);
    }

    private async Task SuggestScene(int request, SceneNetwork? pending = null)
    {
        bool Current() => request == sceneRequest && !_closed && !_closing;
        try
        {
            // Capture the original profile revision before settling, including at
            // startup. A manual choice during the wait or while hidden wins.
            var initial = pending ?? await CurrentSceneNetwork(includeOffline: true);
            if (!Current() || initial == null) return;
            if (pending == null) await Task.Delay(1500);
            if (!Current()) return;
            var network = await CurrentSceneNetwork(includeOffline: true);
            if (!Current() || network == null || initial.Id != network.Id) return;
            if (network.Offline)
            {
                lastNetwork = null;
                return;
            }
            if (network.AlreadyHandled(lastNetwork)) return;
            var (entry, scene) = network.Resolve(actions.Scenes);
            // Legacy confirmation-only entries still represent the whole named
            // network and should not prompt again when a router ID reappears.
            if (scene != null && entry == network.Key && lastNetwork?.Key == network.Key) return;
            if (scene == null || initial.Revision != network.Revision)
            {
                lastNetwork = network;
                return;
            }
            bool Defer()
            {
                if (!Current()) return true;
                if (!HasEdits && ActiveDialog == null && (scene.Automatic || IsPresenting)) return false;
                pendingScene = network;
                return true;
            }
            if (Defer()) return;
            var profiles = (await Call("profiles:list")).Rows().ToArray();
            if (Defer()) return;
            var profile = profiles.FirstOrDefault(p => p.Str("id") == scene.Profile);
            lastNetwork = network;
            if (profile.ValueKind != JsonValueKind.Object) throw new InvalidOperationException(L("配置已移除"));
            if (profile.Bool("active")) return;
            if (!scene.Automatic)
            {
                var target = profile.Str("name");
                if (!await Confirm(L("网络场景"), LF($"已连接到「{scene.Label}」。切换到配置「{target}」？现有连接可能中断。"))) return;
                if (_closed || _closing) return;
                if (!Current() || HasEdits || ActiveDialog != null || !IsPresenting)
                {
                    Report(new InvalidOperationException(L("当前网络或配置已改变，已取消切换。")), L("无法应用网络场景"));
                    return;
                }
            }
            await Call("profiles:activate", scene.Profile, new
            {
                key = network.Key, binding = network.Binding, revision = network.Revision, automatic = scene.Automatic
            });
            Activity.Reset();
            if (IsPresenting && !HasEdits && ActiveDialog == null) await RefreshAsync();
        }
        catch (Exception error)
        {
            if (!Current()) return;
            pendingScene = null;
            Report(error, L("无法应用网络场景"));
        }
    }

    private static void CheckSceneBindings()
    {
        var legacy = JsonSerializer.Deserialize<Scene>("""{"Label":"Home","Profile":"work"}""")!;
        var network = new SceneNetwork("same-name", "ap-one", 4);
        var entries = new Dictionary<string, Scene> { [network.Key] = legacy };
        var (current, match) = network.Resolve(entries);
        if (legacy.Automatic || match != legacy || network.SaveId(current, false) != network.Key ||
            network.SaveId(current, true) != network.Binding)
            throw new InvalidOperationException("Previous network scenes must require confirmation.");
        if (!(network with { Binding = null }).AlreadyHandled(network) ||
            !(network with { Revision = 5 }).AlreadyHandled(network) ||
            (network with { Binding = "ap-two" }).AlreadyHandled(network) || network.AlreadyHandled(null))
            throw new InvalidOperationException("A temporary router miss or manual choice must not repeat a network scene.");
        entries.Clear();
        var automatic = legacy with { Automatic = true };
        entries[network.Id] = automatic;
        entries[network.Key] = automatic;
        if (network.Resolve(entries).Match != automatic ||
            (network with { Binding = "ap-two" }).Resolve(entries).Match != null ||
            (network with { Binding = null }).Resolve(entries).Match != null)
            throw new InvalidOperationException("A different access point matched an automatic scene.");
    }

    private async Task CheckSceneDialogAsync(Func<Task> capture)
    {
        if (!Smoke.Enabled) throw new InvalidOperationException();
        var network = new SceneNetwork("network", "ap", 1);
        var profiles = new[] { JsonSerializer.SerializeToElement(new { id = "work", name = "Work" }) };
        var editor = SceneEditor(network, profiles, new() { ["ap"] = new Scene("Office", "work", true) });
        var open = editor.ShowAsync();
        try
        {
            await WaitForViewAsync(() => editor.Accept is { IsLoaded: true, ActualWidth: > 0 }, "Scene editor did not open.");
            var toggle = Descendants<ToggleSwitch>(editor).Single();
            if (!toggle.IsOn || !toggle.IsEnabled || Descendants<ComboBox>(editor).Single().SelectedIndex != 0)
                throw new InvalidOperationException("Unexpected initial scene settings.");
            toggle.IsOn = false;
            toggle.IsOn = true;
            editor.UpdateLayout();
            CheckButtonRows(editor, "scene editor");
            await capture();
        }
        finally { editor.Hide(); }
        await open;
    }
}
