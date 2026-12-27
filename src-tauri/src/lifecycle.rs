//! The application quit path — the Rust port of `lifecycle-adapter.ts` +
//! `quit-guard.ts`.
//!
//! Ordering invariants are load-bearing (the TS header states them verbatim):
//! - Restore the OWNED system proxy BEFORE the kernel stops (the registry must
//!   never aim at a port that is about to close).
//! - A failed restore blocks the quit — leaving a dead-port proxy behind is
//!   worse than holding the app open.
//! - Every shutdown signal joins one idempotent flow, so concurrent
//!   session-end/shutdown/before-quit cannot interleave.
//!
//! The Tauri mapping: `RunEvent::ExitRequested` (code None = user interaction)
//! is the `before-quit` equivalent — the first request is prevented, the
//! ordered flow runs, and the real exit goes through `AppHandle::exit(0)`
//! (which re-enters `ExitRequested` with a code and passes straight through).

use std::sync::atomic::{AtomicBool, AtomicU8, Ordering};

use futures_util::future::BoxFuture;

use crate::error::IpcError;

const MAX_QUIT_RESTORE_ATTEMPTS: u32 = 3;
const QUIT_RESTORE_RETRY_DELAY_MS: u64 = 250;
/// How long the quit waits for an in-flight runtime mutation (typically a
/// kernel start that never becomes ready) before tearing down anyway.
const QUIT_DRAIN_TIMEOUT_MS: u64 = 5_000;
/// The whole ordered restore → stop → dispose flow. A wedged step (a service
/// pipe or controller that never answers while the kernel is broken) must not
/// turn 退出 into a silent no-op: past this the app exits regardless.
const QUIT_FLOW_TIMEOUT_MS: u64 = 20_000;
/// Budget of each best-effort step on the forced path.
const FORCED_STEP_TIMEOUT_MS: u64 = 2_000;
/// After a forced `AppHandle::exit`, the process terminates itself if the
/// event loop did not get there first.
const FORCED_EXIT_GRACE_MS: u64 = 5_000;

/// The `state.shutdownPromise` idempotency flag: concurrent quit signals join
/// the flow already in flight instead of interleaving with it.
static SHUTDOWN_IN_FLIGHT: AtomicBool = AtomicBool::new(false);

const SESSION_ENDING: u8 = 1;
const ORDINARY_QUIT: u8 = 2;
/// The `state.isQuitting` guard: ordinary quit can be cancelled, but a
/// concurrent Windows session end remains latched.
static IS_QUITTING: AtomicU8 = AtomicU8::new(0);

pub fn is_quitting() -> bool {
    IS_QUITTING.load(Ordering::SeqCst) != 0
}

/// Check after acquiring the FIFO boundary: a request queued before shutdown
/// must not restart a core or rewrite the proxy after shutdown has drained it.
pub async fn runtime_update_guard() -> Result<tokio::sync::MutexGuard<'static, ()>, IpcError> {
    lock_runtime_update(&crate::kernel::RUNTIME_UPDATE, &IS_QUITTING).await
}

async fn lock_runtime_update<'a>(
    gate: &'a tokio::sync::Mutex<()>,
    quitting: &AtomicU8,
) -> Result<tokio::sync::MutexGuard<'a, ()>, IpcError> {
    let guard = gate.lock().await;
    if quitting.load(Ordering::SeqCst) != 0 {
        return Err(IpcError::internal("应用正在退出，请稍后重试"));
    }
    Ok(guard)
}

/// A normal quit can be cancelled; a concurrent Windows session end cannot.
fn cancel_normal_quit(quitting: &AtomicU8) {
    quitting.fetch_and(!ORDINARY_QUIT, Ordering::SeqCst);
}

/// Fence every reconnect/replay path before a session-end shutdown starts
/// (the Windows session-end handler calls this first).
pub fn mark_quitting() {
    IS_QUITTING.fetch_or(SESSION_ENDING, Ordering::SeqCst);
}

/// Whether a live native tray exists. Without one, close-to-tray would strand
/// a windowless process the user cannot reach, so the close button quits.
static TRAY_READY: AtomicBool = AtomicBool::new(false);

#[cfg(feature = "winui")]
pub fn tray_ready() -> bool {
    TRAY_READY.load(Ordering::SeqCst)
}

pub fn set_tray_ready(ready: bool) {
    TRAY_READY.store(ready, Ordering::SeqCst);
}

