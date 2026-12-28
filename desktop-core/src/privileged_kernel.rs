//! The Windows production kernel gateway backed by the installed LocalSystem
//! service — Rust port of `kernel/privileged-service-gateway.ts` and
//! `kernel/privileged-exit-monitor.ts`.
//!
//! The service owns one mihomo process for the complete application runtime,
//! including while TUN is off. TUN is therefore a controller config mutation
//! (the hot-switch adapter), never a second process or a port hand-off.

use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use futures_util::future::BoxFuture;
use serde_json::{json, Value};

use crate::error::{code, IpcError};
use crate::events::EventHub;
use crate::tun_service::{TunOwnedSession, TunServiceClient};

/// One readiness attempt: `Ok(Some(version))` once the authenticated
/// controller answers for this run's endpoint.
pub type ReadinessProbe =
    Arc<dyn Fn() -> BoxFuture<'static, Result<Option<String>, IpcError>> + Send + Sync>;
/// Builds the service profile (ports, secret, active document, TUN block
/// present but disabled) for one start.
pub type ProfileBuilder = Arc<dyn Fn() -> Result<String, IpcError> + Send + Sync>;
/// `(channel, specificVersion)` from the durable kernel selection.
pub type VersionSelection = Arc<dyn Fn() -> (String, Option<String>) + Send + Sync>;

pub struct PrivilegedKernelOptions {
    /// Read on every start: the controller port is user-configurable and a
    /// kernel restart must follow the persisted value (the TS runtime factory).
    pub controller_port: Arc<dyn Fn() -> i64 + Send + Sync>,
    /// Bounded wait for the controller of a freshly started core. A cold
    /// service home may need to initialize provider caches first; liveness is
    /// still checked on every iteration, so this is not a blind delay.
    pub ready_timeout_ms: u64,
    /// The SCM start window absorbed by the service-call retries.
    pub service_retry_ms: u64,
    pub poll_ms: u64,
    /// (网关模式, allow-lan), read after every start and handed to the
    /// service (which forgets both when it restarts). None skips the sync.
    pub lan_gateway: Option<Arc<dyn Fn() -> (bool, bool) + Send + Sync>>,
    /// Polled by every wait loop of a start. True abandons the start (the app
    /// is quitting): a core that never becomes ready must not hold the start
    /// queue — and the runtime gate the quit flow drains — for the whole
    /// ready window.
    pub abort: Arc<dyn Fn() -> bool + Send + Sync>,
    /// Moves configured listener ports that Windows reserves to usable ones
    /// and persists them; returns the `(from, to)` moves. Blocking (it may
    /// run `netsh`). None: a reserved port fails the start with advice.
    pub relocate_reserved: Option<RelocateReserved>,
}

pub type RelocateReserved =
    Arc<dyn Fn(Vec<u16>) -> Result<Vec<(u16, u16)>, IpcError> + Send + Sync>;

fn start_aborted() -> IpcError {
    IpcError::internal("应用正在退出，已取消内核启动")
}

impl Default for PrivilegedKernelOptions {
    fn default() -> Self {
        PrivilegedKernelOptions {
            controller_port: Arc::new(|| 9090),
            ready_timeout_ms: 60_000,
            service_retry_ms: 10_000,
            poll_ms: 100,
            lan_gateway: None,
            abort: Arc::new(|| false),
            relocate_reserved: None,
        }
    }
}

fn stopped_status() -> Value {
    json!({
        "phase": "stopped", "pid": null, "version": null, "controllerUrl": null,
        "startedAt": null, "lastError": null
    })
}

pub(crate) fn failed_status(error: &IpcError) -> Value {
    let mut status = stopped_status();
    status["phase"] = json!("failed");
    status["lastError"] = json!(error.parts().1);
    status["repairable"] = json!(crate::core_recovery::is_service_fault(error));
    status
}

fn owns_child(outcome: &str) -> bool {
    matches!(outcome, "running" | "starting" | "stopping")
}

pub struct PrivilegedKernelGateway {
    client: Arc<TunServiceClient>,
    build_profile: ProfileBuilder,
    readiness: ReadinessProbe,
    can_start: Arc<dyn Fn() -> bool + Send + Sync>,
    version_selection: VersionSelection,
    options: PrivilegedKernelOptions,
    status: Mutex<Value>,
    /// Start/stop/liveness share one queue: the five-second monitor must never
    /// reconcile halfway through a start and overwrite its transitional status.
    queue: tokio::sync::Mutex<()>,
    pub status_listeners: EventHub,
}

impl PrivilegedKernelGateway {
    pub fn new(
        client: Arc<TunServiceClient>,
        build_profile: ProfileBuilder,
        readiness: ReadinessProbe,
        can_start: Arc<dyn Fn() -> bool + Send + Sync>,
        version_selection: VersionSelection,
        options: PrivilegedKernelOptions,
    ) -> Self {
        PrivilegedKernelGateway {
            client,
            build_profile,
            readiness,
            can_start,
            version_selection,
            options,
            status: Mutex::new(stopped_status()),
            queue: tokio::sync::Mutex::new(()),
            status_listeners: EventHub::new(),
        }
    }

    pub fn client(&self) -> &Arc<TunServiceClient> {
        &self.client
    }

    pub fn get_status(&self) -> Value {
        self.status
            .lock()
            .expect("privileged status mutex poisoned")
            .clone()
    }

    fn set_status(&self, status: Value) {
        *self
            .status
            .lock()
            .expect("privileged status mutex poisoned") = status.clone();
        self.status_listeners.emit(&status);
    }

    fn phase(&self) -> String {
        self.get_status()["phase"]
            .as_str()
            .unwrap_or("stopped")
            .to_string()
    }

    fn controller_url(&self) -> String {
        format!("http://127.0.0.1:{}", (self.options.controller_port)())
    }

    /// Remove a service-owned child left by an abnormal GUI exit before the
    /// persisted runtime intent replays. This also guarantees stale TUN
    /// routes are gone. One immediate probe keeps startup responsive; start()
    /// repeats it with the bounded SCM retry.
    /// Return true only when the service positively confirmed there is no
    /// child. A transition without an owned session makes stop() a no-op.
    pub async fn initialize(&self) -> Result<bool, IpcError> {
        let _queue = self.queue.lock().await;
        let response = self.client.reconcile().await?;
        let confirmed = if owns_child(&response.outcome) {
            let owned = self.client.get_owned_session().is_some_and(|session| {
                response.session_id.as_ref() == Some(&session.session_id)
                    && response.pid == Some(session.pid)
            });
            self.client.stop().await?;
            owned
        } else {
            response.outcome == "stopped"
        };
        self.set_status(stopped_status());
        Ok(confirmed && self.client.get_owned_session().is_none())
    }

    pub async fn start(&self) -> Result<Value, IpcError> {
        let _queue = self.queue.lock().await;
        if matches!(self.phase().as_str(), "running" | "starting") {
            return Ok(self.get_status());
        }
        if !(self.can_start)() {
            return Err(IpcError::unsupported(
                "内核已停用，请先在通用设置中启用内核。",
            ));
        }
        let started = Instant::now();
        self.set_status(json!({
            "phase": "starting", "pid": null, "version": null,
            "controllerUrl": self.controller_url(), "startedAt": null, "lastError": null
        }));
        let result = self.start_inner().await;
        crate::file_log::kernel_result(
            "service-ready",
            &format!(
                "pid={:?}",
                self.client.get_owned_session().map(|session| session.pid)
            ),
            started,
            &result,
        );
        match result {
            Ok(status) => Ok(status),
            Err(error) => {
                let _ = self.client.stop().await;
                self.set_status(failed_status(&error));
                Err(error)
            }
        }
    }

