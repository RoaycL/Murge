using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using static Client.Views.SettingsLayout;
using static Client.Views.LocalForms;

namespace Client.Views;

internal sealed partial class ResourcesPage : EditorPage
{
    private readonly ProvidersPage.Filters filters = new();
    private readonly ContentControl catalog = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    internal Func<string, Task<JsonElement>>? ReadCatalog { get; set; }
    protected override Task LoadAsync(CancellationToken token) => LoadResourcesAsync(token);

    private async Task LoadResourcesAsync(CancellationToken token, bool providersOnly = false)
    {
        var panel = await ProvidersPage.Build(this, true, () => LoadResourcesAsync(default, true), token, filters, ReadCatalog);
        token.ThrowIfCancellationRequested();
        if (filters.Updating) return;
        catalog.Content = panel;
        // A provider refresh should not erase edits in the geodata fields.
        if (providersOnly && HasUnsavedChanges) return;
        var settings = await Call("geodata-settings:get");
        token.ThrowIfCancellationRequested();
        if (providersOnly && HasUnsavedChanges) return;
        ResetEditors();
        Body.Spacing = 12;
        var intro = Hint(L("代理集合、规则集合、重写模块与脚本，以及地理数据库。"));
        intro.Margin = new Thickness(0, 0, 0, 4);
        Body.Children.Add(intro);
        Body.Children.Add(catalog);
        var divider = Divider();
        divider.Margin = new Thickness(0, 14, 0, 6);
        Body.Children.Add(divider);
        BuildGeodata(settings);
    }