// ---------------------------------------------------------------------------
// quit-guard.ts — the before-quit decision, unit-testable without a runtime
// ---------------------------------------------------------------------------

pub enum QuitFlowResult {
    RestoreFailed,
    Quitting,
    /// The flow did not finish within its budget (a step hung).
    TimedOut,
}

type StopKernelCallback =
    Option<Box<dyn FnOnce() -> BoxFuture<'static, Result<serde_json::Value, IpcError>> + Send>>;

pub struct QuitFlowDeps {
    /// Restore the owned system proxy, retrying internally. `true` = confirmed
    /// restored (or nothing owned — conflict is safe); `false` = could not.
    pub restore: Box<dyn FnOnce() -> BoxFuture<'static, bool> + Send>,
    /// Stop the kernel / controller (only called after a confirmed restore).
    pub stop_kernel: StopKernelCallback,
    /// Dispose IPC / services (only called after a confirmed restore).
    pub dispose: Option<Box<dyn FnOnce() -> BoxFuture<'static, ()> + Send>>,
}

/// The core of the app-before-quit decision, split out so the "never stop the
/// kernel and never quit when the owned proxy could not be restored" invariant
/// is unit-testable without a host runtime.
///
/// When `restore()` resolves `false` the flow returns [`QuitFlowResult::RestoreFailed`]
/// WITHOUT touching `stop_kernel` or `dispose` — the caller keeps the window and
/// kernel alive and lets the user retry. Otherwise the kernel is stopped,
/// services disposed, and the caller quits. A post-restore cleanup failure is
/// swallowed (the proxy is already confirmed restored and safe) — never rethrown
/// to the caller, exactly like the TS `onCleanupError` sink.
pub async fn run_quit_flow(deps: QuitFlowDeps) -> QuitFlowResult {
    if !(deps.restore)().await {
        return QuitFlowResult::RestoreFailed;
    }
    if let Some(stop_kernel) = deps.stop_kernel {
        let _ = stop_kernel().await;
    }
    if let Some(dispose) = deps.dispose {
        dispose().await;
    }
    QuitFlowResult::Quitting
}

/// [`run_quit_flow`] under a hard deadline. A confirmed restore failure still
/// blocks the quit (the user can retry); a step that never answers does not.
pub async fn run_bounded_quit_flow(
    deps: QuitFlowDeps,
    timeout: std::time::Duration,
) -> QuitFlowResult {
    tokio::time::timeout(timeout, run_quit_flow(deps))
        .await
        .unwrap_or(QuitFlowResult::TimedOut)
}

/// Acquire-and-release the runtime gate, waiting at most `timeout`. Returns
/// false when a holder (a hung kernel start) outlived the wait.
async fn drain_gate(gate: &tokio::sync::Mutex<()>, timeout: std::time::Duration) -> bool {
    tokio::time::timeout(timeout, gate.lock()).await.is_ok()
}

// ---------------------------------------------------------------------------
// lifecycle-adapter.ts — the ordered restore + the shutdown orchestration
// ---------------------------------------------------------------------------

/// Restore an owned system proxy (if any) before tearing down the controller.
/// A genuine failure is retried a bounded number of times; `true` once the
/// proxy is confirmed restored (or there was nothing owned — conflict is safe,
/// since the proxy no longer points at us).
pub async fn restore_with_retry<'a, F>(mut restore: F) -> bool
where
    F: FnMut() -> BoxFuture<'a, Result<(), IpcError>>,
{
    for attempt in 1..=MAX_QUIT_RESTORE_ATTEMPTS {
        if restore().await.is_ok() {
            return true;
        }
        if attempt < MAX_QUIT_RESTORE_ATTEMPTS {
            tokio::time::sleep(std::time::Duration::from_millis(
                QUIT_RESTORE_RETRY_DELAY_MS,
            ))
            .await;
        }
    }
    false
}