    async fn start_inner(&self) -> Result<Value, IpcError> {
        // Reconcile every start: an abnormal GUI exit leaves a service-owned
        // core with the previous run's controller secret/ports, which must be
        // stopped before this run's authenticated endpoint starts.
        let stale = self.retry_service(|| self.client.reconcile()).await?;
        if owns_child(&stale.outcome) {
            self.client.stop().await?;
        } else {
            // The service just said it owns no core, so a session remembered
            // from an earlier one must not refuse this start locally.
            self.client.forget_owned_session();
        }
        let mut profile = (self.build_profile)()?;
        let (channel, specific) = (self.version_selection)();
        let requested = match channel.as_str() {
            "specific" => specific,
            "preview" | "smart" => Some(channel.clone()),
            _ => None,
        };
        // A Windows-reserved port makes mihomo run without a controller (it
        // only logs the failed listen). The service releases reserved
        // listener ports itself (WinNAT restart) right before it spawns the
        // core, so the configured ports are tried first. Whatever is still
        // reserved after that start moves to usable ports, and only when
        // that is impossible does the start fail, now, with the reason.
        let reserved_before = crate::port_reservation::reserved_ports(
            crate::port_reservation::listener_ports(&profile),
        )
        .await;
        let mut owned = self
            .start_moving_ports(&mut profile, requested.as_deref())
            .await?;
        if !reserved_before.is_empty() {
            // Every listener, not only the ones reserved before: the WinNAT
            // restart can reserve a port that was free until now.
            let mut still = crate::port_reservation::reserved_ports(
                crate::port_reservation::listener_ports(&profile),
            )
            .await;
            if !still.is_empty() {
                self.client.stop().await?;
                if let Some(relocate) = self.options.relocate_reserved.clone() {
                    let ports = still.clone();
                    let moved = tokio::task::spawn_blocking(move || relocate(ports))
                        .await
                        .map_err(|error| IpcError::internal(error.to_string()))??;
                    if !moved.is_empty() {
                        profile = (self.build_profile)()?;
                        still = crate::port_reservation::reserved_ports(
                            crate::port_reservation::listener_ports(&profile),
                        )
                        .await;
                    }
                }
                if !still.is_empty() {
                    return Err(IpcError::code(
                        code::KERNEL_SPAWN_FAILED,
                        crate::port_reservation::reserved_ports_message(&still),
                    ));
                }
                owned = self
                    .start_moving_ports(&mut profile, requested.as_deref())
                    .await?;
            }
        }
        // A port another program holds (one the service could not see or
        // terminate, e.g. inside WSL's mirrored network) makes mihomo log a
        // failed listen and keep running; a foreign controller on our port
        // even answers our readiness probe with 401. Move exactly the ports
        // mihomo could not bind and start once more on the new ones.
        let observed = match self.wait_until_ready_or_exited().await? {
            WaitOutcome::Ready(version) => version,
            WaitOutcome::BindConflict(ports) => {
                self.client.stop().await?;
                self.move_ports(&mut profile, &ports).await?;
                owned = self
                    .start_moving_ports(&mut profile, requested.as_deref())
                    .await?;
                match self.wait_until_ready_or_exited().await? {
                    WaitOutcome::Ready(version) => version,
                    WaitOutcome::BindConflict(ports) => {
                        self.client.stop().await?;
                        return Err(ports_in_use(&ports));
                    }
                }
            }
        };
        if let Some(requested) = requested.as_deref().filter(|value| is_release_tag(value)) {
            let effective = observed
                .as_deref()
                .map(|value| value.trim_start_matches('v'));
            if effective != Some(requested.trim_start_matches('v')) {
                return Err(IpcError::code(
                    code::ARTIFACT_HASH_MISMATCH,
                    format!(
                        "内核版本未生效：请求 {requested}，实际 {}",
                        observed.as_deref().unwrap_or("未知")
                    ),
                ));
            }
        }
        let status = json!({
            "phase": "running", "pid": owned.pid, "version": observed,
            "controllerUrl": self.controller_url(),
            "startedAt": chrono::Utc::now().to_rfc3339_opts(chrono::SecondsFormat::Millis, true),
            "lastError": null
        });
        self.set_status(status.clone());
        if let Some(lan_gateway) = &self.options.lan_gateway {
            let (gateway, allow_lan) = lan_gateway();
            crate::lan_gateway::sync_after_start(&self.client, gateway, allow_lan).await;
        }
        Ok(status)
    }

    pub async fn stop(&self) -> Result<Value, IpcError> {
        let _queue = self.queue.lock().await;
        if self.phase() == "stopped" {
            return Ok(self.get_status());
        }
        let mut stopping = self.get_status();
        stopping["phase"] = json!("stopping");
        self.set_status(stopping);
        match self.client.stop().await {
            Ok(()) => {
                self.set_status(stopped_status());
                Ok(self.get_status())
            }
            Err(error) => {
                let mut failed = self.get_status();
                failed["phase"] = json!("failed");
                failed["lastError"] = json!(error.extract_message());
                self.set_status(failed);
                Err(error)
            }
        }
    }

    /// Poll the service's process identity. Returns false only when a process
    /// this gateway believed live is now definitively gone.
    pub async fn reconcile_liveness(&self) -> Result<bool, IpcError> {
        let _queue = self.queue.lock().await;
        let response = self.client.reconcile().await?;
        let live = matches!(response.outcome.as_str(), "running" | "starting");
        if !live && matches!(self.phase().as_str(), "running" | "starting") {
            // A service reporting the child exited does not clear the client's
            // session; without this the recovery start is refused locally.
            self.client.forget_owned_session();
            let detail = response
                .validation_message
                .as_deref()
                .and_then(core_failure_summary);
            self.mark_failed(&match detail {
                Some(detail) => format!("内核意外退出\nmihomo: {detail}"),
                None => "内核意外退出".to_string(),
            });
            return Ok(false);
        }
        Ok(live)
    }

    /// The exit monitor proved the core gone without the service (the service
    /// itself is down). True when a running/starting core became failed.
    pub async fn declare_lost(&self, reason: &str) -> bool {
        let _queue = self.queue.lock().await;
        if !matches!(self.phase().as_str(), "running" | "starting") {
            return false;
        }
        self.client.forget_owned_session();
        self.mark_failed(reason);
        true
    }

    fn mark_failed(&self, reason: &str) {
        crate::file_log::app_log(
            crate::file_log::FileLogLevel::Error,
            "kernel",
            &format!(
                "action=exit source=watchdog pid={} err={}",
                self.get_status()["pid"],
                crate::file_log::detail(reason)
            ),
        );
        let mut failed = stopped_status();
        failed["phase"] = json!("failed");
        failed["lastError"] = json!(reason);
        self.set_status(failed);
    }

