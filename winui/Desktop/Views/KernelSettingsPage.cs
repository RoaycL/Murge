using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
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

    internal static Grid FieldGroup(string title, params UIElement[] fields)
    {
        var panel = Stack(fields);
        panel.Spacing = 10;
        var halfLine = Ui.Scale(8);
        var frame = new Border
        {
            Margin = new Thickness(0, halfLine, 0, 0),
            Padding = new Thickness(12, 10 + halfLine, 12, 12),
            CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1),
            BorderBrush = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"],
            Background = (Brush)Application.Current.Resources["FormPanelBrush"],
            Child = panel
        };
        var legend = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(12, 0, 0, 0), Padding = new Thickness(6, 0, 6, 0),
            Background = (Brush)Application.Current.Resources["ContentPanelBrush"], Child = Hint(title)
        };
        return new Grid { Children = { frame, legend } };
    }

    internal static ToggleSwitch Switch(string name, bool value, bool showCaption = true)
    {
        TextBlock Caption()
        {
            var text = Hint(name);
            text.Margin = new Thickness(8, 0, 0, 0);
            return text;
        }
        var toggle = new ToggleSwitch
        {
            IsOn = value, MinHeight = 34, HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            OnContent = showCaption ? Caption() : "", OffContent = showCaption ? Caption() : ""
        };
        AutomationProperties.SetName(toggle, name);
        return toggle;
    }

    internal static Grid Fields(params Control[] fields)
    {
        foreach (var field in fields)
        {
            field.FontSize = Ui.Scale(12);
            // A translated header can occupy two lines. Align the inputs below it.
            if (field is TextBox or ComboBox or NumberBox) field.VerticalAlignment = VerticalAlignment.Bottom;
            if (field is ComboBox combo)
            {
                combo.HorizontalAlignment = HorizontalAlignment.Stretch;
                if (combo.Header is string header) combo.Header = Hint(header);
            }
            if (field is TextBox text && text.Header is string label) text.Header = Hint(label);
        }
        var grid = new Grid { ColumnSpacing = 10, RowSpacing = 10 };
        foreach (var field in fields) grid.Children.Add(field);
        void Arrange(double width)
        {
            var columns = Math.Clamp((int)((width + 10) / (Ui.Scale(180) + 10)), 1, Math.Min(fields.Length, 3));
            if (grid.ColumnDefinitions.Count == columns) return;
            grid.ColumnDefinitions.Clear();
            grid.RowDefinitions.Clear();
            for (var i = 0; i < columns; i++) grid.ColumnDefinitions.Add(new ColumnDefinition());
            for (var i = 0; i < fields.Length; i++)
            {
                if (i % columns == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Grid.SetColumn(fields[i], i % columns);
                Grid.SetRow(fields[i], i / columns);
            }
        }
        Arrange(0);
        grid.SizeChanged += (_, args) => Arrange(args.NewSize.Width);
        return grid;
    }
}

