//! The tray controller — Rust port of `src/main/tray/tray-controller.ts`
//! (the state owner) with the `TrayView` seam the TS interface defines, so
//! the menu tree and action routing are unit-testable without a native tray.
//!
//! Structure: the controller owns NO renderer state and trusts nothing
//! optimistic ("Main-process tray state owner"). Every value that can change
//! outside the tray is re-pulled on refresh; a network probe runs inside a
//! bounded window and never blocks longer than that; actions run one at a
//! time (`busy` guard) and re-read authoritative state afterwards.
//!
//! Tauri platform notes (documented differences):
//! - Electron re-renders the menu the instant it opens (`onMenuOpen`). Tauri
//!   has no menu-open hook, so the controller refreshes on every status
//!   event, after every action, and on a bounded cadence instead — the menu
//!   the OS draws is the most recent snapshot.
//! - The native menu is re-created per render (muda menus are immutable once
//!   shown); the TS `setMenu(items)` contract maps onto that.
//!
//! The native view lives in `crate::tray_view` behind the seam.

use std::collections::HashMap;
use std::sync::Arc;

use futures_util::future::BoxFuture;
use serde_json::Value;
use tokio::sync::Mutex;

use crate::error::IpcError;
use crate::i18n::{t, tf};

// ---------------------------------------------------------------------------
// Menu tree (data) — the TS TrayMenuItem shape
// ---------------------------------------------------------------------------

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub(crate) enum MenuKind {
    Normal,
    Separator,
    Checkbox,
    Radio,
}

#[derive(Clone, Debug)]
pub(crate) struct TrayMenuItem {
    pub(crate) id: String,
    pub(crate) label: String,
    pub(crate) enabled: bool,
    pub(crate) checked: bool,
    pub(crate) kind: MenuKind,
    pub(crate) children: Vec<TrayMenuItem>,
}

impl TrayMenuItem {
    fn normal(id: &str, label: &str, enabled: bool) -> Self {
        Self {
            id: id.to_string(),
            label: label.to_string(),
            enabled,
            checked: false,
            kind: MenuKind::Normal,
            children: Vec::new(),
        }
    }

    fn separator() -> Self {
        Self {
            id: String::new(),
            label: String::new(),
            enabled: false,
            checked: false,
            kind: MenuKind::Separator,
            children: Vec::new(),
        }
    }

    fn stateful(id: &str, label: &str, enabled: bool, checked: bool, radio: bool) -> Self {
        Self {
            id: id.to_string(),
            label: label.to_string(),
            enabled,
            checked,
            kind: if radio {
                MenuKind::Radio
            } else {
                MenuKind::Checkbox
            },
            children: Vec::new(),
        }
    }

    fn submenu(id: &str, label: &str, enabled: bool, children: Vec<TrayMenuItem>) -> Self {
        Self {
            id: id.to_string(),
            label: label.to_string(),
            enabled,
            checked: false,
            kind: MenuKind::Normal,
            children,
        }
    }
}

/// The TS `TrayView` seam: the controller paints state; the native view draws it.
pub(crate) trait TrayView: Send + Sync {
    fn set_tooltip(&self, value: &str);
    fn set_menu(&self, items: Vec<TrayMenuItem>);
    /// Recompute the notification-area icon from the runtime accent + theme.
    fn set_runtime_appearance(&self, accent: &str, dark: bool);
}

// ---------------------------------------------------------------------------
// Labels + pure row helpers (the TS module-level helpers, byte-exact)
// ---------------------------------------------------------------------------

pub fn phase_label(phase: &str) -> &'static str {
    match phase {
        "starting" => t("tray.phase.starting"),
        "running" => t("tray.phase.running"),
        "stopping" => t("tray.phase.stopping"),
        "failed" => t("tray.phase.failed"),
        _ => t("tray.phase.stopped"),
    }
}

pub fn mode_label(mode: &str) -> &'static str {
    match mode {
        "global" => t("tray.mode.global"),
        "direct" => t("tray.mode.direct"),
        _ => t("tray.mode.rule"),
    }
}

const SELECTABLE_GROUP_TYPES: [&str; 3] = ["Selector", "URLTest", "Fallback"];

/// `proxy.fixed ?? proxy.now` — a fixed selection wins over the reported one.
pub fn selected_member(proxy: &Value) -> Option<String> {
    if let Some(fixed) = proxy["fixed"].as_str() {
        if !fixed.is_empty() {
            return Some(fixed.to_string());
        }
    }
    proxy["now"].as_str().map(str::to_string)
}

/// The TS `formatBytes` (B / KB / MB / GB, one decimal above a KiB).
pub fn format_bytes(bytes: u64) -> String {
    if bytes < 1024 {
        return format!("{bytes} B");
    }
    if bytes < 1024u64.pow(2) {
        return format!("{:.1} KB", bytes as f64 / 1024.0);
    }
    if bytes < 1024u64.pow(3) {
        return format!("{:.1} MB", bytes as f64 / 1024f64.powi(2));
    }
    format!("{:.1} GB", bytes as f64 / 1024f64.powi(3))
}

/// Top-12 processes by total transfer over the live connections
/// (`metadata.process?.trim() || '未知进程'`).
pub fn process_rows(connections: &Value) -> Vec<(String, u64)> {
    let mut totals: HashMap<String, u64> = HashMap::new();
    if let Some(items) = connections["connections"].as_array() {
        for connection in items {
            let upload = connection["upload"].as_u64().unwrap_or(0);
            let download = connection["download"].as_u64().unwrap_or(0);
            let name = connection["metadata"]["process"]
                .as_str()
                .map(str::trim)
                .filter(|name| !name.is_empty())
                .unwrap_or(t("tray.unknownProcess"))
                .to_string();
            *totals.entry(name).or_insert(0) += upload + download;
        }
    }
    let mut rows: Vec<(String, u64)> = totals.into_iter().collect();
    rows.sort_by(|a, b| b.1.cmp(&a.1).then(a.0.cmp(&b.0)));
    rows.truncate(12);
    rows
}

fn client_for(
    models: &crate::enhancements::ModelStores,
) -> Result<crate::mihomo::MihomoClient, IpcError> {
    let core = crate::enhancements::coerce_core_settings(&models.core.get());
    crate::mihomo::MihomoClient::new(
        core["controllerPort"].as_i64().unwrap_or(9090),
        core["controllerSecret"].as_str().unwrap_or_default(),
    )
}

// ---------------------------------------------------------------------------
// Controller
// ---------------------------------------------------------------------------

/// The exact dependency set the TS controller receives (options object).
/// Queue parity: every action the TS runs through a queued gateway takes the
/// dispatcher-level gate here (the kernel/TUN/profile/selection arms share
/// that boundary), and the raw service calls happen inside it.
pub struct TrayDeps {
    pub product_name: String,
    pub kernel: Arc<crate::kernel::KernelServices>,
    pub system_proxy: Arc<crate::system_proxy::SystemProxyService>,
    pub tun: Arc<crate::tun::TunCoordinator>,
    pub profiles: Arc<crate::profile_service::ProfilesService>,
    pub models: Arc<crate::enhancements::ModelStores>,
    pub mihomo: Arc<crate::mihomo::MihomoServices>,
    /// Order from the exact enhanced document materialized for mihomo.
    pub resolve_group_order: Box<dyn Fn() -> Vec<String> + Send + Sync>,
    /// Controller-patch reload used by the tray's 重新载入当前配置 entry.
    pub reload_config: Box<dyn Fn() -> BoxFuture<'static, Result<(), IpcError>> + Send + Sync>,
    /// The ordered-restart fallback (`reloadProfile` + selection replay).
    pub restart_kernel: Box<dyn Fn() -> BoxFuture<'static, Result<(), IpcError>> + Send + Sync>,
    /// The `profiles:*` ipc arms (activate / update-from-source), reused
    /// verbatim so the tray cannot drift from the renderer's gateway
    /// semantics (gates + rollback live in ONE place).
    pub profiles_arm: SelectProxyCallback,
    /// The `tun:enable`/`tun:disable` ipc arms, reused verbatim so the tray
    /// cannot drift from the renderer's gateway semantics.
    pub tun_desired: Box<dyn Fn(bool) -> BoxFuture<'static, Result<Value, IpcError>> + Send + Sync>,
    pub on_check_update: Box<dyn Fn() + Send + Sync>,
    /// Rewrite/MITM modules as `(id, name, enabled)` (the 模块 submenu).
    pub list_modules: Box<dyn Fn() -> Vec<TrayModule> + Send + Sync>,
    /// Sections the user hid in 通用 · 托盘菜单 (`settings::TRAY_SECTIONS` ids).
    pub hidden_sections: Box<dyn Fn() -> Vec<String> + Send + Sync>,
    /// `mitm:set-module-enabled` through the same arm the 重写 page uses (it
    /// hot-reloads a running kernel when the injected config changes).
    pub set_module_enabled: SetModuleCallback,
    /// Called after the tray switched the outbound mode, so open windows can follow.
    pub on_mode_changed: Box<dyn Fn(&str) + Send + Sync>,
    pub show_window: Box<dyn Fn() + Send + Sync>,
    /// Start the ordered quit. Resolves `true` while the app is still on its
    /// way out, `false` when the quit was cancelled (owned proxy could not
    /// be restored) and the tray must return to its normal menu.
    pub quit: Box<dyn Fn() -> BoxFuture<'static, bool> + Send + Sync>,
    /// 强制退出: skip the ordered flow that is still in flight.
    pub force_quit: Box<dyn Fn() + Send + Sync>,
    pub open_directory: OpenDirectoryCallback,
    pub copy_text: Box<dyn Fn(&str) + Send + Sync>,
    pub on_error: Box<dyn Fn(&str) + Send + Sync>,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct TrayModule {
    pub id: String,
    pub name: String,
    pub enabled: bool,
}

#[derive(Default)]
pub(crate) struct TrayState {
    status_phase: String,
    system_proxy_phase: String,
    system_proxy_supported: bool,
    tun_phase: String,
    tun_supported: bool,
    mode: String,
    mixed_port: Option<u64>,
    proxies: Value,
    group_order: Vec<String>,
    profiles: Vec<Value>,
    connections: Value,
    modules: Vec<TrayModule>,
    /// Sections the user switched off (`settings::TRAY_SECTIONS` ids).
    hidden_sections: Vec<String>,
    network_latency_ms: Option<u64>,
    active_profile_stamp: String,
    busy: bool,
    disposed: bool,
    /// A quit is running: the menu collapses to its progress + 强制退出.
    quitting: bool,
    /// The last quit was cancelled (owned system proxy not restored): say so
    /// next to 退出 and offer 强制退出, instead of a silent no-op.
    quit_blocked: bool,
}

pub struct TrayController {
    deps: TrayDeps,
    view: Arc<dyn TrayView>,
    state: Mutex<TrayState>,
}

impl TrayController {
    pub fn new(deps: TrayDeps, view: Arc<dyn TrayView>) -> Self {
        Self {
            deps,
            view,
            state: Mutex::new(TrayState {
                status_phase: "stopped".to_string(),
                system_proxy_phase: "unsupported".to_string(),
                tun_phase: "unsupported".to_string(),
                mode: "rule".to_string(),
                ..TrayState::default()
            }),
        }
    }