    async fn wait_until_ready_or_exited(&self) -> Result<WaitOutcome, IpcError> {
        let started = Instant::now();
        let deadline = started + Duration::from_millis(self.options.ready_timeout_ms);
        let mut last_failure = "controller did not respond".to_string();
        // None until the first look: a 401 checks right away.
        let mut last_output_check: Option<Instant> = None;
        let mut service_lost: Option<Instant> = None;
        while Instant::now() < deadline {
            if (self.options.abort)() {
                return Err(start_aborted());
            }
            match (self.readiness)().await {
                Ok(version) => {
                    // The controller answered, but the mixed/HTTP/SOCKS
                    // listeners may still have failed to bind.
                    let failed = self.bind_failures().await;
                    if !failed.is_empty() {
                        return Ok(WaitOutcome::BindConflict(failed));
                    }
                    return Ok(WaitOutcome::Ready(version));
                }
                Err(error) => {
                    // 401: a different controller owns our port.
                    let foreign = error.parts().0 == code::UNAUTHORIZED;
                    last_failure = error.extract_message();
                    let since = last_output_check.unwrap_or(started).elapsed();
                    let due = since >= Duration::from_millis(OUTPUT_CHECK_MS)
                        || (foreign
                            && (last_output_check.is_none()
                                || since >= Duration::from_millis(FOREIGN_CHECK_MS)));
                    if due {
                        last_output_check = Some(Instant::now());
                        let failed = self.bind_failures().await;
                        if !failed.is_empty() {
                            return Ok(WaitOutcome::BindConflict(failed));
                        }
                    }
                }
            }
            let response = match self.client.reconcile().await {
                Ok(response) => {
                    service_lost = None;
                    response
                }
                // One missed answer (a busy host, a service being scanned)
                // says nothing about the core that is starting.
                Err(error)
                    if matches!(
                        error.parts().0,
                        code::UPSTREAM_UNREACHABLE | code::UPSTREAM_TIMEOUT
                    ) && service_lost.get_or_insert_with(Instant::now).elapsed()
                        < Duration::from_millis(self.options.service_retry_ms) =>
                {
                    tokio::time::sleep(Duration::from_millis(self.options.poll_ms)).await;
                    continue;
                }
                Err(error) => return Err(error),
            };
            if matches!(response.outcome.as_str(), "failed" | "stopped") {
                return Err(IpcError::code(
                    code::KERNEL_SPAWN_FAILED,
                    response
                        .validation_message
                        .or(response.error_code)
                        .unwrap_or_else(|| {
                            "privileged mihomo exited before its controller became ready".into()
                        }),
                ));
            }
            tokio::time::sleep(Duration::from_millis(self.options.poll_ms)).await;
        }
        let mut message = format!("内核在限定时间内没有就绪：{last_failure}");
        // The core is alive but silent on its controller; its own log says
        // why (a failed listen, a stalled download, a config error).
        if let Ok(output) = self.client.core_output().await {
            if let Some(reason) = core_failure_summary(&output) {
                message.push_str("\nmihomo: ");
                message.push_str(&reason);
            }
        }
        Err(IpcError::code(code::KERNEL_START_TIMEOUT, message))
    }

    /// Ports the live core logged as impossible to listen on (empty when the
    /// service cannot report the core's output).
    async fn bind_failures(&self) -> Vec<u16> {
        match self.client.core_output().await {
            Ok(output) => bind_failed_ports(&output),
            Err(_) => Vec::new(),
        }
    }

    /// Absorb the bounded SCM startup window so a login start or an
    /// in-progress upgrade does not fail before the pipe appears.
    async fn retry_service<T, F, Fut>(&self, operation: F) -> Result<T, IpcError>
    where
        F: Fn() -> Fut,
        Fut: std::future::Future<Output = Result<T, IpcError>>,
    {
        let deadline = Instant::now() + Duration::from_millis(self.options.service_retry_ms);
        loop {
            match operation().await {
                Ok(value) => return Ok(value),
                Err(error)
                    if error.parts().0 == code::UPSTREAM_UNREACHABLE
                        && Instant::now() < deadline =>
                {
                    if (self.options.abort)() {
                        return Err(start_aborted());
                    }
                    tokio::time::sleep(Duration::from_millis(150)).await;
                }
                Err(error) => return Err(error),
            }
        }
    }

    /// Move `ports` to free ones and rebuild the profile on them.
    async fn move_ports(&self, profile: &mut String, ports: &[u16]) -> Result<(), IpcError> {
        let moved = match self.options.relocate_reserved.clone() {
            Some(relocate) => {
                let conflicting = ports.to_vec();
                tokio::task::spawn_blocking(move || relocate(conflicting))
                    .await
                    .map_err(|error| IpcError::internal(error.to_string()))??
            }
            None => Vec::new(),
        };
        if moved.is_empty() {
            return Err(ports_in_use(ports));
        }
        *profile = (self.build_profile)()?;
        Ok(())
    }

    /// Start the core; when the service cannot free a listener port (its owner
    /// is protected or respawned by a supervisor), move it and start once more.
    async fn start_moving_ports(
        &self,
        profile: &mut String,
        version: Option<&str>,
    ) -> Result<TunOwnedSession, IpcError> {
        let error = match self.start_profile(profile, version).await {
            Ok(owned) => return Ok(owned),
            Err(error) => error,
        };
        let ports = blocked_ports(&error);
        if ports.is_empty() {
            return Err(error);
        }
        self.move_ports(profile, &ports).await?;
        match self.start_profile(profile, version).await {
            Err(error) if !blocked_ports(&error).is_empty() => {
                Err(ports_in_use(&blocked_ports(&error)))
            }
            result => result,
        }
    }

    /// Recover the ambiguous "service started the child but the reply was
    /// lost" case by reconciling ownership before retrying: a blind second
    /// start would turn a successful first start into a conflict.
    async fn start_profile(
        &self,
        profile: &str,
        version: Option<&str>,
    ) -> Result<TunOwnedSession, IpcError> {
        let deadline = Instant::now() + Duration::from_millis(self.options.service_retry_ms);
        loop {
            match self.client.start(profile, version).await {
                Ok(owned) => return Ok(owned),
                Err(error)
                    if matches!(
                        error.parts().0,
                        code::UPSTREAM_UNREACHABLE | code::UPSTREAM_TIMEOUT
                    ) =>
                {
                    if (self.options.abort)() {
                        return Err(start_aborted());
                    }
                    // A lost acknowledgement is not permission to start twice.
                    // Only a confirmed stop permits a new start within the budget.
                    let state = self.retry_service(|| self.client.reconcile()).await?;
                    match state.outcome.as_str() {
                        "running" => return self.client.get_owned_session().ok_or(error),
                        "stopped" if Instant::now() < deadline => {
                            tokio::time::sleep(Duration::from_millis(150)).await;
                        }
                        _ => return Err(error),
                    }
                }
                Err(error) => return Err(error),
            }
        }
    }
}

/// How often a not-yet-ready start looks at the core's own log.
const OUTPUT_CHECK_MS: u64 = 2_000;
/// Sooner while a foreign controller (401) answers on our port.
const FOREIGN_CHECK_MS: u64 = 300;

enum WaitOutcome {
    Ready(Option<String>),
    /// mihomo is running but could not listen on these ports.
    BindConflict(Vec<u16>),
}

fn ports_in_use(ports: &[u16]) -> IpcError {
    IpcError::code(
        code::KERNEL_SPAWN_FAILED,
        crate::port_reservation::ports_in_use_message(ports),
    )
}

/// The ports of the service's `listener ports 7890,9090 remain owned by ...`
/// refusal; empty for every other error.
fn blocked_ports(error: &IpcError) -> Vec<u16> {
    let (error_code, message) = error.parts();
    if error_code != crate::tun_service::LISTENER_PORTS_IN_USE {
        return Vec::new();
    }
    message
        .strip_prefix("listener ports ")
        .and_then(|rest| rest.split_whitespace().next())
        .map(|list| {
            list.split(',')
                .filter_map(|port| port.parse().ok())
                .collect()
        })
        .unwrap_or_default()
}

/// `listen tcp 127.0.0.1:9090: bind: ...` lines of mihomo's output → ports.
fn bind_failed_ports(output: &str) -> Vec<u16> {
    let pattern = regex::Regex::new(r"listen tcp [^\s]*:(\d{1,5}): bind:").expect("valid regex");
    let mut ports: Vec<u16> = Vec::new();
    for captures in pattern.captures_iter(output) {
        if let Ok(port) = captures[1].parse::<u16>() {
            if !ports.contains(&port) {
                ports.push(port);
            }
        }
    }
    ports
}

/// The most telling lines of mihomo's captured output: its last
/// error/fatal/warning messages (at most three), else its last line.
fn core_failure_summary(output: &str) -> Option<String> {
    let lines: Vec<&str> = output
        .lines()
        .map(str::trim)
        .filter(|line| !line.is_empty())
        .collect();
    let severe: Vec<&str> = lines
        .iter()
        .copied()
        .filter(|line| {
            line.contains("level=error")
                || line.contains("level=fatal")
                || line.contains("level=warning")
        })
        .collect();
    let picked: Vec<&str> = if severe.is_empty() {
        lines.last().copied().into_iter().collect()
    } else {
        severe[severe.len().saturating_sub(3)..].to_vec()
    };
    let text = picked
        .iter()
        .map(|line| core_log_message(line))
        .collect::<Vec<_>>()
        .join("\n");
    if text.is_empty() {
        return None;
    }
    Some(text.chars().take(1200).collect())
}