    private void BuildGeodata(JsonElement original)
    {
        var enabled = Switch(L("使用此处的地理数据设置"), original.Bool("enabled"));
        AutomationProperties.SetAutomationId(enabled, "GeodataEnabled");
        var dat = Switch(L("使用 GeoData 数据格式"), original.Bool("geodataMode"));
        var loader = new ComboBox
        {
            Header = Hint(L("加载方式")), HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = Ui.Scale(12),
            ItemsSource = new[] { L("标准"), L("节省内存") },
            SelectedIndex = original.Str("geoipMode") == "memconservative" ? 1 : 0
        };
        var auto = Switch(L("自动更新地理数据库"), original.Bool("autoUpdate"));
        var hours = Field(L("更新间隔（1 至 168 小时）"), original.Int("updateIntervalHours", 24).ToString());
        hours.Header = Hint(L("更新间隔（1 至 168 小时）"));
        hours.FontSize = Ui.Scale(12);
        string[] keys = ["geoip", "geosite", "mmdb", "asn"];
        var sources = keys.ToDictionary(k => k, k => Field(k.ToUpperInvariant(), original.Get("geoxUrls").Str(k)));
        var changes = Track();
        changes.Watch(() => (enabled.IsOn, dat.IsOn, auto.IsOn, loader.SelectedIndex, hours.Text));
        foreach (var source in sources.Values) changes.Watch(() => source.Text);
        object Read()
        {
            if (!int.TryParse(hours.Text, out var interval) || interval < 1 || interval > 168)
                throw new InvalidOperationException(L("更新间隔须在 1 至 168 小时之间。"));
            var urls = sources.ToDictionary(pair => pair.Key, pair => pair.Value.Text.Trim());
            if (urls.Values.Any(v => v.Length != 0 && (!Uri.TryCreate(v, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))))
                throw new InvalidOperationException(L("请填写有效的 HTTP 或 HTTPS 地址。"));
            return new
            {
                enabled = enabled.IsOn, geodataMode = dat.IsOn, geoipMode = loader.SelectedIndex == 1 ? "memconservative" : "standard",
                autoUpdate = auto.IsOn, updateIntervalHours = interval, geoxUrls = urls, geoxUrl = original.Str("geoxUrl")
            };
        }
        var show = ActionButton(L("预览 YAML"), async () =>
        {
            var result = await Call("geodata-settings:preview", Read());
            if (IsLoaded) await View(this, L("覆写预览（启用后应用）"), result.GetString() ?? "");
        });
        var save = ActionButton(L("保存"), SaveChanges, true);
        var reset = ActionButton(L("还原"), async () =>
        {
            if (!await Confirm(L("还原地理数据设置"), L("放弃本页未保存的修改并重新读取设置？"))) return;
            await LoadAsync(default);
        });
        save.IsEnabled = false;
        reset.Visibility = Visibility.Collapsed;
        var unsaved = Hint(L("未保存"));
        unsaved.Visibility = Visibility.Collapsed;
        void Invalidate()
        {
            if (!show.IsLoaded) return;
            save.IsEnabled = changes.Changed;
            reset.Visibility = unsaved.Visibility = save.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        }
        foreach (var control in new[] { enabled, dat, auto }) control.Toggled += (_, _) => Invalidate();
        foreach (var field in sources.Values.Append(hours)) field.TextChanged += (_, _) => Invalidate();
        loader.SelectionChanged += (_, _) => Invalidate();
        Body.Children.Add(Dashboard.Line(SectionIntro(L("地理数据设置"),
            L("管理 GeoIP、GeoSite 与 ASN 数据库的匹配方式、加载方式和下载地址。保存后立即应用，订阅文件保持不变。")), reset, 480));
        Body.Children.Add(FieldGroup(L("启用"), enabled));
        // Align the tracks with the input boxes, excluding their headers.
        dat.VerticalAlignment = auto.VerticalAlignment = VerticalAlignment.Bottom;
        Body.Children.Add(FieldGroup(L("匹配模式"), Dashboard.Pair(dat, loader, 460)));
        Body.Children.Add(FieldGroup(L("自动更新"), Dashboard.Pair(auto, hours, 460)));
        var upgrade = ActionButton(L("立即更新"), async () =>
        {
            await Call("mihomo:upgrade-geo");
            await Notice(L("地理数据库"), L("内核已完成更新请求。"));
        });
        Grid Source(string key, string title)
        {
            var field = sources[key];
            field.Header = null;
            field.IsSpellCheckEnabled = false;
            field.FontSize = Ui.Scale(12);
            AutomationProperties.SetName(field, title);
            var label = Label(title);
            label.FontSize = Ui.Scale(12);
            var row = Dashboard.Line(label, field, 370);
            row.ColumnDefinitions[0].Width = new GridLength(Ui.Scale(150));
            row.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
            row.SizeChanged += (_, args) => Grid.SetColumnSpan(field, args.NewSize.Width < 370 ? 2 : 1);
            return row;
        }
        Body.Children.Add(FieldGroup(L("数据库来源"),
            Dashboard.Line(Hint(L("留空时使用默认地址。")), upgrade),
            Source("geoip", L("GeoIP-DAT 数据库")), Divider(),
            Source("mmdb", L("GeoIP-MMDB 数据库")), Divider(),
            Source("geosite", L("GeoSite 数据库")), Divider(),
            Source("asn", L("IP-ASN 数据库"))));
        var inspect = ActionButton(L("查看生效配置"), async () =>
        {
            var inspection = await Call("profiles:inspect-active-config");
            var geo = inspection.Get("sections").Get("geodata");
            await View(this, L("地理数据库"), LF($"原始配置\n{geo.Str("profileYaml")}\n\n运行配置\n{geo.Str("effectiveYaml")}\n{string.Join("\n", Strings(geo.Get("notes")))}"));
        });
        Body.Children.Add(ActionRow(unsaved, inspect, show, save));

        async Task SaveChanges()
        {
            var values = Read();
            IsEnabled = false;
            try
            {
                var latest = await Call("geodata-settings:get");
                if (!show.IsLoaded) return;
                if (!JsonElement.DeepEquals(original, latest))
                    throw new InvalidOperationException(L("地理数据设置已被其他操作修改，请先还原并核对后再保存。"));
                original = await Call("geodata-settings:set", values);
                if (!show.IsLoaded) return;
                changes.AcceptCurrent();
                try { await LoadAsync(default); }
                catch (Exception error)
                {
                    Ui.Window.Report(error, L("地理数据设置已保存，但刷新页面失败"));
                    return;
                }
                if (IsLoaded) await Notice(L("地理数据设置"), L("已保存并应用。"));
            }
            finally { IsEnabled = true; }
        }
    }
}