/// `restoreNetworkBeforeQuit`: inside the ONE mode-transition queue, so a
/// concurrent renderer start/stop can never interleave with the shutdown
/// sequence. Restores the owned system proxy FIRST (while the live host still
/// holds the unified mixed port), then emergency-disables the TUN device.
pub async fn restore_network_before_quit(app: &tauri::AppHandle) -> bool {
    let _gate = crate::kernel::RUNTIME_UPDATE.lock().await;
    use tauri::Manager;
    let restored = match app.try_state::<std::sync::Arc<crate::system_proxy::SystemProxyService>>()
    {
        Some(proxy) => {
            let proxy = proxy.inner();
            restore_with_retry(|| Box::pin(proxy.restore_before_kernel_unavailable())).await
        }
        None => true,
    };
    if let Some(tun) = app.try_state::<std::sync::Arc<crate::tun::TunCoordinator>>() {
        let status = tun.emergency_disable().await;
        // Unconfirmed TUN teardown is logged, never blocking (the TS console).
        if !matches!(status.phase.as_str(), "configured" | "unsupported") {
            crate::diag!(
                "[tun] TUN stop was not confirmed during quit: {}",
                status.phase
            );
        }
    }
    restored
}

/// `deps.flushLogs`: the shutdown marker (`bootstrap.ts` will-quit) + the
/// final queue flush. Best-effort — logging failures never block the exit.
async fn flush_logs(app: &tauri::AppHandle) {
    use tauri::Manager;
    if let Some(file_logs) = app.try_state::<std::sync::Arc<crate::file_log::FileLogService>>() {
        file_logs.write_app(
            crate::file_log::FileLogLevel::Info,
            "application shutdown completed",
            "shutdown",
        );
        let _ = file_logs.flush().await; // Best effort on exit, unlike diagnostics.
    }
}

/// The dispose step (the TS `state.*` teardown list, minus the surfaces this
/// build has not ported yet: tray, IPC dispose, exit monitor).
async fn dispose_services(app: &tauri::AppHandle) {
    use tauri::Manager;
    crate::runtime_intent::stop(app);
    if let Some(worker) =
        app.try_state::<std::sync::Arc<crate::profile_auto_update::ProfileAutoUpdater>>()
    {
        worker.stop();
    }
    if let Some(detector) =
        app.try_state::<std::sync::Arc<crate::network_detector::NetworkDetector>>()
    {
        detector.stop();
    }
    if let Some(updates) = app.try_state::<std::sync::Arc<crate::updates::UpdateService>>() {
        updates.dispose();
    }
    if let Some(substore) = app.try_state::<std::sync::Arc<crate::substore::SubStoreService>>() {
        substore.dispose();
    }
    if let Some(usage) = app.try_state::<std::sync::Arc<crate::usage::UsageHistoryService>>() {
        if let Err(error) = usage.flush() {
            crate::diag!("[usage-history] final flush failed: {error:?}");
        }
    }
    flush_logs(app).await;
}

/// `beginApplicationShutdown` — the single idempotent shutdown flow. Every
/// quit signal funnels here; the first call runs the ordered sequence, later
/// calls join it (no-op).
pub async fn begin_application_shutdown(app: tauri::AppHandle, session_ending: bool) {
    let _ = begin_application_shutdown_inner(app, session_ending, false).await;
}

/// Backup restore registration: reuse W3's complete shutdown sequence and
/// report network restore failures to the invoking renderer before relaunch.
pub async fn begin_application_restart(app: tauri::AppHandle) -> Result<(), IpcError> {
    begin_application_shutdown_inner(app, false, true).await
}