/// `time=".." level=error msg="X"` → `X`; other lines unchanged.
fn core_log_message(line: &str) -> String {
    match line.find("msg=\"") {
        Some(start) => {
            let body = &line[start + 5..];
            body.strip_suffix('"').unwrap_or(body).replace("\\\"", "\"")
        }
        None => line.to_string(),
    }
}

fn is_release_tag(value: &str) -> bool {
    let Some(rest) = value.strip_prefix('v') else {
        return false;
    };
    let parts: Vec<&str> = rest.split('.').collect();
    parts.len() == 3
        && parts
            .iter()
            .all(|part| !part.is_empty() && part.bytes().all(|byte| byte.is_ascii_digit()))
}

// ---------------------------------------------------------------------------
// Exit monitor (privileged-exit-monitor.ts)
// ---------------------------------------------------------------------------

/// Automatic restarts allowed inside this sliding window (the stable build's
/// `maxRestarts` / `restartWindowMs`); the next exit pauses them until the
/// user acts or the window passes.
pub const CRASH_LOOP_WINDOW_MS: u64 = 10 * 60 * 1000;
pub const MAX_AUTO_RESTARTS: usize = 3;
/// The `on_error` step of a paused automatic restart.
pub const CRASH_LOOP_STEP: &str = "crash loop";
/// Consecutive ticks with an unreachable service AND a dead controller before
/// the core is declared lost: an SCM service restart takes several seconds.
pub const UNREACHABLE_TICKS: usize = 3;

pub struct ExitMonitorDeps {
    pub kernel: Arc<PrivilegedKernelGateway>,
    pub handle_host_exit: Arc<dyn Fn() -> BoxFuture<'static, ()> + Send + Sync>,
    pub restore_system_proxy:
        Arc<dyn Fn() -> BoxFuture<'static, Result<(), IpcError>> + Send + Sync>,
    /// `(autoStartKernel, tunDesired, systemProxyDesired)`.
    pub read_settings: Arc<dyn Fn() -> (bool, bool, bool) + Send + Sync>,
    pub start_kernel: Arc<dyn Fn() -> BoxFuture<'static, Result<(), IpcError>> + Send + Sync>,
    pub wake_intent_recovery: Arc<dyn Fn() + Send + Sync>,
    pub cancel_intent_recovery: Arc<dyn Fn() + Send + Sync>,
    pub is_controller_alive: Arc<dyn Fn() -> BoxFuture<'static, bool> + Send + Sync>,
    pub is_suspended: Arc<dyn Fn() -> bool + Send + Sync>,
    pub on_error: ErrorCallback,
    pub now_ms: Arc<dyn Fn() -> u64 + Send + Sync>,
}

/// One monitor tick. Ticks never overlap (`busy`), and every recovery step is
/// best-effort: a failing step logs and the next one still runs.
pub struct PrivilegedExitMonitor {
    deps: ExitMonitorDeps,
    busy: std::sync::atomic::AtomicBool,
    unreachable_streak: std::sync::atomic::AtomicUsize,
    restarts: Mutex<Vec<u64>>,
    /// An exit confirmed while suspended (quit in progress). The failed kernel
    /// is never probed again, so a cancelled quit recovers it on the next tick.
    deferred_recovery: std::sync::atomic::AtomicBool,
}

impl PrivilegedExitMonitor {
    pub fn new(deps: ExitMonitorDeps) -> Self {
        PrivilegedExitMonitor {
            deps,
            busy: std::sync::atomic::AtomicBool::new(false),
            unreachable_streak: std::sync::atomic::AtomicUsize::new(0),
            restarts: Mutex::new(Vec::new()),
            deferred_recovery: std::sync::atomic::AtomicBool::new(false),
        }
    }

    pub async fn tick(&self) {
        use std::sync::atomic::Ordering;
        if (self.deps.is_suspended)() || self.busy.swap(true, Ordering::SeqCst) {
            return;
        }
        if self.deferred_recovery.swap(false, Ordering::SeqCst) {
            // Only while the recorded exit still stands: a start (or an
            // explicit stop) after the cancelled quit owns the runtime now, and
            // replaying the host-exit cleanup would reset its live TUN.
            if self.deps.kernel.get_status()["phase"].as_str() == Some("failed") {
                self.recover().await;
            }
        } else {
            self.tick_inner().await;
        }
        self.busy.store(false, Ordering::SeqCst);
    }

    async fn tick_inner(&self) {
        let phase = self.deps.kernel.get_status()["phase"]
            .as_str()
            .unwrap_or("stopped")
            .to_string();
        use std::sync::atomic::Ordering;
        if phase != "running" && phase != "starting" {
            self.unreachable_streak.store(0, Ordering::SeqCst);
            return;
        }
        let lost = match self.deps.kernel.reconcile_liveness().await {
            Ok(true) => {
                self.unreachable_streak.store(0, Ordering::SeqCst);
                return;
            }
            Ok(false) => {
                self.unreachable_streak.store(0, Ordering::SeqCst);
                true
            }
            Err(error) if error.parts().0 == code::UPSTREAM_UNREACHABLE => {
                // The service itself is gone (crashed or being restarted by the
                // SCM). Its job object has already killed the core; only the
                // controller can tell us whether something still listens.
                if (self.deps.is_controller_alive)().await {
                    self.unreachable_streak.store(0, Ordering::SeqCst);
                    return;
                }
                if self.unreachable_streak.fetch_add(1, Ordering::SeqCst) + 1 < UNREACHABLE_TICKS {
                    return;
                }
                self.unreachable_streak.store(0, Ordering::SeqCst);
                self.deps
                    .kernel
                    .declare_lost("核心服务已停止，内核随之退出")
                    .await
            }
            Err(error) => {
                (self.deps.on_error)(&error.extract_message(), "liveness probe");
                return;
            }
        };
        if !lost {
            return;
        }
        if (self.deps.is_suspended)() {
            self.deferred_recovery.store(true, Ordering::SeqCst);
            return;
        }
        self.recover().await;
    }

    /// Make the network safe (TUN reset, owned proxy restored), then restart
    /// within the crash-loop budget. Each step is best-effort.
    async fn recover(&self) {
        (self.deps.handle_host_exit)().await;
        if let Err(error) = (self.deps.restore_system_proxy)().await {
            (self.deps.on_error)(&error.extract_message(), "system proxy restore");
        }
        if !self.consume_restart() {
            (self.deps.cancel_intent_recovery)();
            (self.deps.on_error)(
                "core exited repeatedly; automatic restart paused",
                CRASH_LOOP_STEP,
            );
            return;
        }
        // Shutdown may have begun while the steps above were awaiting; a
        // restart queued now would run after the quit flow's own core stop.
        // Keep it deferred (and refund the restart) in case that quit is
        // cancelled too.
        if (self.deps.is_suspended)() {
            self.restarts
                .lock()
                .expect("exit monitor mutex poisoned")
                .pop();
            self.deferred_recovery
                .store(true, std::sync::atomic::Ordering::SeqCst);
            return;
        }
        let (auto_start, tun_desired, proxy_desired) = (self.deps.read_settings)();
        if auto_start && !tun_desired && !proxy_desired {
            crate::file_log::kernel_event("restart", "reason=watchdog");
            if let Err(error) =
                crate::file_log::triggered("watchdog", (self.deps.start_kernel)()).await
            {
                (self.deps.on_error)(&error.extract_message(), "restart");
            }
        } else {
            (self.deps.wake_intent_recovery)();
        }
    }

    /// Spend one automatic restart; false once the window's budget is used.
    fn consume_restart(&self) -> bool {
        let now = (self.deps.now_ms)();
        let mut restarts = self.restarts.lock().expect("exit monitor mutex poisoned");
        restarts.retain(|at| now.saturating_sub(*at) < CRASH_LOOP_WINDOW_MS);
        if restarts.len() >= MAX_AUTO_RESTARTS {
            return false;
        }
        restarts.push(now);
        true
    }
}

