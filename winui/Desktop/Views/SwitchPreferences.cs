using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Client.Views;

internal static class SwitchPreferences
{
    internal static UIElement Build(JsonElement settings)
    {
        Border Option(string key, string title, string hint)
        {
            bool previous = settings.Bool(key, true);
            var toggle = GeneralPage.Switch(previous);
            toggle.Toggled += async (_, _) =>
            {
                if (!toggle.IsEnabled || toggle.IsOn == previous) return;
                toggle.IsEnabled = false;
                bool requested = toggle.IsOn;
                try
                {
                    var applied = await Call("app-settings:set", new Dictionary<string, bool> { [key] = requested });
                    if (applied.Bool(key, !requested) != requested)
                        throw new InvalidOperationException(L("未能确认设置已保存，请刷新后检查。"));
                    previous = requested;
                }
                catch (Exception error)
                {
                    toggle.IsOn = previous;
                    Ui.Window.Report(error, title);
                }
                finally { toggle.IsEnabled = true; }
            };
            return GeneralPage.Setting(title, toggle, hint);
        }
        return GeneralPage.PreferencesList(L("切换时断开旧连接"),
            Option("closeOnNodeSwitch", L("切换节点"), L("只断开经过该策略组的旧连接。")),
            Option("closeOnProfileSwitch", L("切换配置"), L("热重载后只断开切换前的连接。重启内核始终会中断连接。")),
            Option("closeOnModeSwitch", L("切换出站模式"), L("模式生效后只断开切换前的连接。关闭时，已有连接沿用原链路。")));
    }
}
