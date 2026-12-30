using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Client.Views;

internal static class NetworkHealth
{
    internal static string Port(long value) => value switch
    {
        0 => L("未启用"), > 0 and <= 65535 => value.ToString(), _ => L("未确认")
    };

    internal static string Route(JsonElement state)
    {
        var path = string.Join(" → ", state.Get("path").Rows().Select(p => p.GetString()));
        return state.Str("outcome") switch
        {
            "direct" => LF($"全局模式 · 当前直连（{path}）"),
            "reject" => LF($"全局模式 · 当前拒绝连接（{path}）"),
            "node" => LF($"当前选择 · {path}"),
            _ => L("全局出口未确认，请查看具体连接。")
        };
    }

    internal sealed record Finding(string Message, string Destination);

    // A missing readback is not evidence that an adapter is down or a port is free.
    // The service always owns the listener ports, even with optional core overrides off.
    internal static IEnumerable<Finding> Findings(JsonElement report)
    {
        var host = report.Get("host");
        var runtime = report.Get("runtime");
        var saved = runtime.Get("saved");
        var ports = runtime.Get("ports");
        var running = runtime.Get("kernel").Str("phase") == "running";
        if (host.Str("coreService") == "missing")
            yield return new(L("内核服务未安装，请从概览修复服务。"), "overview");
        else if (!running)
            yield return new(L("内核未运行，启动后可核对端口与出站模式。"), "overview");
        else if (ports.Int("mixed", -1) < 0)
            yield return new(L("无法读取运行配置，请核对控制器端口并查看日志。"), "kernel-settings");

        foreach (var (kind, title) in PortNames())
        {
            var expected = saved.Int(kind + "Port", -1);
            var current = ports.Int(kind, -1);
            if (running && current > 0)
            {
                var row = Listener(host, kind, current);
                if (row.Get("ownedByKernel").ValueKind == JsonValueKind.False)
                    yield return new(row.Get("ownerPids").Rows().Any()
                        ? LF($"{title} {current} 由其他进程监听，请检查端口占用。")
                        : LF($"{title} {current} 未监听，请查看内核启动日志。"), "logs");
                else if (row.Get("ownedByKernel").ValueKind != JsonValueKind.True)
                    yield return new(LF($"{title} {current} 的监听归属未确认。"), "logs");
            }
            if (running && current >= 0 && expected >= 0 && expected != current)
                yield return new(LF($"{title} 设置与运行值不一致，请核对设置及重启状态。"), "kernel-settings");
        }

        var managed = runtime.Get("systemProxy");
        var registry = host.Get("systemProxyRegistry");
        if (managed.Str("phase") == "enabled")
        {
            if (registry.Str("target") is not ("none" or "loopback" or "external"))
                yield return new(L("无法确认 Windows 系统代理目标。"), "network");
            else if (registry.Str("target") != "loopback" || (ports.Int("mixed", -1) >= 0 &&
                registry.Int("port", -1) != ports.Int("mixed")))
                yield return new(L("Windows 系统代理未指向当前混合端口，请核对代理设置。"), "overview");
        }
        else if (managed.Str("phase") is "restore-failed" or "conflict")
            yield return new(LF($"系统代理{RuntimePanel.Phase(managed.Str("phase"))}，请核对 Windows 代理设置。"), "network");
        else if (running && managed.Bool("desired") && managed.Str("phase") is "disabled" or "failed" or "unsupported")
            yield return new(L("已请求开启系统代理，但尚未生效。"), "overview");

        var tun = runtime.Get("tun");
        if (running && tun.Str("phase") == "active")
        {
            if (host.Get("tunAdapterPresent").ValueKind == JsonValueKind.False)
                yield return new(L("TUN 已启用，但未找到对应网卡，请核对设备名称。"), "network");
        }
        else if (tun.Str("phase") is "restore-failed" or "conflict")
            yield return new(LF($"TUN {RuntimePanel.Phase(tun.Str("phase"))}，请核对网卡和路由设置。"), "network");
        else if (running && tun.Bool("desired") && tun.Str("phase") is "failed" or "configured" or "unsupported")
            yield return new(L("已请求开启 TUN，但尚未生效。"), "network");
    }

    private static (string, string)[] PortNames() =>
        [("mixed", L("混合端口")), ("http", L("HTTP 端口")), ("socks", L("SOCKS5 端口")), ("controller", L("控制器端口"))];

    private static string Category(string key) => key switch
    {
        "controller-auth" => L("控制器认证"), "controller-unreachable" => L("控制器连接"),
        "kernel-start" => L("内核启动"), "tun" => "TUN", "system-proxy" => L("系统代理"),
        "subscription" => L("订阅"), "update" => L("更新"), _ => L("其他")
    };

    private static JsonElement Listener(JsonElement host, string kind, long port) =>
        host.Get("ports").Rows().FirstOrDefault(r => r.Str("label") == kind && r.Int("port") == port);

    private static string Owner(JsonElement host, string kind, long port)
    {
        var row = Listener(host, kind, port);
        var pids = string.Join(", ", row.Get("ownerPids").Rows().Select(i => i.ToString()));
        if (row.Bool("ownedByKernel")) return L("内核正在监听");
        if (pids.Length != 0) return LF($"监听进程 PID {pids}");
        return row.Get("ownedByKernel").ValueKind == JsonValueKind.False ? L("未监听") : L("监听状态未确认");
    }

