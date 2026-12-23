//! What the user can do about a core that does not start: the failure notice
//! (banner state and system notification), a retry that also brings back the
//! wanted proxy/TUN state, and the one-click repair of the installed service.
//!
//! The repair runs the packaged `tun-service.exe --install` behind a UAC
//! prompt, exactly what the installer runs. It re-creates the service, its
//! trust and its data; the user's settings live elsewhere and are untouched.

use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::Arc;
use std::time::Duration;

use serde_json::Value;

use crate::error::{code, IpcError};
use crate::ipc::IpcResult;

/// Written by a failed `--install` (native/tun-service/service_replacement.go),
/// removed by a successful one.
const INSTALL_FAILURE_FILE: &str = "install-failure.txt";
/// The UAC prompt plus stopping, replacing and starting the service.
const REPAIR_TIMEOUT: Duration = Duration::from_secs(300);
/// Background starts that fail in a row before a notification is shown: the
/// first ones are often a service that is still starting after a logon.
const FAILURES_BEFORE_NOTICE: usize = 3;

/// Reinstalling the service can fix these; a bad profile or a busy port are
/// not the service's fault.
pub fn is_service_fault(error: &IpcError) -> bool {
    matches!(
        error.parts().0,
        code::UPSTREAM_UNREACHABLE | code::TUN_SERVICE_CONFLICT | code::TUN_HELPER_PROTOCOL_INVALID
    )
}

/// Counts failed background starts; true exactly when the user should be told.
#[derive(Default)]
pub struct FailureStreak(AtomicUsize);

impl FailureStreak {
    pub fn failed(&self) -> bool {
        self.0.fetch_add(1, Ordering::SeqCst) + 1 == FAILURES_BEFORE_NOTICE
    }
    pub fn succeeded(&self) {
        self.0.store(0, Ordering::SeqCst);
    }
}

/// The system notification of a core that stays down. The window may be
/// hidden in the tray, where nothing else would show it.
pub fn notify_failure(app: &tauri::AppHandle, reason: &str) {
    if crate::lifecycle::is_quitting() {
        return;
    }
    crate::notifications::show_navigate_toast(
        app,
        crate::i18n::t("notify.kernelFailedTitle").to_string(),
        notice_body(reason),
        "/overview",
    );
}

fn notice_body(reason: &str) -> String {
    let first = reason.lines().next().unwrap_or_default().trim();
    let mut short: String = first.chars().take(120).collect();
    if short.len() < first.len() {
        short.push('…');
    }
    crate::i18n::tf(
        "notify.kernelFailedBody",
        &[short.trim_end_matches(['。', '.'])],
    )
}

fn service_directory() -> Option<PathBuf> {
    let executable = std::env::current_exe().ok()?;
    Some(executable.parent()?.join("resources").join("tun-service"))
}

fn read_install_failure(directory: &Path) -> Option<String> {
    let text = std::fs::read(directory.join(INSTALL_FAILURE_FILE)).ok()?;
    let text = String::from_utf8_lossy(&text);
    let reason: String = text.trim().chars().take(1000).collect();
    Some(if reason.is_empty() {
        "unknown error".into()
    } else {
        reason
    })
}

/// Outcome of the elevated install, from the launcher's exit code.
fn repair_result(exit_code: Option<i32>, failure: Option<String>) -> Result<(), IpcError> {
    match exit_code {
        Some(0) => Ok(()),
        Some(1223) => Err(IpcError::internal("未获得管理员授权，核心服务没有修复")),
        _ => Err(IpcError::internal(format!(
            "修复核心服务失败：{}",
            failure.unwrap_or_else(|| "请重新运行安装包".into())
        ))),
    }
}

/// `Start-Process -Verb RunAs` shows the UAC prompt; 1223 is its refusal.
fn repair_launcher(executable: &Path) -> String {
    let executable = crate::updates::ps_literal(&executable.to_string_lossy());
    [
        "try {".to_string(),
        format!("  $process = Start-Process -FilePath {executable} -ArgumentList '--install' -Verb RunAs -WindowStyle Hidden -Wait -PassThru -ErrorAction Stop"),
        "  exit $process.ExitCode".to_string(),
        "} catch {".to_string(),
        "  exit 1223".to_string(),
        "}".to_string(),
    ]
    .join("\n")
}

