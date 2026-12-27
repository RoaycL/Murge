using Microsoft.UI.Xaml.Controls;
using static Client.Views.LocalForms;

namespace Client.Views;

// Both pages show the same saved state and re-read it after a change.
internal abstract partial class MitmStatusPage : NativePage
{
    private bool _busy;

    protected sealed override async Task LoadAsync(CancellationToken token)
    {
        var snapshot = await Call("mitm:get-state");
        token.ThrowIfCancellationRequested();
        Body.Children.Clear();
        Display(snapshot);
    }

    protected abstract void Display(JsonElement state);

    protected async Task Apply(string channel, params object?[] args)
    {
        if (_busy) throw new InvalidOperationException("正在应用其他更改，请稍后再试。");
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
    protected override void Display(JsonElement state)
    {
        var settings = state.Get("settings");
        var status = Stack(
            Label(state.Bool("active") ? "HTTPS 解密已生效" : state.Str("inactiveReason", "解密未生效")),
            Label(settings.Bool("enabled")
                ? $"本地引擎 · {(state.Get("engine").Bool("running") ? "运行中" : "已停止")}    域名数量 · {state.Get("summary").Get("hostnames").Rows().Count()}"
                : "仅在开启后才会处理所选域名的 HTTPS 流量。", true));
        if (settings.Bool("enabled"))
            status.Children.Add(Manage("关闭 HTTPS 解密", "将停用现有 HTTPS 解密设置，已保存的模块和证书会保留。", "mitm:set-enabled", false));
        else if (state.Get("ca").Bool("trusted") && !settings.Bool("skipServerCertVerify"))
            status.Children.Add(Manage("开启 HTTPS 解密", "仅用于你自己的设备和获授权的流量。请先核对下方生效域名及模块范围。", "mitm:set-enabled", true));
        if (settings.Bool("skipServerCertVerify"))
        {
            status.Children.Add(Label("当前已跳过服务器证书验证。"));
            status.Children.Add(Manage("恢复证书验证", "恢复后将拒绝服务器证书无效的连接。", "mitm:set-skip-verify", false));
        }
        Body.Children.Add(Card("运行状态", status));

        var ca = state.Get("ca");
        if (ca.ValueKind == JsonValueKind.Object)
        {
            var trusted = ca.Get("trusted").ValueKind;
            var trust = trusted switch
            {
                JsonValueKind.True => "系统已信任",
                JsonValueKind.False => "系统未信任",
                _ => "无法确认系统信任状态"
            };
            var certificate = Stack(Label($"{ca.Str("commonName")} · {trust}"),
                Label($"SHA-256  {ca.Str("fingerprint")}", true));
            if (ca.Int("notAfter") > 0)
                certificate.Children.Add(Label($"有效期至 {DateTimeOffset.FromUnixTimeMilliseconds(ca.Int("notAfter")).LocalDateTime:yyyy-MM-dd}", true));
            certificate.Children.Add(ActionButton("导出公有证书", async () =>
            {
                if ((await Call("mitm:export-ca")).Bool("saved")) await Notice("导出完成", "已保存公有证书，不包含私钥。");
            }));
            if (state.Bool("trustSupported") && trusted != JsonValueKind.False)
                certificate.Children.Add(Manage("移除系统信任", "将从系统信任列表中移除此证书，保留本地证书文件。", "mitm:uninstall-ca"));
            if (state.Bool("trustSupported") && trusted == JsonValueKind.False)
                certificate.Children.Add(Manage("在当前账户中信任", $"仅在自己的设备上继续。此操作会更改当前 Windows 用户的根证书信任列表，请先核对指纹。\n{ca.Str("fingerprint")}", "mitm:install-ca"));
            if (trusted == JsonValueKind.False)
                certificate.Children.Add(Manage("删除本地证书", "将永久删除本地根证书及对应密钥，无法撤销。", "mitm:delete-ca"));
            Body.Children.Add(Card("本地根证书", certificate));
        }
        else Body.Children.Add(Card("本地根证书", Label("尚无本地证书。", true),
            Manage("生成本地证书", "将在本机生成根证书。系统信任和 HTTPS 解密需要分别确认。", "mitm:generate-ca")));

        var hosts = Strings(settings.Get("hostnames"));
        var disabled = Strings(settings.Get("disabledHostnames")).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var effective = Strings(state.Get("summary").Get("hostnames"));
        Body.Children.Add(Card("域名范围",
            Label($"手动配置 {hosts.Length} 项，停用 {disabled.Count} 项。模块也可提供域名。", true),
            Row(ActionButton("编辑域名", async () =>
            {
                var box = Field("手动配置，每行一个域名", string.Join("\n", hosts), 8);
                var off = Field("停用项，每行一个域名", string.Join("\n", disabled), 4);
                await Edit(this, "编辑域名范围", "保存", async () =>
                {
                    var next = Lines(Document(box));
                    var exclusions = Lines(Document(off));
                    if (exclusions.Except(next, StringComparer.OrdinalIgnoreCase).Any())
                        throw new ArgumentException("停用项必须包含在手动配置列表中。");
                    await Apply("mitm:set-hostnames", next, exclusions);
                }, box, off);
            }), ActionButton("查看合并结果", () => View(this, "合并后的配置域名",
                effective.Length == 0 ? "没有配置域名。" : string.Join("\n", effective))),
                ActionButton("管理模块", () => { Navigate("rewrite"); return Task.CompletedTask; }))));
        var http2 = settings.Bool("http2");
        var quic = settings.Bool("blockQuic");
        Body.Children.Add(Card("协议设置",
            Label($"当前配置：HTTP/2 {(http2 ? "已启用" : "已停用")}，QUIC {(quic ? "已禁用" : "已允许")}。", true),
            Row(Manage(http2 ? "停用 HTTP/2" : "启用 HTTP/2", "仅影响新建连接。", "mitm:set-http2", !http2),
                Manage(quic ? "允许 QUIC" : "禁用 QUIC", "更改此设置可能影响域名范围内的连接。", "mitm:set-block-quic", !quic))));
        Body.Children.Add(Card("本地记录", Row(ActionButton("查看请求摘要", async () =>
        {
            var rows = (await Call("mitm:recent-requests")).Rows().ToArray();
            await View(this, "最近请求", rows.Length == 0 ? "暂无请求记录。" : string.Join("\n", rows.Select(r =>
                $"{Time(r.Int("time"))}  {r.Str("method")}  {r.Str("host")}  {r.Int("status")}  {r.Int("durationMs")} ms")));
        }), ActionButton("清空请求记录", async () =>
        {
            if (!await Confirm("清空请求记录", "确定清空当前保留的请求记录吗？")) return;
            await Call("mitm:clear-requests");
            await Notice("清理完成", "已清空本地请求记录。");
        }))));
    }
}