type ErrorCallback = Arc<dyn Fn(&str, &str) + Send + Sync>;

#[cfg(test)]
mod tests {
    use super::*;
    use crate::tun_service::tests::{reply, ScriptedTransport};
    use std::sync::atomic::{AtomicUsize, Ordering};

    const SESSION: &str = "6f1c2f1e-8a5b-4c1d-9e2f-0a1b2c3d4e5f";

    fn gateway(
        transport: ScriptedTransport,
        ready_after: usize,
        channel: &str,
    ) -> (Arc<PrivilegedKernelGateway>, Arc<AtomicUsize>) {
        let probes = Arc::new(AtomicUsize::new(0));
        let counter = probes.clone();
        let channel = channel.to_string();
        let gateway = PrivilegedKernelGateway::new(
            Arc::new(TunServiceClient::new(Box::new(transport))),
            Arc::new(|| Ok("mixed-port: 7890\n".to_string())),
            Arc::new(move || {
                let attempt = counter.fetch_add(1, Ordering::SeqCst) + 1;
                Box::pin(async move {
                    if attempt > ready_after {
                        Ok(Some("v1.19.30".to_string()))
                    } else {
                        Err(IpcError::code(
                            code::UPSTREAM_UNREACHABLE,
                            "controller unreachable",
                        ))
                    }
                })
            }),
            Arc::new(|| true),
            Arc::new(move || (channel.clone(), Some("v1.19.30".to_string()))),
            PrivilegedKernelOptions {
                controller_port: Arc::new(|| 9097),
                ready_timeout_ms: 2_000,
                service_retry_ms: 500,
                poll_ms: 1,
                lan_gateway: None,
                abort: Arc::new(|| false),
                relocate_reserved: None,
            },
        );
        (Arc::new(gateway), probes)
    }

    fn running(transport: &ScriptedTransport) {
        transport.push(|request| {
            Ok(reply(
                request,
                "running",
                request["sessionId"].as_str(),
                Some(321),
            ))
        });
    }

    #[tokio::test]
    async fn start_reconciles_starts_and_waits_for_the_controller() {
        let transport = ScriptedTransport::default();
        transport.push(|request| Ok(reply(request, "stopped", None, None))); // stale reconcile
        running(&transport); // start
        transport.push(move |request| Ok(reply(request, "running", Some(SESSION), Some(321)))); // liveness while not ready
        let (gateway, probes) = gateway(transport.clone(), 1, "stable");
        let events = Arc::new(Mutex::new(Vec::new()));
        let sink = events.clone();
        gateway.status_listeners.subscribe(Arc::new(move |status| {
            sink.lock()
                .unwrap()
                .push(status["phase"].as_str().unwrap().to_string())
        }));
        let status = gateway.start().await.unwrap();
        assert_eq!(status["phase"], "running");
        assert_eq!(status["pid"], 321);
        assert_eq!(status["version"], "v1.19.30");
        assert_eq!(status["controllerUrl"], "http://127.0.0.1:9097");
        assert_eq!(probes.load(Ordering::SeqCst), 2);
        assert_eq!(*events.lock().unwrap(), vec!["starting", "running"]);
        let operations: Vec<String> = transport
            .requests
            .lock()
            .unwrap()
            .iter()
            .map(|r| r["operation"].as_str().unwrap().to_string())
            .collect();
        // core-output: the controller answered, the core's log is checked
        // for listeners that failed to bind.
        assert_eq!(
            operations,
            vec!["reconcile", "start", "reconcile", "core-output"]
        );
        // A second start while running is a no-op.
        assert_eq!(gateway.start().await.unwrap()["phase"], "running");
    }

    #[tokio::test]
    async fn a_stale_core_is_stopped_before_this_runs_start() {
        let transport = ScriptedTransport::default();
        transport.push(move |request| Ok(reply(request, "running", Some(SESSION), Some(11)))); // stale
        transport.push(|request| {
            assert_eq!(request["operation"], "stop");
            assert_eq!(request["sessionId"], SESSION);
            Ok(reply(request, "stopped", None, None))
        });
        running(&transport);
        let (gateway, _) = gateway(transport, 0, "stable");
        assert_eq!(gateway.start().await.unwrap()["pid"], 321);
    }

    #[tokio::test]
    async fn a_core_that_exits_before_ready_fails_the_start() {
        let transport = ScriptedTransport::default();
        transport.push(|request| Ok(reply(request, "stopped", None, None)));
        running(&transport);
        transport.push(|request| {
            let mut value = reply(request, "failed", None, None);
            value["errorCode"] = json!("CHILD_EXITED");
            Ok(value)
        });
        // Cleanup stop after the failure: the client still owns the session.
        transport.push(|request| Ok(reply(request, "stopped", None, None)));
        let (gateway, _) = gateway(transport, usize::MAX, "stable");
        let error = gateway.start().await.unwrap_err();
        assert_eq!(error.parts().0, code::KERNEL_SPAWN_FAILED);
        assert_eq!(gateway.get_status()["phase"], "failed");
        assert_eq!(gateway.get_status()["lastError"], "CHILD_EXITED");
    }

    #[tokio::test]
    async fn the_requested_release_must_take_effect() {
        let transport = ScriptedTransport::default();
        transport.push(|request| Ok(reply(request, "stopped", None, None)));
        transport.push(|request| {
            assert_eq!(request["version"], "v1.19.31");
            Ok(reply(
                request,
                "running",
                request["sessionId"].as_str(),
                Some(5),
            ))
        });
        transport.push(|request| Ok(reply(request, "stopped", None, None)));
        let probes = Arc::new(AtomicUsize::new(0));
        let gateway = PrivilegedKernelGateway::new(
            Arc::new(TunServiceClient::new(Box::new(transport))),
            Arc::new(|| Ok("a: 1\n".to_string())),
            Arc::new(move || {
                probes.fetch_add(1, Ordering::SeqCst);
                Box::pin(async { Ok(Some("v1.19.30".to_string())) })
            }),
            Arc::new(|| true),
            Arc::new(|| ("specific".to_string(), Some("v1.19.31".to_string()))),
            PrivilegedKernelOptions {
                poll_ms: 1,
                ..PrivilegedKernelOptions::default()
            },
        );
        let error = gateway.start().await.unwrap_err();
        assert_eq!(error.parts().0, code::ARTIFACT_HASH_MISMATCH);
    }

    #[tokio::test]
    async fn a_quit_abandons_a_start_whose_controller_never_becomes_ready() {
        // The broken-kernel case: the service runs the core, the controller
        // never answers. Without the abort the start holds its queue (and
        // the runtime gate the quit drains) for the whole 60s ready window.
        let transport = ScriptedTransport::default();
        transport.push(|request| Ok(reply(request, "stopped", None, None))); // stale reconcile
        running(&transport); // start
        for _ in 0..64 {
            transport.push(move |request| Ok(reply(request, "running", Some(SESSION), Some(321))));
        }
        let quitting = Arc::new(std::sync::atomic::AtomicBool::new(false));
        let flag = quitting.clone();
        let polls = Arc::new(AtomicUsize::new(0));
        let counter = polls.clone();
        let gateway = PrivilegedKernelGateway::new(
            Arc::new(TunServiceClient::new(Box::new(transport))),
            Arc::new(|| Ok("mixed-port: 7890\n".to_string())),
            Arc::new(move || {
                // The user picks 退出 while the core is still not ready.
                if counter.fetch_add(1, Ordering::SeqCst) == 2 {
                    flag.store(true, Ordering::SeqCst);
                }
                Box::pin(async {
                    Err(IpcError::code(
                        code::UPSTREAM_UNREACHABLE,
                        "controller unreachable",
                    ))
                })
            }),
            Arc::new(|| true),
            Arc::new(|| ("stable".to_string(), None)),
            PrivilegedKernelOptions {
                ready_timeout_ms: 60_000,
                poll_ms: 1,
                abort: {
                    let quitting = quitting.clone();
                    Arc::new(move || quitting.load(Ordering::SeqCst))
                },
                ..PrivilegedKernelOptions::default()
            },
        );
        let started = Instant::now();
        let error = gateway.start().await.unwrap_err();
        assert!(
            started.elapsed() < Duration::from_secs(5),
            "start must not wait out the ready window"
        );
        assert!(error.extract_message().contains("正在退出"));
        assert_eq!(gateway.get_status()["phase"], "failed");
    }