    /// Pull every value that can also change outside the tray. Best-effort at
    /// every step: a failing source keeps the previous snapshot (the TS
    /// `.catch(() => this.…)` guards).
    pub async fn refresh(&self) {
        let kernel = self.deps.kernel.get_status_value();
        let system_proxy = self.deps.system_proxy.get_status();
        let tun = self.deps.tun.get_status_value();
        let profiles: Vec<Value> = self
            .deps
            .profiles
            .list()
            .ok()
            .and_then(|profiles| profiles.as_array().cloned())
            .unwrap_or_default();
        let group_order = (self.deps.resolve_group_order)();
        let modules = (self.deps.list_modules)();
        let hidden_sections = (self.deps.hidden_sections)();

        let mut config = None;
        let mut proxies = None;
        let mut connections = None;
        if kernel["phase"].as_str() == Some("running") {
            let Ok(client) = client_for(&self.deps.models) else {
                let mut state = self.state.lock().await;
                state.hidden_sections = hidden_sections;
                self.render_locked(&mut state);
                return;
            };
            // The three controller reads are independent (the TS Promise.all).
            let (config_result, proxies_result, connections_result) = tokio::join!(
                client.get_config(),
                client.get_proxies(),
                client.get_connections()
            );
            config = config_result.ok();
            proxies = proxies_result.ok();
            connections = connections_result.ok();
        }

        let mut state = self.state.lock().await;
        state.status_phase = kernel["phase"].as_str().unwrap_or("stopped").to_string();
        state.system_proxy_phase = system_proxy.phase.clone();
        state.system_proxy_supported = system_proxy.supported;
        state.tun_phase = tun["phase"].as_str().unwrap_or("unsupported").to_string();
        state.tun_supported = tun["supported"].as_bool().unwrap_or(false);
        state.profiles = profiles;
        state.modules = modules;
        state.hidden_sections = hidden_sections;
        state.group_order = group_order;

        let active = state
            .profiles
            .iter()
            .find(|profile| profile["active"].as_bool() == Some(true))
            .cloned();
        // The TS stamp is `id:updatedAt` (any revision re-arms the icon
        // sources); this build's metas carry the same updatedAt.
        let active_stamp = active
            .as_ref()
            .map(|profile| {
                format!(
                    "{}:{}",
                    profile["id"].as_str().unwrap_or(""),
                    profile["updatedAt"].as_u64().unwrap_or(0)
                )
            })
            .unwrap_or_default();
        if active_stamp != state.active_profile_stamp {
            state.active_profile_stamp = active_stamp;
        }

        if state.status_phase == "running" {
            if let Some(config) = &config {
                state.mode = config["mode"].as_str().unwrap_or("rule").to_string();
                state.mixed_port = config["mixed-port"].as_u64().or(config["port"].as_u64());
            }
            if let Some(proxies) = &proxies {
                state.proxies = proxies["proxies"].clone();
            }
            if let Some(connections) = &connections {
                state.connections = connections.clone();
            }
        } else {
            state.proxies = Value::Null;
            state.connections = Value::Null;
            state.network_latency_ms = None;
            state.mixed_port = None;
        }
        self.render_locked(&mut state);
    }

    /// The TS `refreshLatency`: a network probe may take seconds, so it never
    /// holds the menu refresh open; the row re-renders when the sample lands.
    pub async fn refresh_latency(&self) {
        if self.state.lock().await.status_phase != "running" {
            return;
        }
        let Ok(client) = client_for(&self.deps.models) else {
            return;
        };
        let sample = tokio::time::timeout(
            std::time::Duration::from_secs(10),
            crate::internet_latency::sample(&client, None),
        )
        .await
        .ok();
        let mut state = self.state.lock().await;
        if state.disposed || state.status_phase != "running" {
            return;
        }
        state.network_latency_ms = sample.and_then(|sample| sample.proxy_ms.or(sample.gateway_ms));
        self.render_locked(&mut state);
    }

    pub async fn on_kernel_status(&self, status: &Value) {
        let mut state = self.state.lock().await;
        state.status_phase = status["phase"].as_str().unwrap_or("stopped").to_string();
        self.render_locked(&mut state);
    }

    pub async fn on_system_proxy_status(&self, status: &Value) {
        let mut state = self.state.lock().await;
        state.system_proxy_phase = status["phase"]
            .as_str()
            .unwrap_or("unsupported")
            .to_string();
        state.system_proxy_supported = status["supported"].as_bool().unwrap_or(false);
        self.render_locked(&mut state);
    }

    pub async fn on_tun_status(&self, status: &Value) {
        let mut state = self.state.lock().await;
        state.tun_phase = status["phase"]
            .as_str()
            .unwrap_or("unsupported")
            .to_string();
        state.tun_supported = status["supported"].as_bool().unwrap_or(false);
        self.render_locked(&mut state);
    }

    /// Dispatch a menu id to its action, then re-read authoritative state.
    pub async fn handle_menu(&self, id: &str) {
        match id {
            "show" => (self.deps.show_window)(),
            "check-update" => (self.deps.on_check_update)(),
            // Never behind the busy guard or a kernel round-trip: quitting
            // must work exactly when everything else is stuck.
            "quit" => self.quit().await,
            "force-quit" => (self.deps.force_quit)(),
            _ => {
                if let Some(mode) = id.strip_prefix("outbound-mode:") {
                    let mode = mode.to_string();
                    self.act(move |this| Box::pin(async move { this.patch_mode(&mode).await }))
                        .await;
                } else if let Some(rest) = id.strip_prefix("group:") {
                    if let Some((group, member)) = rest.split_once('\u{0}') {
                        let group = group.to_string();
                        let member = member.to_string();
                        self.act(move |this| {
                            Box::pin(async move { this.select_proxy(&group, &member).await })
                        })
                        .await;
                    }
                } else if id == "system-proxy" {
                    self.act(|this| Box::pin(async move { this.toggle_system_proxy().await }))
                        .await;
                } else if id == "tun" {
                    self.act(|this| Box::pin(async move { this.toggle_tun().await }))
                        .await;
                } else if id == "copy-terminal-proxy" {
                    self.copy_proxy().await;
                } else if id == "reload-config" {
                    self.act(|this| Box::pin(async move { this.run_reload_config().await }))
                        .await;
                } else if id == "restart-kernel" {
                    self.act(|this| Box::pin(async move { this.run_restart_kernel().await }))
                        .await;
                } else if let Some(profile_id) = id.strip_prefix("profile:") {
                    let profile_id = profile_id.to_string();
                    self.act(move |this| {
                        Box::pin(async move { this.activate_profile(&profile_id).await })
                    })
                    .await;
                } else if let Some(profile_id) = id.strip_prefix("update-profile:") {
                    let profile_id = profile_id.to_string();
                    self.act(move |this| {
                        Box::pin(async move { this.update_profile(&profile_id).await })
                    })
                    .await;
                } else if id == "update-all-profiles" {
                    self.act(|this| Box::pin(async move { this.update_all_profiles().await }))
                        .await;
                } else if let Some(module_id) = id.strip_prefix("module:") {
                    let module_id = module_id.to_string();
                    self.act(move |this| {
                        Box::pin(async move { this.toggle_module(&module_id).await })
                    })
                    .await;
                } else if let Some(directory) = id.strip_prefix("open-directory:") {
                    if let Err(error) = (self.deps.open_directory)(directory) {
                        (self.deps.on_error)(&error);
                    }
                }
            }
        }
    }

    // -- actions ------------------------------------------------------------

    async fn quit(&self) {
        {
            let mut state = self.state.lock().await;
            if state.quitting {
                return;
            }
            state.quitting = true;
            state.quit_blocked = false;
            self.render_locked(&mut state);
        }
        let still_quitting = (self.deps.quit)().await;
        if !still_quitting {
            let mut state = self.state.lock().await;
            state.quitting = false;
            state.quit_blocked = true;
            self.render_locked(&mut state);
        }
    }

    /// The TS `act()`: busy-guarded, then action + authoritative refresh.
    async fn act<F>(&self, action: F)
    where
        F: FnOnce(&TrayController) -> BoxFuture<'_, ()>,
    {
        if !self.begin_act().await {
            return;
        }
        action(self).await;
        self.refresh().await;
        let mut state = self.state.lock().await;
        state.busy = false;
        self.render_locked(&mut state);
    }

