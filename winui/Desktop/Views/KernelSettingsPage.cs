using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using static Client.Views.SettingsLayout;
using System.Text.Json.Nodes;

namespace Client.Views;

internal static class SettingsLayout
{
    internal static TextBlock Hint(string text) => new()
    {
        Text = text, Style = StyleFor("ColumnLabel"), FontSize = Ui.Scale(11), TextWrapping = TextWrapping.Wrap
    };

    internal static Border Divider() => new()
    {
        Height = 1, Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"]
    };

    internal static StackPanel SectionIntro(string name, string description)
    {
        var heading = Dashboard.Heading(name);
        heading.FontSize = Ui.Scale(15);
        return new StackPanel { Spacing = 4, Children = { heading, Hint(description) } };
    }

    internal static Border FieldGroup(string title, params UIElement[] fields)
    {
        var panel = Stack(fields);
        panel.Spacing = 8;
        panel.Children.Insert(0, Hint(title));
        var card = Card("", panel);
        card.CornerRadius = new CornerRadius(10);
        card.Padding = new Thickness(12, 8, 12, 12);
        return card;
    }

    internal static Grid Fields(params Control[] fields)
    {
        foreach (var field in fields)
        {
            field.FontSize = Ui.Scale(12);
            if (field is ComboBox combo)
            {
                combo.HorizontalAlignment = HorizontalAlignment.Stretch;
                if (combo.Header is string header) combo.Header = Hint(header);
            }
            if (field is TextBox text && text.Header is string label) text.Header = Hint(label);
        }
        return TileGrid(fields, 190, 10);
    }
}

internal sealed partial class KernelSettingsPage : NativePage
{
    protected override async Task LoadAsync(CancellationToken token)
    {
        var manager = await Call("kernel-manager:get-state");
        var settings = await Call("core-settings:get");
        var interfaces = await Call("app:list-network-interfaces");
        token.ThrowIfCancellationRequested();
        Body.Children.Clear();
        Body.Children.Add(Hint("内核随应用运行，可切换稳定版、预览版、Smart 或指定版本。"));
        Body.Children.Add(VersionCard(manager));
        Body.Children.Add(Divider());
        Body.Children.Add(SectionIntro("内核运行设置", "管理日志级别、IPv6、并发连接、延迟计算、进程识别、出站网卡和监听端口。启用后会覆盖配置文件中的对应设置。"));

        var form = new SettingsForm(settings, this);
        var network = new ComboBox { Header = "出站网卡", IsEditable = true, PlaceholderText = "自动选择", MinWidth = 200, MaxWidth = 340 };
        foreach (var item in interfaces.Rows()) network.Items.Add(item.GetString());
        network.Text = settings.Str("interfaceName");
        var submit = form.Actions("core-settings:set", "内核设置已保存。重启内核后应用端口和运行参数。", "core-settings:preview",
            prepare: model =>
            {
                model["interfaceName"] = (network.Text ?? "").Trim();
                string[] keys = ["mixedPort", "httpPort", "socksPort", "controllerPort"];
                if (keys.Select(key => model[key]!.GetValue<int>()).Distinct().Count() != keys.Length)
                    throw new InvalidOperationException("混合、HTTP、SOCKS5 和控制器端口不能重复。");
            });
        NumberBox Port(string key, string title, double width = 154)
        {
            var field = form.Number(key, title);
            field.Header = null;
            field.Width = width;
            AutomationProperties.SetName(field, title);
            return field;
        }
        static Grid Setting(string title, string hint, FrameworkElement control, int threshold = 360)
        {
            var heading = Dashboard.Heading(title);
            heading.FontSize = Ui.Scale(12);
            var text = new StackPanel { Spacing = 2, Children = { heading, Hint(hint) } };
            return Dashboard.Line(text, control, threshold);
        }

        Body.Children.Add(form.Flag("enabled", "使用本地内核参数覆盖订阅"));
        var host = form.Pick("controllerHost", "控制器监听地址", ("127.0.0.1", "127.0.0.1（仅本机）"), ("0.0.0.0", "0.0.0.0（所有网卡）"));
        host.Header = null;
        host.FontSize = Ui.Scale(12);
        AutomationProperties.SetName(host, "控制器监听地址");
        Body.Children.Add(FieldGroup("监听与控制器",
            Hint("端口设置在下次重启内核后生效。请输入 1024–65535 之间互不重复的数值。"),
            Setting("混合端口", "系统代理与应用内服务统一使用", Port("mixedPort", "混合端口")), Divider(),
            Setting("SOCKS 端口", "独立 SOCKS5 入口", Port("socksPort", "SOCKS5 端口")), Divider(),
            Setting("HTTP 端口", "独立 HTTP 代理入口", Port("httpPort", "HTTP 端口")), Divider(),
            Setting("控制器监听", "选择监听网卡并填写端口", Row(host, Port("controllerPort", "控制器端口", 112)), 510), Divider(),
            Row(form.Flag("controllerPanel", "使用内核面板"), form.Flag("allowLan", "允许局域网访问代理端口")),
            Hint("仅在可信网络向其他设备开放代理和控制器。代理端口的局域网开关即时生效。")));
        network.MinWidth = 160;
        Body.Children.Add(FieldGroup("运行参数",
            Fields(form.Pick("logLevel", "日志级别", ("silent", "静默"), ("error", "错误"), ("warning", "警告"), ("info", "信息"), ("debug", "调试")),
                form.Pick("findProcessMode", "匹配进程", ("off", "关闭"), ("strict", "按需"), ("always", "始终")), network),
            Hint("本组参数仅在启用本地覆盖后生效。出站网卡留空时自动选择。"),
            Fields(form.Flag("ipv6", "IPv6"), form.Flag("tcpConcurrent", "TCP 并发连接"), form.Flag("unifiedDelay", "统一延迟")),
            Row(form.Flag("storeSelected", "记住策略组选择"), form.Flag("storeFakeIp", "保留 Fake-IP 映射"))));
        submit.HorizontalAlignment = HorizontalAlignment.Right;
        Body.Children.Add(submit);
        Body.Children.Add(Card("相关配置", Row(SettingsForm.Inspect("core", "内核"),
            ActionButton("地理数据库", () => { Navigate("/resources"); return Task.CompletedTask; }))));
    }

