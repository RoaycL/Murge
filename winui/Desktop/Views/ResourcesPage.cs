using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static Client.Views.LocalForms;

namespace Client.Views;

internal sealed partial class ResourcesPage : NativePage
{
    private readonly ProvidersPage.Filters filters = new();

    protected override async Task LoadAsync(CancellationToken token)
    {
        var panel = await ProvidersPage.Build(this, true, () => LoadAsync(default), token, filters);
        var settings = await Call("geodata-settings:get");
        token.ThrowIfCancellationRequested();
        if (filters.Updating) return;
        Body.Children.Clear();
        Body.Children.Add(panel);
        Body.Children.Add(Card("地理数据库",
            Label(settings.Bool("enabled") ? $"已启用自定义设置   ·   {settings.Str("geoipMode")}" : "使用配置中的数据库设置。", true),
            Row(ActionButton("编辑设置", () => EditGeodata(settings)),
                ActionButton("立即更新", async () =>
                {
                    await Call("mihomo:upgrade-geo");
                    await LoadAsync(default);
                    await Notice("地理数据库", "内核已完成更新请求。");
                }), ActionButton("查看生效配置", async () =>
                {
                    var inspection = await Call("profiles:inspect-active-config");
                    var geo = inspection.Get("sections").Get("geodata");
                    await View(this, "地理数据库", $"原始配置\n{geo.Str("profileYaml")}\n\n运行配置\n{geo.Str("effectiveYaml")}\n{string.Join("\n", Strings(geo.Get("notes")))}");
                }))));
    }

    private async Task EditGeodata(JsonElement original)
    {
        var enabled = new CheckBox { Content = "启用地理数据库覆写", IsChecked = original.Bool("enabled") };
        var dat = new CheckBox { Content = "启用 Geodata 模式", IsChecked = original.Bool("geodataMode") };
        var loader = Choice("加载方式", new[] { "standard", "memconservative" }, original.Str("geoipMode"));
        var auto = new CheckBox { Content = "自动更新", IsChecked = original.Bool("autoUpdate") };
        var hours = Field("更新间隔（1 至 168 小时）", original.Int("updateIntervalHours", 24).ToString());
        string[] keys = ["geoip", "geosite", "mmdb", "asn"];
        var sources = keys.ToDictionary(k => k, k => Field(k.ToUpperInvariant(), original.Get("geoxUrls").Str(k)));
        object Read()
        {
            if (!int.TryParse(hours.Text, out var interval) || interval < 1 || interval > 168)
                throw new InvalidOperationException("更新间隔须在 1 至 168 小时之间。");
            var urls = sources.ToDictionary(pair => pair.Key, pair => pair.Value.Text.Trim());
            if (urls.Values.Any(v => v.Length != 0 && (!Uri.TryCreate(v, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))))
                throw new InvalidOperationException("请填写有效的 HTTP 或 HTTPS 地址。");
            return new
            {
                enabled = enabled.IsChecked == true, geodataMode = dat.IsChecked == true, geoipMode = (string)loader.SelectedItem,
                autoUpdate = auto.IsChecked == true, updateIntervalHours = interval, geoxUrls = urls, geoxUrl = original.Str("geoxUrl")
            };
        }
        var preview = Field("覆写预览（启用后应用）", "", 9);
        preview.IsReadOnly = true;
        preview.Visibility = Visibility.Collapsed;
        var show = new Button { Content = "预览 YAML" };
        int generation = 0;
        void Invalidate()
        {
            generation++;
            preview.Visibility = Visibility.Collapsed;
        }
        foreach (var control in new[] { enabled, dat, auto }) control.Click += (_, _) => Invalidate();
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
        if (await Edit(this, "编辑地理数据库", "保存", async () => { await Call("geodata-settings:set", Read()); },
            enabled, dat, loader, auto, hours, Label("数据源地址留空时使用默认地址。", true),
            sources["geoip"], sources["geosite"], sources["mmdb"], sources["asn"], show, preview)) await LoadAsync(default);
    }
}
