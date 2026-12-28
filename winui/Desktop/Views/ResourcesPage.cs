using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using static Client.Views.LocalForms;

namespace Client.Views;

internal sealed partial class ResourcesPage : EditorPage
{
    private readonly ProvidersPage.Filters filters = new();
    private readonly ContentControl catalog = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    protected override Task LoadAsync(CancellationToken token) => LoadResourcesAsync(token);

    private async Task LoadResourcesAsync(CancellationToken token, bool providersOnly = false)
    {
        var panel = await ProvidersPage.Build(this, true, () => LoadResourcesAsync(default, true), token, filters);
        token.ThrowIfCancellationRequested();
        if (filters.Updating) return;
        catalog.Content = panel;
        // A provider refresh should not erase edits in the geodata fields.
        if (providersOnly && HasUnsavedChanges) return;
        var settings = await Call("geodata-settings:get");
        token.ThrowIfCancellationRequested();
        if (providersOnly && HasUnsavedChanges) return;
        ResetEditors();
        Body.Children.Add(SettingsLayout.Hint(L("代理集合、规则集合、重写模块与脚本，以及地理数据库。")));
        Body.Children.Add(catalog);
        Body.Children.Add(new Border
        {
            Margin = new Thickness(0, 10, 0, 2), Height = 1,
            Background = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"]
        });
        BuildGeodata(settings);
    }

    private void BuildGeodata(JsonElement original)
    {
        static ToggleSwitch Toggle(string name, bool value)
        {
            TextBlock Caption() => new()
            {
                Text = name, Margin = new Thickness(8, 0, 0, 0), FontSize = Ui.Scale(12),
                TextWrapping = TextWrapping.Wrap
            };
            var toggle = new ToggleSwitch
            {
                OnContent = Caption(), OffContent = Caption(), IsOn = value, MinWidth = 0
            };
            AutomationProperties.SetName(toggle, name);
            return toggle;
        }
        var enabled = Toggle(L("使用此处的地理数据设置"), original.Bool("enabled"));
        var dat = Toggle(L("使用 GeoData 数据格式"), original.Bool("geodataMode"));
        var loader = Choice(L("加载方式"), new[] { "standard", "memconservative" }, original.Str("geoipMode"));
        var auto = Toggle(L("自动更新地理数据库"), original.Bool("autoUpdate"));
        var hours = Field(L("更新间隔（1 至 168 小时）"), original.Int("updateIntervalHours", 24).ToString());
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
                enabled = enabled.IsOn, geodataMode = dat.IsOn, geoipMode = (string)loader.SelectedItem,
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
        var unsaved = SettingsLayout.Hint(L("未保存"));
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
        Body.Children.Add(Dashboard.Line(SettingsLayout.SectionIntro(L("地理数据设置"),
            L("管理 GeoIP、GeoSite 与 ASN 数据库的匹配方式、加载方式和下载地址。保存后立即应用，订阅文件保持不变。")), reset, 480));
        Body.Children.Add(SettingsLayout.FieldGroup(L("启用"), enabled));
        Body.Children.Add(SettingsLayout.FieldGroup(L("匹配模式"), Dashboard.Pair(dat, loader, 460)));
        Body.Children.Add(SettingsLayout.FieldGroup(L("自动更新"), Dashboard.Pair(auto, hours, 460)));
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
            row.ColumnDefinitions[0].Width = new GridLength(Ui.Scale(135));
            row.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
            row.SizeChanged += (_, args) => Grid.SetColumnSpan(field, args.NewSize.Width < 370 ? 2 : 1);
            return row;
        }
        Body.Children.Add(SettingsLayout.FieldGroup(L("数据库来源"),
            Dashboard.Line(SettingsLayout.Hint(L("留空时使用默认地址。")), upgrade),
            Source("geoip", L("GeoIP-DAT 数据库")), SettingsLayout.Divider(),
            Source("mmdb", L("GeoIP-MMDB 数据库")), SettingsLayout.Divider(),
            Source("geosite", L("GeoSite 数据库")), SettingsLayout.Divider(),
            Source("asn", L("IP-ASN 数据库"))));
        var inspect = ActionButton(L("查看生效配置"), async () =>
        {
            var inspection = await Call("profiles:inspect-active-config");
            var geo = inspection.Get("sections").Get("geodata");
            await View(this, L("地理数据库"), LF($"原始配置\n{geo.Str("profileYaml")}\n\n运行配置\n{geo.Str("effectiveYaml")}\n{string.Join("\n", Strings(geo.Get("notes")))}"));
        });
        Body.Children.Add(Dashboard.Line(inspect, Row(show, unsaved, save), 440));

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
