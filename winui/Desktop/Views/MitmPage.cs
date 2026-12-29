using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using static Client.Views.LocalForms;

namespace Client.Views;

// Both pages show the same saved state and re-read it after a change.
internal abstract partial class MitmStatusPage : EditorPage
{
    private bool _busy;
    protected bool Applying => _busy;
    private int _generation;
    protected MitmStatusPage() => Unloaded += (_, _) => ++_generation;

    protected sealed override async Task LoadAsync(CancellationToken token)
    {
        int request = ++_generation;
        var snapshot = await Call("mitm:get-state");
        token.ThrowIfCancellationRequested();
        if (request != _generation) return;
        ResetEditors();
        Display(snapshot);
    }

    protected abstract void Display(JsonElement state);

    protected static TextBlock Note(string text) => new()
    {
        Text = text, Style = StyleFor("ColumnLabel"), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
    };

    protected static Button Link(string title, Func<Task> action)
    {
        var button = Dashboard.Quiet(title, action);
        button.Foreground = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"];
        button.FontSize = Ui.Scale(11);
        button.Padding = new Thickness(4, 2, 4, 2);
        button.MinHeight = 24;
        return button;
    }

    protected void HeaderSwitch(bool enabled, string name, string message, string channel, string? blocked = null)
        => Ui.Window.SetHeaderAccessory(Switch(enabled, name, message, () => Apply(channel, !enabled), blocked));

    protected ToggleSwitch Switch(bool enabled, string name, string message, Func<Task> apply, string? blocked = null)
    {
        var toggle = new ToggleSwitch
        {
            IsOn = enabled, IsEnabled = blocked == null, MinWidth = 0, Width = 46,
            OnContent = "", OffContent = "", VerticalAlignment = VerticalAlignment.Center
        };
        var action = enabled ? LF($"关闭{name}") : LF($"开启{name}");
        AutomationProperties.SetName(toggle, name);
        AutomationProperties.SetHelpText(toggle, blocked ?? message);
        ToolTipService.SetToolTip(toggle, blocked ?? action);
        toggle.Toggled += async (_, _) =>
        {
            if (toggle.IsOn == enabled) return;
            // Keep showing the saved state until the user confirms and we receive a fresh snapshot.
            toggle.IsOn = enabled;
            if (_busy || !toggle.IsEnabled || !toggle.IsLoaded) return;
            toggle.IsEnabled = false;
            try
            {
                if (await Confirm(action, message) && toggle.IsLoaded) await apply();
            }
            catch (Exception error) { if (IsLoaded) Ui.Window.Report(error, LF($"{action}失败")); }
            finally { toggle.IsEnabled = true; }
        };
        return toggle;
    }

    protected async Task Apply(string channel, params object?[] args)
    {
        if (_busy) throw new InvalidOperationException(L("正在应用其他更改，请稍后再试。"));
        _busy = true;
        try
        {
            await Call(channel, args);
            if (IsLoaded) await LoadAsync(CancellationToken.None);
        }
        finally { _busy = false; }
    }

    protected Button Manage(string title, string message, string channel, params object?[] args) =>
        ActionButton(title, async () =>
        {
            if (_busy || !await Confirm(title, message)) return;
            await Apply(channel, args);
        });
}

internal sealed partial class MitmPage : MitmStatusPage
{
    private static string RecentRequest(JsonElement entry)
    {
        var status = entry.Get("status") is { ValueKind: JsonValueKind.Number } value ? value.ToString() : "—";
        var summary = $"{Time(entry.Int("time"))}  {entry.Str("method")}  {entry.Str("host")}  {status}  {entry.Int("durationMs")} ms";
        var error = entry.Str("error").Trim();
        if (error.Length == 0) return summary;
        // Keep this local summary to one host and its failure. A provider may
        // include the complete request URL (including query credentials) in an error.
        var reason = System.Text.RegularExpressions.Regex.Replace(error.ReplaceLineEndings(" "),
            @"https?://\S+", "[URL]", System.Text.RegularExpressions.RegexOptions.IgnoreCase |
                System.Text.RegularExpressions.RegexOptions.NonBacktracking);
        return $"{summary}\n    {L("错误")} · {reason}";
    }

    internal static void CheckRecentRequest()
    {
        var failed = RecentRequest(JsonSerializer.SerializeToElement(new
        {
            method = "TLS", host = "example.test", status = (int?)null, durationMs = 7,
            error = "Handshake failed https://example.test/?private-fixture", scriptLogs = new[] { "private-fixture" }
        }));
        var success = RecentRequest(JsonSerializer.SerializeToElement(new { status = 204, durationMs = 1 }));
        if (!failed.Contains("example.test  —  7 ms") || !failed.Contains("Handshake failed") ||
            failed.Contains("private-fixture") || !success.Contains("204  1 ms"))
            throw new InvalidOperationException("Recent request status or safe failure reason was lost.");
    }

