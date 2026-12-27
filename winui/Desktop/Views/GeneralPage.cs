using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Client.Views;

internal sealed partial class GeneralPage : NativePage
{
    private bool backingUp;
    private const string Extension = ".murge-backup";

    protected override async Task LoadAsync(CancellationToken token)
    {
        if (backingUp) return;
        var settings = await Call("app-settings:get");
        var startup = await Call("startup:get-status");
        token.ThrowIfCancellationRequested();
        if (backingUp) return;
        Body.Children.Clear();
        Body.Children.Add(Preferences(settings, startup));
        Body.Children.Add(Card("打开目录", Row(
            ActionButton("应用目录", () => Call("app:open-directory", "application")),
            ActionButton("工作目录", () => Call("app:open-directory", "working")),
            ActionButton("内核目录", () => Call("app:open-directory", "kernel")),
            ActionButton("日志目录", () => Call("app:open-directory", "logs")))));
        Body.Children.Add(LocalBackup());
        var webdav = await Call("backup:webdav-settings");
        token.ThrowIfCancellationRequested();
        if (webdav.ValueKind == JsonValueKind.Object) Body.Children.Add(WebDav(webdav));
        else Body.Children.Add(Label("当前环境不支持 WebDAV 备份。", true));
    }

    private static StackPanel Preferences(JsonElement settings, JsonElement startup)
    {
        var status = Label("", true);
        Button launch = null!;
        launch = ActionButton("开机启动", async () =>
        {
            var enabled = !startup.Bool("enabled");
            DisplayStartup(await Call("startup:set-enabled", enabled));
            if (startup.Str("phase") == "error" || startup.Bool("enabled") != enabled)
                throw new InvalidOperationException(startup.Str("errorMessage", "开机启动设置未生效。"));
        });
        void DisplayStartup(JsonElement state)
        {
            startup = state;
            launch.Content = state.Bool("enabled") ? "关闭开机启动" : "开启开机启动";
            launch.IsEnabled = state.Bool("supported");
            status.Text = state.Str("errorMessage", state.Bool("supported") ? "" : "当前环境不支持开机启动。");
            status.Visibility = status.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        DisplayStartup(startup);
        CheckBox Flag(string key, string title) => new() { Content = title, IsChecked = settings.Bool(key) };
        var silent = Flag("silentLaunch", "开机时静默启动");
        var tray = Flag("closeToTray", "关闭窗口后留在托盘");
        var guard = Flag("proxyGuard", "守护系统代理");
        var update = Flag("autoCheckUpdate", "自动检查更新");
        string[] languages = ["system", "zh-CN", "en"];
        var language = new ComboBox
        {
            Header = "托盘和通知语言", ItemsSource = new[] { "跟随系统", "简体中文", "English" },
            SelectedIndex = Math.Max(0, Array.IndexOf(languages, settings.Str("language"))), MinWidth = 150
        };
        var scope = new ComboBox
        {
            Header = "延迟测试地址", ItemsSource = new[] { "优先使用策略组配置", "使用全局地址" },
            SelectedIndex = settings.Str("delayTestUrlScope") == "global" ? 1 : 0
        };
        var url = new TextBox
        {
            Header = "全局测速地址", PlaceholderText = "留空使用内置地址", Text = settings.Str("delayTestUrl"),
            IsSpellCheckEnabled = false, IsTextPredictionEnabled = false
        };
        var editor = new TextBox
        {
            Header = "应用程序路径", Text = settings.Str("profileEditor"), PlaceholderText = "使用系统默认应用",
            IsReadOnly = true, TextWrapping = TextWrapping.Wrap
        };
        (string Id, string Title)[] sections =
        [
            ("copy-terminal-proxy", "终端代理"), ("outbound-mode", "出站模式"), ("groups", "策略组"),
            ("network-quality", "网络质量"), ("processes", "进程"), ("configuration", "配置"),
            ("modules", "模块"), ("open-directory", "打开目录"), ("check-update", "检查更新")
        ];
        var hidden = settings.Get("trayHiddenSections").Rows().Select(x => x.GetString()).ToHashSet();
        var entries = sections.Select(s => new CheckBox { Content = s.Title, IsChecked = !hidden.Contains(s.Id) }).ToArray();
        var save = ActionButton("保存偏好设置", async () =>
        {
            var address = url.Text.Trim();
            if (address.Length > 0 && (!Uri.TryCreate(address, UriKind.Absolute, out var uri)
                || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0))
                throw new ArgumentException("请输入不含凭据的 HTTP 或 HTTPS 测速地址，或留空。");
            var patch = new
            {
                silentLaunch = silent.IsChecked == true,
                closeToTray = tray.IsChecked == true,
                proxyGuard = guard.IsChecked == true,
                autoCheckUpdate = update.IsChecked == true,
                language = languages[language.SelectedIndex],
                delayTestUrlScope = scope.SelectedIndex == 1 ? "global" : "group",
                delayTestUrl = address, profileEditor = editor.Text,
                trayHiddenSections = sections.Where((_, i) => entries[i].IsChecked != true).Select(s => s.Id).ToArray()
            };
            var applied = await Call("app-settings:set", patch);
            foreach (var field in JsonSerializer.SerializeToElement(patch).EnumerateObject())
                if (!JsonElement.DeepEquals(applied.Get(field.Name), field.Value))
                    throw new InvalidOperationException($"设置项 {field.Name} 与保存结果不一致，请刷新后核对。");
            await Notice("偏好设置已保存", "开机启动行为将在下次登录时生效。");
        }, true);
        return Stack(
            Card("启动与偏好", Row(launch, status), Row(silent, tray, guard, update),
                Label("开机启动开关立即生效。其他偏好请在配置编辑器下方点击“保存偏好设置”。", true)),
            Card("托盘与通知", language, new Expander { Header = "在托盘菜单中显示", Content = Row(entries),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch }),
            Card("延迟测试", scope, url),
            Card("配置编辑器", editor, Row(ActionButton("选择编辑器", async () =>
            {
                var path = await Call("profiles:pick-editor");
                if (path.ValueKind == JsonValueKind.String) editor.Text = path.GetString()!;
            }), ActionButton("使用系统默认", () => { editor.Text = ""; return Task.CompletedTask; }))), save);
    }

    private Button BackupAction(string title, Func<Task> action) =>
        ActionButton(title, async () =>
        {
            if (backingUp) throw new InvalidOperationException("另一个备份操作仍在进行，请稍候。");
            backingUp = true;
            try { await action(); }
            finally { backingUp = false; }
        });

    private Border LocalBackup()
    {
        var pass = new PasswordBox { Header = "加密口令", PlaceholderText = "8 至 256 个字符", Width = 210, MaxLength = 256 };
        var verify = new PasswordBox { Header = "再次输入口令", Width = 210, MaxLength = 256 };
        var restore = new PasswordBox { Header = "备份文件口令", Width = 210, MaxLength = 256 };
        return Card("本地配置备份", Label("请妥善保管口令。丢失后无法恢复加密备份。", true),
            Row(pass, verify), BackupAction("导出加密备份", async () =>
            {
                if (pass.Password.Length < 8 || pass.Password != verify.Password)
                    throw new ArgumentException("请输入至少 8 位的口令，且两次输入必须一致。");
                if (!(await Call("backup:create", pass.Password)).Bool("saved")) return;
                pass.Password = verify.Password = "";
                await Notice("备份已导出", "请将加密口令与备份文件分开存放。");
            }),
            Row(restore, BackupAction("选择备份并预览", async () =>
            {
                if (restore.Password.Length < 8) throw new ArgumentException("请输入备份文件的加密口令。");
                var preview = await Call("backup:preview", restore.Password);
                restore.Password = "";
                await Restore(preview);
            })));
    }

    private static async Task Restore(JsonElement preview)
    {
        if (preview.ValueKind == JsonValueKind.Null) return;
        if (!preview.Bool("compatible") || preview.Str("token").Length == 0)
            throw new InvalidOperationException(preview.Str("compatibilityMessage", "备份不兼容，无法恢复。"));
        var when = preview.Str("createdAt");
        if (DateTimeOffset.TryParse(when, out var date)) when = date.ToLocalTime().ToString("g");
        var message = $"创建时间 {when}   ·   版本 {preview.Str("appVersion")}\n" +
            $"配置 {preview.Int("profileCount")} 份，订阅源 {preview.Int("subscriptionSourceCount")} 个。\n" +
            $"包含覆写：{(preview.Bool("includesOverrides") ? "是" : "否")}    包含 Sub-Store：{(preview.Bool("includesSubStore") ? "是" : "否")}\n" +
            $"新增 {preview.Int("addCount")} 个文件，替换 {preview.Int("replaceCount")} 个，删除 {preview.Int("removeCount")} 个。\n\n" +
            "恢复将覆盖当前配置并重启应用。请先备份当前配置。确定继续吗？";
        var acknowledge = new CheckBox { Content = "我已了解此操作无法撤销。" };
        var dialog = Dialog("恢复配置并重启", Stack(ScrollContent(Label(message), 230), acknowledge), "恢复并重启");
        dialog.IsPrimaryButtonEnabled = false;
        acknowledge.Checked += (_, _) => dialog.IsPrimaryButtonEnabled = true;
        acknowledge.Unchecked += (_, _) => dialog.IsPrimaryButtonEnabled = false;
        if (await dialog.ShowAsync() == ContentDialogResult.Primary) await Call("backup:restore", preview.Str("token"));
    }

    private Border WebDav(JsonElement settings)
    {
        var address = new TextBox { Header = "服务器地址", PlaceholderText = "https://example.com/dav/", IsSpellCheckEnabled = false };
        var path = new TextBox { Header = "远程文件路径", PlaceholderText = $"backup/backup{Extension}", IsSpellCheckEnabled = false };
        var account = new TextBox { Header = "用户名", Width = 208 };
        var pass = new PasswordBox { Header = "WebDAV 密码", Width = 208, MaxLength = 1024 };
        var key = new PasswordBox { Header = "备份加密口令", Width = 208, MaxLength = 256 };
        var auto = new CheckBox { Content = "定时备份" };
        var hours = new ComboBox { Header = "备份间隔" };
        var summary = Label("", true);
        var intervals = settings.Get("intervals").Rows().Select(x => x.GetInt32()).ToArray();
        hours.ItemsSource = intervals.Select(h => $"每 {h} 小时").ToArray();
        void Display(JsonElement state)
        {
            if (state.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("无法读取 WebDAV 设置。");
            settings = state;
            address.Text = state.Str("address");
            path.Text = state.Str("filePath");
            account.Text = state.Str("username");
            pass.Password = key.Password = "";
            pass.PlaceholderText = state.Bool("hasPassword") ? "已保存，留空沿用" : "未保存";
            key.PlaceholderText = state.Bool("hasPassphrase") ? "已保存，留空沿用" : "至少 8 位";
            auto.IsChecked = state.Bool("autoEnabled");
            hours.SelectedIndex = Array.IndexOf(intervals, (int)state.Int("intervalHours"));
            var last = state.Int("lastSuccessAt");
            summary.Text = last > 0 ? $"上次备份成功  {LocalForms.Time(last)}" : "暂无成功备份记录";
            if (state.Str("lastError") is { Length: > 0 } error) summary.Text += $"\n上次失败  {error}";
        }
        Display(settings);
        var destination = Label("", true);
        void PreviewDestination()
        {
            var server = address.Text.Trim();
            path.IsEnabled = !server.EndsWith(Extension, StringComparison.OrdinalIgnoreCase);
            try { destination.Text = server.Length == 0 ? "" : $"远程文件  {WebDavUrl(server, path.Text.Trim())}"; }
            catch (ArgumentException e) { destination.Text = e.Message; }
            catch (UriFormatException) { destination.Text = "请检查远程文件路径。"; }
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
            if (passphrase?.Length < 8) throw new ArgumentException("备份加密口令至少需要 8 位。");
            if (password == null &&
                (settings.Str("username") != username || !Uri.TryCreate(settings.Str("url"), UriKind.Absolute, out var old)
                    || old.Authority != new Uri(url).Authority))
                throw new InvalidOperationException("服务器或用户名已更改。请重新输入 WebDAV 密码，或先清除保存的凭据。");
            if (password is { Length: > 0 } && username.Length == 0)
                throw new ArgumentException("输入 WebDAV 密码后，必须同时填写用户名。");
            if ((command != "backup:webdav-save" || auto.IsChecked == true)
                && passphrase == null && !settings.Bool("hasPassphrase"))
                throw new ArgumentException("请输入至少 8 位的备份加密口令。");
            if (command == "backup:webdav-save")
            {
                if (hours.SelectedIndex < 0) throw new ArgumentException("请选择备份间隔。");
                var form = new { address = server, filePath, url, username, autoEnabled = auto.IsChecked == true,
                    intervalHours = intervals[hours.SelectedIndex] };
                Display(await Call(command, form, new { password, passphrase }));
                await Notice("WebDAV 设置已保存", "密码和加密口令由系统凭据管理器保管。");
                return;
            }
            if (command == "backup:webdav-upload" &&
                !await Confirm("上传加密备份", $"将覆盖下列地址已有的备份文件。\n{url}\n确定继续吗？")) return;
            var result = await Call(command, new { url, username, password }, passphrase);
            pass.Password = key.Password = "";
            if (command == "backup:webdav-preview") await Restore(result);
            else if (result.Bool("saved"))
            {
                summary.Text = $"已上传至 {url}";
                await Notice("上传完成", "备份已上传。手动上传不会更改定时备份设置。");
            }
            else throw new InvalidOperationException("未能确认远程备份已保存，请检查 WebDAV 目录。");
        }
        return Card("WebDAV 备份", summary, address, path, destination, Row(account, pass, key),
            Label("仅支持 HTTPS。保存设置时会将凭据保存在本机。定时备份会覆盖同名文件。", true),
            Row(auto, hours), Row(BackupAction("保存设置", () => Perform("backup:webdav-save")),
                BackupAction("立即上传", () => Perform("backup:webdav-upload")),
                BackupAction("下载并预览", () => Perform("backup:webdav-preview")),
                BackupAction("清除凭据", async () =>
                {
                    if (await Confirm("清除凭据", "将移除本机保存的 WebDAV 密码与加密口令，并停用定时备份。确定继续吗？"))
                        Display(await Call("backup:webdav-forget"));
                })));
    }

    private static string WebDavUrl(string address, string path)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != "https"
            || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw new ArgumentException("请输入不含账号、密码、查询参数或片段的 HTTPS 地址。");
        if (uri.AbsolutePath.EndsWith(Extension, StringComparison.OrdinalIgnoreCase)) return uri.AbsoluteUri;
        if (path.Length == 0) path = "backup/";
        if (path.EndsWith('/')) path += "backup";
        if (!path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase)) path += Extension;
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();
        if (segments.Any(part => part is "." or ".." || part.Contains('\\') || part.Contains('/')))
            throw new ArgumentException("远程路径不能包含相对目录或转义的路径分隔符。");
        return uri.AbsoluteUri.TrimEnd('/') + "/" + string.Join("/", segments.Select(Uri.EscapeDataString));
    }
}
