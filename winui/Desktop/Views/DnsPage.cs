using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Client.Views;

internal sealed partial class DnsPage : NativePage
{
    private readonly TextBox domain = new()
    {
        PlaceholderText = "example.com", MaxLength = 253,
        IsSpellCheckEnabled = false, IsTextPredictionEnabled = false
    };
    private readonly ComboBox kind = new()
    {
        Width = Ui.Scale(92), ItemsSource = new[] { "A", "AAAA", "CNAME", "TXT", "MX", "NS", "HTTPS" }, SelectedIndex = 0
    };
    private readonly TextBlock result = Label("");

    public DnsPage()
    {
        AutomationProperties.SetName(domain, L("域名"));
        AutomationProperties.SetName(kind, L("记录类型"));
        ToolTipService.SetToolTip(domain, L("输入域名，通过当前内核查询 DNS 记录。"));
        AutomationProperties.SetLiveSetting(result, AutomationLiveSetting.Polite);
        result.Visibility = Visibility.Collapsed;
        result.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
            result.Visibility = result.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible);
        var run = ActionButton(L("查询"), Query, true);
        run.MinWidth = Ui.Scale(72);
        run.VerticalAlignment = VerticalAlignment.Center;
        domain.KeyDown += async (_, e) =>
        {
            if (e.Key != VirtualKey.Enter) return;
            e.Handled = true;
            if (!run.IsEnabled) return;
            run.IsEnabled = false;
            try { await Query(); }
            catch (Exception error) { Ui.Window.Report(error, L("查询失败")); }
            finally { run.IsEnabled = true; }
        };
        var form = Dashboard.Line(domain, ActionRow(kind, run), stackBelow: 340);
        form.ColumnSpacing = 8;
        Body.Children.Add(Card(L("解析测试"), form, result));
        Body.Children.Add(Card(L("缓存管理"),
            CacheRow(L("清除 DNS 缓存"), L("仅清除当前内核维护的 DNS 缓存。"), async () =>
            {
                await Call("mihomo:flush-dns-cache");
                await Notice(L("清除完成"), L("内核 DNS 缓存已清除。"));
            }),
            new Border { Height = 1, Background = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"] },
            CacheRow(L("清除 Fake-IP 映射"), L("现有映射将失效，后续连接会重新分配。已有连接可能中断。"), async () =>
            {
                if (!await Confirm(L("清除 Fake-IP 映射"), L("现有连接可能中断，确定继续吗？"))) return;
                await Call("mihomo:flush-fakeip-cache");
                await Notice(L("清除完成"), L("Fake-IP 映射已清除。"));
            })));
    }

    private static Grid CacheRow(string title, string hint, Func<Task> clear)
    {
        var name = Dashboard.Heading(title);
        name.FontSize = Ui.Scale(13);
        var description = Label(hint, true);
        description.FontSize = Ui.Scale(11);
        var action = Dashboard.Quiet(L("清除"), clear);
        action.Foreground = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"];
        AutomationProperties.SetName(action, title);
        var text = Stack(name, description);
        text.Spacing = 4;
        var row = Dashboard.Line(text, action);
        row.MinHeight = 45;
        return row;
    }

    protected override Task LoadAsync(CancellationToken token) => Task.CompletedTask;

    private async Task Query()
    {
        var host = domain.Text.Trim().TrimEnd('.');
        var type = (string)kind.SelectedItem;
        result.Text = "";
        try { host = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(host); }
        catch (ArgumentException) { throw new ArgumentException(L("请输入有效域名，例如 example.com。")); }
        if (host.Length > 253 || Uri.CheckHostName(host) != UriHostNameType.Dns)
            throw new ArgumentException(L("请只输入域名，例如 example.com，不要包含协议、端口或路径。"));
        result.Text = LF($"正在查询 {host} 的 {type} 记录…");
        try
        {
            var answer = await Call("mihomo:dns-query", host, type);
            if (!IsLoaded) return;
            var status = answer.Int("Status", -1);
            var records = answer.Get("Answer").Rows().Select(record =>
                LF($"{record.Str("name")}   {record.Str("data")}   TTL {record.Int("TTL")} 秒   TYPE {record.Int("type")}")).ToArray();
            var summary = status switch
            {
                0 => records.Length == 0 ? L("无匹配记录") : LF($"共 {records.Length} 条记录"),
                2 => L("服务器解析失败"),
                3 => L("域名不存在"),
                5 => L("服务器拒绝查询"),
                _ => LF($"解析失败，状态码 {status}")
            };
            result.Text = string.Join("\n", records.Prepend($"{host}   {type}   ·   {summary}"));
        }
        catch
        {
            result.Text = LF($"{host} 查询失败。");
            throw;
        }
    }
}