    #[test]
    fn the_core_failure_summary_keeps_the_last_severe_lines() {
        let output = "time=\"t\" level=info msg=\"Start initial configuration in progress\"\n\
                      time=\"t\" level=error msg=\"External controller listen error: listen tcp 127.0.0.1:9090: bind: An attempt was made to access a socket in a way forbidden by its access permissions.\"\n\
                      time=\"t\" level=info msg=\"Mixed(http+socks) proxy listening at: 127.0.0.1:7890\"\n";
        assert_eq!(
            core_failure_summary(output).unwrap(),
            "External controller listen error: listen tcp 127.0.0.1:9090: bind: An attempt was made to access a socket in a way forbidden by its access permissions."
        );
        assert_eq!(
            core_failure_summary("first\nlast line\n").unwrap(),
            "last line"
        );
        assert_eq!(core_failure_summary("  \n"), None);
    }

    /// Moves whatever it is given and rebuilds the profile on 7950.
    fn moving_gateway(transport: ScriptedTransport, movable: bool) -> PrivilegedKernelGateway {
        let moved = Arc::new(Mutex::new(false));
        let built = moved.clone();
        PrivilegedKernelGateway::new(
            Arc::new(TunServiceClient::new(Box::new(transport))),
            Arc::new(move || {
                let port = if *built.lock().unwrap() { 7950 } else { 7890 };
                Ok(format!("mixed-port: {port}\n"))
            }),
            Arc::new(|| Box::pin(async { Ok(Some("v1.19.30".to_string())) })),
            Arc::new(|| true),
            Arc::new(|| ("stable".to_string(), None)),
            PrivilegedKernelOptions {
                poll_ms: 1,
                relocate_reserved: Some(Arc::new(move |ports| {
                    assert_eq!(ports, vec![7890]);
                    *moved.lock().unwrap() = movable;
                    Ok(if movable {
                        vec![(7890, 7950)]
                    } else {
                        Vec::new()
                    })
                })),
                ..PrivilegedKernelOptions::default()
            },
        )
    }

    fn refuse_ports(transport: &ScriptedTransport) {
        transport.push(|request| Ok(reply(request, "stopped", None, None)));
        transport.push(|request| {
            assert_eq!(request["operation"], "start");
            let mut value = reply(request, "failed", None, None);
            value["errorCode"] = json!("LISTENER_PORTS_IN_USE");
            value["validationMessage"] = json!("listener ports 7890 remain owned by process 5006");
            Ok(value)
        });
    }

    #[tokio::test]
    async fn a_port_the_service_cannot_free_is_moved() {
        let transport = ScriptedTransport::default();
        refuse_ports(&transport);
        transport.push(|request| {
            assert!(request["profile"].as_str().unwrap().contains("7950"));
            Ok(reply(
                request,
                "running",
                request["sessionId"].as_str(),
                Some(654),
            ))
        });
        let status = moving_gateway(transport, true).start().await.unwrap();
        assert_eq!(status["phase"], "running");
        assert_eq!(status["pid"], 654);
    }

    #[tokio::test]
    async fn an_immovable_busy_port_names_the_port() {
        let transport = ScriptedTransport::default();
        refuse_ports(&transport);
        let error = moving_gateway(transport, false).start().await.unwrap_err();
        assert_eq!(error.parts().0, code::KERNEL_SPAWN_FAILED);
        assert!(error
            .extract_message()
            .contains("端口 7890 已被其他程序占用"));
    }

    #[tokio::test]
    async fn one_missed_liveness_answer_does_not_fail_a_start() {
        let transport = ScriptedTransport::default();
        transport.push(|request| Ok(reply(request, "stopped", None, None)));
        running(&transport);
        transport.push(|_| {
            Err(IpcError::code(
                code::UPSTREAM_UNREACHABLE,
                "TUN service is unavailable",
            ))
        });
        let (gateway, probes) = gateway(transport, 1, "stable");
        assert_eq!(gateway.start().await.unwrap()["phase"], "running");
        assert_eq!(probes.load(Ordering::SeqCst), 2);
    }

    #[tokio::test]
    async fn a_rejected_client_is_told_to_repair_the_installation() {
        let transport = ScriptedTransport::default();
        transport.push(|request| {
            let mut value = reply(request, "failed", None, None);
            value["errorCode"] = json!("CLIENT_REJECTED");
            value["validationMessage"] = json!("pipe client executable digest mismatch");
            Ok(value)
        });
        let (gateway, _) = gateway(transport, 0, "stable");
        let message = gateway.start().await.unwrap_err().extract_message();
        assert!(message.contains("修复核心服务"), "{message}");
        assert!(message.contains("digest mismatch"), "{message}");
        let status = gateway.get_status();
        assert_eq!(status["phase"], "failed");
        assert_eq!(status["repairable"], true);
    }

    #[tokio::test]
    async fn a_ready_timeout_reports_what_the_core_logged() {
        let transport = ScriptedTransport::default();
        transport.push(|request| Ok(reply(request, "stopped", None, None))); // stale reconcile
        running(&transport); // start
        for _ in 0..256 {
            transport.push(|request| {
                Ok(match request["operation"].as_str().unwrap() {
                    "core-output" => {
                        let mut value = reply(request, "content", None, None);
                        value["content"] = json!("time=\"t\" level=error msg=\"External controller listen error: bind: forbidden\"");
                        value["contentFormat"] = json!("text");
                        value["contentSource"] = json!("inline");
                        value
                    }
                    "stop" => reply(request, "stopped", None, None),
                    _ => reply(request, "running", Some(SESSION), Some(321)),
                })
            });
        }
        let gateway = PrivilegedKernelGateway::new(
            Arc::new(TunServiceClient::new(Box::new(transport))),
            Arc::new(|| Ok("mixed-port: 7890\n".to_string())),
            Arc::new(|| {
                Box::pin(async {
                    Err(IpcError::code(
                        code::UPSTREAM_UNREACHABLE,
                        "controller unreachable",
                    ))
                })
            }),
            Arc::new(|| true),
            Arc::new(|| ("stable".to_string(), None)),
            PrivilegedKernelOptions {
                ready_timeout_ms: 60,
                poll_ms: 10,
                ..PrivilegedKernelOptions::default()
            },
        );
        let error = gateway.start().await.unwrap_err();
        assert_eq!(error.parts().0, code::KERNEL_START_TIMEOUT);
        let message = error.extract_message();
        assert!(message.contains("内核在限定时间内没有就绪：controller unreachable"));
        assert!(message.ends_with("\nmihomo: External controller listen error: bind: forbidden"));
    }

    #[test]
    fn bind_failures_are_read_from_the_core_log() {
        let output = "time=\"t\" level=error msg=\"External controller listen error: listen tcp 127.0.0.1:9090: bind: Only one usage of each socket address (protocol/network address/port) is normally permitted.\"\n\
                      time=\"t\" level=error msg=\"Start Mixed(http+socks) server error: listen tcp 127.0.0.1:7890: bind: Only one usage of each socket address\"\n\
                      time=\"t\" level=error msg=\"External controller listen error: listen tcp 127.0.0.1:9090: bind: again\"";
        assert_eq!(bind_failed_ports(output), vec![9090, 7890]);
        assert!(
            bind_failed_ports("level=info msg=\"Mixed proxy listening at: 127.0.0.1:7890\"")
                .is_empty()
        );
    }