    private Border VersionCard(JsonElement initial)
    {
        var summary = Dashboard.Heading("");
        summary.FontSize = Ui.Scale(15);
        var detail = Label("", true);
        var versions = new ComboBox { Header = "指定版本", MinWidth = 184, MaxWidth = 300 };
        var versionArea = new StackPanel { Spacing = 8 };
        var controls = new ContentControl { Content = versionArea, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var channel = new ComboBox
        {
            ItemsSource = new[] { "稳定版", "预览版", "Smart" },
            PlaceholderText = "使用指定版本", MinWidth = 154
        };
        string[] channels = ["stable", "preview", "smart"];
        void Display(JsonElement state)
        {
            summary.Text = state.Str("effectiveVersion", state.Str("stableVersion", "内置稳定版"));
            channel.SelectedIndex = Array.IndexOf(channels, state.Str("channel"));
            var active = state.Str("installing");
            detail.Text = active.Length > 0 ? $"正在准备 {active}" : state.Str("error");
            detail.Visibility = detail.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            var available = state.Get("versions").Rows().Select(v => v.GetString()).ToArray();
            versions.ItemsSource = available;
            versions.IsEnabled = available.Length > 0;
            versions.PlaceholderText = available.Length > 0 ? "请选择版本" : "先获取版本列表";
            versions.SelectedItem = state.Str("specificVersion");
            controls.Visibility = state.Bool("specificVersionsSupported") ? Visibility.Visible : Visibility.Collapsed;
        }
        bool busy = false;
        async Task Update(string operation, params object?[] args)
        {
            if (busy) return;
            busy = true;
            controls.IsEnabled = false;
            detail.Text = "正在处理，请稍候…";
            detail.Visibility = Visibility.Visible;
            try { Display(await Call(operation, args)); }
            catch
            {
                detail.Text = "操作失败，请刷新确认当前版本。";
                throw;
            }
            finally { controls.IsEnabled = true; busy = false; }
        }
        var change = ActionButton("切换通道", async () =>
        {
            if (channel.SelectedIndex < 0) return;
            await Update("kernel-manager:set-channel", channels[channel.SelectedIndex]);
        });
        change.IsEnabled = false;
        channel.SelectionChanged += (_, _) => change.IsEnabled = channel.SelectedIndex >= 0;
        AutomationProperties.SetName(channel, "内核通道");
        var manage = new Microsoft.UI.Xaml.Controls.Primitives.ToggleButton { Content = "管理版本" };
        var specific = new StackPanel { Visibility = Visibility.Collapsed };
        manage.Checked += (_, _) => specific.Visibility = Visibility.Visible;
        manage.Unchecked += (_, _) => specific.Visibility = Visibility.Collapsed;
        var commands = Row(channel, change, manage);
        commands.HorizontalAlignment = HorizontalAlignment.Right;
        versionArea.Children.Add(commands);
        var install = ActionButton("安装并切换", async () =>
        {
            if (versions.SelectedItem is not string tag) return;
            if (await Confirm("切换内核", $"将下载并校验 {tag}，切换时连接可能短暂中断。"))
                await Update("kernel-manager:install", tag);
        });
        install.IsEnabled = false;
        versions.SelectionChanged += (_, _) => install.IsEnabled = versions.SelectedIndex >= 0;
        specific.Children.Add(Row(versions, ActionButton("获取版本列表", () => Update("kernel-manager:list-versions")), install));
        versionArea.Children.Add(specific);
        Display(initial);
        var current = new StackPanel { Spacing = 5, Children = { Hint("当前内核"), summary } };
        return Card("", Dashboard.Line(current, controls, stackBelow: 610), detail);
    }
}

// Each editor starts with the full model so controls leave unrelated settings intact.
internal sealed class SettingsForm(JsonElement source, NativePage page)
{
    private readonly List<Action<JsonObject>> _read = [];

