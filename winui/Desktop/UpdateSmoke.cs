using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Client;

public sealed partial class MainWindow
{
    // The smoke host uses an isolated APPDATA. Drive real controls with
    // snapshots only, never download a release or launch its installer here.
    private async Task CheckUpdateDialogAsync(string suffix)
    {
        const string next = "1.2.2-beta.6";
        static JsonElement State(string phase, string? version = null, long? total = 100, string? error = null) =>
            JsonSerializer.SerializeToElement(new
            {
                phase, currentVersion = "1.2.1", availableVersion = version, availableProduct = "winui",
                channelsSupported = true, canInstall = phase == "downloaded", error,
                releaseNotes = version == null ? null : "<p>更新说明</p><ul><li>优化活动卡片的排列与显示。</li><li>改进网络信息与流量历史的交互。</li></ul>",
                progress = new { percent = 43, total }
            });

        await WaitForViewAsync(() => CurrentAbout != null && !readingUpdate, "About did not finish loading.");
        var about = CurrentAbout!;
        PresentUpdate(State("not-available"));
        PresentUpdate(State("error", error: "Offline"));
        if (ActiveDialog != null) throw new InvalidOperationException("A background check interrupted the user.");

        var busy = Ui.Dialog(L("检查更新"), Label(""), "", 320);
        var closing = busy.ShowAsync();
        PresentUpdate(State("available", next));
        if (ActiveDialog != busy || !pendingOffer) throw new InvalidOperationException("An update displaced an active dialog.");
        busy.Hide();
        await closing;
        await WaitForViewAsync(() => updatePopup?.Dialog.Panel.ActualWidth > 0, "Deferred update did not open.");
        var dialog = updatePopup!.Dialog;
        var notes = Descendants<TextBlock>(dialog).Single(t => AutomationProperties.GetAutomationId(t) == "UpdateNotes");
        if (notes.Text.Contains('<') || notes.Text.Split('\n').Length != 3 || dialog.Accept.IsEnabled)
            throw new InvalidOperationException("Incorrect update announcement or early install action.");

        PresentUpdate(State("downloading", next, total: null));
        var bar = Descendants<ProgressBar>(dialog).Single(t => AutomationProperties.GetAutomationId(t) == "UpdateProgress");
        if (!bar.IsIndeterminate) throw new InvalidOperationException("Missing download size was displayed as a percentage.");
        PresentUpdate(State("downloading", next));
        await WaitForViewAsync(() => bar.ActualWidth > 0, "Download progress is not visible.");
        if (bar.IsIndeterminate || bar.Value != 43 || dialog.Accept.IsEnabled)
            throw new InvalidOperationException("Incorrect download progress.");
        CheckButtonRows(dialog, "updates-download");
        await CaptureAsync(Smoke.ScreenshotPath($"updates{suffix}-download-modal"));

        PresentUpdate(State("downloaded", next));
        await WaitForViewAsync(() => dialog.Accept.IsEnabled && bar.Visibility == Visibility.Collapsed,
            "A verified package did not enable installation.");
        if (ActiveDialog != dialog) throw new InvalidOperationException("The update dialog was recreated during download.");
        CheckButtonRows(dialog, "updates-ready");
        CheckButtonHit(dialog.Accept);
        await CaptureAsync(Smoke.ScreenshotPath($"updates{suffix}-ready-modal"));
        var later = Descendants<Button>(dialog).Single(b => b.Content as string == L("稍后"));
        CheckButtonHit(later);
        InvokeSmokeButton(later);
        await WaitForViewAsync(() => updatePopup == null, "Later did not close the update dialog.");
        PresentUpdate(State("downloaded", next));
        if (ReadDismissedUpdate() != $"winui@{next}" || ActiveDialog != null ||
            !Descendants<Button>(about).Any(b => b.Content as string == L("重启并安装") && b.ActualWidth > 0 && b.IsEnabled))
            throw new InvalidOperationException("Later must silence this offer but keep the update on About.");
        CheckButtonRows(about, "about-ready");
        await CaptureAsync(Smoke.ScreenshotPath($"about{suffix}-ready-actions"));

        PresentUpdate(State("available", "1.2.2"));
        if (updatePopup == null) throw new InvalidOperationException("Later suppressed a different version.");
        updatePopup.Dialog.Hide();
        await WaitForViewAsync(() => updatePopup == null, "The second offer did not close.");
        trayCheck = true;
        PresentUpdate(State("checking"));
        PresentUpdate(State("not-available"));
        await WaitForViewAsync(() => ActiveDialog != null && Descendants<TextBlock>(ActiveDialog)
            .Any(t => t.Text == L("当前已是最新版本。") && t.ActualWidth > 0), "Missing result for manual tray check.");
        PresentUpdate(State("error", error: "Offline"));
        if (!Descendants<TextBlock>(ActiveDialog!).Any(t => t.Text == "Offline") ||
            ActiveDialog!.Accept.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("Manual update failure was hidden or offered an installer.");
        ActiveDialog.Hide();
        await WaitForViewAsync(() => updatePopup == null, "The tray result did not close.");
        File.Delete(DismissedUpdatePath);
        dismissedUpdate = null;
        updateState = default;
    }
}
