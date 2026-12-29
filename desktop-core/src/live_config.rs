//! Live runtime-config composition — Rust port of
//! `main/kernel/live-config-reloader.ts` plus the external-IP probe
//! (`main/services/external-ip.ts`, threaded through
//! `main/ipc/register-ipc.ts:resolveExternalIp`).
//!
//! Contract preserved exactly:
//! - `reload_if_running` rebuilds the EXACT complete startup document
//!   (overrides → DNS → sniffer already applied upstream; TUN/core/geodata
//!   models folded by the builders) and PUTs it to `/configs`. No
//!   `force=true`: mihomo keeps the already-bound listeners. `false` when
//!   the kernel is not running/starting (the persisted change is deferred).
//! - `apply_sections` routes every controlled section through the lightest
//!   endpoint that actually owns it: mihomo's PATCH /configs silently
//!   ignores nested DNS and sniffer blocks, so those use the in-process
//!   payload reload (a DNS reload also flushes both caches best-effort,
//!   `Promise.allSettled`); geodata keeps the partial endpoint with the
//!   `buildGeodataBlock` per-key fallback.
//! - `apply_sniffer_transition_if_running` toggles an already-loaded
//!   sniffer dispatcher through mihomo's verified runtime `sniffing` gate
//!   (enable-only change, base document without a live sniffer module);
//!   the suspended signature survives across dispatcher instances (the TS
//!   reloader is a singleton), falling back to the payload reload.
//! - The same service builder owns mode, process matching and TUN on
//!   startup and reload. Only confirmed user choices override profile mode.
//! - The external-IP probe sends an absolute-form GET through the kernel's
//!   mixed port so the echo service sees the NODE's exit address; every
//!   failure degrades to `null` (the `—` fallback in the UI, never an
//!   error).

use std::sync::Arc;

use serde_json::{json, Value};

use crate::enhancements;
use crate::error::IpcError;
use crate::override_apply;
use crate::override_service::OverrideService;
use crate::profile_service::{ProfilesService, ValidationTarget};

/// `LiveConfigSection` — the controlled sections that patch individually.
pub const LIVE_SECTIONS: [&str; 3] = ["dns", "sniffer", "geodata"];

const GEODATA_KEYS: [&str; 5] = [
    "geodata-mode",
    "geodata-loader",
    "geo-auto-update",
    "geo-update-interval",
    "geox-url",
];

const DEFAULT_IP_URL: &str = "http://ip.sb";
const DEFAULT_TIMEOUT_MS: u64 = 5000;

fn live_phase(status: &Value) -> bool {
    matches!(status["phase"].as_str(), Some("running") | Some("starting"))
}

/// Only carry known, observable fields through a partial mutation. In
/// particular, a disabled core enhancement's UI default ("off") is not an
/// instruction to disable process matching on the live profile.
pub(crate) fn protected_patch(current: &Value, patch: &Value) -> Value {
    let mut resolved = patch.clone();
    if let Some(object) = resolved.as_object_mut() {
        if let Some(mode) = enhancements::outbound_mode(&current["mode"]) {
            object.entry("mode").or_insert(json!(mode));
        }
        if let Some(mode) = current["find-process-mode"].as_str() {
            if let Some(valid) = enhancements::FIND_PROCESS_MODES
                .iter()
                .find(|m| m.eq_ignore_ascii_case(mode))
            {
                object.entry("find-process-mode").or_insert(json!(valid));
            }
        }
    }
    resolved
}

/// A 204 only acknowledges the request. Do not let a silent mismatch count
/// as success, or persist a choice that the running core did not accept.
pub(crate) fn verify_modes(expected: &Value, actual: &Value) -> Result<(), IpcError> {
    for key in ["mode", "find-process-mode"] {
        if let Some(wanted) = expected[key].as_str() {
            if !actual[key]
                .as_str()
                .is_some_and(|value| value.eq_ignore_ascii_case(wanted))
            {
                return Err(IpcError::internal(format!(
                    "内核未应用 {key}={wanted}，请刷新确认。"
                )));
            }
        }
    }
    Ok(())
}

fn document_modes(payload: &str) -> Result<Value, IpcError> {
    let config = override_apply::parse_yaml_to_object(payload)
        .ok_or_else(|| IpcError::internal("live config payload failed to parse"))?;
    Ok(protected_patch(&Value::Object(config), &json!({})))
}

/// The readiness probe reads the expectation captured when the service
/// document was emitted. Never re-run scripts or mutate a running controller.
pub(crate) async fn verify_startup(
    client: &crate::mihomo::MihomoClient,
    models: &enhancements::ModelStores,
) -> Result<(), IpcError> {
    let expected = models.startup_modes.lock().expect("startup modes").clone();
    if !expected.is_null() {
        verify_modes(&expected, &client.get_config().await?)?;
    }
    Ok(())
}

/// Used by the tray and IPC under the same runtime mutation guard. The
/// return value indicates whether old connections need to be closed.
pub(crate) async fn apply_config_patch(
    client: &crate::mihomo::MihomoClient,
    models: &enhancements::ModelStores,
    current: &Value,
    patch: &Value,
) -> Result<bool, IpcError> {
    let Some(requested) = patch.get("mode") else {
        client.patch_config_from(current, patch).await?;
        return Ok(false);
    };
    let mode = enhancements::outbound_mode(requested)
        .ok_or_else(|| IpcError::invalid_argument("invalid outbound mode"))?;
    let changed = current["mode"] != mode;
    if changed || patch.as_object().is_some_and(|object| object.len() > 1) {
        client.patch_config_from(current, patch).await?;
    }
    // Even an explicit re-selection is intent. Never remember an unsolicited
    // mode from GET, even if an unrelated PATCH carries it for preservation.
    if let Err(error) = models.remember_mode(mode) {
        if changed {
            if let Some(previous) = enhancements::outbound_mode(&current["mode"]) {
                if client
                    .patch_config(&json!({ "mode": previous }))
                    .await
                    .is_err()
                {
                    return Err(IpcError::internal(format!(
                        "出站模式保存失败，无法确认是否已恢复：{}",
                        error.extract_message()
                    )));
                }
            }
        }
        return Err(error);
    }
    Ok(changed)
}

/// The pinned session listener/auth identity (`LiveConfigRuntime`).
#[derive(Clone)]
pub struct LiveConfigRuntime {
    pub mixed_port: i64,
    pub http_port: i64,
    pub socks_port: i64,
    pub controller_port: i64,
    pub controller_host: String,
    pub allow_lan: bool,
    pub controller_panel: bool,
    pub secret: String,
    /// The brand-derived privileged adapter identity (`<shortName> TUN`).
    pub device: String,
}

impl LiveConfigRuntime {
    /// Read the ports, controller identity and network settings from the
    /// same core model used by the kernel supervisor.
    pub fn from_core(core: &Value) -> Self {
        LiveConfigRuntime {
            mixed_port: core["mixedPort"].as_i64().unwrap_or(0),
            http_port: core["httpPort"].as_i64().unwrap_or(0),
            socks_port: core["socksPort"].as_i64().unwrap_or(0),
            controller_port: core["controllerPort"].as_i64().unwrap_or(9090),
            controller_host: core["controllerHost"]
                .as_str()
                .unwrap_or("127.0.0.1")
                .to_string(),
            allow_lan: core["allowLan"].as_bool() == Some(true),
            controller_panel: core["controllerPanel"].as_bool() == Some(true),
            secret: core["controllerSecret"]
                .as_str()
                .unwrap_or_default()
                .to_string(),
            device: crate::tun_profile::default_device(),
        }
    }

    fn builder_options(&self) -> Value {
        json!({
            "mixedPort": self.mixed_port,
            "httpPort": self.http_port,
            "socksPort": self.socks_port,
            "controllerPort": self.controller_port,
            "controllerHost": self.controller_host,
            "allowLan": self.allow_lan,
            "controllerPanel": self.controller_panel,
            "secret": self.secret,
            "device": self.device,
        })
    }
}

/// The mixed-port the core was started with. Live reloads do not count:
/// they `PUT /configs` without `force`, so mihomo keeps the listeners it
/// already bound. A saved but not yet applied port change must not move
/// app-side clients (HTTPS 解密 upstream legs) off the live listener.
static APPLIED_MIXED_PORT: std::sync::atomic::AtomicU16 = std::sync::atomic::AtomicU16::new(0);

fn record_applied_mixed_port(port: i64) {
    if let Ok(port) = u16::try_from(port) {
        if port != 0 {
            APPLIED_MIXED_PORT.store(port, std::sync::atomic::Ordering::SeqCst);
        }
    }
}

/// `None` until a config was handed to the core in this session.
pub fn applied_mixed_port() -> Option<u16> {
    match APPLIED_MIXED_PORT.load(std::sync::atomic::Ordering::SeqCst) {
        0 => None,
        port => Some(port),
    }
}

/// `snifferSignature` — the model with `enabled` normalized to `true`, so a
/// signature comparison checks everything EXCEPT the enabled flag.
fn sniffer_signature(value: &Value) -> String {
    let mut object = value.as_object().cloned().unwrap_or_default();
    object.insert("enabled".into(), json!(true));
    Value::Object(object).to_string()
}

/// The exact `resolveEnhancedActiveDocument` composition: active profile →
/// overrides → DNS enhancement → sniffer enhancement. `None` when no active
/// profile exists (the strict direct config is the runtime document then).
pub fn resolve_enhanced_document(
    profiles: &Arc<ProfilesService>,
    overrides: &OverrideService,
    models: &enhancements::ModelStores,
) -> Result<Option<String>, IpcError> {
    let profile = profiles.get_active()?;
    if profile.is_null() {
        return Ok(None);
    }
    let document = profile["document"].as_str().unwrap_or_default().to_string();
    let profile_id = profile["meta"]["id"].as_str().unwrap_or_default();
    compose_profile_document(
        &document,
        (!profile_id.is_empty()).then_some(profile_id),
        overrides,
        models,
    )
    .map(Some)
}