async fn begin_application_shutdown_inner(
    app: tauri::AppHandle,
    session_ending: bool,
    restart_after_shutdown: bool,
) -> Result<(), IpcError> {
    if session_ending {
        // Never launch a downloaded update's installer while Windows ends the session.
        crate::updates::cancel_install_on_exit();
    }
    if SHUTDOWN_IN_FLIGHT.swap(true, Ordering::SeqCst) {
        return Err(IpcError::internal("应用正在退出，请稍后重试"));
    }
    crate::diag!("[lifecycle] shutdown requested (session_ending={session_ending})");
    if restart_after_shutdown {
        crate::updates::cancel_install_on_exit();
    }
    IS_QUITTING.fetch_or(ORDINARY_QUIT, Ordering::SeqCst);
    use tauri::Manager;
    if let Some(proxy) = app.try_state::<std::sync::Arc<crate::system_proxy::SystemProxyService>>()
    {
        proxy.fence_for_quit();
    }

    // Proxy selections share the profile mutation boundary; the RUNTIME_UPDATE
    // gate IS that boundary in this build. Acquiring and RELEASING it once
    // here drains every accepted dispatcher-level mutation before teardown
    // (the TS `waitForProfileOperations` waits for the queue tail without
    // holding the boundary). Each flow step re-acquires the gate separately —
    // holding it across the whole flow would deadlock against the restore
    // step's own acquisition.
    //
    // Bounded: the fence above makes a kernel start abandon its ready wait,
    // but a holder that still does not let go (a wedged service pipe) must
    // not swallow the quit. The restore step's own acquisition is covered by
    // the flow deadline below.
    if !drain_gate(
        &crate::kernel::RUNTIME_UPDATE,
        std::time::Duration::from_millis(QUIT_DRAIN_TIMEOUT_MS),
    )
    .await
    {
        crate::diag!("[lifecycle] runtime gate still held after the drain window; continuing");
    }
    if !restart_after_shutdown {
        #[cfg(feature = "winui")]
        crate::winui::notify("hide");
        // Immediate feedback: the window goes away while teardown runs. A
        // cancelled quit (restore failed) reveals it again below.
        if let Some(window) = app.get_webview_window("main") {
            let _ = window.hide();
        }
    }
    let result = run_bounded_quit_flow(
        QuitFlowDeps {
            restore: {
                let app = app.clone();
                Box::new(move || Box::pin(async move { restore_network_before_quit(&app).await }))
            },
            stop_kernel: {
                let app = app.clone();
                Some(Box::new(move || {
                    Box::pin(async move {
                        // Inside the same mode queue as the restore step, so a
                        // queued renderer transition cannot interleave.
                        let _gate = crate::kernel::RUNTIME_UPDATE.lock().await;
                        if let Some(kernel) =
                            app.try_state::<std::sync::Arc<crate::kernel::KernelServices>>()
                        {
                            return kernel.stop().await;
                        }
                        Ok(serde_json::Value::Null)
                    })
                }))
            },
            dispose: {
                let app = app.clone();
                Some(Box::new(move || {
                    Box::pin(async move { dispose_services(&app).await })
                }))
            },
        },
        std::time::Duration::from_millis(QUIT_FLOW_TIMEOUT_MS),
    );

    let result = result.await;
    match result {
        QuitFlowResult::TimedOut => {
            crate::diag!(
                "[lifecycle] shutdown did not finish within {QUIT_FLOW_TIMEOUT_MS}ms; forcing exit"
            );
            if restart_after_shutdown {
                // A restart must not relaunch onto a half-torn-down runtime;
                // forcing the exit is the safe end state either way.
                crate::updates::cancel_install_on_exit();
            }
            force_exit(&app).await;
            Ok(())
        }
        QuitFlowResult::RestoreFailed => {
            if session_ending {
                // The host may terminate the process immediately. Preserve the
                // proxy backup/TUN journal so the next launch's init restores
                // them before replaying the saved user intent.
                flush_logs(&app).await;
                app.exit(0);
                return Ok(());
            }
            cancel_normal_quit(&IS_QUITTING);
            if let Some(proxy) =
                app.try_state::<std::sync::Arc<crate::system_proxy::SystemProxyService>>()
            {
                proxy.resume_mutations();
            }
            // Reveal the window so the user can fix the proxy and retry.
            #[cfg(feature = "winui")]
            crate::winui::notify("restore-failed");
            if let Some(window) = app.get_webview_window("main") {
                let _ = window.unminimize();
                let _ = window.show();
                let _ = window.set_focus();
            }
            // Release single-flight last: another quit must not set its
            // fences until this cancellation has finished clearing ours.
            SHUTDOWN_IN_FLIGHT.store(false, Ordering::SeqCst);
            Err(IpcError::internal(
                "无法恢复系统网络设置，应用尚未重启，请检查后重试",
            ))
        }
        QuitFlowResult::Quitting => {
            if restart_after_shutdown {
                // Give the successful IPC response time to reach the renderer.
                // Relaunch is requested only after proxy/kernel/guards/update
                // teardown and final log flush have completed.
                tauri::async_runtime::spawn(async move {
                    tokio::time::sleep(std::time::Duration::from_millis(250)).await;
                    app.request_restart();
                });
            } else {
                app.exit(0);
            }
            Ok(())
        }
    }
}

