using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace Client;

public sealed partial class MainWindow
{
    private async Task CheckActivityMenusAsync(Views.ActivityPage page)
    {
        foreach (var id in new[] { "ActivityMode", "ActivityProfile" })
        {
            var button = Descendants<Button>(page).Single(b => AutomationProperties.GetAutomationId(b) == id);
            var menu = (MenuFlyout)FlyoutBase.GetAttachedFlyout(button);
            InvokeSmokeButton(button);
            try
            {
                await WaitForViewAsync(() => menu.IsOpen && menu.Items.Count > 0 &&
                    menu.Items[0] is { IsLoaded: true, ActualWidth: > 0 }, $"{id} did not open.");
                DependencyObject visual = menu.Items[0];
                while (visual is not MenuFlyoutPresenter)
                    visual = VisualTreeHelper.GetParent(visual) ?? throw new InvalidOperationException($"{id} has no presenter.");

                // UI Automation returns both rectangles in screen coordinates, even across the popup root.
                var anchor = new ButtonAutomationPeer(button).GetBoundingRectangle();
                var presenter = new MenuFlyoutPresenterAutomationPeer((MenuFlyoutPresenter)visual);
                double scale = button.XamlRoot.RasterizationScale;
                await WaitForViewAsync(() =>
                {
                    var bounds = presenter.GetBoundingRectangle();
                    double gap = (bounds.Top - anchor.Bottom) / scale;
                    return bounds.Width > 0 && bounds.Height > 0 &&
                        Math.Abs(bounds.Left - anchor.Left) <= 3 * scale && gap is >= -1 and <= 12;
                }, $"{id} did not open below the left edge of {anchor}. Menu bounds: {presenter.GetBoundingRectangle()}.");
            }
            finally { menu.Hide(); }
            await WaitForViewAsync(() => !menu.IsOpen, $"{id} did not close.");
        }
    }
}
