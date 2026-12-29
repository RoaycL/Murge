using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Client.Views;

// This edits the active profile document. The policy page changes the running core.
internal sealed partial class ProfileProxyPage : EditorPage
{
    protected override async Task LoadAsync(CancellationToken token)
    {
        var active = (await Call("profiles:list")).Rows().FirstOrDefault(p => p.Bool("active"));
        token.ThrowIfCancellationRequested();
        if (active.ValueKind != JsonValueKind.Object)
        {
            ResetEditors();
            Body.Children.Add(Label(L("请先在「配置」页导入并启用一个配置文件。"), true));
            return;
        }

        var id = active.Str("id");
        var original = await Call("profiles:get", id, "proxy");
        token.ThrowIfCancellationRequested();
        if (!original.Get("meta").Bool("active"))
            throw new InvalidOperationException(L("使用中的配置已更改，请刷新后重试。"));
        var document = original.Str("document");
        static bool Remote(JsonElement profile) => profile.Get("meta").Get("source").Str("type") == "url";
        var fields = original.Get("proxy");
        var initialMode = fields.Str("mode", fields.Bool("editable") ? "rule" : "").ToLowerInvariant();
        var initialPort = fields.Str("mixed-port");
        var selected = initialMode;
        var port = new TextBox { Text = initialPort, PlaceholderText = L("mixed-port，例如 7890") };
        AutomationProperties.SetName(port, L("混合端口（留空保持原值）"));
        var purple = (Brush)Application.Current.Resources["UploadBrush"];
        var modes = new Grid { ColumnSpacing = 10 };
        void SelectMode(string value)
        {
            selected = value;
            foreach (Button item in modes.Children)
            {
                bool current = (string)item.Tag == value;
                item.Style = StyleFor(current ? "AccentButtonStyle" : "SecondaryAction");
                if (current) item.Background = purple;
                else item.ClearValue(Control.BackgroundProperty);
                AutomationProperties.SetName(item, current ? LF($"{item.Content}，当前模式") : LF($"切换到{item.Content}模式"));
            }
        }
        foreach (var (mode, text) in new[] { ("rule", L("规则判定")), ("global", L("全局代理")), ("direct", L("直接连接")) })
        {
            var button = ActionButton(text, () => { SelectMode(mode); return Task.CompletedTask; });
            button.Tag = mode;
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            Grid.SetColumn(button, modes.ColumnDefinitions.Count);
            modes.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            modes.Children.Add(button);
        }
        SelectMode(selected);
        ResetEditors();
        Body.Children.Add(Label(LF($"当前配置文件：{active.Str("name")}"), true));
        Body.Children.Add(Stack(Dashboard.Heading(L("运行模式"), true), Card("", modes)));
        Body.Children.Add(Stack(Dashboard.Heading(L("监听端口"), true), Card("", port)));
        if (Remote(original) || !fields.Bool("editable"))
        {
            foreach (Button button in modes.Children) button.IsEnabled = false;
            port.IsReadOnly = true;
            Body.Children.Add(Label(Remote(original)
                ? L("远程订阅只读，请在「配置」页另存为本地副本后编辑。")
                : L("无法安全修改此 YAML 结构，请在「配置」页编辑完整 YAML。"), true));
            return;
        }
        var changes = Track();
        changes.Watch(() => selected);
        changes.Watch(() => port.Text);
        var save = ActionButton(L("保存"), async () =>
        {
            var edits = new List<object>();
            if (selected != initialMode) edits.Add(new { key = "mode", value = selected });
            if (!string.IsNullOrWhiteSpace(port.Text) && port.Text.Trim() != initialPort)
            {
                if (!ushort.TryParse(port.Text, out var number))
                    throw new InvalidOperationException(L("混合端口应为 0 至 65535 之间的整数。"));
                edits.Add(new { key = "mixed-port", value = number.ToString() });
            }
            if (edits.Count == 0) { port.Text = initialPort; return; }
            port.IsEnabled = false;
            foreach (Button button in modes.Children) button.IsEnabled = false;
            try
            {
                var current = await Call("profiles:get", id);
                if (!port.IsLoaded) return;
                if (!current.Get("meta").Bool("active") || Remote(current) || current.Str("document") != document)
                    throw new InvalidOperationException(L("使用中的配置已更改，请刷新后重试。"));
                await Call("profiles:edit-document", id, edits);
                if (port.IsLoaded) await LoadAsync(default);
            }
            finally
            {
                port.IsEnabled = true;
                foreach (Button button in modes.Children) button.IsEnabled = true;
            }
        }, true);
        save.Background = purple;
        Body.Children.Add(Dashboard.Line(Label(L("只修改当前配置文档中的相应字段，保留其他内容与注释。运行端口由“内核设置”接管。"), true),
            save, stackBelow: 410));
    }
}
