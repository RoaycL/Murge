using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using System.Text;
using Windows.Foundation;

namespace Client;

public sealed partial class MainWindow
{
    // Save positions alongside the synthetic host screenshots. Include scroll
    // offsets and ancestry so off-screen rows and nested actions are distinguishable.
    // Never export text, field values or accessible names from a profile.
    private void RecordLayout(string path, FrameworkElement root)
    {
        var view = Path.GetFileNameWithoutExtension(path);
        var panel = root == Surface ? ActiveDialog?.Panel : null;
        var rows = new StringBuilder();
        int index = 0, dialogFields = 0;
        Rect Bounds(FrameworkElement item) => item.TransformToVisual(root)
            .TransformBounds(new Rect(0, 0, item.ActualWidth, item.ActualHeight));
        void Visit(DependencyObject parent, int owner, Rect viewport, bool inDialog = false)
        {
            var count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is not FrameworkElement element)
                {
                    Visit(child, owner, viewport, inDialog);
                    continue;
                }
                if (element.Visibility != Visibility.Visible || element.Opacity == 0 || !element.IsLoaded) continue;
                int next = owner;
                var clip = viewport;
                if (element is ButtonBase or ToggleSwitch or TextBox or PasswordBox or ComboBox or
                    IconElement or Image or NavigationViewItem or ScrollViewer or AppDialog || element == panel)
                {
                    var box = Bounds(element);
                    if (box.Width <= 0 || box.Height <= 0) continue;
                    if (element is ScrollViewer) clip.Intersect(box);
                    if (clip.IsEmpty || box.Right <= clip.Left || box.Left >= clip.Right ||
                        box.Bottom <= clip.Top || box.Top >= clip.Bottom) continue;

                    next = ++index;
                    if (inDialog && element is TextBox) dialogFields++;
                    var name = element.Name;
                    if (string.IsNullOrEmpty(name)) name = AutomationProperties.GetAutomationId(element);
                    var offset = element is ScrollViewer scroll ? scroll.VerticalOffset : 0;
                    rows.Append(FormattableString.Invariant(
                        $"{view}\t{next}\t{owner}\t{element.GetType().Name}\t{name}\t{box.X:F1}\t{box.Y:F1}\t{box.Width:F1}\t{box.Height:F1}\t{offset:F1}\n"));
                    if (element is Button { Content: IconElement icon } && icon.IsLoaded)
                    {
                        var glyph = Bounds(icon);
                        if (glyph.Width <= 0 || glyph.Height <= 0 || glyph.Left < box.Left - 1 ||
                            glyph.Right > box.Right + 1 || glyph.Top < box.Top - 1 || glyph.Bottom > box.Bottom + 1)
                            throw new InvalidOperationException($"{view} icon {name} at {glyph} is clipped by its button {box}.");
                    }
                }
                Visit(child, next, clip, inDialog || element == panel);
            }
        }
        var surface = new Rect(0, 0, root.ActualWidth, root.ActualHeight);
        rows.Append(FormattableString.Invariant($"{view}\t0\t-1\tRoot\t\t0\t0\t{surface.Width:F1}\t{surface.Height:F1}\t0\n"));
        Visit(root, 0, surface);
        if (view.StartsWith("local-nodes-", StringComparison.Ordinal) && view.EndsWith("-options-modal", StringComparison.Ordinal)
            && dialogFields < 5)
            throw new InvalidOperationException($"{view} captured only {dialogFields} of 5 group option fields.");
        File.AppendAllText(Path.Combine(Path.GetDirectoryName(path)!, "layout.tsv"), rows.ToString());
    }
}