/// One profile document as the core loads it: overrides (which also apply
/// the local nodes/rules/groups and per-profile rule edits), DNS + sniffer
/// enhancement, the Tailscale runtime layer and HTTPS 解密 / module rules.
/// Shared by the live reload and the `mihomo -t` gate, so the gate checks
/// exactly what a reload would hand the core.
pub fn compose_profile_document(
    document: &str,
    profile_id: Option<&str>,
    overrides: &OverrideService,
    models: &enhancements::ModelStores,
) -> Result<String, IpcError> {
    let overridden = overrides.apply_for_profile(document, profile_id)?;
    let dns = enhancements::coerce_dns_enhancement(&models.dns.get());
    let (dns_text, _) = crate::inspection::apply_dns_to_document(&overridden, &dns);
    let sniffer = enhancements::coerce_sniffer_enhancement(&models.sniffer.get());
    let (text, _) = crate::inspection::apply_sniffer_to_document(&dns_text, &sniffer);
    // Tailscale DNS / coexistence after DNS enhancement (which may replace
    // the dns block); HTTPS 解密 last: its rules must precede every rule.
    let text = crate::local_edits::apply_runtime_global(&text);
    Ok(crate::mitm::apply_global(&text))
}

/// Hot-apply a change to a layer composed on top of every profile (local
/// nodes / rules / groups, HTTPS 解密 / rewrite modules) that is already
/// saved and already passed the `mihomo -t` gate. A failed reload keeps the
/// saved change (the next kernel start composes the same document) but is
/// logged and handed back so the page can say the core still runs the old
/// config. `Ok` when no core is running.
pub async fn reload_saved_layer(
    kernel: &crate::kernel::KernelServices,
    models: &enhancements::ModelStores,
    profiles: &Arc<ProfilesService>,
    overrides: &OverrideService,
) -> Result<(), String> {
    let result = match LiveConfigReloader::from_ipc(kernel, models, profiles, overrides) {
        Ok(reloader) => reloader.reload_if_running().await.map(|_| ()),
        Err(error) => Err(error),
    };
    result.map_err(|error| {
        let message = format!("已保存，但内核暂未应用新配置：{}", error.extract_message());
        crate::diag!("[live-config] {message}");
        message
    })
}

/// `resolveOverriddenActiveDocument` — active profile → overrides ONLY (the
/// base document before DNS/sniffer enhancement). `None` when no active
/// profile exists.
pub fn resolve_overridden_document(
    profiles: &Arc<ProfilesService>,
    overrides: &OverrideService,
) -> Result<Option<String>, IpcError> {
    let profile = profiles.get_active()?;
    if profile.is_null() {
        return Ok(None);
    }
    let document = profile["document"].as_str().unwrap_or_default().to_string();
    let profile_id = profile["meta"]["id"].as_str().unwrap_or_default();
    let overridden = overrides.apply_for_profile(
        &document,
        if profile_id.is_empty() {
            None
        } else {
            Some(profile_id)
        },
    )?;
    Ok(Some(overridden))
}

/// `LiveConfigReloader` — one instance per dispatch call; everything it
/// reads is either owned-cheap or a borrow of the managed states.
pub struct LiveConfigReloader<'a> {
    kernel: &'a dyn crate::kernel::KernelStatusSource,
    client: crate::mihomo::MihomoClient,
    runtime: LiveConfigRuntime,
    profiles: &'a Arc<ProfilesService>,
    overrides: &'a OverrideService,
    models: &'a enhancements::ModelStores,
    /// How often a pending reload checks that the controller still answers.
    reload_timeout_ms: u64,
}

/// mihomo answers PUT /configs only after every proxy/rule provider without
/// a fresh cache has been downloaded, which can take far longer than this:
/// each interval past it asks /version whether the core is still alive.
const RELOAD_TIMEOUT_MS: u64 = 10_000;
/// The longest a live core may take to apply a config.
const RELOAD_CAP_MS: u64 = 120_000;

impl<'a> LiveConfigReloader<'a> {
    /// The dispatch composition: controller + runtime from the core model
    /// (the same identity `controller_client` uses for every REST arm).
    pub fn from_ipc(
        kernel: &'a dyn crate::kernel::KernelStatusSource,
        models: &'a enhancements::ModelStores,
        profiles: &'a Arc<ProfilesService>,
        overrides: &'a OverrideService,
    ) -> Result<Self, IpcError> {
        let core = enhancements::coerce_core_settings(&models.core.get());
        let client = crate::mihomo::MihomoClient::new(
            core["controllerPort"].as_i64().unwrap_or(9090),
            core["controllerSecret"].as_str().unwrap_or_default(),
        )?;
        Ok(LiveConfigReloader {
            kernel,
            client,
            runtime: LiveConfigRuntime::from_core(&core),
            profiles,
            overrides,
            models,
            reload_timeout_ms: RELOAD_TIMEOUT_MS,
        })
    }

    /// Test seam: explicit controller + runtime.
    #[cfg_attr(not(test), allow(dead_code))]
    pub fn with_client(
        kernel: &'a dyn crate::kernel::KernelStatusSource,
        client: crate::mihomo::MihomoClient,
        runtime: LiveConfigRuntime,
        profiles: &'a Arc<ProfilesService>,
        overrides: &'a OverrideService,
        models: &'a enhancements::ModelStores,
    ) -> Self {
        LiveConfigReloader {
            kernel,
            client,
            runtime,
            profiles,
            overrides,
            models,
            reload_timeout_ms: RELOAD_TIMEOUT_MS,
        }
    }

    /// Test seam: a shorter reload budget.
    #[cfg(test)]
    fn with_reload_timeout(mut self, timeout_ms: u64) -> Self {
        self.reload_timeout_ms = timeout_ms;
        self
    }

    fn kernel_running(&self) -> bool {
        live_phase(&self.kernel.kernel_status())
    }

    /// The full payload is authoritative. If a core accepted it but retained
    /// an old mode, try one bounded correction and check the patched values.
    async fn verify_reload(&self, expected: &Value) -> Result<(), IpcError> {
        let result = self.client.get_config().await;
        let observed = result
            .as_ref()
            .map(|config| protected_patch(config, &json!({})))
            .unwrap_or_default();
        let record = |outcome: &str| {
            crate::file_log::kernel_event("reload-verify", &format!(
            "mode={} find_process_mode={} observed_mode={} observed_find_process_mode={} result={outcome}",
            expected["mode"], expected["find-process-mode"], observed["mode"], observed["find-process-mode"]
        ))
        };
        let current = result.inspect_err(|_| record("read-failed"))?;
        if verify_modes(expected, &current).is_ok() {
            record("confirmed");
            return Ok(());
        }
        let correction = self.client.patch_config_from(&current, expected).await;
        record(if correction.is_ok() {
            "corrected"
        } else {
            "correction-failed"
        });
        correction.map(|_| ())
    }

    /// Returns false when no running core exists and the persisted change is
    /// deferred (the TS `reloadIfRunning` contract).
    pub async fn reload_if_running(&self) -> Result<bool, IpcError> {
        if !self.kernel_running() {
            return Ok(false);
        }
        let current = self.client.get_config().await?;
        let payload = self.build_payload(&current)?;
        let expected = document_modes(&payload)?;
        // mihomo answers only once the new config, including every provider
        // that must be downloaded first, is applied. While the controller
        // keeps answering it is still working, so keep waiting rather than
        // restarting (which would repeat the downloads and tear TUN down);
        // the caller's tail (selection restore) then runs on the applied
        // config. Only a controller that stops answering fails the reload.
        // Rebuilding the dispatcher invalidates the fast toggle even when
        // the PUT response is lost and the new document may already be live.
        self.models
            .suspended_sniffer_signature
            .lock()
            .expect("suspended sniffer signature")
            .take();
        let reload = self.client.reload_config_within(&payload, RELOAD_CAP_MS);
        tokio::pin!(reload);
        let mut reported = false;
        loop {
            // A slow /version probe must not hide an acknowledged PUT.
            tokio::select! {
                biased;
                result = &mut reload => {
                    result?;
                    self.verify_reload(&expected).await?;
                    return Ok(true);
                }
                alive = async {
                    tokio::time::sleep(std::time::Duration::from_millis(self.reload_timeout_ms)).await;
                    self.client.is_responsive(3_000).await
                } => {
                    if !alive {
                        return Err(IpcError::code(
                            crate::error::code::UPSTREAM_TIMEOUT,
                            "mihomo stopped answering while applying the new config",
                        ));
                    }
                    if !reported {
                        reported = true;
                        crate::diag!("[live-config] mihomo is still applying the new config (providers loading); waiting instead of restarting");
                    }
                }
            }
        }
    }

    /// Apply controlled sections through the lightest endpoint that actually
    /// owns them: mihomo's PATCH /configs endpoint silently ignores nested
    /// DNS and sniffer blocks, so those use the full payload reload;
    /// geodata supports the partial endpoint.
    pub async fn apply_sections(&self, sections: &[&str]) -> Result<bool, IpcError> {
        if sections.is_empty() {
            return Err(IpcError::invalid_argument(
                "live config requires at least one section",
            ));
        }
        for section in sections {
            if !LIVE_SECTIONS.contains(section) {
                return Err(IpcError::invalid_argument(format!(
                    "unknown live config section: {section}"
                )));
            }
        }
        if sections.contains(&"dns") || sections.contains(&"sniffer") {
            let applied = self.reload_if_running().await?;
            if applied && sections.contains(&"dns") {
                // Failed cache cleanup must not roll back an applied document.
                let (dns, fake_ip) = tokio::join!(
                    self.client.flush_dns_cache(),
                    self.client.flush_fakeip_cache()
                );
                for (cache, result) in [("dns", dns), ("fake-ip", fake_ip)] {
                    if let Err(error) = result {
                        crate::diag!(
                            "[live-config] action=flush-cache cache={cache} code={} err={}",
                            error.parts().0,
                            crate::file_log::detail(error.parts().1)
                        );
                    }
                }
            }
            return Ok(applied);
        }
        if !self.kernel_running() {
            return Ok(false);
        }
        let current = self.client.get_config().await?;
        let payload = self.build_payload(&current)?;
        let data = override_apply::parse_yaml_to_object(&payload)
            .ok_or_else(|| IpcError::internal("live config payload failed to parse"))?;
        let geodata = enhancements::coerce_geodata_settings(&self.models.geodata.get());
        let fallback = enhancements::build_geodata_block(&geodata);
        let patch = GEODATA_KEYS
            .into_iter()
            .map(|key| {
                let value = data
                    .get(key)
                    .or_else(|| fallback.get(key))
                    .cloned()
                    .unwrap_or(Value::Null);
                (key.to_string(), value)
            })
            .collect();

        self.client
            .patch_config_from(&current, &Value::Object(patch))
            .await?;
        Ok(true)
    }

