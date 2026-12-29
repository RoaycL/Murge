using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace Client;

public sealed partial class MainWindow
{
    private static async Task CheckPolicyDrawerAsync(Views.PoliciesPage policy)
    {
        var drawer = policy.MemberDrawer;
        var test = Descendants<Button>(drawer.Pane).Single(b => b.Name == "MemberTools");
        var left = test.TransformToVisual(drawer).TransformPoint(new(0, 0)).X;
        if (drawer.DisplayMode != SplitViewDisplayMode.Inline || test.ActualWidth <= 0 ||
            policy.OutsideMemberPane(left - 4) || policy.OutsideMemberPane(left + test.ActualWidth + 4) ||
            !policy.OutsideMemberPane(drawer.ActualWidth - drawer.OpenPaneLength - 1))
            throw new InvalidOperationException("The test button and its gutters must be outside the group dismissal zone.");

        var pending = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = policy.SmokeProbeAsync(_ => pending.Task);
        try
        {
            await policy.RefreshAsync(default);
            if (!drawer.IsPaneOpen || test.IsEnabled || policy.SelectedMember != "DIRECT")
                throw new InvalidOperationException("A poll interrupted the first group probe.");
        }
        finally
        {
            pending.TrySetResult(123);
            await probe.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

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
                var options = menu.Items.OfType<MenuFlyoutItem>().ToArray();
                if (options.Any(row => row.Icon != null) ||
                    (id == "ActivityMode" && options.Count(row => AutomationProperties.GetItemStatus(row) == L("已选择")) != 1))
                    throw new InvalidOperationException($"{id} must show text-only choices and retain the current mode for accessibility.");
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