/// The forced path (flow deadline passed, or the user picked 强制退出 while a
/// quit hung): one bounded, gate-free attempt to put the owned system proxy
/// back, a bounded log flush, then exit — with a process-level backstop in
/// case the event loop itself is wedged. Anything left behind (proxy backup,
/// TUN journal) is restored by the next launch's startup recovery.
pub async fn force_exit(app: &tauri::AppHandle) {
    use tauri::Manager;
    IS_QUITTING.fetch_or(ORDINARY_QUIT, Ordering::SeqCst);
    let step = std::time::Duration::from_millis(FORCED_STEP_TIMEOUT_MS);
    if let Some(proxy) = app.try_state::<std::sync::Arc<crate::system_proxy::SystemProxyService>>()
    {
        let proxy = proxy.inner().clone();
        match tokio::time::timeout(step, proxy.restore_before_kernel_unavailable()).await {
            Ok(Ok(())) => {}
            Ok(Err(error)) => crate::diag!(
                "[lifecycle] forced exit: system proxy restore failed: {}",
                error.extract_message()
            ),
            Err(_) => crate::diag!("[lifecycle] forced exit: system proxy restore timed out"),
        }
    }
    let _ = tokio::time::timeout(step, flush_logs(app)).await;
    arm_exit_backstop(std::time::Duration::from_millis(FORCED_EXIT_GRACE_MS));
    app.exit(0);
}

/// A plain OS thread (not a runtime task, which a stuck runtime could starve)
/// that ends the process if the orderly `exit` never completed.
fn arm_exit_backstop(grace: std::time::Duration) {
    static ARMED: AtomicBool = AtomicBool::new(false);
    if ARMED.swap(true, Ordering::SeqCst) {
        return;
    }
    let _ = std::thread::Builder::new()
        .name("murge-exit-backstop".to_string())
        .spawn(move || {
            std::thread::sleep(grace);
            std::process::exit(0);
        });
}

/// The tray's 强制退出 entry: skip the ordered flow still in flight.
pub async fn force_quit_requested(app: tauri::AppHandle) {
    crate::diag!("[lifecycle] force quit requested from the tray");
    force_exit(&app).await;
}

// ---------------------------------------------------------------------------
// window-adapter.ts / boot-flags.ts — launch, close and second-instance rules
// ---------------------------------------------------------------------------

/// `MURGE_CI_BOOT_FLAGS` forwarding + argv, exactly like `parseBootFlags`.
pub fn has_boot_flag(argv: &[String], ci_flags: &str, flag: &str) -> bool {
    argv.iter().any(|arg| arg == flag) || ci_flags.split_whitespace().any(|value| value == flag)
}

/// Login-item silent launch: the window must not be shown.
pub fn launch_hidden() -> bool {
    let argv: Vec<String> = std::env::args().collect();
    has_boot_flag(
        &argv,
        &std::env::var("MURGE_CI_BOOT_FLAGS").unwrap_or_default(),
        "--hidden",
    )
}

/// `onSecondInstance`: a duplicate login registration (`--hidden`) must never
/// turn a tray-only startup into a visible launch; a manual launch reveals
/// the existing window. (Deep links are not registered in this shell yet.)
pub fn second_instance_reveals(argv: &[String]) -> bool {
    !argv.iter().any(|arg| arg == "--hidden")
}

pub fn reveal_main_window(app: &tauri::AppHandle) {
    use tauri::Manager;
    if is_quitting() {
        return;
    }
    #[cfg(feature = "winui")]
    crate::winui::notify("reveal");
    if let Some(window) = app.get_webview_window("main") {
        let _ = window.unminimize();
        let _ = window.show();
        let _ = window.set_focus();
    }
}

pub fn on_second_instance(app: &tauri::AppHandle, argv: &[String]) {
    if second_instance_reveals(argv) {
        reveal_main_window(app);
    }
}

/// What the close button does (the TS `window.on('close')`).
#[derive(Debug, PartialEq, Eq)]
pub enum CloseAction {
    /// A real quit is already running: let the window go.
    Allow,
    /// Close-to-tray (最小化到托盘而非退出).
    Hide,
    /// The same bounded restore-and-shutdown flow as the tray menu.
    Quit,
}

pub fn close_action(quitting: bool, close_to_tray: bool, tray_ready: bool) -> CloseAction {
    if quitting {
        CloseAction::Allow
    } else if close_to_tray && tray_ready {
        CloseAction::Hide
    } else {
        CloseAction::Quit
    }
}