    async fn begin_act(&self) -> bool {
        let mut state = self.state.lock().await;
        if state.busy || state.disposed {
            return false;
        }
        state.busy = true;
        self.render_locked(&mut state);
        true
    }

    async fn patch_mode(&self, mode: &str) {
        // The tray mode patch is the same direct controller PATCH the renderer
        // uses (no queue in the TS gateway chain either).
        if let Ok(client) = client_for(&self.deps.models) {
            if client
                .patch_config(&serde_json::json!({ "mode": mode }))
                .await
                .is_ok()
            {
                // Every connection was routed under the old mode.
                let _ = client.close_all_connections().await;
                (self.deps.on_mode_changed)(mode);
            }
        }
    }

    async fn select_proxy(&self, group: &str, member: &str) {
        // Read attribution under the same gate as profile activation and PUT.
        let Ok(_gate) = crate::lifecycle::runtime_update_guard().await else {
            return;
        };
        let profile_id = match self.deps.profiles.get_active() {
            Ok(active) => active["meta"]["id"].as_str().map(str::to_owned),
            Err(_) => {
                crate::diag!("[tray] proxy selection skipped: unable to read active profile");
                return;
            }
        };
        if let Ok(client) = client_for(&self.deps.models) {
            let _ = self
                .deps
                .mihomo
                .select_proxy_with(&client, profile_id, group, member, true)
                .await;
        }
    }

    async fn toggle_system_proxy(&self) {
        let Ok(_gate) = crate::lifecycle::runtime_update_guard().await else {
            return;
        };
        let (enabled, kernel_running, tun_active) = {
            let state = self.state.lock().await;
            (
                state.system_proxy_phase == "enabled",
                state.status_phase == "running",
                state.tun_phase == "active",
            )
        };
        if enabled {
            let _ = self.deps.system_proxy.disable().await;
        } else {
            // The TS tray starts the (queued) kernel before enabling the proxy.
            if !kernel_running && !tun_active {
                let _ = self.deps.kernel.start().await;
            }
            let _ = self.deps.system_proxy.enable().await;
        }
    }

    async fn toggle_tun(&self) {
        let active = {
            let state = self.state.lock().await;
            state.tun_phase == "active"
        };
        if active {
            // The TS tray disable path is `queuedTun.disable()` =
            // `controller.disableTun()`; the exact disable semantics live in
            // the ipc dispatcher's `tun:disable` arm (gate + tunDesired=false
            // + coordinator disable), so the tray reuses the same gateway.
            let _ = (self.deps.tun_desired)(false).await;
        } else {
            // The `tun:enable` arm semantics: kernel start gate, tunDesired
            // persistence, then the coordinator enable with the exact intent.
            let _ = (self.deps.tun_desired)(true).await;
        }
    }

    async fn copy_proxy(&self) {
        let (running, mixed_port) = {
            let state = self.state.lock().await;
            (state.status_phase == "running", state.mixed_port)
        };
        if running {
            if let Some(port) = mixed_port.filter(|port| *port > 0) {
                let endpoint = format!("127.0.0.1:{port}");
                (self.deps.copy_text)(&format!(
                    "$env:HTTP_PROXY=\"http://{endpoint}\"\n$env:HTTPS_PROXY=$env:HTTP_PROXY\n$env:ALL_PROXY=\"socks5://{endpoint}\""
                ));
            }
        }
    }

    async fn run_reload_config(&self) {
        if let Err(error) = (self.deps.reload_config)().await {
            (self.deps.on_error)(&error.extract_message());
        }
    }

    async fn run_restart_kernel(&self) {
        if let Err(error) = (self.deps.restart_kernel)().await {
            (self.deps.on_error)(&error.extract_message());
        }
    }

    async fn activate_profile(&self, id: &str) {
        if let Err(error) = (self.deps.profiles_arm)("profiles:activate", id).await {
            (self.deps.on_error)(&error.extract_message());
        }
    }

    async fn update_profile(&self, id: &str) {
        if let Err(error) = (self.deps.profiles_arm)("profiles:update-from-source", id).await {
            (self.deps.on_error)(&error.extract_message());
        }
    }

    async fn toggle_module(&self, id: &str) {
        // Re-read the authoritative list: the menu may be a stale snapshot.
        let Some(module) = (self.deps.list_modules)()
            .into_iter()
            .find(|module| module.id == id)
        else {
            return;
        };
        if let Err(error) = (self.deps.set_module_enabled)(id, !module.enabled).await {
            (self.deps.on_error)(&error.extract_message());
        }
    }

    async fn update_all_profiles(&self) {
        // Promise.allSettled parity: run every URL update, surface one failure.
        let url_ids: Vec<String> = {
            let state = self.state.lock().await;
            state
                .profiles
                .iter()
                .filter(|profile| profile["source"]["type"].as_str() == Some("url"))
                .filter_map(|profile| profile["id"].as_str().map(str::to_string))
                .collect()
        };
        let mut results = Vec::new();
        for id in &url_ids {
            results.push((self.deps.profiles_arm)("profiles:update-from-source", id).await);
        }
        if let Some(Err(error)) = results.into_iter().find(|result| result.is_err()) {
            (self.deps.on_error)(&error.extract_message());
        }
    }