    #[tokio::test]
    async fn a_foreign_controller_on_our_port_moves_the_ports_and_restarts() {
        let transport = ScriptedTransport::default();
        transport.push(|request| Ok(reply(request, "stopped", None, None))); // stale reconcile
        running(&transport); // start on 9090/7890
        let core_log = |request: &Value, text: &str| {
            let mut value = reply(request, "content", None, None);
            value["content"] = json!(text);
            value["contentFormat"] = json!("text");
            value["contentSource"] = json!("inline");
            value
        };
        transport.push(move |request| {
            assert_eq!(request["operation"], "core-output");
            Ok(core_log(request, "level=error msg=\"External controller listen error: listen tcp 127.0.0.1:9090: bind: Only one usage\"\nlevel=error msg=\"Start Mixed(http+socks) server error: listen tcp 127.0.0.1:7890: bind: Only one usage\""))
        });
        transport.push(|request| {
            assert_eq!(request["operation"], "stop");
            Ok(reply(request, "stopped", None, None))
        });
        transport.push(|request| {
            assert_eq!(request["operation"], "start");
            assert!(request["profile"]
                .as_str()
                .unwrap()
                .contains("mixed-port: 7950"));
            Ok(reply(
                request,
                "running",
                request["sessionId"].as_str(),
                Some(654),
            ))
        });
        transport.push(move |request| Ok(core_log(request, "level=info msg=\"ok\"")));
        let moved_to = Arc::new(Mutex::new(None::<Vec<u16>>));
        let moved = moved_to.clone();
        let profile_moved = moved_to.clone();
        let probes = Arc::new(AtomicUsize::new(0));
        let gateway = PrivilegedKernelGateway::new(
            Arc::new(TunServiceClient::new(Box::new(transport.clone()))),
            Arc::new(move || {
                Ok(if profile_moved.lock().unwrap().is_some() {
                    "mixed-port: 7950\nexternal-controller: 127.0.0.1:9150\n".to_string()
                } else {
                    "mixed-port: 7890\nexternal-controller: 127.0.0.1:9090\n".to_string()
                })
            }),
            Arc::new(move || {
                let attempt = probes.fetch_add(1, Ordering::SeqCst);
                Box::pin(async move {
                    if attempt == 0 {
                        Err(IpcError::code(
                            code::UNAUTHORIZED,
                            "controller secret mismatch",
                        ))
                    } else {
                        Ok(Some("v1.19.30".to_string()))
                    }
                })
            }),
            Arc::new(|| true),
            Arc::new(|| ("stable".to_string(), None)),
            PrivilegedKernelOptions {
                poll_ms: 1,
                relocate_reserved: Some(Arc::new(move |ports: Vec<u16>| {
                    assert_eq!(ports, vec![9090, 7890]);
                    *moved.lock().unwrap() = Some(ports);
                    Ok(vec![(7890, 7950), (9090, 9150)])
                })),
                ..PrivilegedKernelOptions::default()
            },
        );
        let status = gateway.start().await.unwrap();
        assert_eq!(status["phase"], "running");
        assert_eq!(status["pid"], 654);
        assert!(moved_to.lock().unwrap().is_some());
    }

    #[tokio::test]
    async fn concurrent_starts_share_a_core_after_a_lost_reply_and_delayed_readiness() {
        let transport = ScriptedTransport::default();
        transport.push(|r| Ok(reply(r, "stopped", None, None)));
        transport.push(|r| {
            assert_eq!(r["operation"], "start");
            Err(IpcError::code(code::UPSTREAM_TIMEOUT, "start reply lost"))
        });
        transport.push(|r| {
            assert_eq!(r["operation"], "reconcile");
            Err(IpcError::code(code::UPSTREAM_UNREACHABLE, "pipe busy"))
        });
        for _ in 0..2 {
            transport.push(|r| {
                assert_eq!(r["operation"], "reconcile");
                Ok(reply(r, "running", Some(SESSION), Some(321)))
            });
        }
        let (gateway, probes) = gateway(transport.clone(), 1, "stable");
        let (first, second) = tokio::join!(gateway.start(), gateway.start());
        assert_eq!(first.unwrap()["pid"], 321);
        assert_eq!(second.unwrap()["pid"], 321);
        assert_eq!(probes.load(Ordering::SeqCst), 2);
        let calls = transport.requests.lock().unwrap();
        assert_eq!(
            calls.iter().filter(|r| r["operation"] == "start").count(),
            1
        );
    }

    #[tokio::test]
    async fn start_retries_while_the_service_pipe_is_not_up_yet() {
        let transport = ScriptedTransport::default();
        transport.push(|_| {
            Err(IpcError::code(
                code::UPSTREAM_UNREACHABLE,
                "TUN service is unavailable",
            ))
        });
        transport.push(|request| Ok(reply(request, "stopped", None, None)));
        running(&transport);
        let (gateway, _) = gateway(transport, 0, "stable");
        assert_eq!(gateway.start().await.unwrap()["phase"], "running");
    }

    #[tokio::test]
    async fn disabled_kernel_refuses_to_start() {
        let gateway = PrivilegedKernelGateway::new(
            Arc::new(TunServiceClient::new(
                Box::new(ScriptedTransport::default()),
            )),
            Arc::new(|| Ok(String::new())),
            Arc::new(|| Box::pin(async { Ok(None) })),
            Arc::new(|| false),
            Arc::new(|| ("stable".to_string(), None)),
            PrivilegedKernelOptions::default(),
        );
        assert_eq!(
            gateway.start().await.unwrap_err().parts().0,
            code::UNSUPPORTED
        );
        assert_eq!(gateway.get_status()["phase"], "stopped");
    }

    struct Recorder {
        calls: Arc<Mutex<Vec<String>>>,
    }

    impl Recorder {
        fn push(&self, call: &str) {
            self.calls.lock().unwrap().push(call.to_string());
        }
    }

    fn monitor(
        gateway: Arc<PrivilegedKernelGateway>,
        settings: (bool, bool, bool),
        controller_alive: bool,
    ) -> (PrivilegedExitMonitor, Arc<Mutex<Vec<String>>>) {
        let suspended = Arc::new(std::sync::atomic::AtomicBool::new(false));
        suspendable_monitor(gateway, settings, controller_alive, suspended)
    }

