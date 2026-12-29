using Client.Views;

namespace Client;

public sealed partial class MainWindow
{
    private string DismissedUpdatePath => Path.Combine(Ui.DataDirectory, "update-dialog-dismissed.txt");
    private string? dismissedUpdate;
    private UpdateDialog? updatePopup;
    private JsonElement updateState;
    private bool updatesReady, updateDirty, readingUpdate;
    private bool pendingOffer, trayCheck, checkingFromPage, installingUpdate;

    private void StartUpdateNotifications()
    {
        dismissedUpdate = ReadDismissedUpdate();
        updatesReady = true;
        if (trayCheck) Reveal();
        // The launch check can finish before the desktop and its locale are ready.
        RefreshUpdateState();
    }

    private string? ReadDismissedUpdate()
    {
        try
        {
            var file = new FileInfo(DismissedUpdatePath);
            return file.Exists && file.Length <= 1024 ? File.ReadAllText(file.FullName) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Report(e, L("无法读取更新提醒偏好"));
            return null;
        }
    }

    private void UpdateNotification(bool fromTray)
    {
        if (fromTray)
        {
            if (updatesReady) Reveal();
            trayCheck = true;
        }
        if (updatesReady) RefreshUpdateState();
    }

    internal async Task CheckUpdatesAsync()
    {
        if (checkingFromPage || installingUpdate) return;
        checkingFromPage = true;
        try
        {
            // Dispatch starts a background job. Its reply may already be older
            // than a completion delivered by the native event stream.
            await Call("updates:check");
            RefreshUpdateState();
        }
        catch (Exception e)
        {
            checkingFromPage = false;
            Report(e, L("检查更新失败。"));
            RefreshUpdateState();
        }
    }

    // Invalidation messages carry no release notes or installer data. Coalesce
    // bursts and never paint a reply superseded by another transition.
    internal void RefreshUpdateState()
    {
        updateDirty = true;
        if (!readingUpdate && IsPresenting && !_starting) _ = ReadUpdatesAsync();
    }

    private async Task ReadUpdatesAsync()
    {
        readingUpdate = true;
        try
        {
            while (updateDirty && IsPresenting)
            {
                updateDirty = false;
                var state = await Call("updates:get-state");
                if (updateDirty || _closed) continue;
                if (!IsPresenting) { updateDirty = true; break; }
                if (Smoke.Enabled) CurrentAbout?.Display(state);
                else PresentUpdate(state);
            }
        }
        catch (Exception e)
        {
            checkingFromPage = trayCheck = false;
            if (!_closed) Report(e, L("无法读取更新状态"));
        }
        finally { readingUpdate = false; }
    }

    private AboutPage? CurrentAbout => Host.Children.OfType<AboutPage>().FirstOrDefault();

    private static string? OfferKey(JsonElement state) =>
        state.Str("phase") is "available" or "downloading" or "downloaded" &&
        state.Str("availableVersion") is { Length: > 0 } version
            ? state.Str("availableProduct") + "@" + version : null;

    private void PresentUpdate(JsonElement state)
    {
        updateState = state;
        var about = CurrentAbout;
        about?.Display(state);
        var phase = state.Str("phase");
        var key = OfferKey(state);
        // A manual check still gets a result if the user navigates away.
        if (checkingFromPage && phase != "checking")
        {
            checkingFromPage = false;
            if (about == null && phase is ("not-available" or "error")) trayCheck = true;
        }
        if (updatePopup != null)
        {
            trayCheck = false;
            if (phase == "idle") updatePopup.Dialog.Hide();
            else updatePopup.Display(state);
            return;
        }
        pendingOffer = key != null && key != dismissedUpdate;
        TryShowUpdate();
    }

    internal void ResumePendingActions()
    {
        ResumePendingScene();
        if (updateDirty) RefreshUpdateState();
        else if (pendingOffer || trayCheck)
            DispatcherQueue.TryEnqueue(() => { if (!readingUpdate) TryShowUpdate(); });
    }

    private void TryShowUpdate()
    {
        if ((!trayCheck && !pendingOffer) || updateDirty || _starting || _closing ||
            !IsPresenting || ActiveDialog != null || updatePopup != null || installingUpdate ||
            updateState.ValueKind != JsonValueKind.Object || !trayCheck && HasEdits) return;
        pendingOffer = trayCheck = false;
        _ = ShowUpdateAsync();
    }

    private async Task ShowUpdateAsync()
    {
        try
        {
            var popup = updatePopup = new UpdateDialog();
            popup.Display(updateState);
            string? install = null;
            popup.Dialog.Apply = () =>
            {
                if (!updateState.Bool("canInstall") || OfferKey(updateState) == null) return Task.FromResult(false);
                install = updateState.Str("availableVersion");
                return Task.FromResult(true);
            };
            popup.Dialog.CanCancel = () =>
            {
                if (OfferKey(updateState) is not { } key) return true;
                // Close, Escape, the shade and Later all dismiss just this offer.
                dismissedUpdate = key;
                try
                {
                    Directory.CreateDirectory(Ui.DataDirectory);
                    File.WriteAllText(DismissedUpdatePath, key);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Report(e, L("本次已关闭提醒，无法保存此偏好"));
                }
                return true;
            };
            var accepted = await popup.Dialog.ShowAsync();
            updatePopup = null;
            if (accepted && install != null) await InstallUpdateAsync(install);
        }
        catch (Exception e)
        {
            updatePopup = null;
            if (!_closed) Report(e, L("无法显示更新提示"));
        }
    }

    internal async Task InstallUpdateAsync(string version)
    {
        if (installingUpdate || _closing || _closed) return;
        installingUpdate = true;
        try
        {
            if (!await MayDiscardAsync(L("重启并安装更新将丢失未保存的修改。"))) return;
            await Call("updates:install", version);
        }
        catch (Exception e)
        {
            Report(e, L("无法安装更新"));
            RefreshUpdateState();
        }
        finally { installingUpdate = false; }
    }
}