    // Compose the menu tree (the TS `render()`), then hand it to the view.
    pub(crate) fn render_locked(&self, state: &mut TrayState) {
        if state.disposed {
            return;
        }
        self.view
            .set_tooltip(&tooltip_text(&self.deps.product_name, &state.status_phase));
        self.view
            .set_menu(render_menu(&self.deps.product_name, state));
    }
}

fn mode_menu(state: &TrayState, transition: bool) -> TrayMenuItem {
    TrayMenuItem::submenu(
        "outbound-mode",
        &tf("tray.outboundMode", &[mode_label(&state.mode)]),
        state.status_phase == "running" && !transition,
        ["rule", "global", "direct"]
            .iter()
            .map(|mode| {
                TrayMenuItem::stateful(
                    &format!("outbound-mode:{mode}"),
                    mode_label(mode),
                    !transition,
                    state.mode == *mode,
                    true,
                )
            })
            .collect(),
    )
}

fn selectable_groups(state: &TrayState) -> Vec<(String, Value)> {
    let mut order: HashMap<String, usize> = HashMap::new();
    for (index, name) in state.group_order.iter().enumerate() {
        order.insert(name.clone(), index);
    }
    let mut groups: Vec<(String, Value)> = state
        .proxies
        .as_object()
        .map(|map| {
            map.iter()
                .filter(|(_, proxy)| {
                    // `hidden: true` helper groups stay out of the menu, as on the policy page.
                    SELECTABLE_GROUP_TYPES.contains(&proxy["type"].as_str().unwrap_or_default())
                        && proxy["hidden"].as_bool() != Some(true)
                        && proxy["all"]
                            .as_array()
                            .map(|all| !all.is_empty())
                            .unwrap_or(false)
                })
                .map(|(name, proxy)| (name.clone(), proxy.clone()))
                .collect()
        })
        .unwrap_or_default();
    groups.sort_by_key(|(name, _)| order.get(name).copied().unwrap_or(usize::MAX));
    groups
}

fn group_menus(state: &TrayState, transition: bool) -> Vec<TrayMenuItem> {
    selectable_groups(state)
        .into_iter()
        .map(|(group, proxy)| {
            let selected = selected_member(&proxy);
            let label = selected
                .as_ref()
                .map(|member| format!("{group} · {member}"))
                .unwrap_or_else(|| group.clone());
            let children = proxy["all"]
                .as_array()
                .map(|all| {
                    all.iter()
                        .filter_map(|member| member.as_str())
                        .map(|member| {
                            TrayMenuItem::stateful(
                                &format!("group:{group}\u{0}{member}"),
                                member,
                                !transition,
                                selected.as_deref() == Some(member),
                                true,
                            )
                        })
                        .collect()
                })
                .unwrap_or_default();
            TrayMenuItem::submenu(&format!("group:{group}"), &label, !transition, children)
        })
        .collect()
}

fn process_menu(state: &TrayState) -> TrayMenuItem {
    let rows = process_rows(&state.connections);
    let count = state.connections["connections"]
        .as_array()
        .map(|items| items.len())
        .unwrap_or(0);
    let children = rows
        .iter()
        .enumerate()
        .map(|(index, (name, bytes))| {
            TrayMenuItem::normal(
                &format!("process:{index}"),
                &format!("{name} · {}", format_bytes(*bytes)),
                false,
            )
        })
        .collect();
    TrayMenuItem::submenu(
        "processes",
        &tf("tray.processes", &[&count.to_string()]),
        !rows.is_empty(),
        children,
    )
}

fn configuration_menu(state: &TrayState, transition: bool) -> TrayMenuItem {
    let active = state
        .profiles
        .iter()
        .find(|profile| profile["active"].as_bool() == Some(true));
    let active_is_url =
        active.and_then(|profile| profile["source"]["type"].as_str()) == Some("url");
    let url_ids: Vec<String> = state
        .profiles
        .iter()
        .filter(|profile| profile["source"]["type"].as_str() == Some("url"))
        .filter_map(|profile| profile["id"].as_str().map(str::to_string))
        .collect();
    let mut children = vec![
        TrayMenuItem::normal(
            "reload-config",
            t("tray.reloadConfig"),
            active.is_some() && state.status_phase == "running" && !transition,
        ),
        TrayMenuItem::normal(
            if state.status_phase == "running" {
                "restart-kernel"
            } else {
                "start-kernel"
            },
            if state.status_phase == "running" {
                t("tray.restartKernel")
            } else {
                t("tray.startKernel")
            },
            !transition,
        ),
    ];
    if !state.profiles.is_empty() {
        children.push(TrayMenuItem::separator());
        children.extend(state.profiles.iter().map(|profile| {
            TrayMenuItem::stateful(
                &format!("profile:{}", profile["id"].as_str().unwrap_or("")),
                profile["name"].as_str().unwrap_or(""),
                !transition,
                profile["active"].as_bool() == Some(true),
                true,
            )
        }));
    }
    if !url_ids.is_empty() {
        children.push(TrayMenuItem::separator());
        if let Some(active) = active {
            let id = active["id"].as_str().unwrap_or("");
            children.push(TrayMenuItem::normal(
                &format!("update-profile:{id}"),
                t("tray.updateCurrent"),
                active_is_url && !transition,
            ));
        }
        children.push(TrayMenuItem::normal(
            "update-all-profiles",
            t("tray.updateAll"),
            !url_ids.is_empty() && !transition,
        ));
    }
    TrayMenuItem::submenu("configuration", t("tray.configuration"), true, children)
}

/// 模块: every rewrite/MITM module as a toggle (Surge's Modules menu).
fn module_menu(state: &TrayState) -> TrayMenuItem {
    let enabled = state.modules.iter().filter(|module| module.enabled).count();
    let label = if state.modules.is_empty() {
        t("tray.modules").to_string()
    } else {
        tf(
            "tray.modulesEnabled",
            &[&enabled.to_string(), &state.modules.len().to_string()],
        )
    };
    let children = state
        .modules
        .iter()
        .map(|module| {
            TrayMenuItem::stateful(
                &format!("module:{}", module.id),
                &module.name,
                !state.busy,
                module.enabled,
                false,
            )
        })
        .collect();
    TrayMenuItem::submenu("modules", &label, !state.modules.is_empty(), children)
}

fn directory_menu() -> TrayMenuItem {
    TrayMenuItem::submenu(
        "open-directory",
        t("tray.openDirectory"),
        true,
        vec![
            TrayMenuItem::normal("open-directory:application", t("tray.dirApplication"), true),
            TrayMenuItem::normal("open-directory:working", t("tray.dirWorking"), true),
            TrayMenuItem::normal("open-directory:kernel", t("tray.dirKernel"), true),
            TrayMenuItem::normal("open-directory:logs", t("tray.dirLogs"), true),
        ],
    )
}

// Compose the menu tree (the TS `render()`), then hand it to the view.
// Callers hold the state lock (internal + test seams only).

/// The tooltip line (`{product} · {phase label}`).
pub(crate) fn tooltip_text(product: &str, phase: &str) -> String {
    format!("{product} · {}", phase_label(phase))
}

/// The pure menu tree — everything the TS `render()` composes, independent of
/// any service, so the whole tree is unit-testable on state alone.
pub(crate) fn render_menu(product: &str, state: &TrayState) -> Vec<TrayMenuItem> {
    if state.quitting {
        return vec![
            TrayMenuItem::normal("quitting", &tf("tray.quitting", &[product]), false),
            TrayMenuItem::separator(),
            TrayMenuItem::normal("force-quit", t("tray.forceQuit"), true),
        ];
    }
    let phase = state.status_phase.clone();
    let transition = phase == "starting" || phase == "stopping" || state.busy;
    let system_proxy_busy =
        state.system_proxy_phase == "enabling" || state.system_proxy_phase == "restoring";
    let tun_busy = state.tun_phase == "starting" || state.tun_phase == "restoring";
    let shown = |section: &str| !state.hidden_sections.iter().any(|hidden| hidden == section);
    // The two switches sit above the mode and policy groups: with many
    // groups they would otherwise be a long scroll away.
    let mut menu = vec![
        TrayMenuItem::normal("show", t("tray.show"), true),
        TrayMenuItem::separator(),
        TrayMenuItem::stateful(
            "system-proxy",
            t("tray.systemProxy"),
            state.system_proxy_supported && !system_proxy_busy && !transition,
            state.system_proxy_phase == "enabled",
            false,
        ),
        TrayMenuItem::stateful(
            "tun",
            t("tray.tun"),
            state.tun_supported && !tun_busy && !transition,
            state.tun_phase == "active",
            false,
        ),
    ];
    if shown("copy-terminal-proxy") {
        menu.push(TrayMenuItem::normal(
            "copy-terminal-proxy",
            t("tray.copyTerminalProxy"),
            state.status_phase == "running" && state.mixed_port.is_some(),
        ));
    }
    menu.push(TrayMenuItem::separator());
    if shown("outbound-mode") {
        menu.push(mode_menu(state, transition));
    }
    if shown("groups") {
        menu.extend(group_menus(state, transition));
    }
    menu.push(TrayMenuItem::separator());
    if shown("network-quality") {
        menu.push(TrayMenuItem::normal(
            "network-quality",
            &tf(
                "tray.networkQuality",
                &[&match state.network_latency_ms {
                    Some(ms) => format!("{ms} ms"),
                    None => "—".to_string(),
                }],
            ),
            false,
        ));
    }
    if shown("processes") {
        menu.push(process_menu(state));
    }
    menu.push(TrayMenuItem::separator());
    if shown("configuration") {
        menu.push(configuration_menu(state, transition));
    }
    if shown("modules") {
        menu.push(module_menu(state));
    }
    if shown("open-directory") {
        menu.push(directory_menu());
    }
    if shown("check-update") {
        menu.push(TrayMenuItem::normal(
            "check-update",
            t("tray.checkUpdate"),
            true,
        ));
    }
    menu.push(TrayMenuItem::separator());
    if state.quit_blocked {
        menu.push(TrayMenuItem::normal(
            "quit-blocked",
            t("tray.quitBlocked"),
            false,
        ));
        menu.push(TrayMenuItem::normal(
            "force-quit",
            t("tray.forceQuit"),
            true,
        ));
    }
    menu.push(TrayMenuItem::normal(
        "quit",
        &tf("tray.quit", &[product]),
        true,
    ));
    collapse_separators(menu)
}

/// A hidden section can leave two separators next to each other; keep one.
fn collapse_separators(items: Vec<TrayMenuItem>) -> Vec<TrayMenuItem> {
    let mut out: Vec<TrayMenuItem> = Vec::with_capacity(items.len());
    for item in items {
        let separator = item.kind == MenuKind::Separator;
        if separator
            && out
                .last()
                .is_none_or(|last| last.kind == MenuKind::Separator)
        {
            continue;
        }
        out.push(item);
    }
    if out
        .last()
        .is_some_and(|last| last.kind == MenuKind::Separator)
    {
        out.pop();
    }
    out
}

// ---------------------------------------------------------------------------
// Composition-root wiring (the tray-adapter.ts construction block)
// ---------------------------------------------------------------------------

use tauri::Manager;

/// The runtime accent contract (shared/runtime-accent.ts): TUN wins while it
/// owns the network path; a verified system proxy wins otherwise.
pub(crate) fn resolve_runtime_accent(system_proxy_phase: &str, tun_phase: &str) -> &'static str {
    if tun_phase == "active" {
        "tun"
    } else if system_proxy_phase == "enabled" {
        "proxy"
    } else {
        "idle"
    }
}

fn reveal_window(app: &tauri::AppHandle) {
    #[cfg(feature = "winui")]
    crate::lifecycle::reveal_main_window(app);
    #[cfg(not(feature = "winui"))]
    if let Some(window) = app.get_webview_window("main") {
        let _ = window.unminimize();
        let _ = window.show();
        let _ = window.set_focus();
    }
}

/// The tray icon root, mirroring the TS adapter: dev uses the checkout's
/// `resources/tray`, a packaged build uses the bundled resource directory
/// (`bundle.resources` ships `resources/tray/*.png`).
fn tray_icon_root(app: &tauri::AppHandle) -> std::path::PathBuf {
    if cfg!(debug_assertions) {
        std::env::current_dir()
            .map(|dir| dir.join("resources").join("tray"))
            .unwrap_or_else(|_| std::path::PathBuf::from("resources/tray"))
    } else {
        app.path()
            .resource_dir()
            .unwrap_or_default()
            .join("resources")
            .join("tray")
    }
}

/// Open one of the named app folders (application / working / kernel / logs)
/// in the system file manager. Shared by the tray's 打开目录 submenu and the
/// `app:open-directory` IPC behind 更多 › 通用.
pub(crate) fn open_named_directory(directory: &str) -> Result<(), String> {
    let target = match directory {
        "application" => {
            return std::env::current_exe()
                .ok()
                .and_then(|exe| exe.parent().map(|dir| dir.to_path_buf()))
                .ok_or_else(|| "unable to resolve the application directory".to_string())
                .and_then(|dir| open_file_manager(&dir));
        }
        "working" => match crate::paths::AppPaths::probe().app_data_root {
            Some(root) => root,
            None => return Err("no working directory in dev".to_string()),
        },
        "kernel" => match crate::paths::AppPaths::probe().kernel_root() {
            Some(root) => root,
            None => return Err("no kernel directory in dev".to_string()),
        },
        "logs" => match crate::paths::AppPaths::probe().app_data_root {
            Some(root) => root.join("logs"),
            None => return Err("no log directory in dev".to_string()),
        },
        _ => return Err(format!("unknown directory: {directory}")),
    };
    open_file_manager(&target)
}

pub(crate) fn open_file_manager(target: &std::path::Path) -> Result<(), String> {
    std::fs::create_dir_all(target).map_err(|error| error.to_string())?;
    #[cfg(target_os = "windows")]
    let program = "explorer";
    #[cfg(target_os = "macos")]
    let program = "open";
    #[cfg(all(unix, not(target_os = "macos")))]
    let program = "xdg-open";
    std::process::Command::new(program)
        .arg(target)
        .spawn()
        .map_err(|error| error.to_string())
        .map(|_| ())
}