async fn reinstall_service() -> Result<(), IpcError> {
    if !cfg!(windows) {
        return Err(IpcError::unsupported("仅 Windows 支持修复核心服务"));
    }
    let directory = service_directory()
        .filter(|directory| directory.join("tun-service.exe").is_file())
        .ok_or_else(|| {
            IpcError::internal("安装目录缺少核心服务组件，请重新下载安装包并安装，配置不会丢失")
        })?;
    let launcher = repair_launcher(&directory.join("tun-service.exe"));
    let exit_code = tokio::time::timeout(
        REPAIR_TIMEOUT,
        crate::lan_gateway::run_powershell(&launcher),
    )
    .await
    .map_err(|_| IpcError::internal("修复核心服务超时，请重启电脑后重试"))?
    .map_err(IpcError::internal)?;
    repair_result(exit_code, read_install_failure(&directory))
}

/// `core-recovery:*` — these need the app handle, so they sit beside the
/// main dispatch table like `local:*` and `mitm:*`.
pub async fn dispatch(app: &tauri::AppHandle, channel: &str) -> IpcResult {
    use tauri::Manager;
    let kernel = app
        .state::<Arc<crate::kernel::KernelServices>>()
        .inner()
        .clone();
    match channel {
        "core-recovery:get-install-failure" => Ok(service_directory()
            .and_then(|directory| read_install_failure(&directory))
            .map_or(Value::Null, Value::String)),
        "core-recovery:retry" => {
            let started = {
                let _gate = crate::lifecycle::runtime_update_guard().await?;
                kernel.start().await
            };
            // The wanted system proxy and TUN state follows the core.
            crate::runtime_intent::wake(app);
            started
        }
        "core-recovery:repair" => {
            let proxy = app
                .state::<Arc<crate::system_proxy::SystemProxyService>>()
                .inner()
                .clone();
            let tun = app
                .state::<Arc<crate::tun::TunCoordinator>>()
                .inner()
                .clone();
            let (repaired, started) = {
                let _gate = crate::lifecycle::runtime_update_guard().await?;
                // Reinstalling stops the core: the system proxy must not keep
                // pointing at it. The wanted state is restored below.
                proxy.restore_before_kernel_unavailable().await?;
                let _ = crate::runtime_intent::stop_kernel_with_tun(&kernel, &tun).await;
                let repaired = reinstall_service().await;
                // Also after a refusal: a core that ran before runs again.
                (repaired, kernel.start().await)
            };
            crate::runtime_intent::wake(app);
            repaired?;
            started
        }
        _ => Err(IpcError::unsupported(format!(
            "channel {channel} is not supported"
        ))),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_service_faults_offer_a_repair() {
        for fault in [
            code::UPSTREAM_UNREACHABLE,
            code::TUN_SERVICE_CONFLICT,
            code::TUN_HELPER_PROTOCOL_INVALID,
        ] {
            assert!(is_service_fault(&IpcError::code(fault, "x")), "{fault}");
        }
        for other in [code::KERNEL_SPAWN_FAILED, code::KERNEL_START_TIMEOUT] {
            assert!(!is_service_fault(&IpcError::code(other, "x")), "{other}");
        }
    }

    #[test]
    fn a_streak_notifies_once_until_a_start_succeeds() {
        let streak = FailureStreak::default();
        let told: Vec<bool> = (0..5).map(|_| streak.failed()).collect();
        assert_eq!(told, [false, false, true, false, false]);
        streak.succeeded();
        assert!(!streak.failed() && !streak.failed() && streak.failed());
    }

    #[test]
    fn install_failure_is_read_only_when_recorded() {
        let directory = tempfile::tempdir().unwrap();
        assert_eq!(read_install_failure(directory.path()), None);
        std::fs::write(
            directory.path().join(INSTALL_FAILURE_FILE),
            "start service: access denied\n",
        )
        .unwrap();
        assert_eq!(
            read_install_failure(directory.path()).as_deref(),
            Some("start service: access denied")
        );
    }

    #[test]
    fn launcher_elevates_the_packaged_service_and_reports_its_result() {
        let script = repair_launcher(Path::new("C:\\Program Files\\It's\\tun-service.exe"));
        assert!(script.contains("-FilePath 'C:\\Program Files\\It''s\\tun-service.exe'"));
        assert!(script.contains("-ArgumentList '--install' -Verb RunAs"));
        assert!(script.contains("exit $process.ExitCode"));

        assert!(repair_result(Some(0), None).is_ok());
        let refused = repair_result(Some(1223), None).unwrap_err();
        assert!(refused.extract_message().contains("管理员授权"));
        let failed = repair_result(Some(1), Some("stop timed out".into())).unwrap_err();
        assert!(failed.extract_message().contains("stop timed out"));
    }

    #[test]
    fn notice_shows_the_first_line_only() {
        let body = notice_body("核心服务没有运行。\nmihomo: detail");
        assert!(body.contains("核心服务没有运行"));
        assert!(!body.contains("mihomo"));
        assert!(notice_body(&"长".repeat(300)).contains('…'));
    }
}