/// Main-window wiring: close-to-tray and the hidden login launch. The window
/// is created invisible (`visible: false` in tauri.conf.json) and shown here
/// unless this is a `--hidden` login launch with 静默启动 on.
pub fn wire_main_window(app: &tauri::AppHandle) {
    use tauri::Manager;
    let Some(window) = app.get_webview_window("main") else {
        return;
    };
    crate::window_backdrop::apply(&window);
    // Before the window is shown: reopen at the size it was last left at.
    crate::window_state::attach(
        &window,
        app.try_state::<crate::paths::AppPaths>()
            .and_then(|paths| paths.app_data_root.clone())
            .as_deref(),
    );
    let handle = app.clone();
    let target = window.clone();
    window.on_window_event(move |event| {
        if let tauri::WindowEvent::CloseRequested { api, .. } = event {
            let close_to_tray = handle
                .try_state::<std::sync::Arc<crate::settings::SettingsStore>>()
                .map(|settings| settings.get().close_to_tray)
                .unwrap_or(true);
            match close_action(
                is_quitting(),
                close_to_tray,
                TRAY_READY.load(Ordering::SeqCst),
            ) {
                CloseAction::Allow => {}
                CloseAction::Hide => {
                    api.prevent_close();
                    let _ = target.hide();
                }
                CloseAction::Quit => {
                    api.prevent_close();
                    let app = handle.clone();
                    tauri::async_runtime::spawn(async move {
                        begin_application_shutdown(app, false).await;
                    });
                }
            }
        }
    });
    let silent_launch = app
        .try_state::<std::sync::Arc<crate::settings::SettingsStore>>()
        .map(|settings| settings.get().silent_launch)
        .unwrap_or(true);
    if show_on_launch(launch_hidden(), silent_launch) {
        let _ = window.show();
    }
}

/// A manual launch always shows the window. A login launch (`--hidden`)
/// stays in the tray only while 静默启动 is on.
pub fn show_on_launch(launch_hidden: bool, silent_launch: bool) -> bool {
    !launch_hidden || !silent_launch
}

/// Proxy guard cadence (clash-verge-rev defaults to 30s; same as Electron).
const PROXY_GUARD_INTERVAL_SECS: u64 = 30;

/// The proxy guard loop: repair an externally degraded owned proxy, never
/// fight a takeover. Gated live on the `proxyGuard` setting.
fn start_proxy_guard(app: tauri::AppHandle) {
    use tauri::Manager;
    tauri::async_runtime::spawn(async move {
        let mut interval =
            tokio::time::interval(std::time::Duration::from_secs(PROXY_GUARD_INTERVAL_SECS));
        interval.tick().await;
        loop {
            interval.tick().await;
            if is_quitting() {
                continue;
            }
            let enabled = app
                .try_state::<std::sync::Arc<crate::settings::SettingsStore>>()
                .map(|settings| settings.get().proxy_guard)
                .unwrap_or(false);
            if !enabled {
                continue;
            }
            let Ok(_gate) = runtime_update_guard().await else {
                continue;
            };
            if let Some(proxy) =
                app.try_state::<std::sync::Arc<crate::system_proxy::SystemProxyService>>()
            {
                match proxy.verify_integrity().await {
                    "repaired" => {
                        crate::diag!("[system-proxy] guard repaired an externally mutated proxy")
                    }
                    "repair-failed" => crate::diag!("[system-proxy] guard re-apply failed"),
                    _ => {}
                }
            }
        }
    });
}

