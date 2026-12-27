using System.Globalization;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace Client.Views;

internal sealed partial class DnsPage : NativePage
{
    private readonly TextBox domain = new()
    {
        Header = "域名", PlaceholderText = "example.com", Width = 255, MaxLength = 253,
        IsSpellCheckEnabled = false, IsTextPredictionEnabled = false
    };
    private readonly ComboBox kind = new()
    {
        Header = "记录类型", ItemsSource = new[] { "A", "AAAA", "CNAME", "TXT", "MX", "NS", "HTTPS" }, SelectedIndex = 0
    };
    private readonly TextBlock result = Label("输入域名，通过当前内核查询 DNS 记录。");

    public DnsPage()
    {
        AutomationProperties.SetLiveSetting(result, AutomationLiveSetting.Polite);
        var run = ActionButton("查询", Query, true);
        domain.KeyDown += async (_, e) =>
        {
            if (e.Key != VirtualKey.Enter) return;
            e.Handled = true;
            if (!run.IsEnabled) return;
            run.IsEnabled = false;
            try { await Query(); }
            catch (Exception error) { Ui.Window.Report(error, "查询失败"); }
            finally { run.IsEnabled = true; }
        };
        Body.Children.Add(Card("解析测试", Row(domain, kind, run), result));
        Body.Children.Add(Card("缓存管理", Label("清除 Fake-IP 映射可能影响已有连接。", true),
            Row(ActionButton("清除 DNS 缓存", async () =>
            {
                await Call("mihomo:flush-dns-cache");
                await Notice("清除完成", "内核 DNS 缓存已清除。");
            }),
            ActionButton("清除 Fake-IP 映射", async () =>
            {
                if (!await Confirm("清除 Fake-IP 映射", "现有连接可能中断，确定继续吗？")) return;
                await Call("mihomo:flush-fakeip-cache");
                await Notice("清除完成", "Fake-IP 映射已清除。");
            }))));
    }

    protected override Task LoadAsync(CancellationToken token) => Task.CompletedTask;

    private async Task Query()
    {
        var host = domain.Text.Trim().TrimEnd('.');
        var type = (string)kind.SelectedItem;
        result.Text = "";
        try { host = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(host); }
        catch (ArgumentException) { throw new ArgumentException("请输入有效域名，例如 example.com。"); }
        if (host.Length > 253 || Uri.CheckHostName(host) != UriHostNameType.Dns)
            throw new ArgumentException("请只输入域名，例如 example.com，不要包含协议、端口或路径。");
        result.Text = $"正在查询 {host} 的 {type} 记录…";
        try
        {
            var answer = await Call("mihomo:dns-query", host, type);
            if (!IsLoaded) return;
            var status = answer.Int("Status", -1);
            var records = answer.Get("Answer").Rows().Select(record =>
                $"{record.Str("name")}   {record.Str("data")}   TTL {record.Int("TTL")} 秒   TYPE {record.Int("type")}").ToArray();
            var summary = status switch
            {
                0 => records.Length == 0 ? "无匹配记录" : $"共 {records.Length} 条记录",
                2 => "服务器解析失败",
                3 => "域名不存在",
                5 => "服务器拒绝查询",
                _ => $"解析失败，状态码 {status}"
            };
            result.Text = string.Join("\n", records.Prepend($"{host}   {type}   ·   {summary}"));
        }
        catch
        {
            result.Text = $"{host} 查询失败。";
            throw;
        }
    }
}