    /// Toggle an already-loaded sniffer dispatcher through mihomo's
    /// lightweight legacy `sniffing` runtime flag. A full payload reload
    /// remains the safe fallback when the underlying dispatcher/config must
    /// change.
    pub async fn apply_sniffer_transition_if_running(
        &self,
        previous: &Value,
        next: &Value,
    ) -> Result<bool, IpcError> {
        if !self.kernel_running() {
            return Ok(false);
        }
        let signature = sniffer_signature(next);
        let enabled_only = previous.get("enabled").and_then(Value::as_bool)
            != next.get("enabled").and_then(Value::as_bool)
            && sniffer_signature(previous) == signature;
        let base_has_enabled_sniffer = self.base_document_sniffer_enabled()?;

        if enabled_only && !base_has_enabled_sniffer {
            // Decide under the lock, never hold it across an await.
            let disabling = next.get("enabled").and_then(Value::as_bool) == Some(false);
            let armed = {
                let suspended = self
                    .models
                    .suspended_sniffer_signature
                    .lock()
                    .expect("suspended sniffer signature");
                disabling || suspended.as_deref() == Some(signature.as_str())
            };
            if armed {
                let current = self.client.get_config().await?;
                let confirmed = self
                    .client
                    .patch_config_from(&current, &json!({ "sniffing": !disabling }))
                    .await?;
                if confirmed["sniffing"] == !disabling {
                    *self
                        .models
                        .suspended_sniffer_signature
                        .lock()
                        .expect("suspended sniffer signature") = disabling.then_some(signature);
                    return Ok(true);
                }
            }
        }
        self.apply_sections(&["sniffer"]).await
    }

    /// `baseDocumentSnifferEnabled`: whether the OVERRIDES-ONLY base document
    /// (before DNS/sniffer enhancement) carries a live sniffer module.
    fn base_document_sniffer_enabled(&self) -> Result<bool, IpcError> {
        let Some(text) = resolve_overridden_document(self.profiles, self.overrides)? else {
            return Ok(false);
        };
        let Some(data) = override_apply::parse_yaml_to_object(&text) else {
            return Ok(false);
        };
        let sniffer = data.get("sniffer");
        Ok(matches!(sniffer, Some(sniffer) if sniffer.is_object()
            && sniffer.get("enable") == Some(&json!(true))))
    }

    /// Only TUN's on/off state comes from the live snapshot. Mode and
    /// process matching come from the same trusted sources as cold start.
    fn build_payload(&self, current: &Value) -> Result<String, IpcError> {
        let tun_enabled = current["tun"]["enable"] == true;
        let document = resolve_enhanced_document(self.profiles, self.overrides, self.models)?;
        // A non-service core without a profile has no privileged TUN block.
        if document.is_none()
            && !tun_enabled
            && self
                .models
                .startup_modes
                .lock()
                .expect("startup modes")
                .is_null()
        {
            return crate::kernel_process::generate_mihomo_config(&self.runtime.builder_options());
        }
        build_tun_profile(
            document,
            self.models.runtime_core(),
            &self.runtime,
            self.models,
            tun_enabled,
        )
    }
}

/// `reloadKernelForActiveProfile` + the `ProfileAutoReloadGateway` reload
/// fallback: the controller hot reload FIRST (`reloadIfRunning`); when it
/// cannot run (kernel stopped) or fails, fall back to the full lifecycle —
/// stop (the ordered `kernel:stop` restores the system proxy first) then
/// start; the proxy is only re-enabled when it was owned before the
/// restart. The active-pointer rollback belongs to the caller.
/// A caller-supplied rollback (`KernelReloadOptions.rollbackActive`): runs
/// when the restart cannot be applied (stop failure or replacement failure).
pub type RollbackActiveFn =
    Arc<dyn Fn() -> futures_util::future::BoxFuture<'static, Result<(), IpcError>> + Send + Sync>;

#[cfg_attr(not(test), allow(dead_code))]
pub async fn reload_active_profile(
    profiles: &Arc<ProfilesService>,
    overrides: &OverrideService,
    models: &enhancements::ModelStores,
    kernel: &crate::kernel::KernelServices,
    system_proxy: &crate::system_proxy::SystemProxyService,
) -> Result<bool, IpcError> {
    reload_active_profile_with_rollback(profiles, overrides, models, kernel, system_proxy, None)
        .await
}

pub async fn reload_active_profile_with_rollback(
    profiles: &Arc<ProfilesService>,
    overrides: &OverrideService,
    models: &enhancements::ModelStores,
    kernel: &crate::kernel::KernelServices,
    system_proxy: &crate::system_proxy::SystemProxyService,
    rollback_active: Option<RollbackActiveFn>,
) -> Result<bool, IpcError> {
    let reloader = LiveConfigReloader::from_ipc(kernel, models, profiles, overrides)?;
    if let Ok(applied) = reloader.reload_if_running().await {
        return Ok(applied);
    }
    if !live_phase(&kernel.get_status_value()) {
        // No running core: the active profile is picked up on the next
        // manual start; never spin up a kernel the user did not ask for.
        return Ok(false);
    }
    restart_kernel_for_active_profile(kernel, system_proxy, rollback_active)
        .await
        .map(|()| true)
}

/// The full stop + start of the shared core (`reloadProfile` in-place +
/// `reloadKernelForActiveProfile`). A hot reload never swaps the binary, so a
/// kernel version change and the tray "restart kernel" must come through
/// here. The new core starts with TUN off: an active TUN is taken down first
/// and brought back once the core runs again, so its status never claims a
/// device the new process does not have.
pub async fn restart_kernel_for_active_profile(
    kernel: &crate::kernel::KernelServices,
    system_proxy: &crate::system_proxy::SystemProxyService,
    rollback_active: Option<RollbackActiveFn>,
) -> Result<(), IpcError> {
    if !live_phase(&kernel.get_status_value()) {
        return Ok(());
    }
    let started = std::time::Instant::now();
    crate::file_log::kernel_event("restart", "reason=refresh-active-profile result=begin");
    // The startup document already contains the last confirmed choice.
    // Never restore a previous profile's live mode over the new document.
    let tun = kernel.tun.get().cloned();
    let tun_was_active = tun
        .as_ref()
        .is_some_and(|tun| tun.get_status().phase == "active");
    if let Some(tun) = tun.as_ref().filter(|_| tun_was_active) {
        // Best-effort orderly teardown. It can fail when the persisted
        // controller endpoint no longer matches the running core; the stop
        // removes the device either way, so it never blocks the restart.
        let disabled = tun.emergency_disable().await;
        if !matches!(disabled.phase.as_str(), "configured" | "unsupported") {
            crate::diag!(
                "[tun] disable before kernel restart not confirmed: {}",
                disabled.phase
            );
        }
    }
    let result = restart_kernel_inner(kernel, system_proxy, rollback_active).await;
    let running = kernel.get_status_value()["phase"].as_str() == Some("running");
    if let Some(tun) = tun.as_ref().filter(|_| tun_was_active) {
        // The old core and its device are gone: never report a stale phase.
        if !matches!(
            tun.get_status().phase.as_str(),
            "configured" | "unsupported"
        ) {
            tun.handle_host_exit().await;
        }
        // Restore the user's TUN whenever a live core exists, including
        // after a failed replacement that recovered the previous profile.
        if running {
            let intent = json!({ "schemaVersion": 2, "device": "Mihomo", "stack": "mixed" });
            let started = std::time::Instant::now();
            let restored = tun.enable(&intent).await.and_then(|status| {
                if status.phase == "active" {
                    Ok(())
                } else {
                    let detail = status
                        .error_message
                        .or(status.conflict_detail)
                        .unwrap_or_default();
                    Err(IpcError::internal(format!(
                        "phase={} {detail}",
                        status.phase
                    )))
                }
            });
            // Keep the new profile committed. A failed TUN restore is a
            // separate operational failure, including Ok(conflict/failed).
            if restored.is_err() {
                crate::file_log::kernel_result("restore-tun", "reason=restart", started, &restored);
            }
        }
    }
    crate::file_log::kernel_result(
        "restart",
        &format!("running={running} tun_was_active={tun_was_active}"),
        started,
        &result,
    );
    result
}