    private static Border Section(string title, string brush)
    {
        var heading = Dashboard.Heading(title, true);
        if (Application.Current.Resources.TryGetValue(brush, out var value) && value is Brush color)
            heading.Foreground = color;
        return new Border
        {
            Child = heading, BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(0, 0, 0, 4),
            BorderBrush = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"]
        };
    }

    // Match the certificate artwork from the legacy page, including the trust seal.
    private static Canvas CertificateIcon(bool trusted)
    {
        var icon = new Canvas { Width = 40, Height = 46, IsHitTestVisible = false };
        void Shape(double x, double y, double width, double height, byte r, byte g, byte b, double radius)
        {
            var block = new Border
            {
                Width = width, Height = height, CornerRadius = new CornerRadius(radius),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, r, g, b))
            };
            Canvas.SetLeft(block, x);
            Canvas.SetTop(block, y);
            icon.Children.Add(block);
        }
        Shape(2, 1, 34, 36, 29, 125, 235, 3);
        Shape(2, 1, 34, 5, 13, 95, 201, 2);
        Shape(8, 12, 22, 2.6, 255, 255, 255, 1.3);
        Shape(8, 18, 16, 2.6, 255, 255, 255, 1.3);
        Shape(8, 24, 12, 2.6, 255, 255, 255, 1.3);
        Shape(24, 34, 8, 11, 226, 70, 59, 1);
        if (trusted) Shape(20, 24, 16, 16, 255, 183, 39, 8);
        else Shape(20, 24, 16, 16, 196, 200, 207, 8);
        return icon;
    }

    private StackPanel Option(string title, string hint, bool enabled, string action, string message, string channel)
    {
        var check = new CheckBox
        {
            Content = title, IsChecked = enabled, MinHeight = 24, MinWidth = 0, FontSize = Ui.Scale(13)
        };
        AutomationProperties.SetHelpText(check, hint);
        check.Click += async (_, _) =>
        {
            check.IsChecked = enabled;
            check.IsEnabled = false;
            try
            {
                if (await Confirm(action, message) && check.IsLoaded) await Apply(channel, !enabled);
            }
            catch (Exception error) { if (IsLoaded) Ui.Window.Report(error, LF($"{action}失败")); }
            finally { check.IsEnabled = true; }
        };
        var caption = Note(hint);
        caption.Margin = new Thickness(29, 0, 0, 0);
        return new StackPanel { Spacing = 3, Children = { check, caption } };
    }

    protected override void Display(JsonElement state)
    {
        var settings = state.Get("settings");
        var enabled = settings.Bool("enabled");
        var ca = state.Get("ca");
        var skip = settings.Bool("skipServerCertVerify");
        var effective = Strings(state.Get("summary").Get("hostnames"));
        string? blocked = enabled ? null : skip ? L("需先恢复服务器证书验证。") :
            !ca.Bool("trusted") ? L("未确认本地根证书受信任，暂不可开启。") : null;
        HeaderSwitch(enabled, L("HTTPS 解密"), enabled ? L("将停用现有 HTTPS 解密设置，已保存的模块和证书会保留。") :
            L("仅用于你自己的设备和获授权的流量。请先核对下方生效域名及模块范围。"), "mitm:set-enabled", blocked);

        var status = state.Bool("active") ? L("HTTPS 解密已生效") : state.Str("inactiveReason", L("解密未生效"));
        Body.Children.Add(Note(enabled
            ? LF($"{status}  ·  本地引擎{(state.Get("engine").Bool("running") ? L("运行中") : L("已停止"))}  ·  {effective.Length} 个域名")
            : $"{status}。{blocked ?? L("仅在开启后才会处理所选域名的 HTTPS 流量。")}"));

        var certificate = Stack(Section(L("CA 证书"), "SystemFillColorCautionBrush"));
        var icon = CertificateIcon(ca.Bool("trusted"));
        var actions = new StackPanel { Spacing = 9, MaxWidth = 182, HorizontalAlignment = HorizontalAlignment.Right };
        var description = Stack();
        description.Spacing = 4;
        var banner = Dashboard.Line(icon, description);
        banner.Margin = new Thickness(24, 4, 0, 0);
        banner.ColumnDefinitions[0].Width = GridLength.Auto;
        banner.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
        certificate.Children.Add(banner);
        if (ca.ValueKind != JsonValueKind.Object)
        {
            description.Children.Add(Dashboard.Heading(L("尚未生成 CA 证书")));
            description.Children.Add(Note(L("本机尚无专用的本地根证书。")));
            actions.Children.Add(Manage(L("生成本地证书"), L("将在本机生成根证书。系统信任和 HTTPS 解密需要分别确认。"), "mitm:generate-ca"));
        }
        else
        {
            var trusted = ca.Get("trusted").ValueKind;
            var trust = trusted switch
            {
                JsonValueKind.True => L("系统已信任"),
                JsonValueKind.False => L("系统未信任"),
                _ => L("无法确认系统信任状态")
            };
            description.Children.Add(Dashboard.Heading(ca.Str("commonName")));
            description.Children.Add(Note(trust));
            var fingerprint = $"SHA-256  {ca.Str("fingerprint")}";
            ToolTipService.SetToolTip(banner, fingerprint);
            var details = Link(L("证书详情"), () => Notice(ca.Str("commonName"), fingerprint));
            description.Children.Add(ca.Int("notAfter") is > 0 and <= 253402300799999
                ? Row(Note(LF($"有效期至 {DateTimeOffset.FromUnixTimeMilliseconds(ca.Int("notAfter")).LocalDateTime:yyyy-MM-dd}")), details)
                : details);
            if (state.Bool("trustSupported") && trusted != JsonValueKind.False)
                actions.Children.Add(Manage(L("移除系统信任"), L("将从系统信任列表中移除此证书，保留本地证书文件。"), "mitm:uninstall-ca"));
            if (state.Bool("trustSupported") && trusted == JsonValueKind.False)
                actions.Children.Add(Manage(L("在当前账户中信任"), LF($"仅在自己的设备上继续。此操作会更改当前 Windows 用户的根证书信任列表，请先核对指纹。\n{ca.Str("fingerprint")}"), "mitm:install-ca"));
        }
        var export = ActionButton(L("导出公有证书"), async () =>
        {
            if ((await Call("mitm:export-ca")).Bool("saved")) await Notice(L("导出完成"), L("已保存公有证书，不包含私钥。"));
        });
        export.IsEnabled = ca.ValueKind == JsonValueKind.Object;
        var delete = Manage(L("删除本地证书"), L("将永久删除本地根证书及对应密钥，无法撤销。"), "mitm:delete-ca");
        delete.IsEnabled = ca.Get("trusted").ValueKind == JsonValueKind.False;
        delete.Foreground = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"];
        actions.Children.Add(export);
        actions.Children.Add(delete);
        foreach (var button in actions.Children.OfType<Button>())
        {
            button.Width = 182;
            button.FontSize = Ui.Scale(12);
            button.MinHeight = 25;
            button.Padding = new Thickness(6, 2, 6, 2);
        }
        var operations = Dashboard.Line(Label(L("操作")), actions, 260);
        operations.Margin = new Thickness(24, 8, 0, 0);
        ((FrameworkElement)operations.Children[0]).VerticalAlignment = VerticalAlignment.Top;
        certificate.Children.Add(operations);

        var hosts = Strings(settings.Get("hostnames"));
        var disabled = Strings(settings.Get("disabledHostnames")).ToHashSet(StringComparer.OrdinalIgnoreCase);
        async Task EditHosts(string? toggle = null, string? remove = null)
        {
            var draft = hosts.Where(host => host != remove);
            var inactive = new HashSet<string>(disabled, StringComparer.OrdinalIgnoreCase);
            if (remove != null) inactive.Remove(remove);
            if (toggle != null && !inactive.Remove(toggle)) inactive.Add(toggle);
            var box = Field(L("手动配置，每行一个域名"), string.Join("\n", draft), 8);
            var off = Field(L("停用项，每行一个域名"), string.Join("\n", inactive), 4);
            await Edit(this, L("编辑域名范围"), L("保存"), async () =>
            {
                var next = Lines(Document(box));
                var exclusions = Lines(Document(off));
                if (exclusions.Except(next, StringComparer.OrdinalIgnoreCase).Any())
                    throw new ArgumentException(L("停用项必须包含在手动配置列表中。"));
                await Apply("mitm:set-hostnames", next, exclusions);
            }, box, off);
        }

        var add = Dashboard.Quiet(L("编辑域名"), () => EditHosts(), "\uE710");
        add.MinHeight = 24;
        add.Padding = new Thickness(5, 1, 5, 1);
        var entries = new StackPanel { Padding = new Thickness(12, 5, 6, 5) };
        AutomationProperties.SetName(entries, L("合并后的配置域名"));
        var own = hosts.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var all = hosts.Concat(effective.Where(host => !own.Contains(host))).ToArray();
        const int pageSize = 14;
        void RenderHosts(int index)
        {
            entries.Children.Clear();
            foreach (var host in all.Skip(index * pageSize).Take(pageSize))
            {
                bool manual = own.Contains(host);
                var active = !manual || !disabled.Contains(host);
                var name = new TextBlock
                {
                    Text = host, FontSize = Ui.Scale(13), TextTrimming = TextTrimming.CharacterEllipsis,
                    Style = StyleFor(active && manual ? "BodyTextBlockStyle" : "SecondaryLabel")
                };
                var check = new CheckBox
                {
                    Content = name, IsChecked = active, IsEnabled = manual, MinHeight = 25,
                    MinWidth = 0, Padding = new Thickness(5, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Stretch
                };
                AutomationProperties.SetName(check, host);
                ToolTipService.SetToolTip(check, host);
                if (manual)
                {
                    check.Click += async (_, _) =>
                    {
                        check.IsChecked = active;
                        try { await EditHosts(toggle: host); }
                        catch (Exception error) { if (IsLoaded) Ui.Window.Report(error, L("编辑域名")); }
                    };
                    var remove = Dashboard.Quiet(L("删除"), () => EditHosts(remove: host), "\uE711");
                    AutomationProperties.SetName(remove, $"{L("删除")} · {host}");
                    remove.MinHeight = 23;
                    remove.Padding = new Thickness(4, 0, 4, 0);
                    entries.Children.Add(Dashboard.Line(check, remove));
                }
                else entries.Children.Add(Dashboard.Line(check, Note(L("模块"))));
            }
            if (all.Length == 0)
            {
                var empty = Note(L("暂无配置域名"));
                empty.HorizontalAlignment = HorizontalAlignment.Center;
                empty.Margin = new Thickness(0, 20, 0, 0);
                entries.Children.Add(empty);
            }
            if (all.Length > pageSize)
            {
                var previous = Link(L("上一页"), () => { RenderHosts(index - 1); return Task.CompletedTask; });
                var next = Link(L("下一页"), () => { RenderHosts(index + 1); return Task.CompletedTask; });
                previous.IsEnabled = index > 0;
                next.IsEnabled = (index + 1) * pageSize < all.Length;
                entries.Children.Add(Row(previous, Note($"{index + 1} / {(all.Length + pageSize - 1) / pageSize}"), next));
            }
        }
        RenderHosts(0);
        var title = Note(L("MitM 主机名"));
        title.FontSize = Ui.Scale(13);
        var domains = new Border
        {
            BorderBrush = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
            Child = new StackPanel { Children = { new Border
            {
                Child = Dashboard.Line(title, add), Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"],
                Padding = new Thickness(14, 1, 7, 1)
            }, entries } }
        };
        var domainPanel = Stack(domains, Note(LF($"手动配置 {hosts.Length} 项，停用 {disabled.Count} 项。列表包含来自模块的域名。")),
            Row(Link(L("查看合并结果"), () => View(this, L("合并后的配置域名"),
                effective.Length == 0 ? L("没有配置域名。") : string.Join("\n", effective))),
                Link(L("管理模块"), () => { Navigate("rewrite"); return Task.CompletedTask; })));
        domainPanel.Spacing = 7;
        var options = Stack(Section(L("选项"), "SystemFillColorSuccessBrush"));
        if (skip)
        {
            options.Children.Add(Label(L("当前已跳过服务器证书验证。")));
            options.Children.Add(ActionRow(Manage(L("恢复证书验证"), L("恢复后将拒绝服务器证书无效的连接。"), "mitm:set-skip-verify", false)));
        }
        else options.Children.Add(Note(L("已开启服务器证书验证。")));
        var http2 = settings.Bool("http2");
        var quic = settings.Bool("blockQuic");
        options.Children.Add(Option(L("屏蔽 QUIC"), L("更改此设置可能影响域名范围内的连接。"), quic,
            quic ? L("允许 QUIC") : L("禁用 QUIC"), L("更改此设置可能影响域名范围内的连接。"), "mitm:set-block-quic"));
        options.Children.Add(Option("MitM over HTTP/2", L("仅影响新建连接。"), http2,
            http2 ? L("停用 HTTP/2") : L("启用 HTTP/2"), L("仅影响新建连接。"), "mitm:set-http2"));
        var left = Stack(certificate, options);
        left.Spacing = 18;
        var layout = Dashboard.Pair(left, domainPanel, 660);
        layout.ColumnSpacing = 24;
        layout.Margin = new Thickness(0, 6, 0, 0);
        layout.SizeChanged += (_, args) => domains.MinHeight = args.NewSize.Width < 660 ? 130 : 420;
        Body.Children.Add(layout);
        Body.Children.Add(ActionRow(Link(L("最近解密的请求…"), async () =>
        {
            var rows = (await Call("mitm:recent-requests")).Rows().ToArray();
            await View(this, L("最近请求"), rows.Length == 0 ? L("暂无请求记录。") : string.Join("\n", rows.Select(RecentRequest)));
        }), Link(L("清空请求记录"), async () =>
        {
            if (!await Confirm(L("清空请求记录"), L("确定清空当前保留的请求记录吗？"))) return;
            await Call("mitm:clear-requests");
            await Notice(L("清理完成"), L("已清空本地请求记录。"));
        })));
    }
}