    internal static Task ShowAsync() => ShowAsync(null);

    internal static async Task ShowAsync(Func<Task>? networkInfo)
    {
        var results = Stack();
        var status = Label("", true);
        AppDialog dialog = null!;
        Func<Task>? afterClose = null;
        JsonElement snapshot = default;
        Button Leave(string name, Func<Task> action) => Dashboard.Quiet(name, () =>
        {
            afterClose = action;
            dialog.Hide();
            return Task.CompletedTask;
        });
        Button Open(string name, string page) => Leave(name, () => { Navigate(page); return Task.CompletedTask; });
        Button refresh = null!;
        ScrollViewer scroll = null!;
        var export = Leave(L("导出诊断报告"), () => LogsPage.ExportDiagnostics(snapshot));
        refresh = ActionButton(L("重新检查"), Inspect);
        var tools = ActionRow(Open(L("DNS 查询"), "dns"), Open(L("全部日志"), "logs"), export);
        if (networkInfo != null) tools.Children.Insert(0, Leave(L("网络信息"), networkInfo));
        foreach (var tool in tools.Children.OfType<Button>()) tool.Style = StyleFor("SecondaryAction");
        var panel = Stack(Dashboard.Line(status, refresh), results, tools);
        scroll = ScrollContent(panel, 540);
        dialog = Dialog(L("网络诊断"), scroll, width: 620);
        var ready = dialog.ShowAsync();
        _ = Inspect();
        await ready;
        if (afterClose != null) await afterClose();

        async Task Inspect()
        {
            export.IsEnabled = refresh.IsEnabled = false;
            status.Text = L("正在核对内核与 Windows 监听状态…");
            results.Children.Clear();
            try
            {
                var report = await Call("diagnostics:collect");
                if (Ui.Window.ActiveDialog != dialog) return;
                snapshot = report;
                export.IsEnabled = true;
                var host = report.Get("host");
                var runtime = report.Get("runtime");
                var saved = runtime.Get("saved");
                var ports = runtime.Get("ports");
                var kernel = runtime.Get("kernel");
                var service = host.Str("coreService");
                var findings = Findings(report).ToArray();
                status.Text = report.Get("collectionWarnings").Rows().Any()
                    ? L("部分数据未确认，请查看日志。") : LF($"检查时间 · {DateTime.Now:t}");
                if (findings.Length != 0)
                {
                    results.Children.Add(Dashboard.Heading(L("需要关注"), true));
                    foreach (var group in findings.GroupBy(f => f.Destination))
                    {
                        var message = Label(string.Join("\n", group.Select(f => f.Message)));
                        results.Children.Add(Dashboard.Line(message, Open(Client.Route.Find(group.Key).Title, group.Key), 400));
                    }
                }
                string Phase(JsonElement state) => RuntimePanel.Phase(state.Str("phase"));
                void Show(string title, string value)
                {
                    var entry = Stack(Dashboard.Heading(title), Label(value, true));
                    entry.Spacing = 3;
                    results.Children.Add(entry);
                }
                var serviceText = service == "missing" ? L("未安装") : RuntimePanel.Phase(service);
                Show(L("内核与服务"), LF($"内核 {Phase(kernel)} · 服务 {serviceText} · TUN {Phase(runtime.Get("tun"))}"));
                results.Children.Add(Label(saved.Bool("enabled")
                    ? L("本地内核参数覆盖已启用。端口修改需重启内核。")
                    : L("本地参数覆盖已关闭。监听端口仍由应用管理，修改后需重启内核。"), true));
                foreach (var (kind, title) in PortNames())
                {
                    var expected = saved.Int(kind + "Port", -1);
                    var current = ports.Int(kind, -1);
                    var value = LF($"本地设置 {Port(expected)} · 运行值 {Port(current)}");
                    if (current > 0) value += " · " + Owner(host, kind, current);
                    if (expected > 0 && expected != current)
                        value += "\n" + LF($"设置端口 {expected} · {Owner(host, kind, expected)}");
                    Show(title, value);
                }
                var registry = host.Get("systemProxyRegistry");
                var proxy = registry.Str("target") switch
                {
                    "none" => L("未启用"), "loopback" => $"127.0.0.1:{Port(registry.Int("port", -1))}",
                    "external" => L("其他代理地址"), _ => L("未确认")
                };
                Show(L("系统代理"), LF($"应用 {Phase(runtime.Get("systemProxy"))} · Windows {proxy}"));
                if (kernel.Str("phase") == "running")
                {
                    var mode = runtime.Str("mode", L("未确认"));
                    var process = runtime.Str("findProcessMode", L("未确认"));
                    var adapter = host.Get("tunAdapterPresent").ValueKind switch
                    {
                        JsonValueKind.True => L("已检测到"), JsonValueKind.False => L("未检测到"), _ => L("未确认")
                    };
                    Show(L("内核运行信息"), LF($"出站模式 {mode} · 进程识别 {process} · TUN 网卡 {adapter}"));
                }
                var recent = report.Get("recentErrors").Rows().Select(r => $"{Category(r.Str("category"))} × {r.Int("count")}").ToArray();
                if (recent.Length > 0) Show(L("近期错误分类"), string.Join(" · ", recent));
                scroll.ChangeView(null, 0, null, true);
            }
            catch (Exception error) { status.Text = LF($"检查失败 · {error.Message}"); }
            finally { refresh.IsEnabled = true; }
        }
    }
}