async fn restart_kernel_inner(
    kernel: &crate::kernel::KernelServices,
    system_proxy: &crate::system_proxy::SystemProxyService,
    rollback_active: Option<RollbackActiveFn>,
) -> Result<(), IpcError> {
    let proxy_was_enabled = system_proxy.get_status().phase == "enabled";
    // Unlike the dispatcher, KernelServices::stop is a raw lifecycle call.
    // Confirm proxy restoration before taking its listener away, including
    // when the replacement or the rollback's recovery start later fails.
    if let Err(error) = system_proxy.restore_before_kernel_unavailable().await {
        if let Some(rollback) = &rollback_active {
            let _ = rollback().await;
        }
        return Err(error);
    }
    if let Err(error) = kernel.stop().await {
        if let Some(rollback) = &rollback_active {
            let _ = rollback().await; // Preserve the lifecycle failure.
        }
        return Err(error);
    }
    match kernel.start().await {
        Ok(_) => {
            if proxy_was_enabled {
                // Keep the successfully applied profile committed even if an
                // external proxy takeover prevents re-enabling. The proxy
                // service publishes its own visible error/conflict state.
                let _ = system_proxy.enable().await;
            }
            Ok(())
        }
        Err(replacement_error) => {
            if let Some(rollback) = &rollback_active {
                let rollback_succeeded = rollback().await.is_ok();
                // Best-effort recovery BEFORE propagating the original
                // failure: never restart against a pointer whose restoration
                // failed, and the kernel status/logs retain any recovery
                // failure for diagnostics.
                if rollback_succeeded && kernel.start().await.is_ok() && proxy_was_enabled {
                    let _ = system_proxy.enable().await;
                }
            }
            Err(replacement_error)
        }
    }
}

/// Replay the active profile's remembered node picks after a successful
/// live reload/restart (the `proxySelectionService.restoreSelections()`
/// tail of every ProfileAutoReloadGateway reload path). Best-effort.
pub async fn restore_selections_after_reload(
    mihomo: &crate::mihomo::MihomoServices,
    models: &enhancements::ModelStores,
    profiles: &Arc<ProfilesService>,
) {
    let core = enhancements::coerce_core_settings(&models.core.get());
    let Ok(client) = crate::mihomo::MihomoClient::new(
        core["controllerPort"].as_i64().unwrap_or(9090),
        core["controllerSecret"].as_str().unwrap_or_default(),
    ) else {
        return;
    };
    let active = profiles.list().ok().and_then(|list| {
        list.as_array()
            .and_then(|metas| {
                metas
                    .iter()
                    .find(|meta| meta["active"].as_bool() == Some(true))
            })
            .and_then(|meta| meta["id"].as_str().map(str::to_string))
    });
    let _ = mihomo.restore_selections(&client, active).await;
}

// ---------------------------------------------------------------------------
// External-IP probe (external-ip.ts + register-ipc resolveExternalIp)
// ---------------------------------------------------------------------------

/// `extractIp`: the first line is a whole dotted-quad → it; otherwise the
/// first dotted-quad anywhere in the body. IPv6 never matches.
pub fn extract_ip(text: &str) -> Option<String> {
    let first_line = text.trim().split(['\r', '\n']).next().unwrap_or("").trim();
    if is_dotted_quad(first_line) {
        return Some(first_line.to_string());
    }
    let mut candidate = String::new();
    let mut dots = 0usize;
    for character in text.chars() {
        if character.is_ascii_digit() {
            candidate.push(character);
        } else if character == '.' {
            if dots == 3 {
                // A fifth group: abandon and restart after this dot.
                candidate.clear();
                dots = 0;
                continue;
            }
            dots += 1;
            candidate.push(character);
        } else {
            if dots == 3 && candidate.matches('.').count() == 3 {
                return Some(candidate);
            }
            candidate.clear();
            dots = 0;
        }
    }
    if dots == 3 && candidate.matches('.').count() == 3 {
        return Some(candidate);
    }
    None
}

fn is_dotted_quad(text: &str) -> bool {
    let parts: Vec<&str> = text.split('.').collect();
    parts.len() == 4
        && parts.iter().all(|part| {
            !part.is_empty()
                && part.len() <= 3
                && part.bytes().all(|b| b.is_ascii_digit())
                && part.parse::<u16>().map(|n| n <= 255).unwrap_or(false)
        })
}

/// `fetchExternalIpViaProxy`: absolute-form GET through the mixed port; the
/// IP-echo service sees the NODE's exit address. Every failure → `None`.
/// Only plain http targets are supported (the absolute-form contract).
pub fn fetch_external_ip_via_proxy(
    proxy_port: u16,
    url: Option<&str>,
    timeout_ms: Option<u64>,
) -> futures_util::future::BoxFuture<'static, Option<String>> {
    let target = url.unwrap_or(DEFAULT_IP_URL).to_string();
    let timeout = std::time::Duration::from_millis(timeout_ms.unwrap_or(DEFAULT_TIMEOUT_MS));
    Box::pin(async move {
        let parsed = match reqwest::Url::parse(&target) {
            Ok(parsed) if parsed.scheme() == "http" => parsed,
            _ => return None,
        };
        let proxy = match reqwest::Proxy::http(format!("http://127.0.0.1:{proxy_port}")) {
            Ok(proxy) => proxy,
            Err(_) => return None,
        };
        let client = match reqwest::Client::builder()
            .proxy(proxy)
            .timeout(timeout)
            .build()
        {
            Ok(client) => client,
            Err(_) => return None,
        };
        match client.get(parsed).send().await {
            Ok(response) => match response.text().await {
                Ok(body) => extract_ip(&body),
                Err(_) => None,
            },
            Err(_) => None,
        }
    })
}

/// `register-ipc.ts:resolveExternalIp` — null unless the kernel is running;
/// the port comes from the live controller config (`mixed-port` ?? `port`).
/// Every failure degrades to `null`.
/// The privileged service profile (`PrivilegedServiceKernelGateway.buildProfile`):
/// the same safety transform the live reload uses, with the TUN block present
/// but disabled, so later TUN toggles are a controller hot-switch.
pub fn build_service_profile(
    profiles: &Arc<ProfilesService>,
    overrides: &OverrideService,
    models: &enhancements::ModelStores,
) -> Result<String, IpcError> {
    let document = resolve_enhanced_document(profiles, overrides, models)?;
    let core = models.runtime_core();
    let runtime = LiveConfigRuntime::from_core(&core);
    let payload = build_tun_profile(document, core, &runtime, models, false)?;
    *models.startup_modes.lock().expect("startup modes") = document_modes(&payload)?;
    models
        .suspended_sniffer_signature
        .lock()
        .expect("suspended sniffer signature")
        .take();
    record_applied_mixed_port(runtime.mixed_port);
    Ok(payload)
}

/// The TUN DNS takeover after a hot switch turned TUN on while the active
/// profile has no usable DNS module: the regular live reload (TUN is on now,
/// so the payload carries the managed DNS and port-53 hijacking), then the
/// tails every full reload needs: the sniffer fast path is re-armed and the
/// remembered node picks are replayed. Failures are logged; TUN keeps
/// working on the system resolver.
pub async fn apply_tun_dns_takeover(
    kernel: &crate::kernel::KernelServices,
    models: &enhancements::ModelStores,
    profiles: &Arc<ProfilesService>,
    overrides: &OverrideService,
    mihomo: &crate::mihomo::MihomoServices,
) {
    let document = match resolve_enhanced_document(profiles, overrides, models) {
        Ok(Some(document)) => document,
        _ => return,
    };
    let dns =
        override_apply::parse_yaml_to_object(&document).and_then(|data| data.get("dns").cloned());
    if !crate::tun_profile::dns_takeover_needed(dns.as_ref()) {
        return;
    }
    crate::diag!("[tun] profile has no usable DNS: applying the managed DNS");
    let reloaded = match LiveConfigReloader::from_ipc(kernel, models, profiles, overrides) {
        Ok(reloader) => reloader.reload_if_running().await,
        Err(error) => Err(error),
    };
    match reloaded {
        Ok(true) => {
            restore_selections_after_reload(mihomo, models, profiles).await;
        }
        Ok(false) => {}
        Err(error) => crate::diag!(
            "[tun] managed DNS reload failed: {}",
            error.extract_message()
        ),
    }
}

fn build_tun_profile(
    document: Option<String>,
    core: Value,
    runtime: &LiveConfigRuntime,
    models: &enhancements::ModelStores,
    tun_enabled: bool,
) -> Result<String, IpcError> {
    let mut options = runtime.builder_options();
    if let Some(map) = options.as_object_mut() {
        map.insert(
            "tunConfig".into(),
            enhancements::coerce_tun_config(&models.tun_config.get()),
        );
        map.insert("tunEnabled".into(), json!(tun_enabled));
    }
    match document {
        Some(document) => {
            if let Some(map) = options.as_object_mut() {
                map.insert("document".into(), json!(document));
                map.insert("core".into(), core);
                map.insert(
                    "geodata".into(),
                    enhancements::coerce_geodata_settings(&models.geodata.get()),
                );
                map.insert("dnsSettings".into(), models.dns.get());
            }
            crate::tun_profile::generate_proxied_tun_config(&options)
        }
        None => crate::tun_profile::generate_mihomo_tun_config(&options),
    }
}

/// Both forms of `mihomo -t` keep the managed listener and provider-path
/// safety transformations. Only a document about to run inherits runtime
/// layers (including overrides and TUN DNS takeover).
pub fn build_validation_profile(
    document: &str,
    target: &ValidationTarget,
    overrides: &OverrideService,
    models: &enhancements::ModelStores,
) -> Result<String, IpcError> {
    let (enhanced, tun_enabled) = match target {
        ValidationTarget::Source => (document.to_owned(), false),
        ValidationTarget::Live(id) => (
            compose_profile_document(document, id.as_deref(), overrides, models)?,
            true,
        ),
    };
    let core = models.runtime_core();
    let runtime = LiveConfigRuntime::from_core(&core);
    build_tun_profile(Some(enhanced), core, &runtime, models, tun_enabled)
}

pub async fn resolve_external_ip(
    kernel: &dyn crate::kernel::KernelStatusSource,
    models: &enhancements::ModelStores,
) -> Value {
    let status = kernel.kernel_status();
    if status["phase"].as_str() != Some("running") {
        return Value::Null;
    }
    let core = enhancements::coerce_core_settings(&models.core.get());
    let Ok(client) = crate::mihomo::MihomoClient::new(
        core["controllerPort"].as_i64().unwrap_or(9090),
        core["controllerSecret"].as_str().unwrap_or_default(),
    ) else {
        return Value::Null;
    };
    let config = match client.get_config().await {
        Ok(config) => config,
        Err(_) => return Value::Null,
    };
    let port = config
        .get("mixed-port")
        .and_then(Value::as_i64)
        .or_else(|| config.get("port").and_then(Value::as_i64))
        .unwrap_or(0);
    if !(1..=65535).contains(&port) {
        return Value::Null;
    }
    fetch_external_ip_via_proxy(port as u16, None, None)
        .await
        .map(Value::String)
        .unwrap_or(Value::Null)
}

