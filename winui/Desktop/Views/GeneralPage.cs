using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Client.Views;

internal sealed partial class GeneralPage : EditorPage
{
    private bool backingUp;
    private EditGroup? _webDavChanges;
    private const string Extension = ".murge-backup";

    protected override async Task LoadAsync(CancellationToken token)
    {
        if (backingUp) return;
        var settings = await Call("app-settings:get");
        var startup = await Call("startup:get-status");
        token.ThrowIfCancellationRequested();
        if (backingUp) return;
        ResetEditors();
        _webDavChanges = null;
        Body.Children.Add(Preferences(settings, startup));
        Body.Children.Add(SwitchPreferences.Build(settings));
        Body.Children.Add(Card(L("本机快捷设置"), ActionRow(
            ActionButton(L("全局快捷键"), Ui.Window.EditShortcuts),
            ActionButton(L("网络场景"), Ui.Window.EditScenes),
            ActionButton(L("网页导入"), SubscriptionLinks.EditAsync))));
        Body.Children.Add(Card(L("打开目录"), ActionRow(
            ActionButton(L("应用目录"), () => Call("app:open-directory", "application")),
            ActionButton(L("工作目录"), () => Call("app:open-directory", "working")),
            ActionButton(L("内核目录"), () => Call("app:open-directory", "kernel")),
            ActionButton(L("日志目录"), () => Call("app:open-directory", "logs")))));
        Body.Children.Add(LocalBackup());
        var webdav = await Call("backup:webdav-settings");
        token.ThrowIfCancellationRequested();
        if (webdav.ValueKind == JsonValueKind.Object) Body.Children.Add(WebDav(webdav));
        else Body.Children.Add(Label(L("当前环境不支持 WebDAV 备份。"), true));
    }

    internal static ToggleSwitch Switch(bool enabled) => new()
    {
        IsOn = enabled, OnContent = "", OffContent = "",
        HorizontalAlignment = HorizontalAlignment.Right
    };

    internal static Border Setting(string title, Control control, string hint = "")
    {
        AutomationProperties.SetName(control, title);
        var text = new StackPanel { Spacing = 4 };
        text.Children.Add(new TextBlock
        {
            Text = title, Style = StyleFor("BodyStrongTextBlockStyle"), FontSize = Ui.Scale(13), TextWrapping = TextWrapping.Wrap
        });
        if (hint.Length > 0)
        {
            text.Children.Add(new TextBlock { Text = hint, Style = StyleFor("ColumnLabel"), TextWrapping = TextWrapping.Wrap });
            AutomationProperties.SetHelpText(control, hint);
        }
        return new Border
        {
            MinHeight = 65, Padding = new Thickness(14, 10, 14, 10),
            Child = Dashboard.Line(text, control)
        };
    }

    internal static StackPanel PreferencesList(string title, params Border[] rows)
    {
        var list = new StackPanel();
        foreach (var row in rows)
        {
            row.BorderBrush = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"];
            if (list.Children.Count > 0) row.BorderThickness = new Thickness(0, 1, 0, 0);
            list.Children.Add(row);
        }
        return Stack(Dashboard.Heading(title, true), new Border
        {
            Style = StyleFor("PanelCard"), Padding = new Thickness(0), CornerRadius = new CornerRadius(10), Child = list
        });
    }