/// Background cadence for the tray snapshot + icon (the hover refresh does
/// the user-facing work).
const TRAY_CADENCE_SECS: u64 = 15;
/// Hover refreshes closer together than this reuse the last snapshot.
const TRAY_HOVER_THROTTLE_MS: u128 = 1_500;

/// Single-flight, throttled refresh (the TS `refreshPromise` reuse), with
/// the latency probe in the background (the TS `latencyPromise`).
struct TrayRefresher {
    controller: Arc<TrayController>,
    refreshing: std::sync::atomic::AtomicBool,
    sampling: std::sync::atomic::AtomicBool,
    last: std::sync::Mutex<Option<std::time::Instant>>,
}

impl TrayRefresher {
    fn new(controller: Arc<TrayController>) -> Arc<Self> {
        Arc::new(TrayRefresher {
            controller,
            refreshing: std::sync::atomic::AtomicBool::new(false),
            sampling: std::sync::atomic::AtomicBool::new(false),
            last: std::sync::Mutex::new(None),
        })
    }

    fn trigger(self: &Arc<Self>) {
        use std::sync::atomic::Ordering;
        {
            let mut last = self.last.lock().expect("tray refresher mutex");
            if last
                .map(|at| at.elapsed().as_millis() < TRAY_HOVER_THROTTLE_MS)
                .unwrap_or(false)
            {
                return;
            }
            *last = Some(std::time::Instant::now());
        }
        if self.refreshing.swap(true, Ordering::SeqCst) {
            return;
        }
        let this = self.clone();
        tauri::async_runtime::spawn(async move {
            this.controller.refresh().await;
            this.refreshing.store(false, Ordering::SeqCst);
            if !this.sampling.swap(true, Ordering::SeqCst) {
                this.controller.refresh_latency().await;
                this.sampling.store(false, Ordering::SeqCst);
            }
        });
    }
}