// ---------------------------------------------------------------------------
// Tests
// ---------------------------------------------------------------------------

#[cfg(test)]
mod tests {
    use super::*;
    use crate::override_service::OverrideService;
    use crate::profile_service::ProfilesService;
    use serde_json::json;
    use std::sync::Mutex;

    fn runtime() -> LiveConfigRuntime {
        LiveConfigRuntime {
            mixed_port: 21000,
            http_port: 0,
            socks_port: 0,
            controller_port: 20001,
            controller_host: "127.0.0.1".to_string(),
            allow_lan: false,
            controller_panel: false,
            secret: "a".repeat(64),
            device: "Murge TUN".to_string(),
        }
    }

    fn service() -> (
        tempfile::TempDir,
        Arc<ProfilesService>,
        OverrideService,
        enhancements::ModelStores,
    ) {
        let temp = tempfile::TempDir::new().unwrap();
        let profiles = Arc::new(ProfilesService::for_development(temp.path()));
        let overrides = OverrideService::new(None);
        let models = enhancements::ModelStores::new(None);
        (temp, profiles, overrides, models)
    }

    // -- extractIp ----------------------------------------------------------

    #[test]
    fn extract_ip_prefers_a_clean_first_line() {
        assert_eq!(
            extract_ip("198.51.100.7\nmore"),
            Some("198.51.100.7".to_string())
        );
        assert_eq!(
            extract_ip("203.0.113.4\r\ntail"),
            Some("203.0.113.4".to_string())
        );
    }

    #[test]
    fn extract_ip_falls_back_to_a_scan() {
        assert_eq!(
            extract_ip("ip: 198.51.100.7 (exit)\n"),
            Some("198.51.100.7".to_string())
        );
        assert_eq!(extract_ip("no address here"), None);
        assert_eq!(extract_ip(""), None);
    }

    #[test]
    fn extract_ip_ignores_out_of_range_octets_and_ipv6() {
        // 999 octet: the TS regex would still match it (no range check) — but
        // the FIRST-LINE branch requires the exact shape, so a 999 body only
        // matches through the scan. Keep parity with the TS \d{1,3} rule.
        assert_eq!(extract_ip("999.1.1.1"), Some("999.1.1.1".to_string()));
        // IPv6 bodies without an IPv4 address yield nothing.
        assert_eq!(extract_ip("2001:db8::1"), None);
    }

    // -- probe through a real local proxy -----------------------------------

    #[test]
    fn probe_flows_through_the_local_proxy() {
        let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        let port = listener.local_addr().unwrap().port();
        std::thread::spawn(move || {
            if let Ok((mut stream, _)) = listener.accept() {
                use std::io::{Read, Write};
                let mut buffer = [0u8; 4096];
                let _ = stream.read(&mut buffer);
                let body = "198.51.100.7\n";
                let _ = stream.write_all(
                    format!(
                        "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
                        body.len()
                    )
                    .as_bytes(),
                );
            }
        });
        let ip = tokio::runtime::Runtime::new()
            .unwrap()
            .block_on(async { fetch_external_ip_via_proxy(port, None, Some(3000)).await });
        assert_eq!(ip, Some("198.51.100.7".to_string()));
    }

    #[test]
    fn probe_degrades_to_none_on_a_dead_proxy() {
        // Nothing listens on port 1.
        let ip = tokio::runtime::Runtime::new()
            .unwrap()
            .block_on(fetch_external_ip_via_proxy(1, None, Some(300)));
        assert_eq!(ip, None);
    }

    #[test]
    fn probe_rejects_non_http_targets() {
        let ip = tokio::runtime::Runtime::new()
            .unwrap()
            .block_on(fetch_external_ip_via_proxy(
                1,
                Some("https://ip.sb"),
                Some(300),
            ));
        assert_eq!(ip, None);
    }

    // -- payload composition --------------------------------------------------

    #[tokio::test]
    async fn mode_patch_is_verified_and_survives_a_fresh_store_without_clobbering_other_fields() {
        let temp = tempfile::tempdir().unwrap();
        let models = enhancements::ModelStores::new(Some(temp.path().to_owned()));
        let patches = Arc::new(Mutex::new(Vec::<Value>::new()));
        let seen = patches.clone();
        let server =
            crate::mihomo::mock_controller::MockServer::start("s3cret", move |method, _, body| {
                let mut log = seen.lock().unwrap();
                if method == "PATCH" {
                    log.push(serde_json::from_str(body).unwrap());
                    return (204, String::new());
                }
                let mode = if log.is_empty() { "global" } else { "direct" };
                (
                    200,
                    json!({"mode":mode, "find-process-mode":"always"}).to_string(),
                )
            });
        let client = crate::mihomo::MihomoClient::new(server.port, "s3cret").unwrap();
        let patch = json!({"mode":"direct"});
        let current = client.get_config().await.unwrap();
        assert!(apply_config_patch(&client, &models, &current, &patch)
            .await
            .unwrap());
        let current = client.get_config().await.unwrap();
        assert!(!apply_config_patch(&client, &models, &current, &patch)
            .await
            .unwrap());
        assert!(!apply_config_patch(
            &client,
            &models,
            &current,
            &json!({"mode":"direct", "ipv6": true})
        )
        .await
        .unwrap());
        assert_eq!(
            *patches.lock().unwrap(),
            [
                json!({"mode":"direct","find-process-mode":"always"}),
                json!({"mode":"direct","ipv6":true,"find-process-mode":"always"}),
            ]
        );
        // A successful HTTP response alone cannot change durable intent.
        assert!(
            apply_config_patch(&client, &models, &current, &json!({"mode":"rule"}))
                .await
                .is_err()
        );
        models
            .core
            .set(
                &json!({"runtimeMode":"global"}),
                enhancements::coerce_core_settings,
            )
            .unwrap();
        let fresh = enhancements::ModelStores::new(Some(temp.path().to_owned()));
        assert_eq!(fresh.runtime_core()["runtimeMode"], "direct");
        fresh
            .core
            .set(
                &json!({"controllerSecret":"a".repeat(64)}),
                enhancements::coerce_core_settings,
            )
            .unwrap();
        let profiles = Arc::new(ProfilesService::for_development(temp.path()));
        profiles.import(&json!({"name":"p", "document":"mode: rule\nproxies: []\nrules: [MATCH]\n","activate":true})).unwrap();
        let payload =
            build_service_profile(&profiles, &OverrideService::new(None), &fresh).unwrap();
        assert_eq!(document_modes(&payload).unwrap(), json!({"mode":"direct"}));
        verify_startup(&client, &fresh).await.unwrap();
    }

    #[tokio::test]
    async fn service_validation_and_reload_share_modes_even_when_tun_is_off() {
        let (_temp, profiles, overrides, models) = service();
        let document =
            "mode: Direct\nfind-process-mode: always\nproxies: []\nrules:\n  - MATCH,DIRECT\n";
        profiles
            .import(&json!({"name":"p","document":document,"activate":true}))
            .unwrap();
        let kernel = running_kernel().await;
        for enabled in [false, true] {
            let core = models.core.set(&json!({
                "controllerSecret":"a".repeat(64), "enabled":enabled, "findProcessMode":"off"
            }), enhancements::coerce_core_settings).unwrap();
            if enabled {
                models.remember_mode("rule").unwrap();
            }
            let reloader = LiveConfigReloader::with_client(
                kernel.as_ref(),
                crate::mihomo::MihomoClient::new(1, "").unwrap(),
                LiveConfigRuntime::from_core(&core),
                &profiles,
                &overrides,
                &models,
            );
            let startup = build_service_profile(&profiles, &overrides, &models).unwrap();
            let reload = reloader
                .build_payload(&json!({"mode":"global","tun":{"enable":false}}))
                .unwrap();
            assert_eq!(reload, startup);
            let validation = build_validation_profile(
                document,
                &ValidationTarget::Live(None),
                &overrides,
                &models,
            )
            .unwrap();
            let expected = if enabled {
                json!({"mode":"rule","find-process-mode":"off"})
            } else {
                json!({"mode":"direct","find-process-mode":"always"})
            };
            assert_eq!(document_modes(&startup).unwrap(), expected);
            assert_eq!(document_modes(&validation).unwrap(), expected);
            let running = reloader
                .build_payload(&json!({"mode":"global","tun":{"enable":true}}))
                .unwrap();
            assert_eq!(document_modes(&running).unwrap(), expected);
            assert_eq!(
                override_apply::parse_yaml_to_object(&running).unwrap()["tun"]["enable"],
                true
            );
        }
    }

    #[tokio::test]
    async fn ignored_put_and_stale_startup_do_not_report_success() {
        let (_temp, profiles, overrides, models) = service();
        models
            .core
            .set(
                &json!({"controllerSecret":"a".repeat(64)}),
                enhancements::coerce_core_settings,
            )
            .unwrap();
        profiles.import(&json!({"name":"p","document":"find-process-mode: always\nproxies: []\nrules:\n - MATCH,DIRECT\n","activate":true})).unwrap();
        let server =
            crate::mihomo::mock_controller::MockServer::start(
                "s3cret",
                |method, _, _| match method {
                    "GET" => (
                        200,
                        json!({"mode":"rule","find-process-mode":"off"}).to_string(),
                    ),
                    "PUT" | "PATCH" => (204, String::new()),
                    _ => (500, String::new()),
                },
            );
        let kernel = running_kernel().await;
        let client = crate::mihomo::MihomoClient::new(server.port, "s3cret").unwrap();
        build_service_profile(&profiles, &overrides, &models).unwrap();
        assert!(verify_startup(&client, &models)
            .await
            .unwrap_err()
            .extract_message()
            .contains("find-process-mode"));
        let reloader = LiveConfigReloader::with_client(
            kernel.as_ref(),
            client,
            runtime(),
            &profiles,
            &overrides,
            &models,
        );
        for result in [
            reloader.reload_if_running().await,
            reloader.apply_sections(&["dns"]).await,
        ] {
            assert!(result
                .unwrap_err()
                .extract_message()
                .contains("find-process-mode"));
        }
    }

