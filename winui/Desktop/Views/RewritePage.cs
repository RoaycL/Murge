using Microsoft.UI.Xaml.Controls;

namespace Client.Views;

internal sealed partial class RewritePage : MitmStatusPage
{
    protected override void Display(JsonElement state)
    {
        var enabled = state.Get("settings").Bool("rewriteEnabled");
        var summary = state.Get("summary");
        var status = Stack(Label(enabled ? "重写开关已开启" : "重写开关已关闭"),
            Label($"URL 重写 {summary.Int("urlRewrites")}    请求头与响应头 {summary.Int("headerRewrites")}    正文 {summary.Int("bodyRewrites")}", true),
            Label($"本地映射 {summary.Int("mapLocals")}    规则 {summary.Int("rules")}    脚本 {summary.Int("scripts")}", true));
        if (enabled)
            status.Children.Add(Manage("关闭重写", "关闭重写并保留已有模块设置。", "mitm:set-rewrite-enabled", false));
        Body.Children.Add(Card("重写设置", status));

        var modules = state.Get("modules").Rows().ToArray();
        var list = Stack();
        if (modules.Length == 0) list.Children.Add(Label("暂无已保存的模块。", true));
        foreach (var module in modules)
        {
            var id = module.Str("id");
            var name = module.Str("name", "未命名模块");
            var active = module.Bool("enabled");
            var row = Row(Label($"{name} · {(active ? "已启用" : "已停用")} · {module.Int("ruleCount")} 条规则"));
            if (active)
                row.Children.Add(Manage("停用", $"停用「{name}」并保留模块配置？", "mitm:set-module-enabled", id, false));
            row.Children.Add(Manage("移除", $"将永久移除「{name}」及其本地配置。", "mitm:remove-module", id));
            list.Children.Add(row);
            if (module.Str("error").Length > 0)
                list.Children.Add(Label("此模块加载失败。", true));
        }
        Body.Children.Add(Card($"已保存的模块（{modules.Length}）", list));

        var count = summary.Int("scriptStoreKeys");
        var store = Stack(Label($"本地存储中有 {count} 项数据。", true));
        if (count > 0)
            store.Children.Add(Manage("清空脚本数据", "将删除所有脚本保存在本机的数据，无法撤销。", "mitm:clear-script-store"));
        Body.Children.Add(Card("脚本数据", store));
    }
}
