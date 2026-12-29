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

    internal static async Task ShowAsync()
    {
        var results = Stack();
        var status = Label("", true);
        AppDialog dialog = null!;
        Button refresh = null!;
        refresh = ActionButton(L("重新检查"), Inspect);
        bool openLogs = false;
        var logs = ActionButton(L("全部日志"), () =>
        {
            openLogs = true;
            dialog.Hide();
            return Task.CompletedTask;
        });
        var panel = Stack(Dashboard.Line(status, Row(logs, refresh), 400), results);
        dialog = Dialog(L("网络诊断"), ScrollContent(panel, 540), width: 620);
        var ready = dialog.ShowAsync();
        _ = Inspect();
        await ready;
        if (openLogs) Navigate("/logs");

        async Task Inspect()
        {
            refresh.IsEnabled = false;
            status.Text = L("正在核对内核与 Windows 监听状态…");
            results.Children.Clear();
            try
            {
                var report = await Call("diagnostics:collect");
                if (Ui.Window.ActiveDialog != dialog) return;
                var host = report.Get("host");
                var runtime = report.Get("runtime");
                var saved = runtime.Get("saved");
                var ports = runtime.Get("ports");
                var kernel = runtime.Get("kernel");
                var service = host.Str("coreService");
                status.Text = report.Get("collectionWarnings").Rows().Any()
                    ? L("部分数据未确认，请查看日志。") : LF($"检查时间 · {DateTime.Now:t}");
                string Phase(JsonElement state) => RuntimePanel.Phase(state.Str("phase"));
                void Show(string title, string value) => results.Children.Add(Stack(Dashboard.Heading(title), Label(value, true)));
                var serviceText = service == "missing" ? L("未安装") : RuntimePanel.Phase(service);
                Show(L("内核与服务"), LF($"内核 {Phase(kernel)} · 服务 {serviceText} · TUN {Phase(runtime.Get("tun"))}"));
                results.Children.Add(Label(saved.Bool("enabled")
                    ? L("本地内核参数覆盖已启用。端口修改需重启内核。")
                    : L("本地参数覆盖已关闭。端口以运行中内核回读为准。"), true));
                foreach (var (kind, title) in new[] { ("mixed", L("混合端口")), ("http", L("HTTP 端口")),
                    ("socks", L("SOCKS5 端口")), ("controller", L("控制器端口")) })
                {
                    var expected = saved.Int(kind + "Port", -1);
                    var current = ports.Int(kind, -1);
                    var value = LF($"本地设置 {Port(expected)} · 运行值 {Port(current)}");
                    string Owner(long port)
                    {
                        var row = host.Get("ports").Rows().FirstOrDefault(r => r.Str("label") == kind && r.Int("port") == port);
                        var pids = string.Join(", ", row.Get("ownerPids").Rows().Select(i => i.ToString()));
                        if (row.Bool("ownedByKernel")) return L("内核正在监听");
                        if (pids.Length != 0) return LF($"监听进程 PID {pids}");
                        return row.Get("ownedByKernel").ValueKind == JsonValueKind.False ? L("未监听") : L("监听状态未确认");
                    }
                    if (current > 0) value += " · " + Owner(current);
                    if (expected > 0 && expected != current)
                    {
                        value += "\n" + LF($"设置端口 {expected} · {Owner(expected)}");
                        if (current >= 0) value += " · " + L("请检查端口占用和重启状态");
                    }
                    Show(title, value);
                }
                var registry = host.Get("systemProxyRegistry");
                var port = registry.Int("port", -1);
                var proxy = registry.Str("target") switch
                {
                    "none" => L("未启用"), "loopback" => $"127.0.0.1:{Port(port)}",
                    "external" => L("其他代理地址"), _ => L("未确认")
                };
                var managed = runtime.Get("systemProxy");
                if (managed.Str("phase") == "enabled" && ports.Int("mixed") > 0 &&
                    registry.Str("target") is "loopback" or "external" or "none" && port != ports.Int("mixed"))
                    proxy += " · " + L("与混合端口不一致，请检查系统代理。");
                Show(L("系统代理"), LF($"应用 {Phase(managed)} · Windows {proxy}"));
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
                var recent = report.Get("recentErrors").Rows().Select(r => $"{r.Str("category")} × {r.Int("count")}").ToArray();
                if (recent.Length > 0) Show(L("近期错误分类"), string.Join(" · ", recent));
            }
            catch (Exception error) { status.Text = LF($"检查失败 · {error.Message}"); }
            finally { refresh.IsEnabled = true; }
        }
    }
}