    #[tokio::test]
    async fn reload_repairs_both_modes_once_without_persisting_observed_global() {
        let (_temp, profiles, overrides, models) = service();
        profiles.import(&json!({"name":"p","document":"find-process-mode: always\nproxies: []\nrules:\n - MATCH,DIRECT\n","activate":true})).unwrap();
        let calls = Arc::new(Mutex::new(Vec::<String>::new()));
        let recorded = calls.clone();
        let server =
            crate::mihomo::mock_controller::MockServer::start("s3cret", move |method, _, body| {
                let mut log = recorded.lock().unwrap();
                log.push(method.to_owned());
                match method {
                    "GET" if log.iter().any(|item| item == "PATCH") => (
                        200,
                        json!({"mode":"rule","find-process-mode":"always"}).to_string(),
                    ),
                    "GET" => (
                        200,
                        json!({"mode":"global","find-process-mode":"off"}).to_string(),
                    ),
                    "PUT" => (204, String::new()),
                    "PATCH"
                        if serde_json::from_str::<Value>(body).unwrap()
                            == json!({"mode":"rule","find-process-mode":"always"}) =>
                    {
                        (204, String::new())
                    }
                    _ => (500, String::new()),
                }
            });
        let kernel = running_kernel().await;
        let client = crate::mihomo::MihomoClient::new(server.port, "s3cret").unwrap();
        let reloader = LiveConfigReloader::with_client(
            kernel.as_ref(),
            client,
            runtime(),
            &profiles,
            &overrides,
            &models,
        );
        assert!(reloader.reload_if_running().await.unwrap());
        assert_eq!(
            *calls.lock().unwrap(),
            ["GET", "PUT", "GET", "PATCH", "GET"]
        );
        assert_eq!(models.runtime_core()["runtimeMode"], Value::Null);
    }

    #[test]
    fn an_absent_process_mode_is_not_an_instruction_to_apply_off() {
        assert_eq!(
            protected_patch(&json!({}), &json!({"allow-lan":true})),
            json!({"allow-lan":true})
        );
        assert_eq!(
            protected_patch(
                &json!({"mode":"rule","find-process-mode":"invalid"}),
                &json!({"mode":"direct"})
            ),
            json!({"mode":"direct"})
        );
        assert_eq!(
            protected_patch(
                &json!({"mode":"rule","find-process-mode":"strict"}),
                &json!({"sniffing":true})
            ),
            json!({"sniffing":true,"mode":"rule","find-process-mode":"strict"})
        );
    }

    #[tokio::test]
    async fn payload_without_a_profile_is_the_strict_direct_config() {
        let (_temp, profiles, overrides, models) = service();
        let kernel = running_kernel().await;
        let reloader = LiveConfigReloader::with_client(
            kernel.as_ref(),
            crate::mihomo::MihomoClient::new(1, "").unwrap(),
            runtime(),
            &profiles,
            &overrides,
            &models,
        );
        let payload = reloader
            .build_payload(&json!({ "tun": { "enable": false } }))
            .unwrap();
        assert!(
            crate::kernel_config_validation::mihomo_config_errors(&payload).is_empty(),
            "{payload}"
        );
        assert!(payload.contains("mixed-port: 21000"));
        assert!(payload.contains("external-controller: 127.0.0.1:20001"));
    }

    #[tokio::test]
    async fn bootstrap_never_inherits_a_controller_mode() {
        let (_temp, profiles, overrides, models) = service();
        let kernel = running_kernel().await;
        let reloader = LiveConfigReloader::with_client(
            kernel.as_ref(),
            crate::mihomo::MihomoClient::new(1, "").unwrap(),
            runtime(),
            &profiles,
            &overrides,
            &models,
        );
        // No active profile: the mode fold is document-only (strict config is
        // always direct).
        let payload = reloader
            .build_payload(&json!({ "mode": "global", "tun": { "enable": false } }))
            .unwrap();
        assert!(payload.contains("mode: direct"), "{payload}");
    }

    #[tokio::test]
    async fn stale_global_cannot_override_an_active_rule_profile() {
        let (temp, profiles, overrides, models) = service();
        let import = json!({ "name": "p", "document": "proxies:\n  - name: a\n    type: ss\n    server: s\n    port: 1\nmode: rule\n", "activate": true });
        profiles.import(&import).unwrap();
        let kernel = running_kernel().await;
        let reloader = LiveConfigReloader::with_client(
            kernel.as_ref(),
            crate::mihomo::MihomoClient::new(1, "").unwrap(),
            runtime(),
            &profiles,
            &overrides,
            &models,
        );
        let _ = temp; // keeps the tempdir alive
        let payload = reloader
            .build_payload(&json!({ "mode": "global", "tun": { "enable": false } }))
            .unwrap();
        assert!(payload.contains("mode: rule"), "{payload}");
        assert!(payload.contains("name: a"), "{payload}");
        // The safety-critical keys are still forced.
        assert!(payload.contains("mixed-port: 21000"), "{payload}");
    }

    #[tokio::test]
    async fn payload_composes_the_tun_branch_when_the_kernel_runs_tun() {
        let (_temp, profiles, overrides, models) = service();
        let kernel = running_kernel().await;
        let reloader = LiveConfigReloader::with_client(
            kernel.as_ref(),
            crate::mihomo::MihomoClient::new(1, "").unwrap(),
            runtime(),
            &profiles,
            &overrides,
            &models,
        );
        // No active profile + tun enabled → the privileged bootstrap profile.
        let payload = reloader
            .build_payload(&json!({ "tun": { "enable": true } }))
            .unwrap();
        assert!(
            crate::tun_profile::mihomo_tun_config_errors(&payload).is_empty(),
            "{payload}"
        );
        assert!(payload.contains("tun:"), "{payload}");
        assert!(payload.contains("enable: true"), "{payload}");
    }

    // -- section patch ---------------------------------------------------------

    #[tokio::test]
    async fn apply_sections_reloads_the_payload_for_dns_and_flushes_caches() {
        let (temp, profiles, overrides, models) = service();
        let requests: Arc<Mutex<Vec<String>>> = Arc::new(Mutex::new(Vec::new()));
        let captured = requests.clone();
        let server = crate::mihomo::mock_controller::MockServer::start(
            "s3cret",
            move |method, path, body| {
                captured
                    .lock()
                    .unwrap()
                    .push(format!("{method} {path} {body}"));
                match (method, path) {
                    ("GET", "/configs") => (
                        200,
                        json!({ "mode": "direct", "tun": { "enable": false } }).to_string(),
                    ),
                    ("PUT", "/configs") => (204, String::new()),
                    ("PATCH", "/configs") => (204, String::new()),
                    ("POST", "/cache/dns/flush") => (204, String::new()),
                    ("POST", "/cache/fakeip/flush") => (204, String::new()),
                    _ => (404, String::new()),
                }
            },
        );
        let kernel = running_kernel().await;
        let reloader = LiveConfigReloader::with_client(
            kernel.as_ref(),
            crate::mihomo::MihomoClient::new(server.port, "s3cret").unwrap(),
            runtime(),
            &profiles,
            &overrides,
            &models,
        );
        let _ = temp;
        let applied = reloader.apply_sections(&["dns"]).await.unwrap();
        assert!(applied);
        let log = requests.lock().unwrap();
        // mihomo's PATCH /configs silently ignores nested DNS blocks: the DNS
        // section applies through the full payload reload instead.
        assert!(
            log.iter().any(|entry| entry.starts_with("PUT /configs")),
            "{log:?}"
        );
        let put = log
            .iter()
            .find(|entry| entry.starts_with("PUT /configs"))
            .unwrap();
        assert!(put.contains("dns:"), "{put}");
        assert!(
            !log.iter().any(|entry| entry.starts_with("PATCH /configs")),
            "{log:?}"
        );
        assert!(
            log.iter()
                .any(|entry| entry.starts_with("POST /cache/dns/flush")),
            "{log:?}"
        );
        assert!(
            log.iter()
                .any(|entry| entry.starts_with("POST /cache/fakeip/flush")),
            "{log:?}"
        );
    }

    #[tokio::test]
    async fn geodata_patch_falls_back_to_the_block_per_key() {
        let (temp, profiles, overrides, models) = service();
        let requests: Arc<Mutex<Vec<String>>> = Arc::new(Mutex::new(Vec::new()));
        let captured = requests.clone();
        let server = crate::mihomo::mock_controller::MockServer::start(
            "s3cret",
            move |method, path, body| {
                captured
                    .lock()
                    .unwrap()
                    .push(format!("{method} {path} {body}"));
                match (method, path) {
                    ("GET", "/configs") => (200, json!({ "tun": { "enable": false } }).to_string()),
                    ("PATCH", "/configs") => (204, String::new()),
                    _ => (404, String::new()),
                }
            },
        );
        models
            .geodata
            .set(
                &json!({ "enabled": true, "geodataMode": true }),
                enhancements::coerce_geodata_settings,
            )
            .unwrap();
        let kernel = running_kernel().await;
        let reloader = LiveConfigReloader::with_client(
            kernel.as_ref(),
            crate::mihomo::MihomoClient::new(server.port, "s3cret").unwrap(),
            runtime(),
            &profiles,
            &overrides,
            &models,
        );
        let _ = temp;
        reloader.apply_sections(&["geodata"]).await.unwrap();
        let log = requests.lock().unwrap();
        let patch = log
            .iter()
            .find(|entry| entry.starts_with("PATCH /configs"))
            .unwrap();
        for key in [
            "geodata-mode",
            "geodata-loader",
            "geo-auto-update",
            "geo-update-interval",
            "geox-url",
        ] {
            assert!(patch.contains(key), "{key} missing in {patch}");
        }
        assert!(patch.contains("\"geodata-mode\":true"), "{patch}");
    }

