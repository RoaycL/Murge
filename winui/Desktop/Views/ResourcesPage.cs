using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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
        Body.Children.Add(Label(L("代理集合、规则集合、重写模块与脚本，以及地理数据库。"), true));
        Body.Children.Add(catalog);
        Body.Children.Add(new Border
        {
            Margin = new Thickness(0, 24, 0, 0), Height = 1,
            Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"]
        });
        Body.Children.Add(Stack(Dashboard.Heading(L("地理数据设置")),
            Label(L("管理 GeoIP、GeoSite 与 ASN 数据库的匹配方式、加载方式和下载地址。保存后立即应用，订阅文件保持不变。"), true)));
        BuildGeodata(settings);
    }

    private void BuildGeodata(JsonElement original)
    {
        static ToggleSwitch Toggle(string name, bool value)
        {
            var toggle = new ToggleSwitch { OnContent = name, OffContent = name, IsOn = value };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(toggle, name);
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
        var preview = Field(L("覆写预览（启用后应用）"), "", 9);
        preview.IsReadOnly = true;
        preview.Visibility = Visibility.Collapsed;
        var show = new Button { Content = L("预览 YAML") };
        int generation = 0;
        var save = ActionButton(L("保存"), SaveChanges, true);
        var reset = ActionButton(L("还原"), async () =>
        {
            if (!await Confirm(L("还原地理数据设置"), L("放弃本页未保存的修改并重新读取设置？"))) return;
            await LoadAsync(default);
        });
        save.IsEnabled = reset.IsEnabled = false;
        void Invalidate()
        {
            if (!show.IsLoaded) return;
            generation++;
            save.IsEnabled = reset.IsEnabled = changes.Changed;
            preview.Visibility = Visibility.Collapsed;
        }
        foreach (var control in new[] { enabled, dat, auto }) control.Toggled += (_, _) => Invalidate();
        foreach (var field in sources.Values.Append(hours)) field.TextChanged += (_, _) => Invalidate();
        loader.SelectionChanged += (_, _) => Invalidate();
        show.Click += async (_, _) =>
        {
            int request = generation;
            show.IsEnabled = false;
            try
            {
                var result = await Call("geodata-settings:preview", Read());
                if (request == generation) preview.Text = result.GetString() ?? "";
            }
            catch (Exception error) { if (request == generation) preview.Text = error.Message; }
            finally { show.IsEnabled = true; }
            if (request != generation || !show.IsLoaded) return;
            preview.Visibility = Visibility.Visible;
            preview.StartBringIntoView();
        };
        Body.Children.Add(Card(L("启用"), enabled));
        Body.Children.Add(Card(L("匹配模式"), Dashboard.Pair(dat, loader, 530)));
        Body.Children.Add(Card(L("自动更新"), Dashboard.Pair(auto, hours, 530)));
        Body.Children.Add(Card(L("数据库来源"), Label(L("留空时使用默认地址。"), true),
            Dashboard.Pair(sources["geoip"], sources["geosite"], 530),
            Dashboard.Pair(sources["mmdb"], sources["asn"], 530), Row(show, reset, save), preview));
        Body.Children.Add(Row(ActionButton(L("立即更新"), async () =>
        {
            await Call("mihomo:upgrade-geo");
            await Notice(L("地理数据库"), L("内核已完成更新请求。"));
        }), ActionButton(L("查看生效配置"), async () =>
        {
            var inspection = await Call("profiles:inspect-active-config");
            var geo = inspection.Get("sections").Get("geodata");
            await View(this, L("地理数据库"), LF($"原始配置\n{geo.Str("profileYaml")}\n\n运行配置\n{geo.Str("effectiveYaml")}\n{string.Join("\n", Strings(geo.Get("notes")))}"));
        })));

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