    public static Expander Group(string title, params UIElement[] fields) => new()
    {
        Header = title, Content = Stack(fields),
        HorizontalAlignment = HorizontalAlignment.Stretch,
        HorizontalContentAlignment = HorizontalAlignment.Stretch
    };

    public static Button Inspect(string section, string title) => ActionButton($"查看{title}生效配置", async () =>
    {
        var inspection = await Call("profiles:inspect-active-config");
        var values = inspection.Get("sections").Get(section);
        var lines = new List<string> { inspection.Str("profileName", "当前无活动配置") };
        lines.AddRange(inspection.Get("diagnostics").Rows().Select(issue => issue.Str("message")));
        lines.AddRange(values.Get("notes").Rows().Select(note => note.ToString()));
        var keys = values.Get("managedKeys").Rows().Select(k => k.GetString()).ToArray();
        if (keys.Length > 0) lines.Add($"应用管理的字段 · {string.Join("、", keys)}");
        lines.Add($"\n订阅原值\n{values.Str("profileYaml")}");
        lines.Add($"\n合并结果\n{values.Str("effectiveYaml")}");
        await Notice($"{title}生效配置", SafePreview(string.Join("\n", lines)));
    });

    private static string SafePreview(string text) => string.Join("\n", text.Split('\n').Select(line =>
        line.Contains("://") && line.Contains('@') ? "（已隐藏认证地址）" : line));

    public CheckBox Flag(string key, string label)
    {
        var field = new CheckBox { Content = label, IsChecked = source.Bool(key), MinWidth = 0 };
        _read.Add(model => model[key] = field.IsChecked == true);
        return field;
    }

    public ComboBox Pick(string key, string label, params (string Value, string Caption)[] items)
    {
        var field = new ComboBox
        {
            Header = label, MinWidth = 146, ItemsSource = items.Select(i => i.Caption).ToArray(),
            SelectedIndex = Array.FindIndex(items, item => item.Value == source.Str(key))
        };
        _read.Add(model =>
        {
            if (field.SelectedIndex >= 0) model[key] = items[field.SelectedIndex].Value;
        });
        return field;
    }