    fn suspendable_monitor(
        gateway: Arc<PrivilegedKernelGateway>,
        settings: (bool, bool, bool),
        controller_alive: bool,
        suspended: Arc<std::sync::atomic::AtomicBool>,
    ) -> (PrivilegedExitMonitor, Arc<Mutex<Vec<String>>>) {
        let calls = Arc::new(Mutex::new(Vec::new()));
        let recorder = Arc::new(Recorder {
            calls: calls.clone(),
        });
        let clock = Arc::new(AtomicUsize::new(0));
        let r = |name: &'static str, recorder: &Arc<Recorder>| {
            let recorder = recorder.clone();
            Arc::new(move || recorder.push(name))
        };
        let deps = ExitMonitorDeps {
            kernel: gateway,
            handle_host_exit: {
                let recorder = recorder.clone();
                Arc::new(move || {
                    recorder.push("tun-reset");
                    Box::pin(async {})
                })
            },
            restore_system_proxy: {
                let recorder = recorder.clone();
                Arc::new(move || {
                    recorder.push("proxy-restore");
                    Box::pin(async { Ok(()) })
                })
            },
            read_settings: Arc::new(move || settings),
            start_kernel: {
                let recorder = recorder.clone();
                Arc::new(move || {
                    recorder.push("start");
                    Box::pin(async { Ok(()) })
                })
            },
            wake_intent_recovery: r("wake", &recorder),
            cancel_intent_recovery: r("cancel", &recorder),
            is_controller_alive: Arc::new(move || Box::pin(async move { controller_alive })),
            is_suspended: Arc::new(move || suspended.load(Ordering::SeqCst)),
            on_error: {
                let recorder = recorder.clone();
                Arc::new(move |_message, step| recorder.push(&format!("error:{step}")))
            },
            now_ms: Arc::new(move || clock.fetch_add(1000, Ordering::SeqCst) as u64),
        };
        (PrivilegedExitMonitor::new(deps), calls)
    }

    async fn running_gateway(transport: &ScriptedTransport) -> Arc<PrivilegedKernelGateway> {
        transport.push(|request| Ok(reply(request, "stopped", None, None)));
        running(transport);
        let (gateway, _) = gateway(transport.clone(), 0, "stable");
        gateway.start().await.unwrap();
        gateway
    }

    #[tokio::test]
    async fn monitor_restores_and_wakes_recovery_after_an_unexpected_exit() {
        let transport = ScriptedTransport::default();
        let gateway = running_gateway(&transport).await;
        transport.push(|request| Ok(reply(request, "failed", None, None)));
        let (monitor, calls) = monitor(gateway.clone(), (true, true, false), false);
        monitor.tick().await;
        assert_eq!(
            *calls.lock().unwrap(),
            vec!["tun-reset", "proxy-restore", "wake"]
        );
        assert_eq!(gateway.get_status()["phase"], "failed");
        // A stopped/failed core is not probed again.
        monitor.tick().await;
        assert_eq!(calls.lock().unwrap().len(), 3);
    }

    #[tokio::test]
    async fn monitor_restarts_a_plain_autostart_core_and_ignores_a_live_one() {
        let transport = ScriptedTransport::default();
        let gateway = running_gateway(&transport).await;
        transport.push(move |request| Ok(reply(request, "running", Some(SESSION), Some(321))));
        transport.push(|request| Ok(reply(request, "stopped", None, None)));
        let (monitor, calls) = monitor(gateway, (true, false, false), false);
        monitor.tick().await;
        assert!(
            calls.lock().unwrap().is_empty(),
            "a live core needs nothing"
        );
        monitor.tick().await;
        assert_eq!(
            *calls.lock().unwrap(),
            vec!["tun-reset", "proxy-restore", "start"]
        );
    }

    #[tokio::test]
    async fn monitor_trusts_a_live_controller_when_the_service_is_down() {
        let transport = ScriptedTransport::default();
        let gateway = running_gateway(&transport).await;
        // No scripted reply: the transport reports the pipe unreachable.
        let (alive_monitor, calls) = monitor(gateway.clone(), (true, false, true), true);
        alive_monitor.tick().await;
        assert!(calls.lock().unwrap().is_empty());
        assert_eq!(gateway.get_status()["phase"], "running");
        // A transient outage (SCM restart) is debounced: only the third
        // consecutive unreachable tick with a dead controller declares it lost.
        let (dead_monitor, calls) = monitor(gateway.clone(), (true, false, true), false);
        for _ in 1..UNREACHABLE_TICKS {
            dead_monitor.tick().await;
            assert!(calls.lock().unwrap().is_empty());
            assert_eq!(gateway.get_status()["phase"], "running");
        }
        dead_monitor.tick().await;
        assert_eq!(
            *calls.lock().unwrap(),
            vec!["tun-reset", "proxy-restore", "wake"]
        );
        assert_eq!(gateway.get_status()["phase"], "failed");
    }

    #[tokio::test]
    async fn monitor_pauses_restarts_in_a_crash_loop() {
        let transport = ScriptedTransport::default();
        let gateway = running_gateway(&transport).await;
        let (monitor, calls) = monitor(gateway.clone(), (true, false, false), false);
        // The stable build's budget: three restarts, the fourth exit pauses.
        for round in 0..=MAX_AUTO_RESTARTS {
            if round > 0 {
                transport.push(|request| Ok(reply(request, "stopped", None, None)));
                running(&transport);
                gateway.start().await.unwrap();
            }
            transport.push(|request| Ok(reply(request, "failed", None, None)));
            monitor.tick().await;
        }
        let calls = calls.lock().unwrap();
        assert_eq!(
            calls.iter().filter(|call| *call == "start").count(),
            MAX_AUTO_RESTARTS
        );
        assert_eq!(calls.last().map(String::as_str), Some("error:crash loop"));
        assert!(calls.contains(&"cancel".to_string()));
        // The network is still made safe on the paused exit.
        assert_eq!(
            calls.iter().filter(|call| *call == "proxy-restore").count(),
            MAX_AUTO_RESTARTS + 1
        );
    }

    #[tokio::test]
    async fn monitor_recovers_an_exit_seen_during_a_cancelled_quit() {
        let transport = ScriptedTransport::default();
        let gateway = running_gateway(&transport).await;
        let suspended = Arc::new(std::sync::atomic::AtomicBool::new(false));
        let (monitor, calls) = suspendable_monitor(
            gateway.clone(),
            (true, false, true),
            false,
            suspended.clone(),
        );
        // Quit in progress: the confirmed exit is remembered, not recovered.
        transport.push(|request| Ok(reply(request, "failed", None, None)));
        let tick = monitor.tick_inner();
        suspended.store(true, Ordering::SeqCst);
        tick.await;
        assert!(calls.lock().unwrap().is_empty());
        assert_eq!(gateway.get_status()["phase"], "failed");
        monitor.tick().await;
        assert!(calls.lock().unwrap().is_empty());
        // The quit was cancelled: the next tick recovers once.
        suspended.store(false, Ordering::SeqCst);
        monitor.tick().await;
        assert_eq!(
            *calls.lock().unwrap(),
            vec!["tun-reset", "proxy-restore", "wake"]
        );
        monitor.tick().await;
        assert_eq!(calls.lock().unwrap().len(), 3);
    }

    #[tokio::test]
    async fn a_quit_starting_during_recovery_keeps_the_restart_deferred() {
        let transport = ScriptedTransport::default();
        let gateway = running_gateway(&transport).await;
        let suspended = Arc::new(std::sync::atomic::AtomicBool::new(false));
        let calls = Arc::new(Mutex::new(Vec::<String>::new()));
        let (mut monitor, recorded) = suspendable_monitor(
            gateway.clone(),
            (true, false, true),
            false,
            suspended.clone(),
        );
        // The quit begins while the proxy restore is awaiting.
        monitor.deps.restore_system_proxy = {
            let suspended = suspended.clone();
            let calls = calls.clone();
            Arc::new(move || {
                let mut calls = calls.lock().unwrap();
                if calls.is_empty() {
                    suspended.store(true, Ordering::SeqCst);
                }
                calls.push("proxy-restore".to_string());
                Box::pin(async { Ok(()) })
            })
        };
        transport.push(|request| Ok(reply(request, "failed", None, None)));
        monitor.tick().await;
        assert_eq!(*recorded.lock().unwrap(), vec!["tun-reset"]);
        // The quit is cancelled: the next tick finishes the recovery.
        suspended.store(false, Ordering::SeqCst);
        monitor.tick().await;
        assert_eq!(
            *recorded.lock().unwrap(),
            vec!["tun-reset", "tun-reset", "wake"]
        );
        assert_eq!(calls.lock().unwrap().len(), 2);
        assert_eq!(monitor.restarts.lock().unwrap().len(), 1);
    }

    #[tokio::test]
    async fn a_restart_after_the_cancelled_quit_drops_the_deferred_recovery() {
        let transport = ScriptedTransport::default();
        let gateway = running_gateway(&transport).await;
        let suspended = Arc::new(std::sync::atomic::AtomicBool::new(false));
        let (monitor, calls) = suspendable_monitor(
            gateway.clone(),
            (true, false, true),
            false,
            suspended.clone(),
        );
        transport.push(|request| Ok(reply(request, "failed", None, None)));
        let tick = monitor.tick_inner();
        suspended.store(true, Ordering::SeqCst);
        tick.await;
        suspended.store(false, Ordering::SeqCst);
        // The user (or intent recovery) starts the core before the next tick.
        transport.push(|request| Ok(reply(request, "stopped", None, None)));
        running(&transport);
        gateway.start().await.unwrap();
        monitor.tick().await;
        assert!(calls.lock().unwrap().is_empty());
        assert_eq!(gateway.get_status()["phase"], "running");
    }
}