/// Phase 4 desktop integration, started once from setup after every service
/// is managed: window rules, startup recovery + intent replay, connectivity
/// watchdog, proxy guard and the Windows session/power listener.
pub fn start_desktop_integration(app: &tauri::AppHandle) {
    wire_main_window(app);
    crate::runtime_intent::spawn_startup_recovery(app.clone());
    crate::network_detector::start(app.clone());
    crate::network_watch::start(app.clone());
    start_proxy_guard(app.clone());
    crate::session_events::install(app.clone());
    crate::notifications::start(app);
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::Arc;
    use tokio::sync::Mutex;

    fn ok<T: Send + 'static>(value: T) -> BoxFuture<'static, T> {
        Box::pin(async move { value })
    }

    #[test]
    fn login_launch_follows_silent_launch() {
        assert!(show_on_launch(false, true), "manual launch always shows");
        assert!(show_on_launch(false, false));
        assert!(
            !show_on_launch(true, true),
            "静默启动 keeps login launch in the tray"
        );
        assert!(
            show_on_launch(true, false),
            "静默启动 off pops the window after login"
        );
    }

    #[test]
    fn boot_flags_read_argv_and_the_ci_forwarder() {
        let argv = vec!["murge.exe".to_string(), "--hidden".to_string()];
        assert!(has_boot_flag(&argv, "", "--hidden"));
        assert!(!has_boot_flag(&argv, "", "--hidden-smoke"));
        assert!(has_boot_flag(
            &["murge.exe".to_string()],
            " --hidden-smoke  ",
            "--hidden-smoke"
        ));
    }

    #[test]
    fn a_hidden_second_instance_stays_in_the_tray() {
        assert!(!second_instance_reveals(&[
            "murge.exe".into(),
            "--hidden".into()
        ]));
        assert!(second_instance_reveals(&["murge.exe".into()]));
    }

    #[test]
    fn close_button_follows_the_close_to_tray_preference() {
        assert_eq!(close_action(false, true, true), CloseAction::Hide);
        assert_eq!(close_action(false, false, true), CloseAction::Quit);
        assert_eq!(close_action(true, false, true), CloseAction::Allow);
        assert_eq!(close_action(true, true, true), CloseAction::Allow);
        // No live tray: closing must not strand an unreachable process.
        assert_eq!(close_action(false, true, false), CloseAction::Quit);
    }

    #[tokio::test]
    async fn restore_failure_skips_stop_dispose_and_quit() {
        let stops = Arc::new(Mutex::new(Vec::new()));
        let stops_for_stop = std::sync::Arc::clone(&stops);
        let result = run_quit_flow(QuitFlowDeps {
            restore: Box::new(|| ok(false)),
            stop_kernel: Some(Box::new(move || {
                let stops = std::sync::Arc::clone(&stops_for_stop);
                Box::pin(async move {
                    stops.lock().await.push("stop");
                    Ok(serde_json::Value::Null)
                })
            })),
            dispose: None,
        });
        assert!(matches!(result.await, QuitFlowResult::RestoreFailed));
        assert!(stops.lock().await.is_empty());
    }

    #[tokio::test]
    async fn confirmed_restore_stops_then_disposes_then_quits() {
        let steps = Arc::new(Mutex::new(Vec::new()));
        let steps_for_stop = std::sync::Arc::clone(&steps);
        let steps_for_dispose = std::sync::Arc::clone(&steps);
        let result = run_quit_flow(QuitFlowDeps {
            restore: Box::new(|| ok(true)),
            stop_kernel: Some(Box::new(move || {
                let steps = std::sync::Arc::clone(&steps_for_stop);
                Box::pin(async move {
                    steps.lock().await.push("stop");
                    Ok(serde_json::Value::Null)
                })
            })),
            dispose: Some(Box::new(move || {
                let steps = std::sync::Arc::clone(&steps_for_dispose);
                Box::pin(async move {
                    steps.lock().await.push("dispose");
                })
            })),
        });
        assert!(matches!(result.await, QuitFlowResult::Quitting));
        assert_eq!(*steps.lock().await, vec!["stop", "dispose"]);
    }

    #[tokio::test]
    async fn cleanup_errors_never_block_the_quit() {
        // The proxy is already confirmed restored: a failing stop/dispose is
        // swallowed (the TS onCleanupError sink) and the quit still happens.
        let disposed = Arc::new(Mutex::new(false));
        let disposed_for_dispose = std::sync::Arc::clone(&disposed);
        let result = run_quit_flow(QuitFlowDeps {
            restore: Box::new(|| ok(true)),
            stop_kernel: Some(Box::new(|| {
                Box::pin(async {
                    let result: Result<serde_json::Value, IpcError> = Err(IpcError::code(
                        crate::error::code::KERNEL_CRASHED,
                        "stop exploded".to_string(),
                    ));
                    result
                })
            })),
            dispose: Some(Box::new(move || {
                let disposed = std::sync::Arc::clone(&disposed_for_dispose);
                Box::pin(async move {
                    *disposed.lock().await = true;
                })
            })),
        });
        assert!(matches!(result.await, QuitFlowResult::Quitting));
        assert!(*disposed.lock().await);
    }

    #[tokio::test]
    async fn a_hung_kernel_stop_cannot_swallow_the_quit() {
        // The kernel failed to start and its service never answers the stop:
        // the bounded flow must still come back (and the caller exits).
        let result = run_bounded_quit_flow(
            QuitFlowDeps {
                restore: Box::new(|| ok(true)),
                stop_kernel: Some(Box::new(|| Box::pin(std::future::pending()))),
                dispose: None,
            },
            std::time::Duration::from_millis(50),
        );
        assert!(matches!(result.await, QuitFlowResult::TimedOut));
    }

    #[tokio::test]
    async fn a_hung_restore_times_out_instead_of_blocking_forever() {
        let result = run_bounded_quit_flow(
            QuitFlowDeps {
                restore: Box::new(|| Box::pin(std::future::pending())),
                stop_kernel: None,
                dispose: None,
            },
            std::time::Duration::from_millis(50),
        );
        assert!(matches!(result.await, QuitFlowResult::TimedOut));
    }

    #[tokio::test]
    async fn the_bounded_flow_keeps_the_restore_failed_and_success_outcomes() {
        let failed = run_bounded_quit_flow(
            QuitFlowDeps {
                restore: Box::new(|| ok(false)),
                stop_kernel: None,
                dispose: None,
            },
            std::time::Duration::from_secs(5),
        );
        assert!(matches!(failed.await, QuitFlowResult::RestoreFailed));
        let quitting = run_bounded_quit_flow(
            QuitFlowDeps {
                restore: Box::new(|| ok(true)),
                stop_kernel: None,
                dispose: None,
            },
            std::time::Duration::from_secs(5),
        );
        assert!(matches!(quitting.await, QuitFlowResult::Quitting));
    }

    #[tokio::test]
    async fn the_gate_drain_gives_up_on_a_holder_that_never_releases() {
        let gate = tokio::sync::Mutex::new(());
        let held = gate.lock().await;
        assert!(!drain_gate(&gate, std::time::Duration::from_millis(50)).await);
        drop(held);
        assert!(drain_gate(&gate, std::time::Duration::from_millis(50)).await);
    }

    #[tokio::test]
    async fn restore_retry_succeeds_after_a_transient_failure() {
        let attempts = Arc::new(Mutex::new(0));
        let attempts_probe = std::sync::Arc::clone(&attempts);
        let restored = restore_with_retry(move || {
            let attempts = std::sync::Arc::clone(&attempts_probe);
            Box::pin(async move {
                let mut count = attempts.lock().await;
                *count += 1;
                if *count < 2 {
                    Err(IpcError::code(
                        crate::error::code::UPSTREAM_UNREACHABLE,
                        "transient".to_string(),
                    ))
                } else {
                    Ok(())
                }
            })
        })
        .await;
        assert!(restored);
        assert_eq!(*attempts.lock().await, 2);
    }

    #[tokio::test]
    async fn restore_retry_gives_up_after_the_bounded_attempts() {
        let attempts = Arc::new(Mutex::new(0));
        let attempts_probe = std::sync::Arc::clone(&attempts);
        let restored = restore_with_retry(move || {
            let attempts = std::sync::Arc::clone(&attempts_probe);
            Box::pin(async move {
                *attempts.lock().await += 1;
                Err(IpcError::code(
                    crate::error::code::UPSTREAM_UNREACHABLE,
                    "down".to_string(),
                ))
            })
        })
        .await;
        assert!(!restored);
        assert_eq!(*attempts.lock().await, 3);
    }

    #[tokio::test]
    async fn queued_mutation_is_rejected_after_shutdown_begins() {
        let gate = std::sync::Arc::new(tokio::sync::Mutex::new(()));
        let quitting = std::sync::Arc::new(AtomicU8::new(0));
        let held = gate.lock().await;
        let next_gate = gate.clone();
        let next_flag = quitting.clone();
        let (queued, ready) = tokio::sync::oneshot::channel();
        let task = tokio::spawn(async move {
            queued.send(()).unwrap();
            lock_runtime_update(&next_gate, &next_flag).await.is_err()
        });
        ready.await.unwrap();
        quitting.store(ORDINARY_QUIT, Ordering::SeqCst);
        drop(held);
        assert!(task.await.unwrap());
        cancel_normal_quit(&quitting);
        assert!(lock_runtime_update(&gate, &quitting).await.is_ok());
    }
    #[tokio::test]
    async fn cancelled_quit_keeps_queued_runtime_mutations_fenced_during_session_end() {
        let gate = tokio::sync::Mutex::new(());
        let quitting = AtomicU8::new(ORDINARY_QUIT | SESSION_ENDING);
        cancel_normal_quit(&quitting);
        assert!(lock_runtime_update(&gate, &quitting).await.is_err());
    }
}
