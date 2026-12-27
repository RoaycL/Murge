using Microsoft.UI.Xaml.Controls;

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

    protected Button Manage(string title, string message, string channel, params object?[] args) =>
        ActionButton(title, async () =>
        {
            if (_busy || !await Confirm(title, message)) return;
            _busy = true;
            try
            {
                await Call(channel, args);
                if (IsLoaded) await LoadAsync(CancellationToken.None);
            }
            finally { _busy = false; }
        });
}

internal sealed partial class MitmPage : MitmStatusPage
{
    protected override void Display(JsonElement state)
    {
        var settings = state.Get("settings");
        var status = Stack(
            Label(state.Bool("active") ? "HTTPS 解密已生效" : state.Str("inactiveReason", "解密未生效")),
            Label($"本地引擎 · {(state.Get("engine").Bool("running") ? "运行中" : "已停止")}    域名数量 · {state.Get("summary").Get("hostnames").Rows().Count()}", true));
        if (settings.Bool("enabled"))
            status.Children.Add(Manage("关闭 HTTPS 解密", "将停用现有 HTTPS 解密设置，已保存的模块和证书会保留。", "mitm:set-enabled", false));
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
            if (state.Bool("trustSupported") && trusted != JsonValueKind.False)
                certificate.Children.Add(Manage("移除系统信任", "将从系统信任列表中移除此证书，保留本地证书文件。", "mitm:uninstall-ca"));
            if (trusted == JsonValueKind.False)
                certificate.Children.Add(Manage("删除本地证书", "将永久删除本地根证书及对应密钥，无法撤销。", "mitm:delete-ca"));
            Body.Children.Add(Card("本地根证书", certificate));
        }
        else Body.Children.Add(Card("本地根证书", Label("尚无本地证书。", true)));

        Body.Children.Add(Card("本地记录", ActionButton("清空请求记录", async () =>
        {
            if (!await Confirm("清空请求记录", "确定清空当前保留的请求记录吗？")) return;
            await Call("mitm:clear-requests");
            await Notice("清理完成", "已清空本地请求记录。");
        })));
    }
}