internal sealed partial class KernelSettingsPage : EditorPage
{
    protected override async Task LoadAsync(CancellationToken token)
    {
        var manager = await Call("kernel-manager:get-state");
        var settings = await Call("core-settings:get");
        var interfaces = await Call("app:list-network-interfaces");
        token.ThrowIfCancellationRequested();
        ResetEditors();
        Body.Spacing = 12;
        Body.Children.Add(Hint(L("内核随应用运行，可切换稳定版、预览版、Smart 或指定版本。")));
        Body.Children.Add(VersionCard(manager));
        Body.Children.Add(Divider());
        Body.Children.Add(SectionIntro(L("内核运行设置"), L("管理日志级别、IPv6、并发连接、延迟计算、进程识别、出站网卡和监听端口。启用后会覆盖配置文件中的对应设置。")));

        var form = new SettingsForm(settings, this);
        var network = new ComboBox { Header = L("出站网卡"), IsEditable = true, PlaceholderText = L("自动选择") };
        foreach (var item in interfaces.Rows()) network.Items.Add(item.GetString());
        network.Text = settings.Str("interfaceName");
        form.Edits.Watch(() => network.Text);
        var submit = form.Actions("core-settings:set", L("内核设置已保存。重启内核后应用端口和运行参数。"), "core-settings:preview",
            prepare: model =>
            {
                model["interfaceName"] = (network.Text ?? "").Trim();
                string[] keys = ["mixedPort", "httpPort", "socksPort", "controllerPort"];
                if (keys.Select(key => model[key]!.GetValue<int>()).Distinct().Count() != keys.Length)
                    throw new InvalidOperationException(L("混合、HTTP、SOCKS5 和控制器端口不能重复。"));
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

        Grid ToggleRow(string key, string title, string? description = null)
        {
            var toggle = form.Flag(key, title, showCaption: false);
            if (description != null) return Setting(title, description, toggle, 0);
            var heading = Dashboard.Heading(title);
            heading.FontSize = Ui.Scale(12);
            return Dashboard.Line(heading, toggle);
        }
        var host = form.Pick("controllerHost", L("控制器监听地址"), ("127.0.0.1", L("127.0.0.1（仅本机）")), ("0.0.0.0", L("0.0.0.0（所有网卡）")));
        host.Header = null;
        host.FontSize = Ui.Scale(12);
        AutomationProperties.SetName(host, L("控制器监听地址"));
        Body.Children.Add(FieldGroup(L("监听与控制器"),
            Hint(L("端口设置在下次重启内核后生效。请输入 1024–65535 之间互不重复的数值。")),
            Setting(L("混合端口"), L("系统代理与应用内服务统一使用"), Port("mixedPort", L("混合端口"))), Divider(),
            Setting(L("SOCKS 端口"), L("独立 SOCKS5 入口"), Port("socksPort", L("SOCKS5 端口"))), Divider(),
            Setting(L("HTTP 端口"), L("独立 HTTP 代理入口"), Port("httpPort", L("HTTP 端口"))), Divider(),
            Setting(L("控制器监听"), L("选择监听网卡并填写端口"), Row(host, Port("controllerPort", L("控制器端口"), 112)), 510), Divider(),
            ToggleRow("controllerPanel", L("使用内核面板")), Divider(),
            ToggleRow("allowLan", L("允许局域网访问代理端口"), L("仅在可信网络向其他设备开放代理和控制器。代理端口的局域网开关即时生效。"))));
        Body.Children.Add(FieldGroup(L("启用"), form.Flag("enabled", L("使用本地内核参数覆盖订阅"))));
        Body.Children.Add(FieldGroup(L("运行参数"),
            Fields(form.Pick("logLevel", L("日志级别"), ("silent", L("静默")), ("error", L("错误")), ("warning", L("警告")), ("info", L("信息")), ("debug", L("调试"))),
                form.Pick("findProcessMode", L("匹配进程"), ("off", L("关闭")), ("strict", L("按需")), ("always", L("始终"))), network),
            Hint(L("本组参数仅在启用本地覆盖后生效。出站网卡留空时自动选择。"))));
        Body.Children.Add(FieldGroup(L("功能开关"),
            Fields(form.Flag("ipv6", "IPv6"), form.Flag("tcpConcurrent", L("TCP 并发连接")), form.Flag("unifiedDelay", L("统一延迟")),
                form.Flag("storeSelected", L("记住策略组选择")), form.Flag("storeFakeIp", L("保留 Fake-IP 映射")))));
        Body.Children.Add(submit);
        Body.Children.Add(Card(L("相关配置"), ActionRow(SettingsForm.Inspect("core", L("内核")),
            ActionButton(L("地理数据库"), () => { Navigate("/resources"); return Task.CompletedTask; }))));
    }

    private Border VersionCard(JsonElement initial)
    {
        var summary = Dashboard.Heading("");
        summary.FontSize = Ui.Scale(15);
        var detail = Label("", true);
        var versions = new ComboBox { Header = L("指定版本"), MinWidth = 184, MaxWidth = 300 };
        var versionArea = new StackPanel { Spacing = 8 };
        var controls = new ContentControl { Content = versionArea, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var channel = new ComboBox
        {
            ItemsSource = new[] { L("稳定版"), L("预览版"), "Smart" },
            PlaceholderText = L("使用指定版本"), MinWidth = 154
        };
        string[] channels = ["stable", "preview", "smart"];
        void Display(JsonElement state)
        {
            summary.Text = state.Str("effectiveVersion", state.Str("stableVersion", L("内置稳定版")));
            channel.SelectedIndex = Array.IndexOf(channels, state.Str("channel"));
            var active = state.Str("installing");
            detail.Text = active.Length > 0 ? LF($"正在准备 {active}") : state.Str("error");
            detail.Visibility = detail.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            var available = state.Get("versions").Rows().Select(v => v.GetString()).ToArray();
            versions.ItemsSource = available;
            versions.IsEnabled = available.Length > 0;
            versions.PlaceholderText = available.Length > 0 ? L("请选择版本") : L("先获取版本列表");
            versions.SelectedItem = state.Str("specificVersion");
            controls.Visibility = state.Bool("specificVersionsSupported") ? Visibility.Visible : Visibility.Collapsed;
        }
        bool busy = false;
        async Task Update(string operation, params object?[] args)
        {
            if (busy) return;
            busy = true;
            controls.IsEnabled = false;
            detail.Text = L("正在处理，请稍候…");
            detail.Visibility = Visibility.Visible;
            try { Display(await Call(operation, args)); }
            catch
            {
                detail.Text = L("操作失败，请刷新确认当前版本。");
                throw;
            }
            finally { controls.IsEnabled = true; busy = false; }
        }
        var change = ActionButton(L("切换通道"), async () =>
        {
            if (channel.SelectedIndex < 0) return;
            await Update("kernel-manager:set-channel", channels[channel.SelectedIndex]);
        });
        change.IsEnabled = false;
        channel.SelectionChanged += (_, _) => change.IsEnabled = channel.SelectedIndex >= 0;
        AutomationProperties.SetName(channel, L("内核通道"));
        var manage = new Microsoft.UI.Xaml.Controls.Primitives.ToggleButton
        {
            Content = L("管理版本"), Background = (Brush)Application.Current.Resources["ButtonBackground"],
            BorderBrush = (Brush)Application.Current.Resources["ButtonBorderBrush"], BackgroundSizing = BackgroundSizing.OuterBorderEdge
        };
        change.VerticalAlignment = manage.VerticalAlignment = VerticalAlignment.Center;
        change.MinHeight = manage.MinHeight = channel.MinHeight = 32;
        var specific = new StackPanel { Visibility = Visibility.Collapsed };
        manage.Checked += (_, _) => specific.Visibility = Visibility.Visible;
        manage.Unchecked += (_, _) => specific.Visibility = Visibility.Collapsed;
        versionArea.Children.Add(ActionRow(channel, change, manage));
        var install = ActionButton(L("安装并切换"), async () =>
        {
            if (versions.SelectedItem is not string tag) return;
            if (await Confirm(L("切换内核"), LF($"将下载并校验 {tag}，切换时连接可能短暂中断。")))
                await Update("kernel-manager:install", tag);
        });
        install.IsEnabled = false;
        versions.SelectionChanged += (_, _) => install.IsEnabled = versions.SelectedIndex >= 0;
        var fetch = ActionButton(L("获取版本列表"), () => Update("kernel-manager:list-versions"));
        fetch.MinHeight = install.MinHeight = 32;
        specific.Children.Add(ActionRow(versions, fetch, install));
        versionArea.Children.Add(specific);
        Display(initial);
        var current = new StackPanel { Spacing = 5, Children = { Hint(L("当前内核")), summary } };
        var row = Dashboard.Line(current, controls, stackBelow: 610);
        // The auto column otherwise measures the expanded version picker with
        // unlimited width and leaves the current version no room to render.
        row.SizeChanged += (_, e) => controls.MaxWidth = Grid.GetRow(controls) == 0
            ? Math.Max(0, e.NewSize.Width - Ui.Scale(160)) : e.NewSize.Width;
        return Card("", row, detail);
    }
}

// Each editor starts with the full model so controls leave unrelated settings intact.
internal sealed class SettingsForm(JsonElement source, EditorPage page)
{
    private readonly List<Action<JsonObject>> _read = [];
    internal EditGroup Edits { get; } = page.Track();

    public static Expander Group(string title, params UIElement[] fields) => new()
    {
        Header = title, Content = Stack(fields),
        HorizontalAlignment = HorizontalAlignment.Stretch,
        HorizontalContentAlignment = HorizontalAlignment.Stretch
    };

    public static Button Inspect(string section, string title) => ActionButton(LF($"查看{Spaced(title, true)}生效配置"), async () =>
    {
        var inspection = await Call("profiles:inspect-active-config");
        var values = inspection.Get("sections").Get(section);
        var lines = new List<string> { inspection.Str("profileName", L("当前无活动配置")) };
        lines.AddRange(inspection.Get("diagnostics").Rows().Select(issue => issue.Str("message")));
        lines.AddRange(values.Get("notes").Rows().Select(note => note.ToString()));
        var keys = values.Get("managedKeys").Rows().Select(k => k.GetString()).ToArray();
        if (keys.Length > 0) lines.Add(LF($"应用管理的字段 · {string.Join("、", keys)}"));
        lines.Add(LF($"\n订阅原值\n{values.Str("profileYaml")}"));
        lines.Add(LF($"\n合并结果\n{values.Str("effectiveYaml")}"));
        await Notice(LF($"{title}生效配置"), SafePreview(string.Join("\n", lines)));
    });

    private static string SafePreview(string text) => string.Join("\n", text.Split('\n').Select(line =>
        line.Contains("://") && line.Contains('@') ? L("（已隐藏认证地址）") : line));

    public ToggleSwitch Flag(string key, string label, bool showCaption = true)
    {
        var field = SettingsLayout.Switch(label, source.Bool(key), showCaption);
        Edits.Watch(() => field.IsOn);
        _read.Add(model => model[key] = field.IsOn);
        return field;
    }

    public ComboBox Pick(string key, string label, params (string Value, string Caption)[] items)
    {
        var field = new ComboBox
        {
            Header = label, MinWidth = 146, ItemsSource = items.Select(i => i.Caption).ToArray(),
            SelectedIndex = Array.FindIndex(items, item => item.Value == source.Str(key))
        };
        Edits.Watch(() => field.SelectedIndex);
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
            Header = label, Minimum = min, Maximum = max, Value = source.Int(key), FontSize = Ui.Scale(12),
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, Width = 132
        };
        Fields.SetCentered(field, true);
        Edits.Watch(() => NumberInput(field));
        _read.Add(model =>
        {
            if (!double.IsInteger(field.Value) || field.Value < min || field.Value > max)
                throw new InvalidOperationException(LF($"{label}必须为 {min} 至 {max} 的整数。"));
            model[key] = (int)field.Value;
        });
        return field;
    }

    private static object NumberInput(NumberBox field)
    {
        // F5 does not move focus, so a NumberBox can still contain uncommitted input.
        if (field.XamlRoot is { } root && Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root) is TextBox input)
            for (DependencyObject? node = input; node != null; node = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(node))
                if (node == field) return double.TryParse(input.Text, out var number) ? number : input.Text;
        return field.Value;
    }

    public TextBox Input(string key, string label)
    {
        var field = new TextBox { Header = label, Text = source.Str(key), MinWidth = 180 };
        Edits.Watch(() => field.Text);
        _read.Add(model => model[key] = field.Text.Trim());
        return field;
    }

    public TextBox Lines(string key, string label, string? nested = null, string? pairKey = null)
    {
        var values = (nested == null ? source : source.Get(nested)).Get(key).Rows();
        var initial = values.Select(item => pairKey == null
            ? item.GetString() ?? "" : $"{item.Str("domain")} {item.Str(pairKey)}").ToArray();
        if (initial.Any(line => line.Contains("://") && line.Contains('@')))
            return new TextBox { Header = label, IsReadOnly = true, Text = L("该列表包含认证信息，已隐藏。保存时将保留原值。") };
        var field = new TextBox
        {
            Header = Hint(label), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            MinHeight = 76, MaxHeight = 160, Height = Ui.Scale(94),
            FontFamily = new FontFamily("Consolas"), FontSize = Ui.Scale(12),
            Text = string.Join(Environment.NewLine, initial)
        };
        Edits.Watch(() => field.Text.ReplaceLineEndings("\n"));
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
                    if (split < 1) throw new InvalidOperationException(LF($"请在「{label}」中用空格分隔域名和值。"));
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
            var model = source.Deserialize<JsonObject>() ?? throw new InvalidOperationException(L("未能读取原配置。"));
            foreach (var read in _read) read(model);
            prepare?.Invoke(model);
            return model;
        }
        var feedback = Label("", true);
        feedback.Visibility = Visibility.Collapsed;
        feedback.TextAlignment = TextAlignment.Right;
        var button = ActionButton(L("保存设置"), async () =>
        {
            feedback.Visibility = Visibility.Collapsed;
            var saved = Edits.Checkpoint();
            await Call(save, Read());
            saved();
            feedback.Text = message;
            feedback.Visibility = Visibility.Visible;
        }, true);
        var controls = ActionRow();
        if (inspect != null) controls.Children.Add(inspect);
        controls.Children.Add(ActionButton(L("恢复默认"), async () =>
        {
            if (!await Confirm(L("恢复默认设置"), L("将立即重置此项配置并刷新本页。其他区域尚未保存的编辑也会丢失。"))) return;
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
        if (preview != null)
            controls.Children.Add(ActionButton(L("预览配置"), async () =>
            {
                var model = Read();
                // The core preview echoes a supplied controller secret verbatim.
                model.Remove("controllerSecret");
                var text = (await Call(preview, model)).GetString() ?? "";
                if (preview == "core-settings:preview")
                    text = string.Join("\n", text.Split('\n').Where(line => !line.StartsWith("secret:", StringComparison.Ordinal)));
                await Notice(L("配置预览"), string.IsNullOrWhiteSpace(text) ? L("当前设置没有附加配置。") : SafePreview(text));
            }));
        controls.Children.Add(button);
        return Stack(controls, feedback);
    }
}