    #[tokio::test]
    async fn sniffer_transition_disables_through_the_runtime_gate() {
        // Enable-only change on a base document WITHOUT a live sniffer module:
        // the runtime `sniffing` gate owns the toggle, no payload reload.
        let (temp, profiles, overrides, models) = service();
        let requests: Arc<Mutex<Vec<String>>> = Arc::new(Mutex::new(Vec::new()));
        let captured = requests.clone();
        let sniffing = std::sync::Arc::new(std::sync::Mutex::new(true));
        let sniffing_state = sniffing.clone();
        let server = crate::mihomo::mock_controller::MockServer::start(
            "s3cret",
            move |method, path, body| {
                captured
                    .lock()
                    .unwrap()
                    .push(format!("{method} {path} {body}"));
                match (method, path) {
                    ("GET", "/configs") => (
                        200,
                        json!({ "mode": "rule", "sniffing": *sniffing_state.lock().unwrap() })
                            .to_string(),
                    ),
                    ("PATCH", "/configs") => {
                        let patch: Value = serde_json::from_str(body).unwrap_or(Value::Null);
                        if let Some(value) = patch.get("sniffing").and_then(Value::as_bool) {
                            *sniffing_state.lock().unwrap() = value;
                        }
                        (204, String::new())
                    }
                    _ => (404, String::new()),
                }
            },
        );
        let kernel = running_kernel().await;
        let reloader = LiveConfigReloader::with_client(
            kernel.as_ref(),
            crate::mihomo::MihomoClient::new(server.port, "s3cret").unwrap(),
            runtime(),
            &profiles,
            &overrides,
            &models,
        );
        let _ = temp;
        let previous = json!({ "enabled": true });
        let next = json!({ "enabled": false });
        let applied = reloader
            .apply_sniffer_transition_if_running(&previous, &next)
            .await
            .unwrap();
        assert!(applied);
        let log = requests.lock().unwrap();
        assert!(
            log.iter().any(|entry| entry.starts_with("PATCH /configs ")
                && entry.contains("\"sniffing\":false")
                && entry.contains("\"mode\":\"rule\"")),
            "{log:?}"
        );
        assert!(
            !log.iter().any(|entry| entry.starts_with("PUT /configs")),
            "{log:?}"
        );
    }

    #[tokio::test]
    async fn sniffer_transition_falls_back_to_the_payload_reload_for_model_changes() {
        // A value change (not enable-only) must NOT use the runtime gate.
        let (temp, profiles, overrides, models) = service();
        let requests: Arc<Mutex<Vec<String>>> = Arc::new(Mutex::new(Vec::new()));
        let captured = requests.clone();
        let server = crate::mihomo::mock_controller::MockServer::start(
            "s3cret",
            move |method, path, body| {
                captured
                    .lock()
                    .unwrap()
                    .push(format!("{method} {path} {body}"));
                match (method, path) {
                    ("GET", "/configs") => (200, json!({ "mode": "direct" }).to_string()),
                    ("PUT", "/configs") => (204, String::new()),
                    _ => (404, String::new()),
                }
            },
        );
        let kernel = running_kernel().await;
        let reloader = LiveConfigReloader::with_client(
            kernel.as_ref(),
            crate::mihomo::MihomoClient::new(server.port, "s3cret").unwrap(),
            runtime(),
            &profiles,
            &overrides,
            &models,
        );
        let _ = temp;
        let previous = json!({ "enabled": true, "overrideDestinations": false });
        let next = json!({ "enabled": true, "overrideDestinations": true });
        let applied = reloader
            .apply_sniffer_transition_if_running(&previous, &next)
            .await
            .unwrap();
        assert!(applied);
        let log = requests.lock().unwrap();
        assert!(
            log.iter().any(|entry| entry.starts_with("PUT /configs")),
            "{log:?}"
        );
        assert!(
            !log.iter().any(|entry| entry.starts_with("PATCH /configs")),
            "{log:?}"
        );
    }

    #[tokio::test]
    async fn apply_sections_defers_when_the_kernel_is_not_running() {
        let (_temp, profiles, overrides, models) = service();
        // The DISABLED supervisor never reports running — the change is
        // deferred and no HTTP call happens (port 1 has no listener).
        let kernel = crate::kernel_process::KernelSupervisor::create(
            crate::kernel_process::KernelDependencies {
                resolver: std::sync::Arc::new(crate::kernel_process::DisabledKernelBinaryResolver),
                config_store: std::sync::Arc::new(crate::kernel_process::TempKernelConfigStore),
                adapter: std::sync::Arc::new(crate::kernel_process::NodeKernelProcessAdapter),
                secret: crate::kernel_process::random_secret(),
                attach_watchdog: None,
            },
            crate::kernel_process::SupervisorOptions::default(),
        );
        let reloader = LiveConfigReloader::with_client(
            &kernel,
            crate::mihomo::MihomoClient::new(1, "").unwrap(),
            runtime(),
            &profiles,
            &overrides,
            &models,
        );
        assert!(reloader.apply_sections(&[]).await.is_err());
        assert!(!reloader.apply_sections(&["dns"]).await.unwrap());
        assert!(!reloader.reload_if_running().await.unwrap());
    }

    // -- full reload ------------------------------------------------------------

    #[tokio::test]
    async fn reload_puts_the_complete_document() {
        let (temp, profiles, overrides, models) = service();
        models.remember_mode("global").unwrap();
        let import = json!({ "name": "p", "document": "proxies:\n  - name: a\n    type: ss\n    server: s\n    port: 1\nrules:\n  - MATCH,A\n", "activate": true });
        profiles.import(&import).unwrap();
        let requests: Arc<Mutex<Vec<String>>> = Arc::new(Mutex::new(Vec::new()));
        let captured = requests.clone();
        let server = crate::mihomo::mock_controller::MockServer::start(
            "s3cret",
            move |method, path, body| {
                captured
                    .lock()
                    .unwrap()
                    .push(format!("{method} {path} {body}"));
                match (method, path) {
                    ("GET", "/configs") => (
                        200,
                        json!({ "mode": "global", "tun": { "enable": false } }).to_string(),
                    ),
                    ("PUT", "/configs") => (204, String::new()),
                    _ => (404, String::new()),
                }
            },
        );
        let kernel = running_kernel().await;
        let reloader = LiveConfigReloader::with_client(
            kernel.as_ref(),
            crate::mihomo::MihomoClient::new(server.port, "s3cret").unwrap(),
            runtime(),
            &profiles,
            &overrides,
            &models,
        );
        let _ = temp;
        assert!(reloader.reload_if_running().await.unwrap());
        let log = requests.lock().unwrap();
        let put = log
            .iter()
            .find(|entry| entry.starts_with("PUT /configs"))
            .unwrap();
        assert!(put.contains("name: a"), "{put}");
        assert!(put.contains("mode: global"), "{put}");
        assert!(put.contains("MATCH,A"), "{put}");
    }

    #[tokio::test]
    async fn reload_errors_propagate_for_the_coordinator_rollback() {
        let (_temp, profiles, overrides, models) = service();
        let server =
            crate::mihomo::mock_controller::MockServer::start("s3cret", |_method, _path, _body| {
                (500, "boom".to_string())
            });
        let kernel = running_kernel().await;
        let reloader = LiveConfigReloader::with_client(
            kernel.as_ref(),
            crate::mihomo::MihomoClient::new(server.port, "s3cret").unwrap(),
            runtime(),
            &profiles,
            &overrides,
            &models,
        );
        assert!(reloader.reload_if_running().await.is_err());
    }

    /// A controller that answers concurrently (like mihomo): PUT /configs
    /// hangs past the reload budget, GET /version answers when `alive`.
    fn slow_apply_controller(alive: bool, apply_ms: u64) -> u16 {
        use std::io::{BufRead, BufReader, Write};
        let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        let port = listener.local_addr().unwrap().port();
        std::thread::spawn(move || {
            for stream in listener.incoming() {
                let Ok(mut stream) = stream else { break };
                std::thread::spawn(move || {
                    let mut reader = BufReader::new(stream.try_clone().unwrap());
                    let mut request_line = String::new();
                    let _ = reader.read_line(&mut request_line);
                    let (status, body) = if request_line.starts_with("PUT /configs") {
                        std::thread::sleep(std::time::Duration::from_millis(apply_ms));
                        (204, String::new())
                    } else if request_line.starts_with("GET /configs") {
                        (200, json!({ "mode": "direct" }).to_string())
                    } else if request_line.starts_with("GET /version") && alive {
                        (
                            200,
                            json!({ "meta": true, "version": "v1.19.30" }).to_string(),
                        )
                    } else {
                        std::thread::sleep(std::time::Duration::from_secs(15));
                        (500, String::new())
                    };
                    let _ = stream.write_all(
                        format!(
                            "HTTP/1.1 {status} X\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
                            body.len()
                        )
                        .as_bytes(),
                    );
                });
            }
        });
        port
    }

    #[tokio::test]
    async fn a_slow_apply_on_a_live_core_is_awaited_not_failed() {
        let (_temp, profiles, overrides, models) = service();
        let port = slow_apply_controller(true, 800);
        let kernel = running_kernel().await;
        let reloader = LiveConfigReloader::with_client(
            kernel.as_ref(),
            crate::mihomo::MihomoClient::new(port as i64, "").unwrap(),
            runtime(),
            &profiles,
            &overrides,
            &models,
        )
        .with_reload_timeout(300);
        assert!(reloader.reload_if_running().await.unwrap());
    }

