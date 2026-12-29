using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static Client.Views.LocalForms;

namespace Client.Views;

internal sealed partial class ProfilesPage
{
    // Missing fields are unknown. A provider can report a single counter or
    // just an expiry, and that must not turn into a false "all data left".
    private readonly record struct Quota(long Upload, long Download, long Total, long Expires)
    {
        internal static Quota Read(JsonElement source)
        {
            var usage = source.Get("usage");
            return new(usage.Int("upload", -1), usage.Int("download", -1),
                usage.Int("total", -1), source.Int("expire", -1));
        }

        internal long Used => Upload >= 0 && Download >= 0 && Upload <= long.MaxValue - Download
            ? Upload + Download : -1;
        internal long Remaining => Total > 0 && Used >= 0 ? Math.Max(0, Total - Used) : -1;
        internal string Expiry => Expires switch
        {
            0 => L("长期有效"),
            > 0 and <= 253402300799 => Time(Expires * 1000),
            _ => "—"
        };

        internal string Summary(long now, bool remind, out bool warning)
        {
            var low = remind && Remaining >= 0 && Remaining <= Total / 10;
            var soon = remind && Expires > 0 && Expires <= now + 7 * 86400;
            warning = low || soon;
            var messages = new List<string>();
            if (low && Remaining == 0) messages.Add(L("流量已用尽"));
            else if (Remaining >= 0) messages.Add(LF($"剩余 {Format.Bytes(Remaining)}"));
            else if (Used >= 0) messages.Add(LF($"已用 {Format.Bytes(Used)}，总量未知"));
            if (soon) messages.Add(Expires <= now ? L("订阅已到期") : L("7 天内到期"));
            else if (Expires is > 0 and <= 253402300799)
                messages.Add(LF($"{DateTimeOffset.FromUnixTimeSeconds(Expires).ToLocalTime().ToString("yyyy-MM-dd")} 到期"));
            return string.Join(" · ", messages);
        }
    }

    private static string RefreshFailure(JsonElement profile) => profile.Str("updateError") switch
    {
        "" => "",
        "UPSTREAM_UNREACHABLE" => L("更新失败，无法连接订阅服务"),
        "UPSTREAM_HTTP_ERROR" => L("更新失败，请检查订阅地址和服务状态"),
        "INVALID_ARGUMENT" => L("更新失败，请检查订阅地址和配置"),
        var code => LF($"更新失败（{code}）")
    };

    private static string DefaultSchedule(JsonElement profile) =>
        profile.Get("source").Int("serverUpdateHours") is > 0 and <= 168 and var hours
            ? LF($"跟随服务端，每 {hours} 小时") : L("启动时及每 72 小时");

    private async Task EditRefresh(JsonElement profile)
    {
        var prefs = profile.Get("refresh");
        var hours = prefs.Int("hours", -1);
        string[] options = [DefaultSchedule(profile), L("仅手动更新"), L("自定义周期")];
        var mode = Choice(L("自动更新"), options, options[hours switch { 0 => 1, > 0 => 2, _ => 0 }]);
        var interval = Field(L("更新间隔（1 至 168 小时）"), (hours > 0 ? hours : 24).ToString());
        void Sync() => interval.Visibility = mode.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        mode.SelectionChanged += (_, _) => Sync();
        Sync();
        var reminders = new CheckBox
        {
            Content = Label(L("剩余流量不超过 10% 或距离到期不足 7 天时在配置卡片提醒")),
            IsChecked = prefs.Bool("remind", true)
        };
        if (await Edit(this, L("订阅更新"), L("保存"), async () =>
        {
            int? selected = mode.SelectedIndex == 1 ? 0 : null;
            if (mode.SelectedIndex == 2)
            {
                if (!int.TryParse(interval.Text.Trim(), out var value) || value is < 1 or > 168)
                    throw new InvalidOperationException(L("请输入 1 至 168 之间的整数小时数。"));
                selected = value;
            }
            await Call("profiles:set-refresh", profile.Str("id"),
                new { hours = selected, remind = reminders.IsChecked == true });
        }, mode, interval, reminders)) await LoadAsync(default);
    }

    private void SubscriptionDetails(JsonElement profile, Quota quota, string failure, Func<Task> refresh)
    {
        var hours = profile.Get("refresh").Int("hours", -1);
        Detail(L("自动更新"), hours switch
        {
            0 => L("仅手动更新"), > 0 => LF($"每 {hours} 小时"), _ => DefaultSchedule(profile)
        });
        if (hours != 0) Detail(L("下次更新"), Time(profile.Int("nextUpdate")));
        if (failure.Length != 0)
        {
            var error = Label(failure);
            error.Foreground = BrushFor("SystemFillColorCriticalBrush");
            contents.Children.Add(Dashboard.Line(error, ActionButton(L("重试"), refresh)));
        }
        if (quota.Used >= 0 || quota.Total > 0)
            Detail(L("已用 / 总量"), $"{Format.Bytes(quota.Used)} / {Format.Bytes(quota.Total > 0 ? quota.Total : -1)}");
        if (quota.Remaining >= 0)
        {
            contents.Children.Add(new ProgressBar { Maximum = quota.Total, Value = Math.Min(quota.Used, quota.Total) });
            Detail(L("剩余流量"), Format.Bytes(quota.Remaining));
        }
        if (quota.Upload >= 0 || quota.Download >= 0)
            Detail(L("上传 / 下载"), $"{Format.Bytes(quota.Upload)} / {Format.Bytes(quota.Download)}");
        if (quota.Upload < 0 && quota.Download < 0 && quota.Total <= 0)
            Detail(L("套餐流量"), L("服务商未提供"));
        Detail(L("到期时间"), quota.Expires < 0 ? L("服务商未提供") : quota.Expiry);
        contents.Children.Add(Dashboard.Line(Label(L("订阅更新"), true),
            Dashboard.Quiet(L("设置"), () => EditRefresh(profile))));
    }
}