/// Build the controller + native view, subscribe every status source, and
/// start the bounded refresh cadence. Returns the error of a failed native
/// tray (the caller logs it and continues tray-less).
pub(crate) fn wire_tray(app: tauri::AppHandle) -> Result<(), tauri::Error> {
    let kernel: Arc<crate::kernel::KernelServices> = app
        .state::<Arc<crate::kernel::KernelServices>>()
        .inner()
        .clone();
    let system_proxy: Arc<crate::system_proxy::SystemProxyService> = app
        .state::<Arc<crate::system_proxy::SystemProxyService>>()
        .inner()
        .clone();
    let tun: Arc<crate::tun::TunCoordinator> = app
        .state::<Arc<crate::tun::TunCoordinator>>()
        .inner()
        .clone();
    let profiles: Arc<crate::profile_service::ProfilesService> = app
        .state::<Arc<crate::profile_service::ProfilesService>>()
        .inner()
        .clone();
    let overrides: Arc<crate::override_service::OverrideService> = app
        .state::<Arc<crate::override_service::OverrideService>>()
        .inner()
        .clone();
    let models: Arc<crate::enhancements::ModelStores> = app
        .state::<Arc<crate::enhancements::ModelStores>>()
        .inner()
        .clone();
    let mihomo: Arc<crate::mihomo::MihomoServices> = app
        .state::<Arc<crate::mihomo::MihomoServices>>()
        .inner()
        .clone();
    let updates: Arc<crate::updates::UpdateService> = app
        .state::<Arc<crate::updates::UpdateService>>()
        .inner()
        .clone();
    let usage: Arc<crate::usage::UsageHistoryService> = app
        .state::<Arc<crate::usage::UsageHistoryService>>()
        .inner()
        .clone();
    let desktop: Arc<crate::icons::DesktopServices> = app
        .state::<Arc<crate::icons::DesktopServices>>()
        .inner()
        .clone();
    let metadata: Arc<crate::network_metadata::NetworkMetadataService> = app
        .state::<Arc<crate::network_metadata::NetworkMetadataService>>()
        .inner()
        .clone();
    let startup: Arc<crate::startup::StartupService> = app
        .state::<Arc<crate::startup::StartupService>>()
        .inner()
        .clone();
    let substore: Arc<crate::substore::SubStoreService> = app
        .state::<Arc<crate::substore::SubStoreService>>()
        .inner()
        .clone();
    let settings: Arc<crate::settings::SettingsStore> = app
        .state::<Arc<crate::settings::SettingsStore>>()
        .inner()
        .clone();
    let paths: crate::paths::AppPaths = app.state::<crate::paths::AppPaths>().inner().clone();

    let native_view = Arc::new(crate::tray_view::NativeTrayView::create(
        app.clone(),
        Some(tray_icon_root(&app)),
    )?);
    let view: Arc<dyn TrayView> = native_view.clone();
    // The frosted popup (Windows). Absent or still loading = native menu.
    let popup = if cfg!(feature = "winui") {
        None
    } else {
        crate::tray_popup::TrayPopup::create(&app)
    };
    if let Some(popup) = &popup {
        native_view.attach_popup(popup.clone());
        let native_view = native_view.clone();
        popup.set_on_ready(Box::new(move || native_view.detach_native_menu()));
        if let Some(slot) = app.try_state::<crate::tray_popup::PopupSlot>() {
            *slot.0.lock().expect("popup slot") = Some(popup.clone());
        }
    }

    let deps = TrayDeps {
        product_name: crate::brand::load_brand()
            .map(|brand| brand.product_name)
            .unwrap_or_else(|_| "Murge".to_string()),
        kernel: kernel.clone(),
        system_proxy: system_proxy.clone(),
        tun: tun.clone(),
        profiles: profiles.clone(),
        models: models.clone(),
        mihomo: mihomo.clone(),
        resolve_group_order: {
            let profiles = profiles.clone();
            let overrides = overrides.clone();
            let models = models.clone();
            Box::new(move || {
                let profile = match profiles.get_active() {
                    Ok(profile) if !profile.is_null() => profile,
                    _ => return Vec::new(),
                };
                let document = profile["document"].as_str().unwrap_or_default().to_string();
                let profile_id = profile["meta"]["id"]
                    .as_str()
                    .unwrap_or_default()
                    .to_string();
                let Ok(overridden) = overrides.apply_for_profile(&document, Some(&profile_id))
                else {
                    return Vec::new();
                };
                let dns = crate::enhancements::coerce_dns_enhancement(&models.dns.get());
                let (dns_text, _) = crate::inspection::apply_dns_to_document(&overridden, &dns);
                let sniffer =
                    crate::enhancements::coerce_sniffer_enhancement(&models.sniffer.get());
                let (text, _) = crate::inspection::apply_sniffer_to_document(&dns_text, &sniffer);
                crate::profile_parse::parse_proxy_group_order(&text)
            })
        },
        reload_config: {
            let models = models.clone();
            let mihomo = mihomo.clone();
            let profiles = profiles.clone();
            let overrides = overrides.clone();
            let kernel = kernel.clone();
            Box::new(move || {
                let models = models.clone();
                let mihomo = mihomo.clone();
                let profiles = profiles.clone();
                let overrides = overrides.clone();
                let kernel = kernel.clone();
                Box::pin(async move {
                    // updateRuntimeConfig parity: the gate serializes the live
                    // reload; a replay follows a successful apply.
                    let _gate = crate::lifecycle::runtime_update_guard().await?;
                    // The composed services, not the raw supervisor: on
                    // Windows the service-owned core is the one that runs.
                    let reloader = crate::live_config::LiveConfigReloader::from_ipc(
                        kernel.as_ref(),
                        &models,
                        &profiles,
                        &overrides,
                    )?;
                    let applied = reloader.reload_if_running().await?;
                    if applied {
                        let client = client_for(&models)?;
                        let active = profiles
                            .get_active()
                            .ok()
                            .and_then(|profile| profile["meta"]["id"].as_str().map(str::to_string));
                        if let Some(active) = active {
                            let _ = mihomo.restore_selections(&client, Some(active)).await;
                        }
                    }
                    Ok(())
                })
            })
        },
        restart_kernel: {
            let models = models.clone();
            let mihomo = mihomo.clone();
            let profiles = profiles.clone();
            let kernel = kernel.clone();
            let system_proxy = system_proxy.clone();
            Box::new(move || {
                let models = models.clone();
                let mihomo = mihomo.clone();
                let profiles = profiles.clone();
                let kernel = kernel.clone();
                let system_proxy = system_proxy.clone();
                Box::pin(async move {
                    // reloadProfile(reloadKernelForActiveProfile) parity: a
                    // real stop + start inside the gate (a hot reload would
                    // keep the old process), then the replay.
                    let _gate = crate::lifecycle::runtime_update_guard().await?;
                    crate::live_config::restart_kernel_for_active_profile(
                        &kernel,
                        &system_proxy,
                        client_for(&models).ok(),
                        None,
                    )
                    .await?;
                    let client = client_for(&models)?;
                    let active = profiles
                        .get_active()
                        .ok()
                        .and_then(|profile| profile["meta"]["id"].as_str().map(str::to_string));
                    if let Some(active) = active {
                        let _ = mihomo.restore_selections(&client, Some(active)).await;
                    }
                    Ok(())
                })
            })
        },
        tun_desired: {
            let settings = settings.clone();
            let profiles = profiles.clone();
            let overrides = overrides.clone();
            let models = models.clone();
            let usage = usage.clone();
            let kernel = kernel.clone();
            let mihomo = mihomo.clone();
            let desktop = desktop.clone();
            let metadata = metadata.clone();
            let startup = startup.clone();
            let substore = substore.clone();
            let system_proxy = system_proxy.clone();
            let tun = tun.clone();
            let updates = updates.clone();
            let paths = paths.clone();
            Box::new(move |enable| {
                let settings = settings.clone();
                let profiles = profiles.clone();
                let overrides = overrides.clone();
                let models = models.clone();
                let usage = usage.clone();
                let kernel = kernel.clone();
                let mihomo = mihomo.clone();
                let desktop = desktop.clone();
                let metadata = metadata.clone();
                let startup = startup.clone();
                let substore = substore.clone();
                let system_proxy = system_proxy.clone();
                let tun = tun.clone();
                let updates = updates.clone();
                let paths = paths.clone();
                Box::pin(async move {
                    let channel = if enable { "tun:enable" } else { "tun:disable" };
                    crate::ipc::dispatch(
                        channel,
                        &serde_json::json!([]),
                        &paths,
                        &settings,
                        &profiles,
                        &overrides,
                        &models,
                        &usage,
                        &kernel,
                        &mihomo,
                        &desktop,
                        &metadata,
                        &startup,
                        &substore,
                        &system_proxy,
                        &tun,
                        &updates,
                    )
                    .await
                })
            })
        },
        profiles_arm: {
            let settings = settings.clone();
            let profiles = profiles.clone();
            let overrides = overrides.clone();
            let models = models.clone();
            let usage = usage.clone();
            let kernel = kernel.clone();
            let mihomo = mihomo.clone();
            let desktop = desktop.clone();
            let metadata = metadata.clone();
            let startup = startup.clone();
            let substore = substore.clone();
            let system_proxy = system_proxy.clone();
            let tun = tun.clone();
            let updates = updates.clone();
            let paths = paths.clone();
            Box::new(move |channel, id| {
                let settings = settings.clone();
                let profiles = profiles.clone();
                let overrides = overrides.clone();
                let models = models.clone();
                let usage = usage.clone();
                let kernel = kernel.clone();
                let mihomo = mihomo.clone();
                let desktop = desktop.clone();
                let metadata = metadata.clone();
                let startup = startup.clone();
                let substore = substore.clone();
                let system_proxy = system_proxy.clone();
                let tun = tun.clone();
                let updates = updates.clone();
                let paths = paths.clone();
                let channel = channel.to_string();
                let id = id.to_string();
                Box::pin(async move {
                    crate::ipc::dispatch(
                        &channel,
                        &serde_json::json!([id]),
                        &paths,
                        &settings,
                        &profiles,
                        &overrides,
                        &models,
                        &usage,
                        &kernel,
                        &mihomo,
                        &desktop,
                        &metadata,
                        &startup,
                        &substore,
                        &system_proxy,
                        &tun,
                        &updates,
                    )
                    .await
                })
            })
        },
        on_mode_changed: {
            let app = app.clone();
            Box::new(move |mode: &str| {
                let _ = tauri::Emitter::emit(&app, "mihomo:mode-changed-event", mode);
            })
        },
        list_modules: Box::new(|| {
            crate::mitm::global()
                .map(|service| {
                    service
                        .settings()
                        .modules
                        .iter()
                        .map(|module| TrayModule {
                            id: module.id.clone(),
                            name: module.name.clone(),
                            enabled: module.enabled,
                        })
                        .collect()
                })
                .unwrap_or_default()
        }),
        hidden_sections: {
            let settings = settings.clone();
            Box::new(move || settings.get().tray_hidden_sections)
        },
        set_module_enabled: {
            let kernel = kernel.clone();
            let models = models.clone();
            let profiles = profiles.clone();
            let overrides = overrides.clone();
            Box::new(move |id, enabled| {
                let kernel = kernel.clone();
                let models = models.clone();
                let profiles = profiles.clone();
                let overrides = overrides.clone();
                let id = id.to_string();
                Box::pin(async move {
                    crate::mitm::dispatch(
                        "mitm:set-module-enabled",
                        &serde_json::json!([id, enabled]),
                        &kernel,
                        &models,
                        &profiles,
                        &overrides,
                    )
                    .await
                })
            })
        },
        on_check_update: {
            let updates = updates.clone();
            Box::new(move || {
                let updates = updates.clone();
                tauri::async_runtime::spawn(async move {
                    if let Err(error) = updates.check().await {
                        crate::diag!("[updates] tray check failed: {}", error.extract_message());
                    }
                });
            })
        },
        show_window: {
            let app = app.clone();
            Box::new(move || reveal_window(&app))
        },
        quit: {
            let app = app.clone();
            Box::new(move || {
                let app = app.clone();
                Box::pin(async move {
                    // Its own task: the shutdown must not depend on this
                    // menu-dispatch future being polled to completion.
                    let _ = tauri::async_runtime::spawn(async move {
                        crate::lifecycle::begin_application_shutdown(app, false).await;
                    })
                    .await;
                    crate::lifecycle::is_quitting()
                })
            })
        },
        force_quit: {
            let app = app.clone();
            Box::new(move || {
                let app = app.clone();
                tauri::async_runtime::spawn(async move {
                    crate::lifecycle::force_quit_requested(app).await;
                });
            })
        },
        open_directory: Box::new(open_named_directory),
        copy_text: Box::new(|value| {
            // Best-effort clipboard write (the TS `clipboard.writeText`).
            if let Ok(mut clipboard) = arboard::Clipboard::new() {
                let _ = clipboard.set_text(value);
            }
        }),
        on_error: Box::new(|error| crate::diag!("[tray] kernel action failed: {error}")),
    };

    let controller = Arc::new(TrayController::new(deps, view.clone()));
    if let Some(popup) = &popup {
        let controller = controller.clone();
        popup.set_dispatch(Arc::new(move |id: String| {
            let controller = controller.clone();
            tauri::async_runtime::spawn(async move {
                controller.handle_menu(&id).await;
            });
        }));
    }

    // Menu events -> actions (muda: ONE id dispatcher; Electron: per-item
    // click closures).
    let controller_for_menu = controller.clone();
    app.on_menu_event(move |_app, event| {
        let controller = controller_for_menu.clone();
        let id = event.id().0.clone();
        tauri::async_runtime::spawn(async move {
            controller.handle_menu(&id).await;
        });
    });

    // Status listeners re-render immediately (the TS onStatus subscribers).
    {
        let controller = controller.clone();
        kernel.status_listeners().subscribe(Arc::new(move |status| {
            let controller = controller.clone();
            let status = status.clone();
            tauri::async_runtime::spawn(async move {
                controller.on_kernel_status(&status).await;
            });
        }));
    }
    // The accent follows proxy/TUN transitions immediately (the TS
    // attachAppearanceListeners), not only on the cadence.
    let repaint: Arc<dyn Fn() + Send + Sync> = {
        let view = view.clone();
        let system_proxy = system_proxy.clone();
        let tun = tun.clone();
        let app = app.clone();
        Arc::new(move || {
            let accent = resolve_runtime_accent(
                system_proxy.get_status().phase.as_str(),
                tun.get_status_value()["phase"]
                    .as_str()
                    .unwrap_or("unsupported"),
            );
            view.set_runtime_appearance(accent, crate::tray_view::dark_theme(&app));
        })
    };
    {
        let controller = controller.clone();
        let repaint = repaint.clone();
        system_proxy.listeners.subscribe(Arc::new(move |status| {
            let controller = controller.clone();
            let status = status.clone();
            let repaint = repaint.clone();
            tauri::async_runtime::spawn(async move {
                controller.on_system_proxy_status(&status).await;
                repaint();
            });
        }));
    }
    tun.subscribe({
        let controller = controller.clone();
        let repaint = repaint.clone();
        Arc::new(move |status| {
            let controller = controller.clone();
            let status = status.clone();
            let repaint = repaint.clone();
            tauri::async_runtime::spawn(async move {
                controller.on_tun_status(&status).await;
                repaint();
            });
        })
    });

    // Tauri has no menu-open hook (the OS draws the attached menu on
    // right-click), so the TS onMenuOpen refresh runs when the pointer
    // enters the icon, which precedes every click; a slow cadence covers
    // keyboard access. Left click/double click reveal the window (the TS
    // onActivate).
    let refresher = TrayRefresher::new(controller.clone());
    {
        // 通用 · 托盘菜单: a shown/hidden section redraws the menu at once.
        let controller = controller.clone();
        let hidden = std::sync::Mutex::new(settings.get().tray_hidden_sections);
        settings.subscribe(Arc::new(move |value| {
            let next: Vec<String> = value["trayHiddenSections"]
                .as_array()
                .map(|items| {
                    items
                        .iter()
                        .filter_map(|item| item.as_str().map(str::to_string))
                        .collect()
                })
                .unwrap_or_default();
            let mut last = hidden.lock().expect("tray sections mutex");
            if *last == next {
                return;
            }
            *last = next;
            let controller = controller.clone();
            tauri::async_runtime::spawn(async move { controller.refresh().await });
        }));
    }
    {
        // A language switch redraws the menu and tooltip at once.
        let controller = controller.clone();
        crate::i18n::on_change(move || {
            let controller = controller.clone();
            tauri::async_runtime::spawn(async move { controller.refresh().await });
        });
    }
    {
        let refresher = refresher.clone();
        let app_for_activate = app.clone();
        let popup = popup.clone();
        app.on_tray_icon_event(move |_app, event| match event {
            tauri::tray::TrayIconEvent::Enter { .. } => refresher.trigger(),
            // Only once the popup page is live; before that the native menu
            // is attached and the OS shows it on its own.
            tauri::tray::TrayIconEvent::Click {
                button: tauri::tray::MouseButton::Right,
                button_state: tauri::tray::MouseButtonState::Up,
                position,
                ..
            } => {
                if let Some(popup) = popup.as_ref().filter(|popup| popup.is_ready()) {
                    refresher.trigger();
                    popup.toggle((position.x, position.y));
                }
            }
            tauri::tray::TrayIconEvent::Click {
                button: tauri::tray::MouseButton::Left,
                button_state: tauri::tray::MouseButtonState::Up,
                ..
            }
            | tauri::tray::TrayIconEvent::DoubleClick {
                button: tauri::tray::MouseButton::Left,
                ..
            } => reveal_window(&app_for_activate),
            _ => {}
        });
    }
    // Status listeners and every tick also recompute the runtime accent (the
    // TS updateRuntimeAppearance) against the OS theme.
    tauri::async_runtime::spawn(async move {
        loop {
            refresher.trigger();
            repaint();
            tokio::time::sleep(std::time::Duration::from_secs(TRAY_CADENCE_SECS)).await;
        }
    });

    Ok(())
}