    #[tokio::test]
    async fn acknowledged_section_reload_wins_even_if_version_probe_stalls() {
        let (_temp, profiles, overrides, models) = service();
        let port = slow_apply_controller(false, 500);
        let kernel = running_kernel().await;
        let reloader = LiveConfigReloader::with_client(
            kernel.as_ref(),
            crate::mihomo::MihomoClient::new(port as i64, "").unwrap(),
            runtime(),
            &profiles,
            &overrides,
            &models,
        )
        .with_reload_timeout(100);
        *models.suspended_sniffer_signature.lock().unwrap() = Some("previous".into());
        assert!(reloader.apply_sections(&["sniffer"]).await.unwrap());
        assert!(models.suspended_sniffer_signature.lock().unwrap().is_none());
    }

    #[tokio::test]
    async fn a_reload_timeout_on_a_hung_controller_still_fails() {
        let (_temp, profiles, overrides, models) = service();
        let port = slow_apply_controller(false, 6000);
        let kernel = running_kernel().await;
        let reloader = LiveConfigReloader::with_client(
            kernel.as_ref(),
            crate::mihomo::MihomoClient::new(port as i64, "").unwrap(),
            runtime(),
            &profiles,
            &overrides,
            &models,
        )
        .with_reload_timeout(300);
        assert!(reloader.reload_if_running().await.is_err());
    }

    // -- external-IP resolve chain ----------------------------------------------

    #[tokio::test]
    async fn external_ip_requires_a_running_kernel() {
        let (_temp, _profiles, _overrides, models) = service();
        let kernel = crate::kernel_process::KernelSupervisor::create(
            crate::kernel_process::KernelDependencies {
                resolver: std::sync::Arc::new(crate::kernel_process::DisabledKernelBinaryResolver),
                config_store: std::sync::Arc::new(crate::kernel_process::TempKernelConfigStore),
                adapter: std::sync::Arc::new(crate::kernel_process::NodeKernelProcessAdapter),
                secret: crate::kernel_process::random_secret(),
                attach_watchdog: None,
            },
            crate::kernel_process::SupervisorOptions::default(),
        );
        assert_eq!(resolve_external_ip(&kernel, &models).await, Value::Null);
    }

    #[tokio::test]
    async fn external_ip_degrades_to_null_on_a_dead_controller() {
        let kernel = running_kernel().await;
        let (_temp, _profiles, _overrides, models) = service();
        assert_eq!(resolve_external_ip(&kernel, &models).await, Value::Null);
    }

    /// A supervisor driven to the running phase through the fake adapter
    /// harness (shared with the kernel_process lifecycle tests).
    async fn running_kernel() -> Arc<crate::kernel_process::KernelSupervisor> {
        let harness = crate::kernel_process::tests::create_harness();
        crate::kernel_process::tests::start_to_running(&harness).await;
        harness.supervisor
    }

    struct FailReplacement(std::sync::atomic::AtomicUsize);
    impl crate::kernel_process::KernelBinaryResolver for FailReplacement {
        fn resolve(
            &self,
        ) -> futures_util::future::BoxFuture<
            '_,
            Result<crate::kernel_process::KernelBinary, IpcError>,
        > {
            Box::pin(async move {
                if self.0.fetch_add(1, std::sync::atomic::Ordering::SeqCst) == 1 {
                    return Err(IpcError::internal("injected replacement failure"));
                }
                crate::kernel_process::FixtureKernelBinaryResolver::default()
                    .resolve()
                    .await
            })
        }
    }

    fn restart_fixture() -> crate::kernel::KernelServices {
        restart_fixture_with(Arc::new(FailReplacement(
            std::sync::atomic::AtomicUsize::new(0),
        )))
    }

    fn restart_fixture_with(
        resolver: Arc<dyn crate::kernel_process::KernelBinaryResolver>,
    ) -> crate::kernel::KernelServices {
        use crate::kernel_process::*;
        crate::kernel::KernelServices {
            supervisor: KernelSupervisor::create(
                KernelDependencies {
                    resolver,
                    config_store: Arc::new(TempKernelConfigStore),
                    adapter: Arc::new(NodeKernelProcessAdapter),
                    secret: random_secret(),
                    attach_watchdog: None,
                },
                SupervisorOptions {
                    readiness_pattern: Some("fixture-ready".into()),
                    ..SupervisorOptions::default()
                },
            ),
            manager: Arc::new(crate::kernel::KernelManagerService::new()),
            ready: None,
            privileged: None,
            tun: std::sync::OnceLock::new(),
        }
    }

    fn proxy_fixture() -> (
        crate::system_proxy::SystemProxyService,
        Arc<crate::system_proxy::FakeSystemProxyAdapter>,
    ) {
        use crate::system_proxy::*;
        let adapter = Arc::new(FakeSystemProxyAdapter::new());
        let proxy = SystemProxyService::new(
            adapter.clone(),
            static_probe(Target {
                host: "127.0.0.1".into(),
                port: 7890,
            }),
            Arc::new(InMemoryBackupStore::new()),
            Arc::new(InMemoryBypassStore::new()),
            "reload-test".into(),
        );
        (proxy, adapter)
    }

    #[tokio::test]
    async fn restart_fallback_never_stops_with_an_unrestored_proxy() {
        use crate::system_proxy::SystemProxyAdapter;
        let (_temp, profiles, overrides, models) = service();
        models
            .core
            .set(
                &json!({"controllerPort":1,"controllerSecret":"a".repeat(64)}),
                enhancements::coerce_core_settings,
            )
            .unwrap();
        let kernel = restart_fixture();
        kernel.start().await.unwrap();
        let (proxy, adapter) = proxy_fixture();
        proxy.enable().await.unwrap();
        adapter.fail_restore(true);
        assert!(
            reload_active_profile(&profiles, &overrides, &models, &kernel, &proxy)
                .await
                .is_err()
        );
        assert_eq!(kernel.get_status_value()["phase"], "running");
        adapter.fail_restore(false);
        assert!(
            reload_active_profile(&profiles, &overrides, &models, &kernel, &proxy)
                .await
                .is_err()
        );
        assert_ne!(kernel.get_status_value()["phase"], "running");
        assert_ne!(adapter.read().await.unwrap().proxy_enable.value, json!(1));
        kernel.stop().await.unwrap();
    }

    #[tokio::test]
    async fn failed_replacement_rolls_back_before_restarting_the_old_profile() {
        let (_temp, profiles, overrides, models) = service();
        models
            .core
            .set(
                &json!({"controllerPort":1,"controllerSecret":"a".repeat(64)}),
                enhancements::coerce_core_settings,
            )
            .unwrap();
        let kernel = restart_fixture();
        kernel.start().await.unwrap();
        let (proxy, _adapter) = proxy_fixture();
        proxy.enable().await.unwrap();
        let restored = Arc::new(std::sync::atomic::AtomicBool::new(false));
        let observed = restored.clone();
        let rollback: RollbackActiveFn = Arc::new(move || {
            observed.store(true, std::sync::atomic::Ordering::SeqCst);
            Box::pin(async { Ok(()) })
        });
        assert!(reload_active_profile_with_rollback(
            &profiles,
            &overrides,
            &models,
            &kernel,
            &proxy,
            Some(rollback)
        )
        .await
        .is_err());
        assert!(restored.load(std::sync::atomic::Ordering::SeqCst));
        assert_eq!(kernel.get_status_value()["phase"], "running");
        assert_eq!(proxy.get_status().phase, "enabled");
        proxy.disable().await.unwrap();
        kernel.stop().await.unwrap();
    }
    #[derive(Default)]
    struct CountingTun {
        enables: std::sync::atomic::AtomicUsize,
        restores: std::sync::atomic::AtomicUsize,
    }

    impl crate::tun::TunMutationAdapter for CountingTun {
        fn recovery_required(&self) -> crate::tun::BoxFut<'_, bool> {
            Box::pin(async { false })
        }
        fn enable(
            &self,
            _intent: &crate::tun::MihomoOwnedTunIntent,
        ) -> crate::tun::BoxFut<'_, Result<crate::tun::TunEnableResult, IpcError>> {
            self.enables
                .fetch_add(1, std::sync::atomic::Ordering::SeqCst);
            Box::pin(async { Ok(crate::tun::TunEnableResult::Active { readiness: None }) })
        }
        fn restore(
            &self,
        ) -> crate::tun::BoxFut<'_, Result<crate::tun::TunRestoreResult, IpcError>> {
            self.restores
                .fetch_add(1, std::sync::atomic::Ordering::SeqCst);
            Box::pin(async { Ok(crate::tun::TunRestoreResult::Restored) })
        }
    }

    #[tokio::test]
    async fn kernel_restart_takes_tun_down_and_brings_it_back() {
        use std::sync::atomic::Ordering;
        let kernel = restart_fixture_with(Arc::new(
            crate::kernel_process::FixtureKernelBinaryResolver::default(),
        ));
        kernel.start().await.unwrap();
        let adapter = Arc::new(CountingTun::default());
        let tun = Arc::new(crate::tun::TunCoordinator::new(adapter.clone(), true));
        assert!(kernel.tun.set(tun.clone()).is_ok());
        tun.enable(&json!({ "schemaVersion": 2, "device": "Mihomo", "stack": "mixed" }))
            .await
            .unwrap();
        let (proxy, _adapter) = proxy_fixture();
        restart_kernel_for_active_profile(&kernel, &proxy, None)
            .await
            .unwrap();
        assert_eq!(kernel.get_status_value()["phase"], "running");
        // Down before the stop, up again on the new core.
        assert_eq!(adapter.restores.load(Ordering::SeqCst), 1);
        assert_eq!(adapter.enables.load(Ordering::SeqCst), 2);
        assert_eq!(tun.get_status().phase, "active");
        kernel.stop().await.unwrap();
    }
}