    public NumberBox Number(string key, string label, int min = 1024, int max = 65535)
    {
        var field = new NumberBox
        {
            Header = label, Minimum = min, Maximum = max, Value = source.Int(key),
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, Width = 132
        };
        _read.Add(model =>
        {
            if (!double.IsInteger(field.Value) || field.Value < min || field.Value > max)
                throw new InvalidOperationException($"{label}必须为 {min} 至 {max} 的整数。");
            model[key] = (int)field.Value;
        });
        return field;
    }

    public TextBox Input(string key, string label)
    {
        var field = new TextBox { Header = label, Text = source.Str(key), MinWidth = 180 };
        _read.Add(model => model[key] = field.Text.Trim());
        return field;
    }

    public TextBox Lines(string key, string label, string? nested = null, string? pairKey = null)
    {
        var values = (nested == null ? source : source.Get(nested)).Get(key).Rows();
        var initial = values.Select(item => pairKey == null
            ? item.GetString() ?? "" : $"{item.Str("domain")} {item.Str(pairKey)}").ToArray();
        if (initial.Any(line => line.Contains("://") && line.Contains('@')))
            return new TextBox { Header = label, IsReadOnly = true, Text = "该列表包含认证信息，已隐藏。保存时将保留原值。" };
        var field = new TextBox
        {
            Header = label, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            MinHeight = 76, MaxHeight = 160,
            Text = string.Join(Environment.NewLine, initial)
        };
        _read.Add(model =>
        {
            var lines = field.Text.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var array = new JsonArray();
            foreach (var line in lines)
            {
                if (pairKey == null) array.Add(line);
                else
                {
                    var split = line.IndexOfAny([' ', '\t']);
                    if (split < 1) throw new InvalidOperationException($"请在「{label}」中用空格分隔域名和值。");
                    array.Add(new JsonObject { ["domain"] = line[..split], [pairKey] = line[split..].Trim() });
                }
            }
            var target = nested == null ? model : model[nested]!.AsObject();
            target[key] = array;
        });
        return field;
    }

    public StackPanel Actions(string save, string message, string? preview = null, Action<JsonObject>? prepare = null,
        Button? inspect = null)
    {
        JsonObject Read()
        {
            var model = source.Deserialize<JsonObject>() ?? throw new InvalidOperationException("未能读取原配置。");
            foreach (var read in _read) read(model);
            prepare?.Invoke(model);
            return model;
        }
        var feedback = Label("", true);
        feedback.Visibility = Visibility.Collapsed;
        var button = ActionButton("保存设置", async () =>
        {
            feedback.Visibility = Visibility.Collapsed;
            await Call(save, Read());
            feedback.Text = message;
            feedback.Visibility = Visibility.Visible;
        }, true);
        var controls = Row(button);
        if (preview != null)
            controls.Children.Add(ActionButton("预览配置", async () =>
            {
                var model = Read();
                // The core preview echoes a supplied controller secret verbatim.
                model.Remove("controllerSecret");
                var text = (await Call(preview, model)).GetString() ?? "";
                if (preview == "core-settings:preview")
                    text = string.Join("\n", text.Split('\n').Where(line => !line.StartsWith("secret:", StringComparison.Ordinal)));
                await Notice("配置预览", string.IsNullOrWhiteSpace(text) ? "当前设置没有附加配置。" : SafePreview(text));
            }));
        controls.Children.Add(ActionButton("恢复默认", async () =>
        {
            if (!await Confirm("恢复默认设置", "将立即重置此项配置并刷新本页。其他区域尚未保存的编辑也会丢失。")) return;
            // Empty input selects the Rust model's defaults. Keep the controller's existing credentials.
            var defaults = new JsonObject();
            if (save == "core-settings:set") defaults["controllerSecret"] = source.Str("controllerSecret");
            if (save == "system-proxy:set-proxy-bypass")
            {
                defaults["enabled"] = false;
                defaults["customEntries"] = new JsonArray();
            }
            await Call(save, defaults);
            if (page.IsLoaded) await page.RefreshAsync(CancellationToken.None);
        }));
        if (inspect != null) controls.Children.Add(inspect);
        return Stack(controls, feedback);
    }
}