type SelectProxyCallback =
    Box<dyn Fn(&str, &str) -> BoxFuture<'static, Result<Value, IpcError>> + Send + Sync>;

type SetModuleCallback =
    Box<dyn Fn(&str, bool) -> BoxFuture<'static, Result<Value, IpcError>> + Send + Sync>;

type OpenDirectoryCallback = Box<dyn Fn(&str) -> Result<(), String> + Send + Sync>;

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    // The pure render/menu/label helpers need no services; TrayDeps is only
    // constructed by the composition root (wire_tray), so no test-side deps
    // exist here — TrayDeps remains fully exercised through its typed fields.
    #[allow(dead_code)]
    fn _deps_fields_covered() {
        let _tun: Box<dyn Fn(bool) -> BoxFuture<'static, Result<Value, IpcError>> + Send + Sync> =
            Box::new(|_| Box::pin(async { Ok(Value::Null) }));
    }

    fn state() -> TrayState {
        TrayState {
            status_phase: "stopped".to_string(),
            system_proxy_phase: "unsupported".to_string(),
            tun_phase: "unsupported".to_string(),
            mode: "rule".to_string(),
            ..TrayState::default()
        }
    }

    fn flat_labels(items: &[TrayMenuItem], out: &mut Vec<(String, bool, bool)>) {
        for item in items {
            if item.kind == MenuKind::Separator {
                continue;
            }
            out.push((item.label.clone(), item.checked, item.enabled));
            flat_labels(&item.children, out);
        }
    }

    fn labels_of(state: &TrayState) -> Vec<(String, bool, bool)> {
        let mut out = Vec::new();
        flat_labels(&render_menu("Murge", state), &mut out);
        out
    }

    #[test]
    fn format_bytes_matches_the_ts_contract() {
        assert_eq!(format_bytes(512), "512 B");
        assert_eq!(format_bytes(2048), "2.0 KB");
        assert_eq!(format_bytes(5 * 1024 * 1024), "5.0 MB");
        assert_eq!(format_bytes(3 * 1024u64.pow(3)), "3.0 GB");
    }

    #[test]
    fn phase_and_mode_labels_are_byte_exact() {
        assert_eq!(phase_label("stopped"), "已停止");
        assert_eq!(phase_label("starting"), "正在启动");
        assert_eq!(phase_label("running"), "运行中");
        assert_eq!(phase_label("stopping"), "正在停止");
        assert_eq!(phase_label("failed"), "启动失败");
        assert_eq!(phase_label("anything-else"), "已停止");
        assert_eq!(mode_label("rule"), "规则");
        assert_eq!(mode_label("global"), "全局");
        assert_eq!(mode_label("direct"), "直连");
        assert_eq!(mode_label("unknown"), "规则");
    }

    #[test]
    fn tooltip_pairs_product_with_phase_label() {
        assert_eq!(tooltip_text("Murge", "running"), "Murge · 运行中");
        assert_eq!(tooltip_text("Murge", "stopped"), "Murge · 已停止");
    }

    #[test]
    fn fixed_selection_wins_over_now() {
        assert_eq!(
            selected_member(&json!({"fixed": "A", "now": "B"})),
            Some("A".to_string())
        );
        assert_eq!(
            selected_member(&json!({"fixed": "", "now": "B"})),
            Some("B".to_string())
        );
        assert_eq!(selected_member(&json!({"now": "B"})), Some("B".to_string()));
        assert_eq!(selected_member(&json!({})), None);
    }

    #[test]
    fn process_rows_rank_merge_and_cap_at_twelve() {
        let connections = json!({
            "connections": [
                {"metadata": {"process": "chrome "}, "upload": 100, "download": 300},
                {"metadata": {"process": ""}, "upload": 10, "download": 10},
                {"metadata": {}, "upload": 5, "download": 5}
            ]
        });
        let rows = process_rows(&connections);
        assert_eq!(rows[0], ("chrome".to_string(), 400));
        // The unnamed processes merge under the same 未知进程 row.
        assert_eq!(rows[1], ("未知进程".to_string(), 30));
        assert_eq!(rows.len(), 2);

        let many = json!({"connections": (0..15)
            .map(|i| json!({"metadata": {"process": format!("p{i:02}")}, "upload": 15 - i, "download": 0}))
            .collect::<Vec<_>>()});
        let rows = process_rows(&many);
        assert_eq!(rows.len(), 12);
        assert_eq!(rows[0], ("p00".to_string(), 15));
        assert_eq!(rows[11], ("p11".to_string(), 4));
    }

    #[test]
    fn accent_resolution_follows_tun_then_proxy() {
        assert_eq!(resolve_runtime_accent("enabled", "active"), "tun");
        assert_eq!(resolve_runtime_accent("enabled", "inactive"), "proxy");
        assert_eq!(resolve_runtime_accent("disabled", "inactive"), "idle");
    }

    #[test]
    fn only_selectable_group_types_with_members_render() {
        let mut state = state();
        state.status_phase = "running".to_string();
        state.proxies = json!({
            "Selector 组": {"type": "Selector", "now": "香港 01", "all": ["香港 01", "日本 02"]},
            "URLTest 组": {"type": "URLTest", "fixed": "美国 03", "all": ["美国 03", "香港 01"]},
            "Empty 组": {"type": "Selector", "now": "x", "all": []},
            "Hidden 组": {"type": "URLTest", "now": "香港 01", "all": ["香港 01"], "hidden": true},
            "Direct": {"type": "Direct", "now": "DIRECT"}
        });
        state.group_order = vec!["URLTest 组".to_string(), "Selector 组".to_string()];
        let labels = labels_of(&state);
        // Order follows the enhanced document (URLTest 组 first), Direct and
        // the empty group never render.
        let url_index = labels
            .iter()
            .position(|(label, _, _)| label == "URLTest 组 · 美国 03")
            .unwrap();
        let selector_index = labels
            .iter()
            .position(|(label, _, _)| label == "Selector 组 · 香港 01")
            .unwrap();
        assert!(url_index < selector_index);
        assert!(!labels
            .iter()
            .any(|(label, _, _)| label == "Direct · DIRECT"));
        assert!(!labels
            .iter()
            .any(|(label, _, _)| label.starts_with("Empty 组")));
        assert!(!labels
            .iter()
            .any(|(label, _, _)| label.starts_with("Hidden 组")));
        // The fixed selection drives the checked member.
        let checked_us = labels
            .iter()
            .any(|(label, checked, _)| label == "美国 03" && *checked);
        assert!(checked_us);
    }

    #[test]
    fn render_paints_the_full_menu_tree_from_state() {
        let mut state = state();
        state.status_phase = "running".to_string();
        state.system_proxy_phase = "enabled".to_string();
        state.system_proxy_supported = true;
        state.tun_phase = "inactive".to_string();
        state.tun_supported = true;
        state.mode = "global".to_string();
        state.mixed_port = Some(7897);
        state.proxies = json!({
            "🚀 节点选择": {"type": "Selector", "now": "香港 01", "all": ["香港 01", "日本 02"]}
        });
        state.group_order = vec!["🚀 节点选择".to_string()];
        state.profiles = vec![
            json!({"id": "p1", "name": "Home", "active": true, "source": {"type": "url"}, "createdAt": 1, "updatedAt": 5}),
            json!({"id": "p2", "name": "Work", "active": false, "source": {"type": "local"}, "createdAt": 2, "updatedAt": 2}),
        ];
        state.connections = json!({"connections": [
            {"metadata": {"process": "chrome"}, "upload": 100, "download": 300}
        ]});
        state.network_latency_ms = Some(42);

        let labels = labels_of(&state);
        assert_eq!(labels[0], ("显示主窗口".to_string(), false, true));
        assert!(labels
            .iter()
            .any(|(label, _, _)| label == "出站模式 · 全局"));
        assert!(labels
            .iter()
            .any(|(label, checked, _)| label == "全局" && *checked));
        assert!(labels
            .iter()
            .any(|(label, _, _)| label == "🚀 节点选择 · 香港 01"));
        assert!(labels
            .iter()
            .any(|(label, _, _)| label == "网络质量 · 42 ms"));
        assert!(labels.iter().any(|(label, _, _)| label == "chrome · 400 B"));
        assert!(labels
            .iter()
            .any(|(label, _, _)| label == "进程与客户端 · 1 个连接"));
        assert!(labels
            .iter()
            .any(|(label, checked, _)| label == "系统代理" && *checked));
        assert!(labels
            .iter()
            .any(|(label, checked, _)| label == "TUN 模式" && !checked));
        assert!(labels
            .iter()
            .any(|(label, _, _)| label == "复制终端代理命令"));
        assert!(labels
            .iter()
            .any(|(label, _, _)| label == "重新载入当前配置"));
        assert!(labels.iter().any(|(label, _, _)| label == "重启内核"));
        assert!(labels
            .iter()
            .any(|(label, checked, _)| label == "Home" && *checked));
        assert!(labels
            .iter()
            .any(|(label, checked, _)| label == "Work" && !checked));
        assert!(labels.iter().any(|(label, _, _)| label == "更新当前订阅"));
        assert!(labels.iter().any(|(label, _, _)| label == "更新全部订阅"));
        assert!(labels.iter().any(|(label, _, _)| label == "应用目录"));
        assert!(labels.iter().any(|(label, _, _)| label == "日志目录"));
        assert!(labels.iter().any(|(label, _, _)| label == "检查更新"));
        assert!(labels.iter().any(|(label, _, _)| label == "退出 Murge"));
        // The switches come before the mode and the policy groups (#110).
        let at = |wanted: &str| {
            labels
                .iter()
                .position(|(label, _, _)| label == wanted)
                .unwrap()
        };
        assert!(at("系统代理") < at("TUN 模式"));
        assert!(at("TUN 模式") < at("出站模式 · 全局"));
        assert!(at("出站模式 · 全局") < at("🚀 节点选择 · 香港 01"));
    }

    #[test]
    fn hidden_sections_drop_out_of_the_menu() {
        let mut state = state();
        state.status_phase = "running".to_string();
        state.proxies = json!({
            "🚀 节点选择": {"type": "Selector", "now": "香港 01", "all": ["香港 01"]}
        });
        state.profiles =
            vec![json!({"id": "p1", "name": "Home", "active": true, "source": {"type": "url"}})];
        state.hidden_sections = crate::settings::TRAY_SECTIONS
            .iter()
            .map(|section| section.to_string())
            .collect();
        let menu = render_menu("Murge", &state);
        let ids: Vec<&str> = menu.iter().map(|item| item.id.as_str()).collect();
        // Everything optional gone: the fixed rows remain, with one separator
        // between them and none doubled or trailing.
        assert_eq!(ids, vec!["show", "", "system-proxy", "tun", "", "quit"]);

        state.hidden_sections = vec!["groups".to_string(), "configuration".to_string()];
        let labels = labels_of(&state);
        assert!(!labels
            .iter()
            .any(|(label, _, _)| label.starts_with("🚀 节点选择")));
        assert!(!labels.iter().any(|(label, _, _)| label == "Home"));
        assert!(labels
            .iter()
            .any(|(label, _, _)| label.starts_with("出站模式")));
        assert!(labels.iter().any(|(label, _, _)| label == "检查更新"));
    }

    #[test]
    fn transitional_phases_and_busy_disable_runtime_controls() {
        let mut starting = state();
        starting.status_phase = "starting".to_string();
        starting.mode = "rule".to_string();
        let labels = labels_of(&starting);
        let mode_item = labels
            .iter()
            .find(|(label, _, _)| label == "出站模式 · 规则")
            .unwrap();
        assert!(!mode_item.2, "outbound-mode disabled while starting");
        let kernel_item = labels
            .iter()
            .find(|(label, _, _)| label == "启动内核")
            .unwrap();
        assert!(!kernel_item.2);
        fn has_id(items: &[TrayMenuItem], id: &str) -> bool {
            items
                .iter()
                .any(|item| item.id == id || has_id(&item.children, id))
        }
        assert!(has_id(&render_menu("Murge", &starting), "start-kernel"));

        let mut busy = starting;
        busy.status_phase = "running".to_string();
        busy.busy = true;
        let labels = labels_of(&busy);
        let mode_item = labels
            .iter()
            .find(|(label, _, _)| label == "出站模式 · 规则")
            .unwrap();
        assert!(!mode_item.2, "outbound-mode disabled while busy");

        let mut stopping = state();
        stopping.status_phase = "stopping".to_string();
        stopping.mode = "rule".to_string();
        let item = labels_of(&stopping)
            .iter()
            .find(|(label, _, _)| label.starts_with("出站模式"))
            .expect("the outbound-mode submenu always renders")
            .2;
        assert!(!item, "outbound-mode disabled while stopping");
    }

    #[test]
    fn quit_stays_enabled_when_the_kernel_failed_or_hangs() {
        for phase in ["failed", "starting", "stopping"] {
            let mut state = state();
            state.status_phase = phase.to_string();
            state.busy = true;
            let quit = labels_of(&state)
                .into_iter()
                .find(|(label, _, _)| label == "退出 Murge")
                .expect("quit always renders");
            assert!(quit.2, "退出 must stay enabled while the kernel is {phase}");
        }
    }

    #[test]
    fn a_running_quit_collapses_the_menu_to_progress_and_force_quit() {
        let mut state = state();
        state.status_phase = "failed".to_string();
        state.quitting = true;
        let menu = render_menu("Murge", &state);
        let ids: Vec<&str> = menu.iter().map(|item| item.id.as_str()).collect();
        assert_eq!(ids, vec!["quitting", "", "force-quit"]);
        assert!(!menu[0].enabled);
        assert_eq!(menu[0].label, "正在退出 Murge…");
        assert!(menu[2].enabled);
    }

    #[test]
    fn a_cancelled_quit_explains_itself_and_offers_force_quit() {
        let mut state = state();
        state.quit_blocked = true;
        let labels = labels_of(&state);
        let at = |needle: &str| {
            labels
                .iter()
                .position(|(label, _, _)| label == needle)
                .unwrap_or_else(|| panic!("missing {needle}"))
        };
        assert!(!labels[at("系统代理未能恢复，已取消退出")].2);
        assert!(labels[at("强制退出")].2);
        assert!(at("强制退出") < at("退出 Murge"));
        assert!(!labels_of(&self::state())
            .iter()
            .any(|(label, _, _)| label == "强制退出"));
    }

    #[test]
    fn modules_render_as_toggles_with_an_enabled_count() {
        let mut state = state();
        let empty = render_menu("Murge", &state);
        let modules = empty
            .iter()
            .find(|item| item.id == "modules")
            .expect("模块 row");
        assert!(!modules.enabled, "no modules: the row is shown but inert");
        state.modules = vec![
            TrayModule {
                id: "a".into(),
                name: "去广告".into(),
                enabled: true,
            },
            TrayModule {
                id: "b".into(),
                name: "BoxJS".into(),
                enabled: false,
            },
        ];
        let menu = render_menu("Murge", &state);
        let modules = menu.iter().find(|item| item.id == "modules").unwrap();
        assert_eq!(modules.label, "模块 · 1/2 已启用");
        assert!(modules.enabled);
        let rows: Vec<(&str, &str, bool, MenuKind)> = modules
            .children
            .iter()
            .map(|item| {
                (
                    item.id.as_str(),
                    item.label.as_str(),
                    item.checked,
                    item.kind,
                )
            })
            .collect();
        assert_eq!(
            rows,
            vec![
                ("module:a", "去广告", true, MenuKind::Checkbox),
                ("module:b", "BoxJS", false, MenuKind::Checkbox),
            ]
        );
        state.busy = true;
        assert!(render_menu("Murge", &state)
            .iter()
            .find(|item| item.id == "modules")
            .unwrap()
            .children
            .iter()
            .all(|item| !item.enabled));
    }

    #[test]
    fn stopped_kernel_clears_runtime_dependent_rows() {
        let mut state = state();
        state.status_phase = "stopped".to_string();
        state.proxies = json!({"stale": {"type": "Selector", "now": "x", "all": ["x", "y"]}});
        state.connections = Value::Null;
        state.network_latency_ms = None;
        state.mixed_port = Some(7897);
        state.mode = "global".to_string();
        let labels = labels_of(&state);
        assert!(labels.iter().any(|(label, _, _)| label == "网络质量 · —"));
        assert!(labels
            .iter()
            .any(|(label, _, _)| label == "进程与客户端 · 0 个连接"));
        let mode_item = labels
            .iter()
            .find(|(label, _, _)| label.starts_with("出站模式"))
            .unwrap();
        assert!(!mode_item.2, "outbound-mode disabled while stopped");
        assert!(labels
            .iter()
            .any(|(label, _, enabled)| label == "复制终端代理命令" && !enabled));
        assert!(labels.iter().any(|(label, _, _)| label == "启动内核"));
    }

    #[test]
    fn unsupported_platforms_disable_the_platform_toggles() {
        let mut state = state();
        state.status_phase = "running".to_string();
        state.system_proxy_phase = "unsupported".to_string();
        state.system_proxy_supported = false;
        state.tun_phase = "unsupported".to_string();
        state.tun_supported = false;
        let labels = labels_of(&state);
        assert!(labels
            .iter()
            .any(|(label, _, enabled)| label == "系统代理" && !enabled));
        assert!(labels
            .iter()
            .any(|(label, _, enabled)| label == "TUN 模式" && !enabled));
    }

    #[test]
    fn active_url_profile_enables_the_update_entries() {
        let mut state = state();
        state.status_phase = "running".to_string();
        state.profiles = vec![
            json!({"id": "p1", "name": "Home", "active": true, "source": {"type": "url"}, "createdAt": 1, "updatedAt": 5}),
        ];
        let labels = labels_of(&state);
        assert!(labels
            .iter()
            .any(|(label, _, enabled)| label == "更新当前订阅" && *enabled));
        assert!(labels
            .iter()
            .any(|(label, _, enabled)| label == "更新全部订阅" && *enabled));

        let mut local = state;
        local.profiles = vec![
            json!({"id": "p2", "name": "Local", "active": true, "source": {"type": "local"}, "createdAt": 1, "updatedAt": 5}),
        ];
        let labels = labels_of(&local);
        assert!(!labels.iter().any(|(label, _, _)| label == "更新当前订阅"));
        assert!(!labels.iter().any(|(label, _, _)| label == "更新全部订阅"));
    }
}
