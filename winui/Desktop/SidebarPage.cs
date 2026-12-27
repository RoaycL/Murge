using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;

namespace Client;

internal sealed record SidebarEntry(string Id, bool Visible)
{
    public string Group => Route.Find(Id).Group;

    private static string FileName => Path.Combine(Ui.DataDirectory, "winui-sidebar.json");

    internal static List<SidebarEntry> Defaults() =>
        Route.All.Where(r => r.Group.Length != 0).Select(r => new SidebarEntry(r.Id, !r.Hidden)).ToList();

    internal static List<SidebarEntry> Read()
    {
        try
        {
            var stored = JsonSerializer.Deserialize<SidebarEntry[]>(File.ReadAllText(FileName)) ?? [];
            var result = new List<SidebarEntry>();
            foreach (var group in Defaults().GroupBy(item => item.Group))
            {
                var remaining = group.ToDictionary(item => item.Id);
                foreach (var item in stored)
                    if (item?.Id != null && remaining.Remove(item.Id)) result.Add(item);
                result.AddRange(remaining.Values);
            }
            return result;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return Defaults();
        }
    }

    internal static void Save(List<SidebarEntry> entries)
    {
        var folder = Directory.CreateDirectory(Path.GetDirectoryName(FileName)!);
        var temp = Path.Combine(folder.FullName, Path.GetRandomFileName());
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(entries));
            File.Move(temp, FileName, true);
        }
        finally { File.Delete(temp); }
    }
}

internal sealed partial class SidebarPage : NativePage
{
    protected override Task LoadAsync(CancellationToken token)
    {
        void Apply(List<SidebarEntry> layout, string? focus = null)
        {
            SidebarEntry.Save(layout);
            Ui.Window.UpdateSidebar(layout);
            Render(layout, focus);
        }

        void Render(List<SidebarEntry> layout, string? focus = null)
        {
            Body.Children.Clear();
            Body.Children.Add(Label(L("更改立即生效。隐藏的页面仍可在“更多”中打开。"), true));
            foreach (var group in layout.GroupBy(entry => entry.Group))
            {
                var rows = new List<UIElement>();
                foreach (var entry in group)
                {
                    int index = layout.IndexOf(entry);
                    var name = Route.Find(entry.Id).Title;
                    var toggle = new CheckBox { IsChecked = entry.Visible, Content = name };
                    if (entry.Id == focus)
                        toggle.Loaded += (_, _) => toggle.Focus(FocusState.Programmatic);
                    toggle.Click += (_, _) =>
                    {
                        var next = layout.ToList();
                        next[index] = entry with { Visible = toggle.IsChecked == true };
                        try { Apply(next, entry.Id); }
                        catch (Exception e) { toggle.IsChecked = entry.Visible; Ui.Window.Report(e, L("无法保存侧边栏")); }
                    };
                    Button Move(string title, int offset)
                    {
                        int target = index + offset;
                        var action = ActionButton(title, () =>
                        {
                            var next = layout.ToList();
                            (next[index], next[target]) = (next[target], next[index]);
                            Apply(next, entry.Id);
                            return Task.CompletedTask;
                        });
                        AutomationProperties.SetName(action, $"{title}{name}");
                        action.IsEnabled = target >= 0 && target < layout.Count && layout[target].Group == entry.Group;
                        return action;
                    }
                    var row = new Grid { ColumnSpacing = 8 };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    var actions = Row(Move(L("上移"), -1), Move(L("下移"), 1));
                    Grid.SetColumn(actions, 1);
                    row.Children.Add(toggle);
                    row.Children.Add(actions);
                    rows.Add(row);
                }
                Body.Children.Add(Card(L(group.Key), rows.ToArray()));
            }
            Body.Children.Add(ActionButton(L("恢复默认布局"), () => { Apply(SidebarEntry.Defaults()); return Task.CompletedTask; }));
        }
        Render(Ui.Window.Layout);
        return Task.CompletedTask;
    }
}
