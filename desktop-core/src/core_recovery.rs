//! What the user can do about a core that does not start: the failure notice
//! (banner state and system notification), a retry that also brings back the
//! wanted proxy/TUN state, and the one-click repair of the installed service.
//!
//! The repair runs the packaged `tun-service.exe --install` behind a UAC
//! prompt, exactly what the installer runs. It re-creates the service, its
//! trust and its data; the user's settings live elsewhere and are untouched.

use std::io::{self, Read};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicUsize, Ordering};
use std::time::Duration;

use serde_json::{json, Value};

use crate::error::{code, IpcError};
use crate::file_log::{app_log, FileLogLevel};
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
pub fn notify_failure(app: &crate::desktop::AppHandle, reason: &str) {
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

fn read_install_failure(directory: &Path) -> io::Result<Option<String>> {
    let file = match std::fs::File::open(directory.join(INSTALL_FAILURE_FILE)) {
        Err(e) if e.kind() == io::ErrorKind::NotFound => return Ok(None),
        other => other?,
    };
    // A damaged record must not allocate the entire file on every app launch.
    let mut bytes = Vec::with_capacity(4096);
    file.take(4096).read_to_end(&mut bytes)?;
    let text = String::from_utf8_lossy(&bytes);
    let reason = text.trim();
    Ok(Some(if reason.is_empty() {
        "unknown error".into()
    } else {
        reason.chars().take(1000).collect()
    }))
}

/// The service stage of CoreRecoveryResult in src/shared/ipc.ts.
/// Only the installer knows whether it actually restarted the previous image.
#[derive(serde::Serialize, Debug, PartialEq)]
#[serde(tag = "state", content = "message", rename_all = "camelCase")]
enum ServiceResult {
    Skipped,
    Installed,
    PreviousRunning(String),
    Failed(String),
    Busy(String),
    Cancelled(String),
    Unconfirmed(String),
}

// Only exits 10 and 12 guarantee that this invocation wrote the record.
// See installerExitCode in native/tun-service/service_replacement.go.
fn repair_result(exit: Option<i32>, directory: &Path) -> ServiceResult {
    use ServiceResult::*;
    match exit {
        Some(0) => Installed,
        Some(code @ (10 | 12)) => {
            let reason = match read_install_failure(directory) {
                Ok(Some(reason)) => reason,
                Ok(None) => "安装失败记录已丢失，请重新运行安装包".into(),
                Err(e) => format!("无法读取安装失败记录：{e}"),
            };
            if code == 12 {
                PreviousRunning(reason)
            } else {
                Failed(reason)
            }
        }
        Some(11) => Busy("已有服务安装、修复或卸载正在进行，请稍后重试".into()),
        Some(13) => PreviousRunning("旧服务已恢复运行，但无法写入本次升级的失败记录".into()),
        Some(1223) => Cancelled("未获得管理员授权，核心服务没有修复".into()),
        Some(125) => Failed("未能启动核心服务安装程序，请检查安装目录和管理员权限".into()),
        Some(code) => Failed(format!(
            "核心服务安装程序异常退出（退出码 {code}），请重新运行安装包"
        )),
        None => Unconfirmed("无法确认核心服务安装结果，请检查服务状态".into()),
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
        "  if ($_.Exception.NativeErrorCode -eq 1223 -or $_.Exception.InnerException.NativeErrorCode -eq 1223) { exit 1223 }".to_string(),
        "  exit 125".to_string(),
        "}".to_string(),
    ]
    .join("\n")
}

fn repair_directory() -> Result<PathBuf, IpcError> {
    if !cfg!(windows) {
        return Err(IpcError::unsupported("仅 Windows 支持修复核心服务"));
    }
    service_directory()
        .filter(|directory| directory.join("tun-service.exe").is_file())
        .ok_or_else(|| {
            IpcError::internal("安装目录缺少核心服务组件，请重新下载安装包并安装，配置不会丢失")
        })
}

async fn reinstall_service(directory: &Path) -> ServiceResult {
    let launcher = repair_launcher(&directory.join("tun-service.exe"));
    match tokio::time::timeout(
        REPAIR_TIMEOUT,
        crate::lan_gateway::run_powershell(&launcher),
    )
    .await
    {
        Ok(Ok(exit)) => repair_result(exit, directory),
        Ok(Err(reason)) => ServiceResult::Failed(reason),
        Err(_) => {
            ServiceResult::Unconfirmed("等待安装程序超时，服务状态尚未确认，请勿重复安装".into())
        }
    }
}

// The UI, diagnostics and retry path all use the same two independent outcomes.
// Once the operation has started, a failure of either stage is data, not an IPC error.
fn recovery_outcome(service: ServiceResult, started: IpcResult) -> Value {
    let kernel = match started {
        Ok(status) if status["phase"] == "running" => status,
        Ok(_) => crate::privileged_kernel::failed_status(&IpcError::internal(
            "未能确认内核已启动，请检查内核状态",
        )),
        Err(e) => crate::privileged_kernel::failed_status(&e),
    };
    let ok = matches!(service, ServiceResult::Skipped | ServiceResult::Installed)
        && kernel["phase"] == "running";
    let result = json!({"service":service, "kernel":kernel});
    app_log(
        if ok {
            FileLogLevel::Info
        } else {
            FileLogLevel::Warn
        },
        "core-recovery",
        &format!(
            "service={} kernel={} serviceDetail={} kernelDetail={}",
            result["service"]["state"].as_str().unwrap_or_default(),
            result["kernel"]["phase"].as_str().unwrap_or_default(),
            result["service"]["message"].as_str().unwrap_or("-"),
            result["kernel"]["lastError"].as_str().unwrap_or("-")
        ),
    );
    result
}

pub async fn dispatch(
    app: &crate::desktop::AppHandle,
    channel: &str,
    kernel: &crate::kernel::KernelServices,
    proxy: &crate::system_proxy::SystemProxyService,
    tun: &crate::tun::TunCoordinator,
) -> IpcResult {
    // Reject duplicate clicks across windows instead of queuing a second UAC prompt.
    static ACTION: tokio::sync::Mutex<()> = tokio::sync::Mutex::const_new(());
    let directory = match channel {
        "core-recovery:get-install-failure" => {
            let dir =
                service_directory().ok_or_else(|| IpcError::internal("无法定位核心服务目录"))?;
            return read_install_failure(&dir).map(Value::from).map_err(|e| {
                crate::diag!("[core-recovery] read install result: {e}");
                IpcError::internal(format!("无法读取核心服务安装记录：{e}"))
            });
        }
        "core-recovery:retry" => None,
        "core-recovery:repair" => Some(repair_directory()?),
        _ => {
            return Err(IpcError::unsupported(format!(
                "unsupported recovery action: {channel}"
            )))
        }
    };
    let _action = ACTION
        .try_lock()
        .map_err(|_| IpcError::internal("内核恢复操作正在进行，请勿重复操作"))?;
    let result = {
        let _gate = crate::lifecycle::runtime_update_guard().await?;
        let service = if let Some(directory) = directory {
            proxy
                .restore_before_kernel_unavailable()
                .await
                .inspect_err(|e| {
                    crate::diag!(
                        "[core-recovery] proxy restore blocked repair: {}",
                        e.parts().0
                    );
                })?;
            // A broken service may itself be the reason stop cannot connect.
            // The elevated installer independently requires a confirmed stop.
            if let Err(e) = crate::runtime_intent::stop_kernel_with_tun(kernel, tun).await {
                crate::diag!(
                    "[core-recovery] stop unconfirmed, installer will recheck: {}",
                    e.parts().0
                );
            }
            reinstall_service(&directory).await
        } else {
            ServiceResult::Skipped
        };
        // Even on UAC cancellation, restore the previously running core.
        recovery_outcome(service, kernel.start().await)
    };
    crate::runtime_intent::wake(app);
    Ok(result)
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
        assert_eq!(read_install_failure(directory.path()).unwrap(), None);
        std::fs::write(
            directory.path().join(INSTALL_FAILURE_FILE),
            "start service: access denied\n",
        )
        .unwrap();
        assert_eq!(
            read_install_failure(directory.path()).unwrap().as_deref(),
            Some("start service: access denied")
        );
    }

    #[test]
    fn recovery_keeps_service_and_kernel_outcomes_independent() {
        use ServiceResult::*;
        for (service, state) in [
            (Skipped, "skipped"),
            (Installed, "installed"),
            (PreviousRunning("rollback".into()), "previousRunning"),
            (Failed("install failure".into()), "failed"),
            (Busy("busy".into()), "busy"),
            (Cancelled("UAC denied".into()), "cancelled"),
            (Unconfirmed("timeout".into()), "unconfirmed"),
        ] {
            let expected = json!(service);
            assert_eq!(expected["state"], state);
            let failure = IpcError::code(code::KERNEL_SPAWN_FAILED, "port 7890 busy");
            let result = recovery_outcome(service, Err(failure));
            assert_eq!(result["service"], expected);
            assert_eq!(result["kernel"]["phase"], "failed");
            assert_eq!(result["kernel"]["lastError"], "port 7890 busy");
            assert_eq!(result["kernel"]["repairable"], false);
        }
        let running = json!({"phase":"running", "pid":123});
        let result = recovery_outcome(
            PreviousRunning("stop timed out".into()),
            Ok(running.clone()),
        );
        assert_eq!(result["service"]["state"], "previousRunning");
        assert_eq!(result["service"]["message"], "stop timed out");
        assert_eq!(result["kernel"], running);
    }

    #[test]
    fn install_record_is_bounded_and_unreadable_is_not_absent() {
        let directory = tempfile::tempdir().unwrap();
        let path = directory.path().join(INSTALL_FAILURE_FILE);
        std::fs::write(&path, "错".repeat(5000)).unwrap();
        assert_eq!(
            read_install_failure(directory.path()).unwrap(),
            Some("错".repeat(1000))
        );
        std::fs::remove_file(&path).unwrap();
        std::fs::create_dir(path).unwrap();
        assert!(read_install_failure(directory.path()).is_err());
    }

    #[test]
    fn launcher_elevates_the_packaged_service_and_reports_its_result() {
        let script = repair_launcher(Path::new("C:\\Program Files\\It's\\tun-service.exe"));
        assert!(script.contains("-FilePath 'C:\\Program Files\\It''s\\tun-service.exe'"));
        assert!(script.contains("-ArgumentList '--install' -Verb RunAs"));
        assert!(script.contains("exit $process.ExitCode"));

        let dir = tempfile::tempdir().unwrap();
        std::fs::write(dir.path().join(INSTALL_FAILURE_FILE), "stop timed out").unwrap();
        use ServiceResult::*;
        let outcome = |code| repair_result(Some(code), dir.path());
        assert_eq!(outcome(0), Installed);
        assert_eq!(outcome(10), Failed("stop timed out".into()));
        assert_eq!(outcome(12), PreviousRunning("stop timed out".into()));
        assert!(matches!(outcome(13), PreviousRunning(msg) if !msg.contains("stop timed out")));
        assert!(matches!(outcome(1223), Cancelled(_)));
        assert!(matches!(outcome(11), Busy(_)));
        assert!(matches!(outcome(1), Failed(msg) if !msg.contains("stop timed out")));
        assert!(matches!(repair_result(None, dir.path()), Unconfirmed(_)));
    }

    #[test]
    fn notice_shows_the_first_line_only() {
        let body = notice_body("核心服务没有运行。\nmihomo: detail");
        assert!(body.contains("核心服务没有运行"));
        assert!(!body.contains("mihomo"));
        assert!(notice_body(&"长".repeat(300)).contains('…'));
    }
}