    private StackPanel Preferences(JsonElement settings, JsonElement startup)
    {
        var status = Label("", true);
        var launch = Switch(startup.Bool("enabled"));
        void DisplayStartup()
        {
            launch.IsOn = startup.Bool("enabled");
            launch.IsEnabled = startup.Bool("supported");
            status.Text = startup.Str("errorMessage", launch.IsEnabled ? "" : L("当前环境不支持登录时启动。"));
            status.Visibility = status.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        DisplayStartup();
        launch.Toggled += async (_, _) =>
        {
            var enabled = launch.IsOn;
            if (!launch.IsEnabled || enabled == startup.Bool("enabled")) return;
            launch.IsEnabled = false;
            try
            {
                startup = await Call("startup:set-enabled", enabled);
                if (startup.Str("phase") == "error" || startup.Bool("enabled") != enabled)
                    throw new InvalidOperationException(startup.Str("errorMessage", L("登录启动设置未生效。")));
            }
            catch (Exception error) { Ui.Window.Report(error, L("设置登录启动失败")); }
            finally { DisplayStartup(); }
        };
        var silent = Switch(settings.Bool("silentLaunch"));
        var tray = Switch(settings.Bool("closeToTray"));
        var guard = Switch(settings.Bool("proxyGuard"));
        var update = Switch(settings.Bool("autoCheckUpdate"));
        string[] languages = ["system", "zh-CN", "en"];
        var language = new ComboBox
        {
            ItemsSource = new[] { L("跟随系统"), "简体中文", "English" },
            SelectedIndex = Math.Max(0, Array.IndexOf(languages, settings.Str("language"))), MinWidth = 150
        };
        var scope = new ComboBox
        {
            ItemsSource = new[] { L("跟随策略组"), L("始终使用全局地址") }, MinWidth = 150,
            SelectedIndex = settings.Str("delayTestUrlScope") == "global" ? 1 : 0
        };
        var url = new TextBox
        {
            Header = L("全局测速地址"), PlaceholderText = L("留空使用内置地址"), Text = settings.Str("delayTestUrl"),
            IsSpellCheckEnabled = false, IsTextPredictionEnabled = false
        };
        var editor = new TextBox
        {
            Header = L("应用程序路径"), Text = settings.Str("profileEditor"), PlaceholderText = L("使用系统默认应用"),
            IsReadOnly = true, TextWrapping = TextWrapping.Wrap
        };
        (string Id, string Title)[] sections =
        [
            ("copy-terminal-proxy", L("复制终端代理命令")), ("outbound-mode", L("出站模式")), ("groups", L("策略组")),
            ("network-quality", L("网络质量")), ("processes", L("进程与客户端")), ("configuration", L("配置")),
            ("modules", L("模块")), ("open-directory", L("打开目录")), ("check-update", L("检查更新"))
        ];
        var hidden = settings.Get("trayHiddenSections").Rows().Select(x => x.GetString()).ToHashSet();
        var entries = sections.Select(s => Switch(!hidden.Contains(s.Id))).ToArray();
        var changes = Track();
        changes.Watch(() => (silent.IsOn, tray.IsOn, guard.IsOn, update.IsOn, language.SelectedIndex,
            scope.SelectedIndex, url.Text, editor.Text));
        foreach (var item in entries) changes.Watch(() => item.IsOn);
        var save = ActionButton(L("保存偏好设置"), async () =>
        {
            var address = url.Text.Trim();
            if (address.Length > 0 && (!Uri.TryCreate(address, UriKind.Absolute, out var uri)
                || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0))
                throw new ArgumentException(L("请输入不含凭据的 HTTP 或 HTTPS 测速地址，或留空。"));
            var patch = new
            {
                silentLaunch = silent.IsOn,
                closeToTray = tray.IsOn,
                proxyGuard = guard.IsOn,
                autoCheckUpdate = update.IsOn,
                language = languages[language.SelectedIndex],
                delayTestUrlScope = scope.SelectedIndex == 1 ? "global" : "group",
                delayTestUrl = address, profileEditor = editor.Text,
                trayHiddenSections = sections.Where((_, i) => !entries[i].IsOn).Select(s => s.Id).ToArray()
            };
            if (patch.language != settings.Str("language", "system") && _webDavChanges?.Changed == true &&
                !await Confirm(L("切换语言"), L("切换语言会重新加载本页，放弃未保存的 WebDAV 设置吗？"))) return;
            var saved = changes.Checkpoint();
            var applied = await Call("app-settings:set", patch);
            foreach (var field in JsonSerializer.SerializeToElement(patch).EnumerateObject())
                if (!JsonElement.DeepEquals(applied.Get(field.Name), field.Value))
                    throw new InvalidOperationException(LF($"设置项 {field.Name} 与保存结果不一致，请刷新后核对。"));
            saved();
            settings = applied;
            await Ui.Window.ChangeLanguageAsync(applied.Str("language", "system"));
            await Notice(L("偏好设置已保存"), L("开机启动行为将在下次登录时生效。"));
        }, true);
        var startupGroup = PreferencesList(L("启动"),
            Setting(L("登录 Windows 时启动"), launch, L("此开关立即生效。其他偏好请按 Ctrl+S 或点击下方的“保存偏好设置”。")),
            Setting(L("静默启动"), silent, L("开启后登录 Windows 时只在托盘运行，不弹出主窗口。关闭则自动打开主窗口。手动启动应用总会显示。")),
            Setting(L("关闭窗口时最小化到托盘"), tray));
        startupGroup.Children.Add(status);
        var trayGroup = PreferencesList(L("托盘菜单"), sections.Select((s, i) => Setting(s.Title, entries[i])).ToArray());
        trayGroup.Children.Add(new TextBlock
        {
            Text = L("选择托盘右键菜单里显示哪些内容。显示主窗口、系统代理、TUN 模式和退出始终显示。"),
            Style = StyleFor("ColumnLabel"), TextWrapping = TextWrapping.Wrap
        });
        var delay = PreferencesList(L("延迟测试"), Setting(L("测试地址来源"), scope),
            new Border { Padding = new Thickness(14, 10, 14, 14), Child = url });
        var preferences = Stack(
            PreferencesList(L("语言"), Setting(L("界面、托盘和通知语言"), language)),
            startupGroup, trayGroup,
            Card(L("配置文件"), Label(L("配置页「外部编辑」使用的程序。未选择时用系统默认应用打开 .yaml 文件。"), true),
                editor, ActionRow(ActionButton(L("选择编辑器"), async () =>
                {
                    var path = await Call("profiles:pick-editor");
                    if (path.ValueKind == JsonValueKind.String) editor.Text = path.GetString()!;
                }), ActionButton(L("使用系统默认"), () => { editor.Text = ""; return Task.CompletedTask; }))),
            PreferencesList(L("更新"), Setting(L("自动检查更新"), update)),
            PreferencesList(L("系统代理"), Setting(L("守护系统代理"), guard)),
            delay, ActionRow(save));
        preferences.Spacing = 24;
        save.KeyboardAccelerators.Add(new KeyboardAccelerator
        {
            ScopeOwner = preferences, Key = VirtualKey.S, Modifiers = VirtualKeyModifiers.Control
        });
        return preferences;
    }

    private Button BackupAction(string title, Func<Task> action, bool primary = false) =>
        ActionButton(title, async () =>
        {
            if (backingUp) throw new InvalidOperationException(L("另一个备份操作仍在进行，请稍候。"));
            backingUp = true;
            try { await action(); }
            finally { backingUp = false; }
        }, primary);

    private Border LocalBackup()
    {
        var pass = new PasswordBox { Header = L("加密口令"), PlaceholderText = L("8 至 256 个字符"), Width = 210, MaxLength = 256 };
        var verify = new PasswordBox { Header = L("再次输入口令"), Width = 210, MaxLength = 256 };
        var restore = new PasswordBox { Header = L("备份文件口令"), Width = 210, MaxLength = 256, HorizontalAlignment = HorizontalAlignment.Left };
        var export = BackupAction(L("导出加密备份"), async () =>
        {
            if (pass.Password.Length < 8 || pass.Password != verify.Password)
                throw new ArgumentException(L("请输入至少 8 位的口令，且两次输入必须一致。"));
            if (!(await Call("backup:create", pass.Password)).Bool("saved")) return;
            pass.Password = verify.Password = "";
            await Notice(L("备份已导出"), L("请将加密口令与备份文件分开存放。"));
        });
        var preview = BackupAction(L("选择备份并预览"), async () =>
        {
            if (restore.Password.Length < 8) throw new ArgumentException(L("请输入备份文件的加密口令。"));
            var result = await Call("backup:preview", restore.Password);
            restore.Password = "";
            await Restore(result);
        });
        var exportRow = Dashboard.Line(Row(pass, verify), export, stackBelow: 650);
        var restoreRow = Dashboard.Line(restore, preview, stackBelow: 650);
        export.VerticalAlignment = preview.VerticalAlignment = VerticalAlignment.Bottom;
        return Card(L("本地配置备份"), Label(L("请妥善保管口令。丢失后无法恢复加密备份。"), true), exportRow, restoreRow);
    }

    private static async Task Restore(JsonElement preview)
    {
        if (preview.ValueKind == JsonValueKind.Null) return;
        if (!preview.Bool("compatible") || preview.Str("token").Length == 0)
            throw new InvalidOperationException(preview.Str("compatibilityMessage", L("备份不兼容，无法恢复。")));
        var when = preview.Str("createdAt");
        if (DateTimeOffset.TryParse(when, out var date)) when = date.ToLocalTime().ToString("g");
        var message = LF($"创建时间 {when}   ·   版本 {preview.Str("appVersion")}\n") +
            LF($"配置 {preview.Int("profileCount")} 份，订阅源 {preview.Int("subscriptionSourceCount")} 个。\n") +
            LF($"包含覆写：{(preview.Bool("includesOverrides") ? L("是") : L("否"))}    包含 Sub-Store：{(preview.Bool("includesSubStore") ? L("是") : L("否"))}\n") +
            LF($"新增 {preview.Int("addCount")} 个文件，替换 {preview.Int("replaceCount")} 个，删除 {preview.Int("removeCount")} 个。\n\n") +
            L("恢复将覆盖当前配置并重启应用。请先备份当前配置。确定继续吗？");
        var acknowledge = new CheckBox { Content = L("我已了解此操作无法撤销。") };
        var dialog = Dialog(L("恢复配置并重启"), Stack(ScrollContent(Label(message), 230), acknowledge), L("恢复并重启"));
        dialog.Accept.IsEnabled = false;
        acknowledge.Checked += (_, _) => dialog.Accept.IsEnabled = true;
        acknowledge.Unchecked += (_, _) => dialog.Accept.IsEnabled = false;
        if (await dialog.ShowAsync()) await Call("backup:restore", preview.Str("token"));
    }

    private StackPanel WebDav(JsonElement settings)
    {
        var address = new TextBox { Header = L("服务器地址"), PlaceholderText = "https://example.com/dav/", IsSpellCheckEnabled = false };
        var path = new TextBox { Header = L("远程文件路径"), PlaceholderText = $"backup/backup{Extension}", IsSpellCheckEnabled = false };
        var account = new TextBox { Header = L("用户名") };
        var pass = new PasswordBox { Header = L("WebDAV 密码"), MaxLength = 1024 };
        var key = new PasswordBox { Header = L("备份加密口令"), MaxLength = 256 };
        AutomationProperties.SetAutomationId(pass, "WebDavPassword");
        AutomationProperties.SetAutomationId(key, "WebDavPassphrase");
        var auto = new CheckBox { Content = L("定时备份"), VerticalAlignment = VerticalAlignment.Bottom };
        var hours = new ComboBox { Header = L("备份间隔") };
        var summary = Label("", true);
        var intervals = settings.Get("intervals").Rows().Select(x => x.GetInt32()).ToArray();
        hours.ItemsSource = intervals.Select(h => LF($"每 {h} 小时")).ToArray();
        var edits = _webDavChanges = Track();
        edits.Watch(() => (address.Text, path.Text, account.Text, auto.IsChecked, hours.SelectedIndex,
            pass.Password.Length > 0, key.Password.Length > 0));
        void Display(JsonElement state)
        {
            if (state.ValueKind != JsonValueKind.Object) throw new InvalidOperationException(L("无法读取 WebDAV 设置。"));
            settings = state;
            address.Text = state.Str("address");
            path.Text = state.Str("filePath");
            account.Text = state.Str("username");
            pass.Password = key.Password = "";
            pass.PlaceholderText = state.Bool("hasPassword") ? L("已保存，留空沿用") : L("未保存");
            key.PlaceholderText = state.Bool("hasPassphrase") ? L("已保存，留空沿用") : L("至少 8 位");
            auto.IsChecked = state.Bool("autoEnabled");
            hours.SelectedIndex = Array.IndexOf(intervals, (int)state.Int("intervalHours"));
            edits.AcceptCurrent();
            var last = state.Int("lastSuccessAt");
            summary.Text = last > 0 ? LF($"上次备份成功  {LocalForms.Time(last)}") : L("暂无成功备份记录");
            if (state.Str("lastError") is { Length: > 0 } error) summary.Text += LF($"\n上次失败  {error}");
        }
        Display(settings);
        var destination = Label("", true);
        void PreviewDestination()
        {
            var server = address.Text.Trim();
            path.IsEnabled = !server.EndsWith(Extension, StringComparison.OrdinalIgnoreCase);
            try { destination.Text = server.Length == 0 ? "" : LF($"远程文件  {WebDavUrl(server, path.Text.Trim())}"); }
            catch (ArgumentException e) { destination.Text = e.Message; }
            catch (UriFormatException) { destination.Text = L("请检查远程文件路径。"); }
            destination.Visibility = destination.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        address.TextChanged += (_, _) => PreviewDestination();
        path.TextChanged += (_, _) => PreviewDestination();
        PreviewDestination();

        async Task Perform(string command)
        {
            var username = account.Text.Trim();
            var server = address.Text.Trim();
            var filePath = path.Text.Trim();
            var url = WebDavUrl(server, filePath);
            var password = pass.Password.Length == 0 && settings.Bool("hasPassword") ? null : pass.Password;
            var passphrase = key.Password.Length == 0 ? null : key.Password;
            if (passphrase?.Length < 8) throw new ArgumentException(L("备份加密口令至少需要 8 位。"));
            if (password == null &&
                (settings.Str("username") != username || !Uri.TryCreate(settings.Str("url"), UriKind.Absolute, out var old)
                    || old.Authority != new Uri(url).Authority))
                throw new InvalidOperationException(L("服务器或用户名已更改。请重新输入 WebDAV 密码，或先清除保存的凭据。"));
            if (password is { Length: > 0 } && username.Length == 0)
                throw new ArgumentException(L("输入 WebDAV 密码后，必须同时填写用户名。"));
            if ((command != "backup:webdav-save" || auto.IsChecked == true)
                && passphrase == null && !settings.Bool("hasPassphrase"))
                throw new ArgumentException(L("请输入至少 8 位的备份加密口令。"));
            if (command == "backup:webdav-save")
            {
                if (hours.SelectedIndex < 0) throw new ArgumentException(L("请选择备份间隔。"));
                var form = new { address = server, filePath, url, username, autoEnabled = auto.IsChecked == true,
                    intervalHours = intervals[hours.SelectedIndex] };
                Display(await Call(command, form, new { password, passphrase }));
                await Notice(L("WebDAV 设置已保存"), L("密码和加密口令由系统凭据管理器保管。"));
                return;
            }
            if (command == "backup:webdav-upload" &&
                !await Confirm(L("上传加密备份"), LF($"将覆盖下列地址已有的备份文件。\n{url}\n确定继续吗？"))) return;
            var result = await Call(command, new { url, username, password }, passphrase);
            pass.Password = key.Password = "";
            if (command == "backup:webdav-preview") await Restore(result);
            else if (result.Bool("saved"))
            {
                summary.Text = LF($"已上传至 {url}");
                await Notice(L("上传完成"), L("备份已上传。手动上传不会更改定时备份设置。"));
            }
            else throw new InvalidOperationException(L("未能确认远程备份已保存，请检查 WebDAV 目录。"));
        }
        var fields = Card(L("WebDAV 备份"), summary, address, path, destination, Dashboard.Columns(account, pass, key),
            Label(L("仅支持 HTTPS。保存设置时会将凭据保存在本机。定时备份会覆盖同名文件。"), true),
            Row(auto, hours));
        return Stack(fields, ActionRow(
            BackupAction(L("清除凭据"), async () =>
            {
                if (await Confirm(L("清除凭据"), L("将移除本机保存的 WebDAV 密码与加密口令，并停用定时备份。确定继续吗？")))
                    Display(await Call("backup:webdav-forget"));
            }),
            BackupAction(L("立即上传"), () => Perform("backup:webdav-upload")),
            BackupAction(L("下载并预览"), () => Perform("backup:webdav-preview")),
            BackupAction(L("保存设置"), () => Perform("backup:webdav-save"), true)));
    }

    private static string WebDavUrl(string address, string path)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != "https"
            || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw new ArgumentException(L("请输入不含账号、密码、查询参数或片段的 HTTPS 地址。"));
        if (uri.AbsolutePath.EndsWith(Extension, StringComparison.OrdinalIgnoreCase)) return uri.AbsoluteUri;
        if (path.Length == 0) path = "backup/";
        if (path.EndsWith('/')) path += "backup";
        if (!path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase)) path += Extension;
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();
        if (segments.Any(part => part is "." or ".." || part.Contains('\\') || part.Contains('/')))
            throw new ArgumentException(L("远程路径不能包含相对目录或转义的路径分隔符。"));
        return uri.AbsoluteUri.TrimEnd('/') + "/" + string.Join("/", segments.Select(Uri.EscapeDataString));
    }
}
