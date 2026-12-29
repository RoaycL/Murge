//! Dispatch desktop calls to process-owned Rust services. The WinUI bridge
//! retains the original Electron channel names and positional JSON arguments.
//! It converts the legacy `IpcError` encoding into structured error responses
//! at the native boundary in `winui::desktop_call_v1`.

use serde_json::Value;
use std::sync::Arc;

use crate::app_info;
use crate::brand;
use crate::enhancements;
use crate::error::IpcError;
use crate::icons;
use crate::inspection;
use crate::kernel;
use crate::live_config;
use crate::mihomo;
use crate::network_metadata::NetworkMetadataService;
use crate::override_service::OverrideService;
use crate::paths::AppPaths;
use crate::profile_service::{ProfilesService, ValidationTarget};
use crate::settings::{AppSettingsPatch, SettingsStore};
use crate::startup::StartupService;
use crate::usage;

pub type IpcResult = Result<Value, IpcError>;

/// The mode-transition queue: kernel transitions and runtime-config updates
/// (profile reloads, enhancement live-apply) are mutually exclusive — the
/// `ModeTransitionController` serialization the TS build gets from its
/// queued kernel/TUN gateways. One process, one queue.
use crate::lifecycle::runtime_update_guard;

/// Dispatch native calls using the process-owned services and lifecycle guards.
pub async fn dispatch_from_app(
    app: &crate::desktop::AppHandle,
    channel: String,
    payload: Value,
) -> IpcResult {
    crate::file_log::triggered(&channel, dispatch_command(app, &channel, payload)).await
}

async fn dispatch_command(
    app: &crate::desktop::AppHandle,
    channel: &str,
    payload: Value,
) -> IpcResult {
    let paths = app.state::<AppPaths>();
    let settings = app.state::<Arc<crate::settings::SettingsStore>>();
    let profiles = app.state::<Arc<ProfilesService>>();
    let overrides = app.state::<Arc<crate::override_service::OverrideService>>();
    let models = app.state::<Arc<crate::enhancements::ModelStores>>();
    let usage = app.state::<Arc<crate::usage::UsageHistoryService>>();
    let kernel = app.state::<Arc<crate::kernel::KernelServices>>();
    let mihomo = app.state::<Arc<crate::mihomo::MihomoServices>>();
    let desktop = app.state::<Arc<crate::icons::DesktopServices>>();
    let metadata = app.state::<Arc<crate::network_metadata::NetworkMetadataService>>();
    let startup = app.state::<Arc<crate::startup::StartupService>>();
    let substore = app.state::<Arc<crate::substore::SubStoreService>>();
    let system_proxy = app.state::<Arc<crate::system_proxy::SystemProxyService>>();
    let tun = app.state::<Arc<crate::tun::TunCoordinator>>();
    let updates = app.state::<Arc<crate::updates::UpdateService>>();
    if channel.starts_with("local:") {
        return crate::local_edits::dispatch(
            channel, &payload, kernel, models, profiles, overrides,
        )
        .await;
    }
    if channel.starts_with("mitm:") {
        return crate::mitm::dispatch(channel, &payload, kernel, models, profiles, overrides).await;
    }
    if channel.starts_with("core-recovery:") {
        if !payload.as_array().is_some_and(Vec::is_empty) {
            return Err(IpcError::invalid_argument(format!("{channel} 不接受参数")));
        }
        return crate::core_recovery::dispatch(app, channel, kernel, system_proxy, tun).await;
    }
    let mut result = dispatch(
        channel,
        &payload,
        paths,
        settings,
        profiles,
        overrides,
        models,
        usage,
        kernel,
        mihomo,
        desktop,
        metadata,
        startup,
        substore,
        system_proxy,
        tun,
        updates,
    )
    .await;
    if channel.starts_with("profiles:") {
        if let Some(worker) = app.try_state::<Arc<crate::profile_auto_update::ProfileAutoUpdater>>()
        {
            worker.on_command(channel, &payload, &mut result);
        }
    }
    result
}

/// Payload arrays arrive as a JSON array; positional access mirrors the
/// preload's argument order.
/// get() goes through the model coercion so a corrupt file can never leak an
/// unnormalized document to the renderer (the TS ensureLoaded does the same).
fn coerce(model: Value) -> Value {
    if model.is_null() {
        Value::Null
    } else {
        model
    }
}

/// The `{ enhancement: ... }` / `{ config: ... }` snapshot envelope.
fn json_envelope(key: &str, model: Value) -> Value {
    let mut object = serde_json::Map::new();
    object.insert(key.to_string(), model);
    Value::Object(object)
}

/// The app log directory: the installed log service's, else the stable
/// `<app data>/logs` (dev without a data root falls back to a temp path).
fn log_directory(paths: &AppPaths) -> std::path::PathBuf {
    crate::file_log::log_directory().unwrap_or_else(|| match &paths.app_data_root {
        Some(root) => root.join("logs"),
        None => std::env::temp_dir().join("murge-dev-logs"),
    })
}

fn arg(payload: &Value, index: usize) -> Option<&Value> {
    payload.get(index)
}

/// Suggested file name for `logs:save-text`: a bare `.txt`/`.json` name with
/// no directory parts, so the renderer cannot steer the default location.
fn save_text_file_name(raw: Option<&str>) -> String {
    let base = raw
        .unwrap_or_default()
        .rsplit(['/', '\\'])
        .next()
        .unwrap_or_default()
        .chars()
        .filter(|c| !matches!(c, ':' | '*' | '?' | '"' | '<' | '>' | '|') && !c.is_control())
        .collect::<String>();
    let base = base.trim().trim_matches('.').to_string();
    let lower = base.to_ascii_lowercase();
    if base.is_empty() {
        "murge-logs.txt".to_string()
    } else if lower.ends_with(".txt") || lower.ends_with(".json") {
        base
    } else {
        format!("{base}.txt")
    }
}

fn string_arg(payload: &Value, index: usize) -> Option<String> {
    arg(payload, index)
        .and_then(Value::as_str)
        .map(str::to_string)
}

/// Channel dispatch table. Phase 3 slices extend this match; channels that do
/// not yet have a Rust handler fail closed with UNSUPPORTED (never silently
/// no-op), so the renderer sees an honest error during the migration. The
/// `paths` parameter is part of the stable dispatch signature from day one —
/// the log/usage slices (3A) consume it.
#[allow(clippy::too_many_arguments)] // Stable vertical-slice dispatch boundary.
pub async fn dispatch(
    channel: &str,
    payload: &Value,
    _paths: &AppPaths,
    settings: &SettingsStore,
    profiles: &Arc<ProfilesService>,
    overrides: &OverrideService,
    models: &enhancements::ModelStores,
    usage: &usage::UsageHistoryService,
    kernel: &kernel::KernelServices,
    mihomo: &mihomo::MihomoServices,
    desktop: &icons::DesktopServices,
    metadata: &NetworkMetadataService,
    startup: &StartupService,
    substore: &crate::substore::SubStoreService,
    system_proxy: &crate::system_proxy::SystemProxyService,
    tun: &crate::tun::TunCoordinator,
    updates: &crate::updates::UpdateService,
) -> IpcResult {
    match channel {
        "diagnostics:collect" => {
            Ok(
                crate::diagnostics::collect(_paths, settings, models, kernel, system_proxy, tun)
                    .await,
            )
        }
        "logs:read-app" => {
            let dir = log_directory(_paths);
            Ok(
                tokio::task::spawn_blocking(move || crate::log_files::read_app_entries(&dir))
                    .await
                    .unwrap_or_else(|_| serde_json::json!({"entries": [], "modules": []})),
            )
        }
        "app:open-directory" => {
            let directory = string_arg(payload, 0).unwrap_or_default();
            crate::tray::open_named_directory(&directory).map_err(IpcError::invalid_argument)?;
            Ok(Value::Null)
        }
        "logs:open-folder" => {
            crate::tray::open_file_manager(&log_directory(_paths))
                .map_err(IpcError::invalid_argument)?;
            Ok(Value::Null)
        }
        "logs:save-text" => {
            // Use the native save picker for text log and JSON diagnostic exports.
            let name = save_text_file_name(string_arg(payload, 0).as_deref());
            let contents = string_arg(payload, 1).unwrap_or_default();
            let extension = name
                .rsplit('.')
                .next()
                .unwrap_or("txt")
                .to_ascii_lowercase();
            let (filter, title) = if extension == "json" {
                ("JSON", "导出诊断")
            } else {
                ("文本", "导出日志")
            };
            let choice = rfd::AsyncFileDialog::new()
                .set_title(title)
                .set_file_name(&name)
                .add_filter(filter, &[extension.as_str()])
                .save_file()
                .await;
            match choice {
                Some(handle) => {
                    std::fs::write(handle.path(), contents.as_bytes()).map_err(|error| {
                        IpcError::invalid_argument(format!("保存失败：{error}"))
                    })?;
                    Ok(
                        serde_json::json!({ "saved": true, "path": handle.path().to_string_lossy() }),
                    )
                }
                None => Ok(serde_json::json!({ "saved": false })),
            }
        }
        "logs:export-bundle" => {
            // collect() flushes for both export paths and records any gaps.
            let report =
                crate::diagnostics::collect(_paths, settings, models, kernel, system_proxy, tun)
                    .await;
            let dir = log_directory(_paths);
            let generated = chrono::Local::now().format("%Y-%m-%d %H:%M:%S").to_string();
            let bytes = tokio::task::spawn_blocking(move || {
                crate::log_files::build_bundle(&dir, &report, &generated)
            })
            .await
            .map_err(|_| IpcError::invalid_argument("日志包生成失败"))?
            .map_err(|error| IpcError::invalid_argument(format!("日志包生成失败：{error}")))?;
            let choice = rfd::AsyncFileDialog::new()
                .set_title("导出日志包")
                .set_file_name(format!(
                    "murge-logs-{}.zip",
                    chrono::Local::now().format("%Y%m%d-%H%M%S")
                ))
                .add_filter("ZIP", &["zip"])
                .save_file()
                .await;
            match choice {
                Some(handle) => {
                    std::fs::write(handle.path(), &bytes).map_err(|error| {
                        IpcError::invalid_argument(format!("保存失败：{error}"))
                    })?;
                    Ok(
                        serde_json::json!({ "saved": true, "path": handle.path().to_string_lossy() }),
                    )
                }
                None => Ok(serde_json::json!({ "saved": false })),
            }
        }
        "backup:create" => crate::backup::create(_paths, payload).await,
        "backup:preview" => crate::backup::local_preview(_paths, payload).await,
        "backup:restore" => crate::backup::restore(_paths, payload).await,
        "backup:webdav-upload" => crate::backup::webdav_upload(_paths, payload).await,
        "backup:webdav-preview" => crate::backup::webdav_preview(_paths, payload).await,
        "backup:webdav-settings" => crate::backup::webdav_settings(_paths).await,
        "backup:webdav-save" => crate::backup::webdav_save(_paths, payload).await,
        "backup:webdav-forget" => crate::backup::webdav_forget(_paths).await,
        "app:get-brand" => Ok(brand::brand_document()),
        // Desktop integrations (Phase 3C): icons + network interfaces. The
        // TS handlers return null/[] quietly on invalid input — no errors.
        // Shell icon extraction blocks (and initializes COM on its thread),
        // so keep it off the async workers.
        "app:get-process-icon" => {
            let path = string_arg(payload, 0);
            Ok(
                tokio::task::spawn_blocking(move || icons::get_process_icon(path.as_deref()))
                    .await
                    .unwrap_or(Value::Null),
            )
        }
        "app:get-cached-icon" => {
            let key = string_arg(payload, 0);
            let url = string_arg(payload, 1);
            let refresh = payload.get(2).and_then(Value::as_bool).unwrap_or(false);
            Ok(desktop
                .icon_cache
                .get(key.as_deref(), url.as_deref(), refresh)
                .await)
        }
        "app:list-network-interfaces" => Ok(desktop.list_network_interfaces()),
        "app:list-local-addresses" => Ok(desktop.list_local_addresses()),
        // 网关模式: Windows IPv4 forwarding, applied by the privileged service.
        "lan-gateway:get-state" => Ok(crate::lan_gateway::get_state(settings, kernel).await),
        "lan-gateway:set-enabled" => {
            let enabled = arg(payload, 0)
                .and_then(Value::as_bool)
                .ok_or_else(|| IpcError::invalid_argument("enabled must be a boolean"))?;
            let device = string_arg(payload, 1);
            crate::lan_gateway::set_enabled(settings, kernel, enabled, device).await
        }
        // Network (egress) metadata — Phase 3C slice 13. State lives on the
        // app handle (cached, single-flight); the payload tail carries the
        // per-call argument.
        "network-metadata:get-providers" => Ok(metadata.get_providers().await),
        "network-metadata:get-state" => Ok(metadata.get_state().await),
        "network-metadata:select-provider" => {
            let id = crate::network_metadata::parse_provider_id(
                arg(payload, 0).unwrap_or(&Value::Null),
            )?;
            Ok(metadata.select_provider(&id).await?)
        }
        "network-metadata:resolve" => {
            let force = crate::subscription::parse_optional_boolean(arg(payload, 0), "force")?;
            Ok(metadata.resolve(force).await)
        }
        // Sub-Store lifecycle (初步接入) — Phase 3C slice 16.
        "substore:get-state" => Ok(substore.snapshot().await),
        "substore:ensure-running" => Ok(substore.ensure_running().await),
        "substore:stop" => Ok(substore.stop().await),
        "substore:check-update" => Ok(substore.check_update().await),
        "substore:open-external" => {
            let url = crate::substore::parse_sub_store_external_url(
                arg(payload, 0).unwrap_or(&Value::Null),
            )?;
            substore
                .open_external(&url)
                .await
                .map_err(|error| IpcError::code(crate::error::code::UPSTREAM_UNREACHABLE, error))?;
            Ok(Value::Null)
        }
        // 系统代理 — Phase 3D slice 17. The enable/disable handlers are
        // intent-first (the TS appSettings.set before the registry work), and
        // enable starts the kernel when it is not running.
        "system-proxy:get-status" => Ok(system_proxy.get_status_value()),
        "system-proxy:enable" => {
            let _gate = runtime_update_guard().await?;
            settings.set(&crate::settings::AppSettingsPatch(
                serde_json::json!({"systemProxyDesired": true}),
            ));
            if kernel.get_status_value()["phase"].as_str() != Some("running") {
                kernel.start().await?;
            }
            Ok(serde_json::to_value(system_proxy.enable().await?).expect("status serializes"))
        }
        "system-proxy:disable" => {
            let _gate = runtime_update_guard().await?;
            settings.set(&crate::settings::AppSettingsPatch(
                serde_json::json!({"systemProxyDesired": false}),
            ));
            Ok(serde_json::to_value(system_proxy.disable().await?).expect("status serializes"))
        }
        "system-proxy:get-proxy-bypass" => Ok(system_proxy.get_proxy_bypass().await),
        "system-proxy:set-proxy-bypass" => {
            let _gate = runtime_update_guard().await?;
            let policy = crate::system_proxy::parse_proxy_bypass_policy(arg(payload, 0))?;
            Ok(system_proxy.set_proxy_bypass(policy).await?)
        }
        "system-proxy:preview-proxy-bypass" => {
            let policy = crate::system_proxy::parse_proxy_bypass_policy(arg(payload, 0))?;
            Ok(Value::String(
                system_proxy.preview_proxy_bypass(&policy).await,
            ))
        }
        // TUN 生命周期 — Phase 3D slice 18. The coordinator is fully ported;
        // the privileged mutation stays behind the fail-closed gate (the same
        // boundary this Electron build ships). Enable/disable are intent-first.
        "tun:get-status" => Ok(tun.get_status_value()),
        "tun:enable" => {
            // queuedTunGateway parity: a TUN toggle shares THE ONE transition
            // queue with kernel start/stop (the coordinator's own queue only
            // serializes TUN work against itself).
            let _gate = runtime_update_guard().await?;
            // enableTunInner in-place parity: a stopped kernel must be started
            // BEFORE the TUN adapter patches the live device — the elevated
            // runtime and the main kernel cannot share the unified ports, and
            // the TS controller starts it explicitly on this path.
            {
                let phase = kernel.get_status_value()["phase"]
                    .as_str()
                    .unwrap_or_default()
                    .to_string();
                if phase != "running" {
                    if phase == "starting" {
                        return Err(IpcError::code(
                            crate::error::code::KERNEL_RUNNING,
                            "A kernel start is already in progress.",
                        ));
                    }
                    kernel.start().await?;
                }
            }
            settings.set(&crate::settings::AppSettingsPatch(
                serde_json::json!({"tunDesired": true}),
            ));
            // The intent device is the shared stock default ('Mihomo'): the
            // profile model overrides it only when the user actually
            // customized the device (EMPTY_TUN_CONFIG parity).
            let intent = serde_json::json!({
                "schemaVersion": 2,
                "device": "Mihomo",
                "stack": "mixed"
            });
            Ok(serde_json::to_value(tun.enable(&intent).await?).expect("tun status serializes"))
        }
        "tun:disable" => {
            let _gate = runtime_update_guard().await?;
            settings.set(&crate::settings::AppSettingsPatch(
                serde_json::json!({"tunDesired": false}),
            ));
            Ok(serde_json::to_value(tun.emergency_disable().await).expect("tun status serializes"))
        }
        // 应用更新 — Phase 5 slice 19. The gated driver reports the honest
        // "not supported" state (no feed in this build) instead of faking one.
        "updates:get-state" => Ok(updates.get_state_value()),
        "updates:check" => {
            Ok(serde_json::to_value(updates.check().await?).expect("update state serializes"))
        }
        "updates:download" => {
            Ok(serde_json::to_value(updates.download().await?).expect("update state serializes"))
        }
        "updates:install" => {
            let version = match payload.as_array().map(Vec::as_slice) {
                Some([]) => None,
                Some([Value::String(version)])
                    if crate::updates::parse_release_version(version).is_some() =>
                {
                    Some(version.as_str())
                }
                _ => return Err(IpcError::invalid_argument("安装更新时请提供有效的版本号。")),
            };
            // Switching channel clears the staged installer. Admit installation
            // and channel changes in the same order as preference writes.
            let _ordered = settings.preference_queue.lock().await;
            updates.install(version)?;
            Ok(Value::Null)
        }
        // OS login-item state (开机自启) — Phase 4 prep, invoke channels first.
        "startup:get-status" => Ok(startup.get_status().await),
        "startup:set-enabled" => {
            let enabled = arg(payload, 0)
                .and_then(Value::as_bool)
                .ok_or_else(|| IpcError::invalid_argument("startup enabled must be a boolean"))?;
            Ok(startup.set_enabled(enabled).await)
        }
        // 解锁测试 probes — Phase 3C slice 14. The transport goes through the
        // kernel's LIVE mixed port (kernel down fails closed with the typed
        // UPSTREAM_UNREACHABLE copy, never a DIRECT sample).
        "network:unlock-test-all" => {
            let port = resolve_mixed_port(models).await?;
            Ok(Value::Array(
                crate::unlock::sample(|_| crate::unlock::real_probe(port)).await,
            ))
        }
        "network:unlock-test-one" => {
            let name =
                crate::unlock::parse_unlock_service_name(arg(payload, 0).unwrap_or(&Value::Null))?;
            let port = resolve_mixed_port(models).await?;
            Ok(Value::Array(vec![crate::unlock::result_to_value(
                &crate::unlock::detect_service(&name, crate::unlock::real_probe(port)).await,
            )]))
        }
        // 带宽 card: one download + one upload burst through the LIVE mixed
        // port, so it measures the path the current rules pick.
        "network:bandwidth-test" => {
            let port = resolve_mixed_port(models).await?;
            Ok(crate::bandwidth::to_value(
                &crate::bandwidth::run(port).await,
            ))
        }
        "network-metadata:resolve-all" => {
            let force = crate::subscription::parse_optional_boolean(arg(payload, 0), "force")?;
            let ids = arg(payload, 1)
                .map(crate::network_metadata::parse_provider_ids)
                .transpose()?;
            Ok(metadata.resolve_all(force, ids.as_deref()).await)
        }
        "app:get-info" => Ok(app_info::app_info(env!("CARGO_PKG_VERSION"))),
        // 自定义界面样式 (ui-style.json, part of the configuration backup).
        "ui-style:get" => Ok(serde_json::to_value(
            crate::ui_style::store(_paths.app_data_root.as_deref()).get(),
        )
        .expect("ui style serializes")),
        "ui-style:set" => {
            let patch = arg(payload, 0).and_then(Value::as_object).ok_or_else(|| {
                IpcError::invalid_argument("ui-style:set payload must be a JSON object")
            })?;
            let saved = crate::ui_style::store(_paths.app_data_root.as_deref())
                .set(patch)
                .map_err(IpcError::invalid_argument)?;
            Ok(serde_json::to_value(saved).expect("ui style serializes"))
        }
        "app-settings:get" => Ok(serde_json::to_value(settings.get()).expect("settings serialize")),
        "app-settings:set" => {
            // The bridge sends positional args; the patch is args[0].
            let Some(patch) = arg(payload, 0).filter(|v| v.is_object()) else {
                return Err(IpcError::invalid_argument(
                    "app-settings:set payload must be a JSON object",
                ));
            };
            // Keep asynchronous side effects in commit order without taking
            // the mode-transition gate or holding the store lock over await.
            let _ordered = settings.preference_queue.lock().await;
            if crate::updates::install_requested()
                && patch
                    .get("updateIncludeBeta")
                    .and_then(Value::as_bool)
                    .is_some_and(|beta| beta != settings.get().update_include_beta)
            {
                return Err(IpcError::internal("应用正在退出，请稍后重试"));
            }
            let (before, applied) =
                settings
                    .try_set(&AppSettingsPatch(patch.clone()))
                    .map_err(|error| {
                        crate::diag!("[app-settings] save failed: {error}");
                        IpcError::internal(
                            "应用设置未保存，请检查应用数据目录的写入权限和可用空间后重试。",
                        )
                    })?;
            // The tray menu, tooltip and notifications follow the language.
            crate::i18n::apply_setting(&applied.language);
            if applied.auto_check_update != before.auto_check_update {
                updates.apply_polling(applied.auto_check_update);
            }
            // "包括 Beta 版本" moved: drop the other feed's offer and check
            // the new one at once.
            if applied.update_include_beta != before.update_include_beta {
                updates
                    .set_channel(crate::updates::update_channel(applied.update_include_beta))
                    .await;
            }
            // The persisted silent-launch preference moved: the login item's
            // registered arguments must follow (the TS appSettings.onChange
            // hook), best-effort.
            if applied.silent_launch != before.silent_launch {
                startup.refresh_registration().await;
            }
            // The Sub-Store mirrors track every settings change; an actual
            // enable/proxy-mode flip drives stop/restart inside the service.
            substore
                .on_settings(applied.sub_store_enabled, applied.sub_store_use_proxy)
                .await;
            Ok(serde_json::to_value(applied).expect("settings serialize"))
        }

        // --- profiles (Phase 3A) -------------------------------------------
        "profiles:list" => profiles.list(),
        "profiles:set-refresh" => profiles.set_refresh(
            &required_string(payload, 0, "profiles:set-refresh id")?,
            &payload[1],
        ),
        "profiles:get" => profiles.get(&required_string(payload, 0, "profiles:get id")?),
        "profiles:open-file" => {
            // 打开文件: a working copy of the stored YAML in the user's own
            // editor. The stored document only changes when the 配置 page
            // applies a validated save (profiles:read-external + the usual
            // replace-document), so a broken save never reaches the runtime
            // and an editor save is never overwritten by the app.
            let id = required_string(payload, 0, "profiles:open-file id")?;
            let profile = profiles.get(&id)?;
            let root = crate::external_editor::staging_root(_paths.app_data_root.as_deref());
            let (path, kept) = crate::external_editor::stage(
                &root,
                &id,
                profile["meta"]["name"].as_str().unwrap_or_default(),
                profile["document"].as_str().unwrap_or_default(),
            )
            .map_err(IpcError::invalid_argument)?;
            let editor = settings.get().profile_editor;
            crate::external_editor::open(&path, &editor).map_err(IpcError::invalid_argument)?;
            Ok(serde_json::json!({ "keptUnapplied": kept }))
        }
        "profiles:read-external" => {
            let id = required_string(payload, 0, "profiles:read-external id")?;
            crate::profiles::sanitize_id(&id)?;
            let root = crate::external_editor::staging_root(_paths.app_data_root.as_deref());
            Ok(crate::external_editor::read_staged(&root, &id)
                .map_err(IpcError::invalid_argument)?
                .map(Value::String)
                .unwrap_or(Value::Null))
        }
        "profiles:pick-editor" => Ok(crate::external_editor::pick()
            .await
            .map(Value::String)
            .unwrap_or(Value::Null)),
        "profiles:import" => {
            let _gate = runtime_update_guard().await?;
            let request = arg(payload, 0).ok_or_else(|| {
                IpcError::invalid_argument("profiles:import requires a request object")
            })?;
            let activate = request
                .get("activate")
                .and_then(Value::as_bool)
                .unwrap_or(false);
            if let Some(document) = request.get("document").and_then(Value::as_str) {
                profiles
                    .check_semantics(document, ValidationTarget::import(activate))
                    .await?;
            }
            let previous_active = profiles.active_id()?;
            let meta = profiles.import(request)?;
            if activate {
                let result = profile_reload_step(
                    profiles,
                    overrides,
                    models,
                    kernel,
                    system_proxy,
                    mihomo,
                    Some((usage, meta["id"].as_str())),
                    &previous_active,
                    None,
                )
                .await;
                if result.is_err() {
                    restore_active(profiles, &previous_active);
                }
                result?;
            }
            Ok(meta)
        }
        "profiles:import-from-url" => {
            let gate = runtime_update_guard().await?;
            // Positional args: [name?, url, activate?] — the bridge forwards
            // the renderer's arg list; schema validation mirrors
            // shared/schemas/profiles.ts (parseOptionalImportName +
            // parseSubscriptionUrl + parseOptionalBoolean).
            let name =
                crate::subscription::parse_optional_import_name(string_arg(payload, 0).as_deref())?;
            let url =
                crate::subscription::parse_subscription_url(string_arg(payload, 1).as_deref())?;
            let activate = crate::subscription::parse_optional_boolean(payload.get(2), "activate")?;
            // Only explicit activation must retain FIFO order through reload
            // and rollback. An ordinary import may download independently,
            // then re-enter the queue (including the shutdown check) to write.
            let download = profiles.fetch_import(name, url);
            if !activate {
                drop(gate);
                let fetched = download.await?;
                let _gate = runtime_update_guard().await?;
                return profiles.commit_import(fetched, false).await;
            }
            let previous_active = profiles.active_id()?;
            let meta = profiles.commit_import(download.await?, true).await?;
            if let Err(error) = profile_reload_step(
                profiles,
                overrides,
                models,
                kernel,
                system_proxy,
                mihomo,
                Some((usage, meta["id"].as_str())),
                &previous_active,
                None,
            )
            .await
            {
                restore_active(profiles, &previous_active);
                return Err(error);
            }
            Ok(meta)
        }
        "profiles:update-from-source" => {
            let id = required_string(payload, 0, "profiles:update-from-source id")?;
            refresh_subscription(
                &id,
                profiles,
                overrides,
                models,
                kernel,
                system_proxy,
                mihomo,
            )
            .await
        }
        "profiles:activate" => {
            let _gate = runtime_update_guard().await?;
            let id = required_string(payload, 0, "profiles:activate id")?;
            let scene = arg(payload, 1).filter(|v| !v.is_null());
            if let Some(expected) = scene {
                if expected["revision"].as_u64() != Some(profiles.repository.activation()) {
                    return Err(IpcError::invalid_argument(
                        "当前网络或配置已改变，已取消切换。",
                    ));
                }
            }
            if let Some(document) = profiles.get(&id)?["document"].as_str() {
                profiles
                    .check_semantics(document, ValidationTarget::Live(Some(id.clone())))
                    .await?;
            }
            let previous_active = profiles.active_id()?;
            let before = kernel.get_status_value();
            let pending = if previous_active.as_deref() != Some(id.as_str())
                && settings.get().close_on_profile_switch
                && before["phase"] == "running"
            {
                Some(match controller_client(models) {
                    Ok(client) => client.connection_starts(None).await,
                    Err(error) => Err(error),
                })
            } else {
                None
            };
            // Semantic validation and connection enumeration can both block.
            // Check again inside the gate, immediately before changing the pointer.
            if let Some(expected) = scene {
                let (current, _) = crate::network_name::current_scene().await?;
                if !current.is_some_and(|identity| {
                    Some(identity.key.as_str()) == expected["key"].as_str()
                        && identity.binding.as_deref() == expected["binding"].as_str()
                        && expected["automatic"]
                            .as_bool()
                            .is_some_and(|automatic| !automatic || identity.binding.is_some())
                }) || expected["revision"].as_u64() != Some(profiles.repository.activation())
                {
                    return Err(IpcError::invalid_argument(
                        "当前网络或配置已改变，已取消切换。",
                    ));
                }
            }
            let meta = profiles.activate(&id)?;
            let result = profile_reload_step(
                profiles,
                overrides,
                models,
                kernel,
                system_proxy,
                mihomo,
                Some((usage, meta["id"].as_str())),
                &previous_active,
                None,
            )
            .await;
            if result.is_err() {
                restore_active(profiles, &previous_active);
            }
            result?;
            if let Some(expected) = scene {
                let mode = if expected["automatic"] == true {
                    "automatic"
                } else {
                    "confirmed"
                };
                crate::file_log::app_log(
                    crate::file_log::FileLogLevel::Info,
                    "profiles",
                    &format!("action=network-scene mode={mode} result=applied"),
                );
            }
            // A failed hot reload can fall back to a successful restart.
            // Every connection on that replacement core is new.
            if let Some(previous) =
                pending.filter(|_| same_kernel(&before, &kernel.get_status_value()))
            {
                let cleanup = match controller_client(models) {
                    Ok(client) => client.close_previous(previous).await,
                    Err(error) => Err(error),
                };
                if let Err(error) = cleanup {
                    mihomo::cleanup_warning("profile", &error);
                }
            }
            Ok(meta)
        }
        "profiles:delete" => {
            let _gate = runtime_update_guard().await?;
            let id = required_string(payload, 0, "profiles:delete id")?;
            // A 机场 feeds the running config: deleting it would leave its
            // nodes running and the next build without the provider its
            // groups use. Turning 用作机场 off goes through the config gate.
            if crate::local_edits::global()
                .is_some_and(|local| crate::airports::is_airport(&local.settings().airports, &id))
            {
                return Err(IpcError::invalid_argument(
                    "这个订阅正用作机场，请先在详情里关闭「用作机场」再删除",
                ));
            }
            profiles.delete(&id)
        }
        "profiles:rename" => {
            let id = required_string(payload, 0, "profiles:rename id")?;
            let name = string_arg(payload, 1).unwrap_or_default();
            let airport = crate::local_edits::global()
                .is_some_and(|local| crate::airports::is_airport(&local.settings().airports, &id));
            if !airport {
                return profiles.rename(&id, &name);
            }
            // A 机场's name is its provider name: check the running config
            // under the new name first, then reload it.
            let _gate = runtime_update_guard().await?;
            let previous = profiles.get(&id)?["meta"]["name"]
                .as_str()
                .unwrap_or_default()
                .to_string();
            let meta = profiles.rename(&id, &name)?;
            if let Err(error) = profiles.check_active_semantics().await {
                let _ = profiles.rename(&id, &previous);
                return Err(error);
            }
            if let Err(message) =
                live_config::reload_saved_layer(kernel, models, profiles, overrides).await
            {
                crate::diag!("[airports] reload after renaming an airport failed: {message}");
            }
            Ok(meta)
        }
        "profiles:edit-document" => {
            let _gate = runtime_update_guard().await?;
            let raw_edits: Vec<serde_json::Value> = arg(payload, 1)
                .and_then(Value::as_array)
                .cloned()
                .unwrap_or_default();
            let edits: Vec<crate::profiles::ConfigEdit> = raw_edits
                .iter()
                .filter_map(|edit| {
                    Some(crate::profiles::ConfigEdit {
                        key: edit.get("key")?.as_str()?.to_string(),
                        value: edit.get("value")?.as_str()?.to_string(),
                    })
                })
                .collect();
            let id = required_string(payload, 0, "profiles:edit-document id")?;
            profiles
                .check_semantics(
                    &profiles.preview_edit(&id, &edits)?,
                    ValidationTarget::Live(Some(id.clone())),
                )
                .await?;
            let previous_active = profiles.active_id()?;
            let previous_document = profiles.get(&id)?["document"]
                .as_str()
                .unwrap_or_default()
                .to_string();
            let meta = profiles.edit_document(&id, &edits)?;
            // Editing the live profile: its pointer is already the desired
            // one; editing a non-active profile auto-activates it first.
            let was_active = previous_active.as_deref() == Some(id.as_str());
            if !was_active {
                // autoActivateOnEdit: saving an edit to a profile that is not
                // currently active first activates it, so the just-edited
                // document becomes the live one before the kernel reloads.
                profiles.activate(&id)?;
            }
            if let Err(error) = profile_reload_step(
                profiles,
                overrides,
                models,
                kernel,
                system_proxy,
                mihomo,
                Some((usage, meta["id"].as_str())),
                &previous_active,
                Some((&id, &previous_document)),
            )
            .await
            {
                // restoreEdit: restore the document, then the pointer.
                let _ = profiles.restore_document(&id, &previous_document);
                restore_active(profiles, &previous_active);
                let _ = was_active;
                return Err(error);
            }
            let _ = was_active;
            Ok(meta)
        }
        "profiles:replace-document" => {
            let _gate = runtime_update_guard().await?;
            let id = required_string(payload, 0, "profiles:replace-document id")?;
            let document = required_string(payload, 1, "profiles:replace-document YAML")?;
            let previous_active = profiles.active_id()?;
            let target = ValidationTarget::save(&id, previous_active.as_deref());
            let is_live = target != ValidationTarget::Source;
            profiles.check_semantics(&document, target).await?;
            let previous_document = profiles.get(&id)?["document"]
                .as_str()
                .unwrap_or_default()
                .to_string();
            let meta = profiles.replace_document(&id, &document)?;
            // The active profile, or a 机场 whose nodes the active config carries.
            // The active profile may be an airport too: re-checked like any other.
            let is_airport = previous_active.is_some() && airport_in_use(&id);
            if is_live || is_airport {
                if is_airport {
                    check_airport_consumer(profiles, &id, &previous_document).await?;
                }
                if let Err(error) = profile_reload_step(
                    profiles,
                    overrides,
                    models,
                    kernel,
                    system_proxy,
                    mihomo,
                    None,
                    &previous_active,
                    Some((&id, &previous_document)),
                )
                .await
                {
                    let _ = profiles.restore_document(&id, &previous_document);
                    restore_active(profiles, &previous_active);
                    return Err(error);
                }
            }
            // A save that came from 打开文件's working copy is now that copy's
            // base, so a later broken save there is kept for fixing on reopen.
            if let Some(stored) = profiles.get(&id)?["document"].as_str() {
                let root = crate::external_editor::staging_root(_paths.app_data_root.as_deref());
                if let Err(error) =
                    crate::external_editor::note_applied(&root, &id, &document, stored)
                {
                    crate::diag!("[profiles] working copy base for {id} not updated: {error}");
                }
            }
            Ok(meta)
        }
        "profiles:get-source-url" => {
            profiles.get_source_url(&required_string(payload, 0, "profiles:get-source-url id")?)
        }
        "profiles:set-source-url" => profiles.set_source_url(
            &required_string(payload, 0, "profiles:set-source-url id")?,
            &string_arg(payload, 1).unwrap_or_default(),
        ),
        "profiles:validate" => {
            let document = required_string(payload, 0, "profiles:validate YAML")?;
            let target = match arg(payload, 1) {
                None | Some(Value::Null) => ValidationTarget::Source,
                Some(Value::String(id)) => {
                    crate::profiles::sanitize_id(id)?;
                    ValidationTarget::save(id, profiles.active_id()?.as_deref())
                }
                _ => {
                    return Err(IpcError::invalid_argument(
                        "profiles:validate id must be a string",
                    ))
                }
            };
            let mut result = profiles.validate(&document)?;
            if let Some(message) = profiles.semantic_error(&document, target).await? {
                result["ok"] = Value::Bool(false);
                if let Some(issues) = result["issues"].as_array_mut() {
                    issues.push(serde_json::json!({ "severity": "error", "message": message }));
                }
            }
            Ok(result)
        }
        "profiles:get-active-group-order" => profiles.get_active_group_order(),
        "profiles:get-active-provider-catalog" => profiles.get_active_provider_catalog(),
        "profiles:get-provider-content" => {
            // Exact handler shape (handlers.ts): kind validation first, then
            // the mihomo-name parse, then the reader gate. The reader routes
            // through the privileged Go service (named pipe) when composed —
            // otherwise the same INTERNAL copy the Electron build surfaces.
            let raw_kind = arg(payload, 0).and_then(Value::as_str).unwrap_or_default();
            if raw_kind != "proxy" && raw_kind != "rule" {
                return Err(IpcError::code(
                    crate::error::code::INVALID_ARGUMENT,
                    "外部资源类型无效",
                ));
            }
            let name = mihomo::parse_mihomo_name(arg(payload, 1).unwrap_or(&Value::Null))?;
            match &kernel.privileged {
                Some(privileged) => {
                    privileged
                        .client()
                        .get_provider_content(raw_kind, &name)
                        .await
                }
                None => Err(IpcError::code(
                    crate::error::code::INTERNAL,
                    "当前运行方式不支持读取外部资源内容",
                )),
            }
        }
        "profiles:inspect-active-config" => {
            // The same composition the live reload and the `mihomo -t` gate
            // use (overrides + local layer, DNS, sniffer, Tailscale runtime
            // layer, HTTPS 解密), then the kernel listener/controller keys.
            // TUN itself is applied by the privileged service; the flag
            // reports whether it is serving traffic right now.
            let tun_enabled = tun.get_status().phase == "active";
            let profile = profiles.get_active()?;
            if profile.is_null() {
                return Ok(inspection::inspect_active_profile_config(
                    None,
                    "",
                    "",
                    &serde_json::json!({
                        "coreOverride": false, "dnsOverride": false, "snifferOverride": false,
                        "geodataOverride": false, "tunEnabled": tun_enabled
                    }),
                ));
            }
            let document = profile["document"].as_str().unwrap_or_default().to_string();
            let profile_id = profile["meta"]["id"]
                .as_str()
                .unwrap_or_default()
                .to_string();
            let profile_name = profile["meta"]["name"].as_str().map(str::to_string);
            let base = live_config::compose_profile_document(
                &document,
                (!profile_id.is_empty()).then_some(profile_id.as_str()),
                overrides,
                models,
            )?;
            let dns = enhancements::coerce_dns_enhancement(&models.dns.get());
            let sniffer = enhancements::coerce_sniffer_enhancement(&models.sniffer.get());
            let core = models.runtime_core();
            let geodata = enhancements::coerce_geodata_settings(&models.geodata.get());
            // The kernel runtime knobs are staged with the Phase 3B/3D
            // supervisor; until then the core-settings model is the
            // authoritative source (the pre-kernel Electron fallbacks match:
            // mixed-port 7890, controller 9090, secret 64 zeros when absent).
            let secret = core["controllerSecret"].as_str().unwrap_or("");
            let secret = if regex::Regex::new(inspection::SECRET_PATTERN)
                .expect("secret pattern")
                .is_match(secret)
            {
                secret.to_string()
            } else {
                "0".repeat(64)
            };
            let runtime = serde_json::json!({
                "mixedPort": core["mixedPort"],
                "httpPort": if core["enabled"].as_bool() == Some(true) { core["httpPort"].clone() } else { serde_json::json!(0) },
                "socksPort": if core["enabled"].as_bool() == Some(true) { core["socksPort"].clone() } else { serde_json::json!(0) },
                "controllerPort": core["controllerPort"],
                "controllerHost": core["controllerHost"],
                "allowLan": core["allowLan"],
                "controllerPanel": core["controllerPanel"],
                "secret": secret,
                "core": core,
                "geodata": geodata
            });
            let effective = inspection::build_profile_kernel_config(&base, &runtime)?;
            Ok(inspection::inspect_active_profile_config(
                profile_name.as_deref(),
                &document,
                &effective,
                &serde_json::json!({
                    "coreOverride": core["enabled"].as_bool() == Some(true),
                    "dnsOverride": dns["enabled"].as_bool() == Some(true),
                    "snifferOverride": sniffer["enabled"].as_bool() == Some(true),
                    "geodataOverride": geodata["enabled"].as_bool() == Some(true),
                    "tunEnabled": tun_enabled
                }),
            ))
        }

        // --- overrides (Phase 3A) -------------------------------------------
        "overrides:list" => overrides.list(),
        "overrides:create" => {
            let input = arg(payload, 0).ok_or_else(|| {
                IpcError::invalid_argument("overrides:create requires an input object")
            })?;
            apply_override_change(kernel, models, profiles, overrides, mihomo, |o| {
                o.create(input)
            })
            .await
        }
        "overrides:update" => {
            let id = required_string(payload, 0, "overrides:update id")?;
            let input = arg(payload, 1).ok_or_else(|| {
                IpcError::invalid_argument("overrides:update requires an input object")
            })?;
            apply_override_change(kernel, models, profiles, overrides, mihomo, |o| {
                o.update(&id, input)
            })
            .await
        }
        "overrides:remove" => {
            let id = required_string(payload, 0, "overrides:remove id")?;
            apply_override_change(kernel, models, profiles, overrides, mihomo, |o| {
                o.remove(&id)
            })
            .await
        }
        "overrides:set-enabled" => {
            let id = required_string(payload, 0, "overrides:set-enabled id")?;
            let enabled = arg(payload, 1).and_then(Value::as_bool).ok_or_else(|| {
                IpcError::invalid_argument("overrides:set-enabled requires a boolean")
            })?;
            apply_override_change(kernel, models, profiles, overrides, mihomo, |o| {
                o.set_enabled(&id, enabled)
            })
            .await
        }
        "overrides:move" => {
            let id = required_string(payload, 0, "overrides:move id")?;
            let direction = string_arg(payload, 1).unwrap_or_default();
            apply_override_change(kernel, models, profiles, overrides, mihomo, |o| {
                o.move_item(&id, &direction)
            })
            .await
        }
        "overrides:preview" => {
            let revision = profiles.repository.activation();
            let status = kernel.get_status_value();
            let tun_config = enhancements::coerce_tun_config(&models.tun_config.get());
            let device = tun_config["device"].as_str().unwrap_or_default();
            let mut result = overrides.preview(device)?;
            if result["unavailable"] == true {
                return Ok(result);
            }
            if status["phase"] == "running" {
                if let Ok(client) = controller_client(models) {
                    result["live"] =
                        crate::override_service::preview_readback(&client, device).await;
                }
                let current = kernel.get_status_value();
                if current["phase"] != "running"
                    || status["pid"] != current["pid"]
                    || status["startedAt"] != current["startedAt"]
                {
                    result["live"] = Value::Null;
                }
            }
            if profiles.repository.activation() != revision {
                return Err(IpcError::invalid_argument("当前配置已切换，请刷新后重试。"));
            }
            Ok(result)
        }
        "overrides:validate" => overrides.validate(),
        "overrides:last-known-good" => overrides.last_known_good(),
        "overrides:reset-to-last-good" => {
            apply_override_change(kernel, models, profiles, overrides, mihomo, |o| {
                o.reset_to_last_good()
            })
            .await
        }

        // --- typed single-model stores (Phase 3A) ---------------------------
        // get/set return the same envelope shapes the Electron services use;
        // preview renders the block a model would produce (never writes).
        "core-settings:get" => Ok(coerce(enhancements::coerce_core_settings(
            &models.core.get(),
        ))),
        "core-settings:set" => {
            let _gate = runtime_update_guard().await?;
            let input = arg(payload, 0).ok_or_else(|| {
                IpcError::invalid_argument("core-settings:set requires a settings object")
            })?;
            // Plain persist: the TS core gateway is NOT live-wrapped; the
            // controlled keys fold into the runtime document on the next
            // materialization/reload. The one exception is allow-lan (the
            // 概览 局域网设备接管 switch), which mihomo applies live through
            // PATCH /configs: its listeners are re-created on the new bind
            // address without dropping the running core or TUN.
            let previous = enhancements::coerce_core_settings(&models.core.get());
            // This write can also change the controller port or secret. The
            // running process still listens on its pre-change endpoint.
            let live = controller_client(models);
            let next = models.core.set(input, enhancements::coerce_core_settings)?;
            let allow_lan = next["allowLan"].as_bool() == Some(true);
            let changed = previous["allowLan"].as_bool() != Some(allow_lan);
            let running = matches!(
                crate::kernel::KernelStatusSource::kernel_status(kernel)["phase"].as_str(),
                Some("running") | Some("starting")
            );
            if changed && running {
                if let Err(error) = async { set_allow_lan(&live?, allow_lan).await }.await {
                    models
                        .core
                        .set(&previous, enhancements::coerce_core_settings)
                        .map_err(|restore| {
                            IpcError::internal(format!(
                                "{}；无法恢复原设置：{}",
                                error.extract_message(),
                                restore.extract_message()
                            ))
                        })?;
                    return Err(error);
                }
            }
            if changed {
                crate::lan_gateway::sync_allow_lan(kernel, allow_lan).await;
            }
            Ok(next)
        }
        "core-settings:preview" => {
            let input = arg(payload, 0).cloned().unwrap_or(Value::Null);
            Ok(Value::String(enhancements::core_preview_text(&input)))
        }
        "geodata-settings:get" => Ok(coerce(enhancements::coerce_geodata_settings(
            &models.geodata.get(),
        ))),
        "geodata-settings:set" => {
            let _gate = runtime_update_guard().await?;
            let input = arg(payload, 0).ok_or_else(|| {
                IpcError::invalid_argument("geodata-settings:set requires a settings object")
            })?;
            let previous = models.geodata.get();
            let next = models
                .geodata
                .set(input, enhancements::coerce_geodata_settings)?;
            match live_config::LiveConfigReloader::from_ipc(kernel, models, profiles, overrides)?
                .apply_sections(&["geodata"])
                .await
            {
                Ok(_) => Ok(next),
                Err(apply_error) => {
                    let _ = models
                        .geodata
                        .set(&previous, enhancements::coerce_geodata_settings);
                    let reloader = live_config::LiveConfigReloader::from_ipc(
                        kernel, models, profiles, overrides,
                    )?;
                    let _ = reloader.apply_sections(&["geodata"]).await;
                    Err(apply_error)
                }
            }
        }
        "geodata-settings:preview" => {
            let input = arg(payload, 0).cloned().unwrap_or(Value::Null);
            Ok(Value::String(enhancements::geodata_preview_text(&input)))
        }
        "dns:get" => Ok(json_envelope(
            "enhancement",
            coerce(enhancements::coerce_dns_enhancement(&models.dns.get())),
        )),
        "dns:set" => {
            let _gate = runtime_update_guard().await?;
            let input = arg(payload, 0).ok_or_else(|| {
                IpcError::invalid_argument("dns:set requires an enhancement object")
            })?;
            let previous = models.dns.get();
            let next = models
                .dns
                .set(input, enhancements::coerce_dns_enhancement)
                .map(|model| json_envelope("enhancement", model))?;
            // EnhancementApplyCoordinator.update: on a live-application
            // failure roll the persistence back and re-apply the restored
            // model, then propagate the original error.
            match live_config::LiveConfigReloader::from_ipc(kernel, models, profiles, overrides)?
                .apply_sections(&["dns"])
                .await
            {
                Ok(_) => Ok(next),
                Err(apply_error) => {
                    let _ = models
                        .dns
                        .set(&previous, enhancements::coerce_dns_enhancement);
                    let reloader = live_config::LiveConfigReloader::from_ipc(
                        kernel, models, profiles, overrides,
                    )?;
                    let _ = reloader.apply_sections(&["dns"]).await;
                    Err(apply_error)
                }
            }
        }
        "dns:preview" => {
            let input = arg(payload, 0).cloned().unwrap_or(Value::Null);
            Ok(Value::String(enhancements::dns_preview_text(&input)))
        }
        "sniffer:get" => Ok(json_envelope(
            "enhancement",
            coerce(enhancements::coerce_sniffer_enhancement(
                &models.sniffer.get(),
            )),
        )),
        "sniffer:set" => {
            let _gate = runtime_update_guard().await?;
            let input = arg(payload, 0).ok_or_else(|| {
                IpcError::invalid_argument("sniffer:set requires an enhancement object")
            })?;
            let previous = models.sniffer.get();
            let next_model = models
                .sniffer
                .set(input, enhancements::coerce_sniffer_enhancement)?;
            // EnhancementApplyCoordinator.update with the sniffer transition
            // apply: the runtime `sniffing` gate fast path, payload-reload
            // fallback. Rollback transitions FROM the failed model TO the
            // restored one.
            match live_config::LiveConfigReloader::from_ipc(kernel, models, profiles, overrides)?
                .apply_sniffer_transition_if_running(&previous, &next_model)
                .await
            {
                Ok(_) => Ok(json_envelope("enhancement", next_model)),
                Err(apply_error) => {
                    let restored = models
                        .sniffer
                        .set(&previous, enhancements::coerce_sniffer_enhancement);
                    let reloader = live_config::LiveConfigReloader::from_ipc(
                        kernel, models, profiles, overrides,
                    )?;
                    let _ = match &restored {
                        Ok(restored_model) => {
                            reloader
                                .apply_sniffer_transition_if_running(&next_model, restored_model)
                                .await
                        }
                        Err(_) => reloader.apply_sections(&["sniffer"]).await,
                    };
                    Err(apply_error)
                }
            }
        }
        "sniffer:preview" => {
            let input = arg(payload, 0).cloned().unwrap_or(Value::Null);
            Ok(Value::String(enhancements::sniffer_preview_text(&input)))
        }
        "tun-config:get" => Ok(json_envelope(
            "config",
            coerce(enhancements::coerce_tun_config(&models.tun_config.get())),
        )),
        "tun-config:set" => {
            let input = arg(payload, 0).ok_or_else(|| {
                IpcError::invalid_argument("tun-config:set requires a config object")
            })?;
            models
                .tun_config
                .set(input, enhancements::coerce_tun_config)
                .map(|model| json_envelope("config", model))
        }
        "tun-config:preview" => {
            let input = arg(payload, 0).cloned().unwrap_or(Value::Null);
            Ok(Value::String(enhancements::tun_config_preview_text(&input)))
        }

        name if name.starts_with("usage-history:") => {
            let args = payload.as_array().ok_or_else(|| {
                IpcError::invalid_argument(format!("{name} expects an argument array"))
            })?;
            match (name, args.as_slice()) {
                ("usage-history:get-window", [Value::String(window)]) => usage.get_window(window),
                ("usage-history:analysis", [Value::String(window)]) => {
                    let mut report = usage.analysis(window)?;
                    let mut names = serde_json::Map::new();
                    if let Ok(Value::Array(items)) = profiles.list() {
                        for meta in items {
                            if let Some(id) = meta["id"].as_str().filter(|id| report["profiles"].get(id).is_some()) {
                                names.insert(id.to_owned(), meta["name"].clone());
                            }
                        }
                    }
                    report["profileNames"] = Value::Object(names);
                    Ok(report)
                }
                ("usage-history:process-ranking", [Value::String(window)]) => usage.process_ranking(window),
                ("usage-history:rank", [Value::String(window), Value::String(metric), rest @ ..]) if rest.len() <= 1 => {
                    let limit = rest.first().map(|value| value.as_u64()
                        .and_then(|n| usize::try_from(n).ok()).filter(|n| *n > 0)
                        .ok_or_else(|| IpcError::invalid_argument("usage-history:rank limit must be a positive integer"))).transpose()?;
                    usage.rank(window, metric, limit)
                }
                ("usage-history:clear", []) => usage.clear().map(|()| Value::Null),
                ("usage-history:get-capacity", []) => Ok(usage.get_capacity()),
                ("usage-history:hourly", [since]) => since.as_i64().filter(|time| *time >= 0)
                    .map(|since| usage.hourly(since))
                    .ok_or_else(|| IpcError::invalid_argument("usage-history:hourly since must be a non-negative integer in milliseconds")),
                _ => Err(IpcError::invalid_argument(format!("{name}: invalid operation or arguments"))),
            }
        }

        // --- kernel + runtime (Phase 3B) ------------------------------------
        // The supervisor runs with the DisabledKernelResolver port until the
        // artifact pipeline lands: start fails with the exact Electron copy
        // and the status records `failed` + lastError.
        "kernel:get-status" => Ok(kernel.get_status_value()),
        "kernel:start" => {
            let _gate = runtime_update_guard().await?;
            kernel.start().await
        }
        "kernel:stop" => {
            let _gate = runtime_update_guard().await?;
            // The ordered gateway (system-proxy precondition): a user stop,
            // mode switch or shutdown must never leave a dead-port proxy.
            system_proxy.restore_before_kernel_unavailable().await?;
            crate::runtime_intent::stop_kernel_with_tun(kernel, tun).await
        }
        "kernel-manager:get-state" => Ok(kernel.manager.get_state(settings)),
        "kernel-manager:set-enabled" => {
            let enabled = arg(payload, 0).and_then(Value::as_bool).ok_or_else(|| {
                IpcError::invalid_argument("kernel-manager:set-enabled requires a boolean")
            })?;
            Ok(kernel.manager.set_enabled(settings, enabled).await)
        }
        "kernel-manager:set-channel" => {
            let channel = required_string(payload, 0, "kernel-manager:set-channel channel")?;
            Ok(kernel.manager.set_channel(settings, &channel).await)
        }
        "kernel-manager:list-versions" => Ok(kernel.manager.list_versions(settings).await),
        "kernel-manager:install" => {
            let version = required_string(payload, 0, "kernel-manager:install version")?;
            Ok(kernel.manager.install(settings, &version).await)
        }
        "runtime:get-summary" => {
            let active = profiles.get_active()?;
            let profile_name = if active.is_null() {
                None
            } else {
                active["meta"]["name"].as_str().map(str::to_string)
            };
            Ok(kernel::build_runtime_summary(profile_name.as_deref()))
        }
        "runtime:get-external-ip" => Ok(live_config::resolve_external_ip(kernel, models).await),

        // --- mihomo controller REST (Phase 3B) ------------------------------
        // The endpoint/secret come from the core-settings model; with no
        // running kernel the requests fail UPSTREAM_UNREACHABLE, which is the
        // exact typed error the renderer already handles for a stopped kernel.
        "mihomo:get-config" => Ok(controller_client(models)?.get_config().await?),
        "mihomo:patch-config" => {
            let patch = mihomo::parse_config_patch(arg(payload, 0).unwrap_or(&Value::Null))?;
            let client = controller_client(models)?;
            client
                .apply_user_patch(
                    models,
                    &patch,
                    "window",
                    settings.get().close_on_mode_switch,
                )
                .await?;
            Ok(Value::Null)
        }
        "mihomo:global-route" => {
            let data = controller_client(models)?.get_proxies().await?;
            Ok(crate::diagnostics::global_route(&data["proxies"]))
        }
        "network:identity" => {
            let revision = profiles.repository.activation();
            let (scene, offline) = crate::network_name::current_scene().await?;
            if arg(payload, 0).and_then(Value::as_str) == Some("scene") {
                return Ok(serde_json::json!({
                    "key": scene.as_ref().map(|s| &s.key),
                    "binding": scene.as_ref().and_then(|s| s.binding.as_deref()),
                    "revision": revision, "offline": offline
                }));
            }
            Ok(scene.map_or(Value::Null, |s| Value::String(s.key)))
        }
        "mihomo:get-proxies" => Ok(controller_client(models)?.get_proxies().await?),
        "mihomo:select-proxy" => {
            // ProxySelectionGateway parity: the attribution -> PUT -> durable
            // record triple runs inside the profile mutation boundary, so a
            // concurrent activation can never swap the live config between
            // attribution and application.
            let _gate = runtime_update_guard().await?;
            let (group, name) = mihomo::parse_proxy_selection(
                arg(payload, 0).unwrap_or(&Value::Null),
                arg(payload, 1).unwrap_or(&Value::Null),
            )?;
            let profile_id = profiles.active_id()?;
            if let Some(expected) = arg(payload, 2).filter(|v| !v.is_null()) {
                if expected["id"].as_str() != Some(profile_id.as_deref().unwrap_or_default())
                    || expected["revision"].as_u64() != Some(profiles.repository.activation())
                {
                    return Err(IpcError::invalid_argument("当前配置已切换，请刷新后重试。"));
                }
            }
            Ok(mihomo::select_proxy_gateway(
                mihomo,
                &controller_client(models)?,
                profile_id,
                &group,
                &name,
                settings.get().close_on_node_switch,
            )
            .await?)
        }
        "mihomo:get-rules" => Ok(controller_client(models)?.get_rules().await?),
        "mihomo:get-proxy-providers" => {
            Ok(controller_client(models)?.get_proxy_providers().await?)
        }
        "mihomo:refresh-proxy-provider" => {
            let name = mihomo::parse_mihomo_name(arg(payload, 0).unwrap_or(&Value::Null))?;
            Ok(controller_client(models)?
                .refresh_proxy_provider(&name)
                .await?)
        }
        "mihomo:health-check-proxy-provider" => {
            let name = mihomo::parse_mihomo_name(arg(payload, 0).unwrap_or(&Value::Null))?;
            Ok(controller_client(models)?
                .health_check_proxy_provider(&name)
                .await?)
        }
        "mihomo:get-rule-providers" => Ok(controller_client(models)?.get_rule_providers().await?),
        "mihomo:refresh-rule-provider" => {
            let name = mihomo::parse_mihomo_name(arg(payload, 0).unwrap_or(&Value::Null))?;
            Ok(controller_client(models)?
                .refresh_rule_provider(&name)
                .await?)
        }
        "mihomo:upgrade-geo" => Ok(controller_client(models)?.upgrade_geo().await?),
        "mihomo:delay-test" => {
            let name = mihomo::parse_mihomo_name(arg(payload, 0).unwrap_or(&Value::Null))?;
            let timeout = mihomo::parse_delay_options(arg(payload, 1))?
                .unwrap_or(mihomo::DEFAULT_DELAY_TIMEOUT_MS as i64);
            Ok(controller_client(models)?
                .delay_test(&name, None, timeout)
                .await?)
        }
        "mihomo:group-member-delay-test" => {
            let (group, name) = mihomo::parse_proxy_selection(
                arg(payload, 0).unwrap_or(&Value::Null),
                arg(payload, 1).unwrap_or(&Value::Null),
            )?;
            let timeout = mihomo::parse_delay_options(arg(payload, 2))?
                .unwrap_or(mihomo::DEFAULT_DELAY_TIMEOUT_MS as i64);
            // Never hold the runtime update lock across remote probes. An old
            // probe must not turn into a false success or failure after activation.
            let revision = profiles.repository.activation();
            let stale = || IpcError::code("PROFILE_CHANGED", "当前配置已切换，请刷新后重试。");
            if arg(payload, 3).is_some_and(|v| v.as_u64() != Some(revision)) {
                return Err(stale());
            }
            let profile_groups = mihomo::get_group_test_urls_cached(mihomo, revision, || {
                resolve_group_test_urls(profiles, overrides, models)
            });
            let app = settings.get();
            let global_scope = app.delay_test_url_scope == "global";
            let global_url = Some(app.delay_test_url.as_str()).filter(|url| !url.trim().is_empty());
            let result = mihomo::group_member_delay_test_gateway(
                mihomo,
                revision,
                &controller_client(models)?,
                &profile_groups["urls"],
                &profile_groups["providers"],
                global_scope,
                global_url,
                &group,
                &name,
                timeout,
            )
            .await;
            if profiles.repository.activation() != revision {
                return Err(stale());
            }
            result
        }
        "mihomo:group-delay-test" => {
            let name = mihomo::parse_mihomo_name(arg(payload, 0).unwrap_or(&Value::Null))?;
            let timeout = mihomo::parse_delay_options(arg(payload, 1))?
                .unwrap_or(mihomo::DEFAULT_DELAY_TIMEOUT_MS as i64);
            Ok(controller_client(models)?
                .group_delay_test(&name, None, timeout)
                .await?)
        }
        "mihomo:get-connections" => Ok(controller_client(models)?.get_connections().await?),
        "mihomo:close-connection" => {
            let id = mihomo::parse_connection_id(arg(payload, 0).unwrap_or(&Value::Null))?;
            Ok(controller_client(models)?.close_connection(&id).await?)
        }
        "mihomo:dns-query" => {
            let (name, kind) = mihomo::parse_dns_query(
                arg(payload, 0).unwrap_or(&Value::Null),
                arg(payload, 1).unwrap_or(&Value::Null),
            )?;
            Ok(controller_client(models)?.dns_query(&name, &kind).await?)
        }
        "mihomo:flush-dns-cache" => Ok(controller_client(models)?.flush_dns_cache().await?),
        "mihomo:flush-fakeip-cache" => Ok(controller_client(models)?.flush_fakeip_cache().await?),
        "mihomo:internet-latency" => {
            // The INTERNET 延迟 card: gateway RTT + kernel DNS + selected-node
            // chain RTT. Each slot degrades independently to null (never a
            // fake number, never a card-wide error).
            let client = controller_client(models)?;
            let active = profiles.get_active()?;
            let document = if active.is_null() {
                None
            } else {
                Some(active["document"].as_str().unwrap_or_default().to_string())
            };
            let sample = crate::internet_latency::sample(&client, document.as_deref()).await;
            Ok(crate::internet_latency::to_value(&sample))
        }
        "mihomo:logs-snapshot" => {
            let after_seq = mihomo::parse_log_after_seq(arg(payload, 0))?;
            Ok(mihomo.logs_snapshot(after_seq))
        }
        "mihomo:clear-logs" => Ok(serde_json::json!(mihomo.clear_logs())),

        _ => Err(IpcError::unsupported_channel(channel)),
    }
}

/// The controller endpoint: the TS production wiring hardcodes the host and
/// reads the port + secret from the persisted core settings (the kernel's
/// materialized config rebinds at the Phase 3D slice).
/// The kernel's LIVE mixed port for proxied probes — the TS
/// `resolveMixedPort` composition: `config['mixed-port'] ?? null`, every
/// failure (controller down, missing key, port <= 0) fails closed null.
/// An override write as it goes live: serialized with profile switches,
/// checked by the core (`mihomo -t` on the active profile with the new
/// override set; a rejection puts the previous list back), then hot-applied.
/// A failed reload keeps the saved change and hands `reloadError` back, the
/// same contract as `local:save`.
async fn apply_override_change(
    kernel: &kernel::KernelServices,
    models: &enhancements::ModelStores,
    profiles: &Arc<ProfilesService>,
    overrides: &OverrideService,
    mihomo: &mihomo::MihomoServices,
    change: impl FnOnce(&OverrideService) -> Result<Value, IpcError>,
) -> IpcResult {
    let _gate = runtime_update_guard().await?;
    let previous = overrides.checkpoint();
    let mut result = change(overrides)?;
    if overrides.items() == previous.items() {
        return Ok(result);
    }
    if let Err(error) = profiles.check_active_semantics().await {
        if let Err(restore) = overrides.restore_checkpoint(previous) {
            crate::diag!(
                "[overrides] restoring the list after a rejected change failed: {}",
                restore.extract_message()
            );
        }
        return Err(error);
    }
    if let Err(message) = live_config::reload_saved_layer(kernel, models, profiles, overrides).await
    {
        if let Some(map) = result.as_object_mut() {
            map.insert("reloadError".into(), Value::String(message));
        }
    } else if crate::kernel::KernelStatusSource::kernel_status(kernel)["phase"].as_str()
        == Some("running")
    {
        // The full reload recreates the selectors: replay the remembered
        // node picks, as the profile reload path does.
        live_config::restore_selections_after_reload(mihomo, models, profiles).await;
    }
    Ok(result)
}

pub(crate) async fn resolve_mixed_port(
    models: &enhancements::ModelStores,
) -> Result<u16, IpcError> {
    let client = controller_client(models)?;
    let Ok(config) = client.get_config().await else {
        return Err(IpcError::code(
            crate::error::code::UPSTREAM_UNREACHABLE,
            "内核未运行，无法通过当前节点执行解锁测试。",
        ));
    };
    let port = config["mixed-port"].as_i64().unwrap_or(0);
    if port <= 0 || port > u16::MAX as i64 {
        return Err(IpcError::code(
            crate::error::code::UPSTREAM_UNREACHABLE,
            "内核未运行，无法通过当前节点执行解锁测试。",
        ));
    }
    Ok(port as u16)
}

/// The live PATCH body for the allow-lan switch: mihomo only listens on every
/// interface when allow-lan is on AND bind-address is `*` (the same pair the
/// runtime config builders write).
async fn set_allow_lan(client: &mihomo::MihomoClient, enable: bool) -> Result<(), IpcError> {
    let current = client.get_config().await?;
    let previous = current["allow-lan"]
        .as_bool()
        .ok_or_else(|| IpcError::internal("内核未报告局域网访问状态，未修改设置。"))?;
    if previous == enable {
        return Ok(());
    }
    let apply = |value| {
        let current = &current;
        async move {
            let confirmed = client
                .patch_config_from(current, &allow_lan_patch(value))
                .await?;
            if confirmed["allow-lan"] != value {
                return Err(IpcError::internal("内核未应用局域网访问设置。"));
            }
            Ok(())
        }
    };
    if let Err(error) = apply(enable).await {
        // A lost response is ambiguous. Use the original endpoint and known
        // modes for a compensating PATCH even if the latest GET timed out.
        if let Err(rollback) = apply(previous).await {
            return Err(IpcError::internal(format!(
                "{} 无法确认回滚，局域网访问可能仍然开启。请检查监听状态：{}",
                error.extract_message(),
                rollback.extract_message()
            )));
        }
        return Err(error);
    }
    Ok(())
}

fn allow_lan_patch(allow_lan: bool) -> Value {
    serde_json::json!({
        "allow-lan": allow_lan,
        "bind-address": if allow_lan { "*" } else { "127.0.0.1" }
    })
}

pub(crate) fn controller_client(
    models: &enhancements::ModelStores,
) -> Result<mihomo::MihomoClient, IpcError> {
    let core = enhancements::coerce_core_settings(&models.core.get());
    mihomo::MihomoClient::new(
        core["controllerPort"].as_i64().unwrap_or(9090),
        core["controllerSecret"].as_str().unwrap_or_default(),
    )
}

/// `{urls, providers}` per group from the ACTIVE enhanced document
/// (overrides -> DNS -> sniffer, exactly `resolveEnhancedActiveDocument`).
/// Every failure mode fails open to `{}` like the TS resolver.
fn resolve_group_test_urls(
    profiles: &Arc<ProfilesService>,
    overrides: &OverrideService,
    models: &enhancements::ModelStores,
) -> Value {
    let profile = match profiles.get_active() {
        Ok(profile) if !profile.is_null() => profile,
        _ => return serde_json::json!({}),
    };
    let document = profile["document"].as_str().unwrap_or_default().to_string();
    let profile_id = profile["meta"]["id"]
        .as_str()
        .unwrap_or_default()
        .to_string();
    let overridden = match overrides.apply_for_profile(&document, Some(&profile_id)) {
        Ok(text) => text,
        Err(_) => return serde_json::json!({}),
    };
    let dns = enhancements::coerce_dns_enhancement(&models.dns.get());
    let (dns_text, _) = inspection::apply_dns_to_document(&overridden, &dns);
    let sniffer = enhancements::coerce_sniffer_enhancement(&models.sniffer.get());
    let (text, _) = inspection::apply_sniffer_to_document(&dns_text, &sniffer);
    serde_json::json!({
        "urls": mihomo::parse_proxy_group_test_urls(&text),
        "providers": mihomo::parse_proxy_group_providers(&text),
    })
}

fn same_kernel(before: &Value, after: &Value) -> bool {
    before["phase"] == "running"
        && after["phase"] == "running"
        && before["pid"].is_u64()
        && before["pid"] == after["pid"]
        && before["startedAt"].is_string()
        && before["startedAt"] == after["startedAt"]
}

/// Restore the active pointer (the `restoreActive` rollback).
fn restore_active(profiles: &ProfilesService, previous: &Option<String>) {
    match previous {
        Some(previous) => {
            let _ = profiles.activate(previous);
        }
        None => {
            let _ = profiles.deactivate();
        }
    }
}

fn profile_rollback(
    profiles: &Arc<ProfilesService>,
    previous_active: &Option<String>,
    previous_document: Option<(&str, &str)>,
) -> live_config::RollbackActiveFn {
    let profiles = profiles.clone();
    let previous_active = previous_active.clone();
    let document = previous_document.map(|(id, text)| (id.to_owned(), text.to_owned()));
    Arc::new(move || {
        let profiles = profiles.clone();
        let previous_active = previous_active.clone();
        let document = document.clone();
        Box::pin(async move {
            if let Some((id, text)) = document {
                profiles.restore_document(&id, &text)?;
            }
            match previous_active {
                Some(id) => {
                    profiles.activate(&id)?;
                }
                None => {
                    profiles.deactivate()?;
                }
            }
            Ok(())
        })
    })
}

/// Shared manual/automatic subscription transaction, including unchanged-YAML
/// suppression and rollback before any fallback recovery start.
/// True when `id` is marked 用作机场, so the active config carries its nodes.
fn airport_in_use(id: &str) -> bool {
    crate::local_edits::global()
        .is_some_and(|local| crate::airports::is_airport(&local.settings().airports, id))
}

/// A changed 机场 must still give the active config what its groups use,
/// whether or not the core runs (a stopped core reloads nothing): check the
/// active profile as the core would load it, and put the old document back
/// when the core rejects it.
async fn check_airport_consumer(
    profiles: &Arc<ProfilesService>,
    id: &str,
    previous_document: &str,
) -> Result<(), IpcError> {
    if let Err(error) = profiles.check_active_semantics().await {
        let _ = profiles.restore_document(id, previous_document);
        return Err(error);
    }
    Ok(())
}

pub(crate) async fn refresh_subscription(
    id: &str,
    profiles: &Arc<ProfilesService>,
    overrides: &OverrideService,
    models: &enhancements::ModelStores,
    kernel: &kernel::KernelServices,
    system_proxy: &crate::system_proxy::SystemProxyService,
    mihomo: &mihomo::MihomoServices,
) -> IpcResult {
    // Download outside the mode queue: a slow source (up to the fetch
    // timeout) must not hold up node picks, proxy/TUN toggles or quit.
    // Refreshes still serialize with each other, so an overlapping manual
    // and automatic refresh can never commit an older download last.
    static SUBSCRIPTION_REFRESH: tokio::sync::Mutex<()> = tokio::sync::Mutex::const_new(());
    let _refresh = SUBSCRIPTION_REFRESH.lock().await;
    let fetched = profiles.fetch_from_source(id).await?;
    let _gate = runtime_update_guard().await?;
    let previous_active = profiles.active_id()?;
    let target = ValidationTarget::save(id, previous_active.as_deref());
    let is_live = target != ValidationTarget::Source;
    let (meta, snapshot) = profiles.commit_fetched(id, fetched, target).await?;
    // ONLY when the updated profile feeds the live config: the active one,
    // or a 机场 whose nodes the active config carries (`crate::airports`).
    // Updating any other profile must not switch or restart anything.
    // The active profile may be an airport too: its stored nodes feed the
    // provider named after it, so it is re-checked like any other airport.
    let is_airport = previous_active.is_some() && airport_in_use(id);
    let Some(snapshot) = snapshot.filter(|_| is_live || is_airport) else {
        return Ok(meta);
    };
    // Refresh never changes the active pointer. Restore the document and
    // provider metadata together before the core attempts a recovery start.
    let rollback: live_config::RollbackActiveFn = {
        let profiles = profiles.clone();
        Arc::new(move || Box::pin(std::future::ready(profiles.restore_refresh(&snapshot))))
    };
    let applied = async {
        if is_airport {
            profiles.check_active_semantics().await?;
        }
        live_config::reload_active_profile_with_rollback(
            profiles,
            overrides,
            models,
            kernel,
            system_proxy,
            Some(rollback.clone()),
        )
        .await
    }
    .await;
    match applied {
        Ok(true) => live_config::restore_selections_after_reload(mihomo, models, profiles).await,
        Ok(false) => {}
        Err(error) => {
            // Consumer rejection and preflight failures never enter restart.
            rollback().await.map_err(|restore| {
                IpcError::internal(format!(
                    "订阅更新失败（{}），还原原配置及订阅信息也失败（{}）",
                    error.extract_message(),
                    restore.extract_message()
                ))
            })?;
            return Err(error);
        }
    }
    Ok(meta)
}

/// The reloader step of every profile-mutating arm: hot reload first
/// (returning early on success), then the ordered restart fallback; a
/// failure propagates AFTER the caller's document rollback.
#[allow(clippy::too_many_arguments)] // Captured pointer/document form the rollback transaction.
async fn profile_reload_step(
    profiles: &Arc<ProfilesService>,
    overrides: &OverrideService,
    models: &enhancements::ModelStores,
    kernel: &kernel::KernelServices,
    system_proxy: &crate::system_proxy::SystemProxyService,
    mihomo: &mihomo::MihomoServices,
    switch: Option<(&usage::UsageHistoryService, Option<&str>)>,
    previous_active: &Option<String>,
    previous_document: Option<(&str, &str)>,
) -> Result<(), IpcError> {
    let switch = switch.filter(|(_, id)| *id != previous_active.as_deref());
    if let Some((usage, _)) = switch {
        usage.set_profile(None);
    }
    let rollback = profile_rollback(profiles, previous_active, previous_document);
    let result = live_config::reload_active_profile_with_rollback(
        profiles,
        overrides,
        models,
        kernel,
        system_proxy,
        Some(rollback),
    )
    .await;
    if let Some((usage, id)) = switch {
        usage.set_profile(if result.is_ok() {
            id
        } else {
            previous_active.as_deref()
        });
    }
    if matches!(&result, Ok(true)) {
        // The kernel came back up on the (possibly new) active profile:
        // replay that profile's remembered node picks so they survive the
        // reload/restart (best-effort, like the TS `await …restoreSelections()`).
        live_config::restore_selections_after_reload(mihomo, models, profiles).await;
    }
    result.map(|_| ())
}

fn required_string(payload: &Value, index: usize, what: &'static str) -> Result<String, IpcError> {
    string_arg(payload, index)
        .ok_or_else(|| IpcError::invalid_argument(format!("{what} must be a string")))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::profile_service::ProfilesService;
    use crate::settings::SettingsStore;
    use std::sync::Arc;
    use tempfile::TempDir;

    #[test]
    fn profile_cleanup_skips_a_restarted_core_even_if_the_pid_is_reused() {
        let running =
            |pid, start| serde_json::json!({"phase":"running","pid":pid,"startedAt":start});
        let before = running(42, "first");
        assert!(same_kernel(&before, &before));
        assert!(!same_kernel(&before, &running(43, "first")));
        assert!(!same_kernel(&before, &running(42, "second")));
        assert!(!same_kernel(
            &before,
            &serde_json::json!({"phase":"stopped"})
        ));
        assert!(!same_kernel(&Value::Null, &Value::Null));
    }

    #[test]
    fn save_text_file_name_strips_directories_and_keeps_text_extensions() {
        assert_eq!(
            save_text_file_name(Some("mihomo-logs-1.txt")),
            "mihomo-logs-1.txt"
        );
        assert_eq!(
            save_text_file_name(Some("murge-diagnostics.json")),
            "murge-diagnostics.json"
        );
        assert_eq!(save_text_file_name(Some("..\\..\\evil.txt")), "evil.txt");
        assert_eq!(save_text_file_name(Some("C:/Windows/x.exe")), "x.exe.txt");
        assert_eq!(save_text_file_name(Some("a:b?.txt")), "ab.txt");
        assert_eq!(save_text_file_name(None), "murge-logs.txt");
        assert_eq!(save_text_file_name(Some("...")), "murge-logs.txt");
    }

    struct Fixture {
        _temp: TempDir,
        paths: AppPaths,
        settings: SettingsStore,
        profiles: Arc<ProfilesService>,
        overrides: OverrideService,
        models: enhancements::ModelStores,
        usage: usage::UsageHistoryService,
        kernel: kernel::KernelServices,
        mihomo: mihomo::MihomoServices,
        desktop: icons::DesktopServices,
        metadata: NetworkMetadataService,
        startup: StartupService,
        substore: crate::substore::SubStoreService,
        system_proxy: crate::system_proxy::SystemProxyService,
        tun: crate::tun::TunCoordinator,
        updates: crate::updates::UpdateService,
    }

    fn test_updates_service() -> crate::updates::UpdateService {
        crate::updates::UpdateService::new(std::sync::Arc::new(
            crate::updates::GatedUpdaterDriver::new(),
        ))
    }

    fn test_tun_coordinator() -> crate::tun::TunCoordinator {
        crate::tun::TunCoordinator::new(
            std::sync::Arc::new(crate::tun::GatedTunMutationAdapter),
            true,
        )
    }

    fn test_system_proxy_service() -> crate::system_proxy::SystemProxyService {
        crate::system_proxy::SystemProxyService::new(
            std::sync::Arc::new(crate::system_proxy::FakeSystemProxyAdapter::new()),
            crate::system_proxy::static_probe(crate::system_proxy::Target {
                host: crate::system_proxy::SYSTEM_PROXY_LOOPBACK_HOST.to_string(),
                port: 7890,
            }),
            std::sync::Arc::new(crate::system_proxy::InMemoryBackupStore::new()),
            std::sync::Arc::new(crate::system_proxy::InMemoryBypassStore::new()),
            "ipc-fixture".to_string(),
        )
    }

    fn test_substore_service() -> crate::substore::SubStoreService {
        crate::substore::SubStoreService::new(crate::substore::SubStoreDeps {
            base_dir: std::env::temp_dir().join("murge-substore-fixture"),
            brand_name: "Murge".to_string(),
            on_log: None,
            get_mixed_port: Box::new(|| None),
            create_worker: None,
            fetch_fn: Some(std::sync::Arc::new(
                |_request: crate::substore::FetchRequest| {
                    Box::pin(async { Err("fixture transport disabled".to_string()) })
                },
            )),
            find_free_port: None,
            settings: std::sync::Arc::new(|| {
                Box::pin(async { crate::settings::AppSettings::default() })
                    as futures_util::future::BoxFuture<'static, crate::settings::AppSettings>
            }),
            pinned_digests: (
                crate::substore::SUB_STORE_BACKEND_DEFAULT_DIGEST.to_string(),
                crate::substore::SUB_STORE_FRONTEND_DEFAULT_DIGEST.to_string(),
            ),
        })
    }

    fn test_startup_service() -> StartupService {
        StartupService::new(crate::startup::ScheduledTaskStartupAdapter::with_runner(
            false,
            std::sync::Arc::new(|_c: String, _a: Vec<String>| {
                Box::pin(async { Ok(crate::startup::RunResult::default()) })
            }),
            std::sync::Arc::new(|| false),
        ))
    }

    fn fixtures() -> Fixture {
        let temp = TempDir::new().unwrap();
        let paths = AppPaths {
            app_data_root: None,
            profile_root: None,
        };
        let settings = SettingsStore::new(None);
        let profiles = Arc::new(ProfilesService::for_development(temp.path()));
        let overrides = OverrideService::new(None);
        let models = enhancements::ModelStores::new(None);
        let usage = usage::UsageHistoryService::new(usage::UsageHistoryStore::in_memory());
        let kernel = kernel::KernelServices::new();
        let mihomo = mihomo::MihomoServices::new(temp.path().to_path_buf().into());
        let desktop = icons::DesktopServices::new(temp.path().to_path_buf().join("icon-cache"));
        Fixture {
            _temp: temp,
            paths,
            settings,
            profiles,
            overrides,
            models,
            usage,
            kernel,
            mihomo,
            desktop,
            metadata: NetworkMetadataService::new(),
            startup: test_startup_service(),
            substore: test_substore_service(),
            system_proxy: test_system_proxy_service(),
            tun: test_tun_coordinator(),
            updates: test_updates_service(),
        }
    }

    #[tokio::test]
    async fn serves_brand_document_from_the_checked_in_file() {
        let f = fixtures();
        let brand = dispatch(
            "app:get-brand",
            &Value::Null,
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap();
        assert_eq!(brand["appId"], "io.murge.desktop");
        assert_eq!(brand["protocolScheme"], "murge");
    }

    #[tokio::test]
    async fn serves_app_info_in_electron_vocabulary() {
        let f = fixtures();
        let info = dispatch(
            "app:get-info",
            &Value::Null,
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap();
        assert_eq!(info["version"], env!("CARGO_PKG_VERSION"));
        assert!(matches!(
            info["platform"].as_str(),
            Some("win32") | Some("darwin") | Some("linux") | Some("other")
        ));
    }

    #[tokio::test]
    async fn updates_install_checks_arguments_before_requesting_shutdown() {
        let f = fixtures();
        for args in [
            serde_json::json!([null]),
            serde_json::json!([""]),
            serde_json::json!(["latest"]),
            serde_json::json!(["1.2.3", true]),
        ] {
            let error = call_dispatch(&f, "updates:install", args)
                .await
                .unwrap_err();
            assert_eq!(error.parts().0, "INVALID_ARGUMENT");
        }
        for args in [serde_json::json!([]), serde_json::json!(["1.2.2-beta.6"])] {
            let error = call_dispatch(&f, "updates:install", args)
                .await
                .unwrap_err();
            assert_eq!(error.parts().0, "UNSUPPORTED");
        }
    }

    #[tokio::test]
    async fn settings_dispatch_rejects_invalid_input_and_failed_persistence() {
        let mut f = fixtures();
        let root = f._temp.path().join("blocked-settings");
        std::fs::write(&root, "not a directory").unwrap();
        f.settings = SettingsStore::new(Some(root));
        let before = f.settings.get();
        let invalid = call_dispatch(&f, "app-settings:set", serde_json::json!([null]))
            .await
            .unwrap_err();
        assert_eq!(invalid.parts().0, crate::error::code::INVALID_ARGUMENT);
        let patch = serde_json::json!([{"closeToTray": false}]);
        let error = call_dispatch(&f, "app-settings:set", patch)
            .await
            .unwrap_err();
        assert_eq!(error.parts().0, crate::error::code::INTERNAL);
        assert_eq!(f.settings.get(), before);
    }

    #[tokio::test]
    async fn settings_round_trip_through_the_dispatch() {
        let f = fixtures();
        let before = dispatch(
            "app-settings:get",
            &Value::Null,
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap();
        assert_eq!(before["closeToTray"], true);
        let after = dispatch(
            "app-settings:set",
            &serde_json::json!([{ "closeToTray": false }]),
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap();
        assert_eq!(after["closeToTray"], false);
        // kernelEnabled is forced true (deprecated field).
        assert_eq!(after["kernelEnabled"], true);
    }

    #[tokio::test]
    async fn profile_channels_flow_through_the_dispatch() {
        let f = fixtures();
        let list = dispatch(
            "profiles:list",
            &Value::Null,
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap();
        assert_eq!(list, serde_json::json!([]));
        let meta = dispatch(
            "profiles:import",
            &serde_json::json!([{ "name": "Home", "document": "port: 7890\n", "source": { "type": "manual" } }]),
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo, &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        ).await
        .unwrap();
        assert_eq!(meta["name"], "Home");
        let id = meta["id"].as_str().unwrap().to_string();
        let profile = dispatch(
            "profiles:get",
            &serde_json::json!([id]),
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap();
        assert_eq!(profile["document"], "port: 7890\n");
        let meta = dispatch(
            "profiles:activate",
            &serde_json::json!([id]),
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap();
        assert_eq!(meta["active"], true);
    }

    #[tokio::test]
    async fn a_slow_inactive_import_leaves_the_runtime_queue_free_and_keeps_its_source() {
        use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
        use tokio::net::TcpListener;
        use tokio::time::{timeout, Duration};

        // Only the preferred route answers, and only after another runtime
        // operation has moved the active pointer while the response is pending.
        let origin = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let url = format!(
            "http://{}/sub?token=private-fixture",
            origin.local_addr().unwrap()
        );
        let proxy = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let route = format!("http://{}", proxy.local_addr().unwrap());
        let mut f = fixtures();
        Arc::get_mut(&mut f.profiles).unwrap().set_fetcher(
            crate::subscription::SubscriptionFetcher::for_testing(Arc::new(|_| vec![]), 5000, 4096)
                .with_proxy(Arc::new(move || {
                    let route = route.clone();
                    Box::pin(async move { Some(route) })
                })),
        );
        let import = call_dispatch(
            &f,
            "profiles:import-from-url",
            serde_json::json!(["", url, false]),
        );
        let respond = async {
            let (mut stream, _) = proxy.accept().await.unwrap();
            let mut request = String::new();
            BufReader::new(&mut stream)
                .read_line(&mut request)
                .await
                .unwrap();
            assert!(request.contains(&url));
            let _gate = runtime_update_guard().await.unwrap();
            assert_eq!(f.profiles.list().unwrap(), serde_json::json!([]));
            let chosen = f
                .profiles
                .import(&serde_json::json!({
                    "name": "chosen", "document": "port: 7890\n", "activate": true
                }))
                .unwrap();
            let body = "proxies: []\nrules: [MATCH,DIRECT]\n";
            let response = format!(
                "HTTP/1.1 200 OK\r\nContent-Disposition: attachment; filename=remote.yaml\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}", body.len()
            );
            stream.write_all(response.as_bytes()).await.unwrap();
            chosen
        };
        let (meta, chosen) = timeout(Duration::from_secs(4), async {
            tokio::join!(import, respond)
        })
        .await
        .expect("the HTTP request must not own the runtime mutex");
        let meta = meta.unwrap();
        assert_eq!(meta["name"], "remote");
        assert_eq!(meta["active"], false);
        assert_eq!(f.profiles.get_active().unwrap()["meta"]["id"], chosen["id"]);
        assert!(!meta.to_string().contains("private-fixture"));
        assert_eq!(
            f.profiles
                .get_source_url(meta["id"].as_str().unwrap())
                .unwrap(),
            url
        );
    }

    #[tokio::test]
    async fn subscription_channels_flow_through_the_dispatch() {
        use crate::subscription::SubscriptionFetcher;
        // A loopback stub answers both the import and the update fetch.
        let (base, _server) = crate::subscription::test_support::start_http_stub(
            200,
            // RFC 5987 extended form (percent-encoded, ASCII on the wire) —
            // what real providers send for non-ASCII filenames.
            vec![("content-disposition", "attachment; filename*=UTF-8''%E6%9C%BA%E5%9C%BA%E8%AE%A2%E9%98%85.yaml".to_string())],
            "mixed-port: 7890\nproxies:\n  - name: node-01\n    server: 127.0.0.1\nrules:\n  - MATCH,DIRECT\n".to_string(),
        );
        let temp = TempDir::new().unwrap();
        let icon_root = temp.path().to_path_buf().join("icon-cache");
        let profiles = ProfilesService::for_development(temp.path()).with_fetcher(
            SubscriptionFetcher::for_testing(
                std::sync::Arc::new(|_| Vec::new()),
                5000,
                1024 * 1024,
            ),
        );
        let profiles = Arc::new(profiles);
        let f = Fixture {
            _temp: temp,
            paths: AppPaths {
                app_data_root: None,
                profile_root: None,
            },
            settings: SettingsStore::new(None),
            profiles: profiles.clone(),
            overrides: OverrideService::new(None),
            models: enhancements::ModelStores::new(None),
            usage: usage::UsageHistoryService::new(usage::UsageHistoryStore::in_memory()),
            kernel: kernel::KernelServices::new(),
            mihomo: mihomo::MihomoServices::new(None),
            desktop: icons::DesktopServices::new(icon_root),
            metadata: NetworkMetadataService::new(),
            startup: StartupService::new(crate::startup::ScheduledTaskStartupAdapter::with_runner(
                false,
                std::sync::Arc::new(|_c: String, _a: Vec<String>| {
                    Box::pin(async { Ok(crate::startup::RunResult::default()) })
                }),
                std::sync::Arc::new(|| false),
            )),
            substore: test_substore_service(),
            system_proxy: test_system_proxy_service(),
            tun: test_tun_coordinator(),
            updates: test_updates_service(),
        };
        // Import from URL: the empty name falls back to the response filename.
        let meta = dispatch(
            "profiles:import-from-url",
            &serde_json::json!(["", format!("{base}/sub"), true]),
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap();
        assert_eq!(meta["name"], "机场订阅");
        assert_eq!(meta["active"], true, "activate=true moved the pointer");
        assert_eq!(meta["source"]["type"], "url");
        // The private raw URL went to the source store; meta keeps the display form.
        let id = meta["id"].as_str().unwrap().to_string();
        assert_eq!(
            dispatch(
                "profiles:get-source-url",
                &serde_json::json!([id]),
                &f.paths,
                &f.settings,
                &f.profiles,
                &f.overrides,
                &f.models,
                &f.usage,
                &f.kernel,
                &f.mihomo,
                &f.desktop,
                &f.metadata,
                &f.startup,
                &f.substore,
                &f.system_proxy,
                &f.tun,
                &f.updates
            )
            .await
            .unwrap(),
            serde_json::json!(format!("{base}/sub"))
        );
        // Update from source: same channel chain replaces the document.
        let updated = dispatch(
            "profiles:update-from-source",
            &serde_json::json!([id]),
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap();
        assert_eq!(updated["name"], "机场订阅");
        // Schema gate: a non-http URL is rejected before any fetch.
        let error = dispatch(
            "profiles:import-from-url",
            &serde_json::json!(["x", "ftp://example.com/sub"]),
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap_err();
        assert!(
            error.0.contains("subscription URL must use http or https"),
            "{}",
            error.0
        );
    }

    #[tokio::test]
    async fn internet_latency_samples_through_the_mock_controller() {
        use crate::mihomo::mock_controller::MockServer;
        // The mock controller serves the proxy map + delay endpoint; DNS is
        // NOT served so the slot degrades to the system fallback (loopback CI
        // has no 1.1.1.1 route guarantee — the system probe returns false on
        // failure, and the slot reads null either way; the gateway slot is
        // environment-dependent and only shape-checked).
        let server = MockServer::start("s3cret", |method, path, _body| {
            match (method, path) {
            ("GET", "/proxies") if !path.contains("/delay") && !path.contains("/dns") => (
                200,
                r#"{"proxies":{"节点选择":{"type":"Selector","name":"节点选择","now":"香港 01"},"香港 01":{"type":"Shadowsocks","name":"香港 01"}}}"#.to_string(),
            ),
            // The delay path carries a query string; prefix-match it.
            (_, p) if p.starts_with("/proxies/%E9%A6%99%E6%B8%AF%2001/delay") => (200, r#"{"delay":220}"#.to_string()),
            (_, p) if p.starts_with("/dns/query") => (500, String::new()),
            _ => (404, String::new()),
        }
        });
        let temp = TempDir::new().unwrap();
        let profiles = ProfilesService::for_development(temp.path());
        profiles
            .import(&serde_json::json!({
                "name": "Home",
                "document": "mixed-port: 7890\nproxy-groups:\n  - name: 节点选择\n    type: select\n    proxies:\n      - 香港 01\n",
                "source": { "type": "manual" },
                "activate": true
            }))
            .unwrap();
        let mut core =
            enhancements::coerce_core_settings(&enhancements::ModelStores::new(None).core.get());
        if let Some(object) = core.as_object_mut() {
            object.insert("controllerPort".into(), serde_json::json!(server.port));
            object.insert("controllerSecret".into(), serde_json::json!("s3cret"));
        }
        let models = enhancements::ModelStores::new(None);
        models
            .core
            .set(&core, enhancements::coerce_core_settings)
            .unwrap();
        let f = Fixture {
            _temp: temp,
            paths: AppPaths {
                app_data_root: None,
                profile_root: None,
            },
            settings: SettingsStore::new(None),
            profiles: Arc::new(profiles),
            overrides: OverrideService::new(None),
            models,
            usage: usage::UsageHistoryService::new(usage::UsageHistoryStore::in_memory()),
            kernel: kernel::KernelServices::new(),
            mihomo: mihomo::MihomoServices::new(None),
            desktop: icons::DesktopServices::new(std::env::temp_dir().join("icon-cache-test")),
            metadata: NetworkMetadataService::new(),
            startup: StartupService::new(crate::startup::ScheduledTaskStartupAdapter::with_runner(
                false,
                std::sync::Arc::new(|_c: String, _a: Vec<String>| {
                    Box::pin(async { Ok(crate::startup::RunResult::default()) })
                }),
                std::sync::Arc::new(|| false),
            )),
            substore: test_substore_service(),
            system_proxy: test_system_proxy_service(),
            tun: test_tun_coordinator(),
            updates: test_updates_service(),
        };
        let sample = dispatch(
            "mihomo:internet-latency",
            &Value::Null,
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap();
        // The proxy slot followed the DECLARED order (节点选择 -> 香港 01) and
        // carries the controller-reported delay.
        assert_eq!(sample["proxyMs"], 220, "{}", sample);
        assert_eq!(sample["proxyNode"], "香港 01");
        // Gateway + DNS slots are present (numbers or nulls — environment
        // dependent on CI), never missing.
        for key in ["gatewayMs", "dnsMs", "proxyMs", "proxyNode"] {
            assert!(sample.get(key).is_some(), "missing {key}");
        }
        // Every numeric slot that IS present is a real number (never a fake
        // placeholder).
        for key in ["gatewayMs", "dnsMs", "proxyMs"] {
            assert!(
                sample[key].is_null() || sample[key].is_u64(),
                "{key}={}",
                sample[key]
            );
        }
    }

    #[tokio::test]
    async fn network_metadata_channels_flow_and_reject_bad_provider_ids() {
        let f = fixtures();
        // Registry: the three shipped providers, function-free wire shape.
        let providers = dispatch(
            "network-metadata:get-providers",
            &Value::Null,
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap();
        let ids: Vec<String> = providers
            .as_array()
            .unwrap()
            .iter()
            .filter_map(|p| p["id"].as_str().map(str::to_string))
            .collect();
        assert_eq!(ids, vec!["ipwhois", "ipapi", "ipinfo"]);
        // Starts idle on the default provider.
        let state = dispatch(
            "network-metadata:get-state",
            &Value::Null,
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap();
        assert_eq!(state["phase"], "idle");
        assert_eq!(state["provider"], "ipwhois");
        // Resolve with no kernel: the typed kernel-not-running error copy.
        let state = dispatch(
            "network-metadata:resolve",
            &serde_json::json!([false]),
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap();
        assert_eq!(state["phase"], "error");
        assert_eq!(state["error"], "内核未运行，无法查询出口信息");
        // Whole-set resolve: every row degrades independently, display order kept.
        let snapshot = dispatch(
            "network-metadata:resolve-all",
            &Value::Null,
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap();
        let results = snapshot["results"].as_array().unwrap();
        assert_eq!(results.len(), 3);
        for result in results {
            assert_eq!(result["state"]["phase"], "error");
        }
        // select-provider: unknown id -> the TS invalid-argument copy.
        let error = dispatch(
            "network-metadata:select-provider",
            &serde_json::json!(["nope"]),
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap_err();
        assert!(
            error.0.starts_with("PROTOCOL_ERROR:INVALID_ARGUMENT::"),
            "{}",
            error.0
        );
        assert!(
            error
                .0
                .contains("invalid network metadata provider: ipwhois, ipapi, ipinfo"),
            "{}",
            error.0
        );
        // select-provider to a valid id resets to idle and reports it.
        let state = dispatch(
            "network-metadata:select-provider",
            &serde_json::json!(["ipapi"]),
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap();
        assert_eq!(state["provider"], "ipapi");
        assert_eq!(state["phase"], "idle");
    }

    #[tokio::test]
    async fn unlock_channels_fail_closed_and_degrade_to_error_rows() {
        use crate::mihomo::mock_controller::MockServer;
        let f = fixtures();
        // No controller: the typed fail-closed copy, never a DIRECT sample.
        let error = dispatch(
            "network:unlock-test-all",
            &Value::Null,
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap_err();
        assert_eq!(
            error.0,
            "PROTOCOL_ERROR:UPSTREAM_UNREACHABLE::内核未运行，无法通过当前节点执行解锁测试。"
        );
        // Invalid service name: the TS invalid-argument list copy.
        let error = dispatch(
            "network:unlock-test-one",
            &serde_json::json!(["未知服务"]),
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap_err();
        assert!(
            error.0.starts_with("PROTOCOL_ERROR:INVALID_ARGUMENT::"),
            "{}",
            error.0
        );
        assert!(error.0.contains("invalid unlock service: ChatGPT, Gemini, Claude, Grok, Netflix, Disney+, TikTok, YouTube, GitHub, Spotify"), "{}", error.0);
        // With a live controller reporting a mixed port, the real probes run
        // through that port (a dead proxy degrades every row to `error` —
        // the honest verdict, never a throw and never a fabricated number).
        let server = MockServer::start("s3cret", |_method, path, _body| {
            if path.starts_with("/configs") {
                (200, r#"{"mixed-port":7897}"#.to_string())
            } else {
                (404, String::new())
            }
        });
        let mut core = enhancements::coerce_core_settings(&f.models.core.get());
        if let Some(object) = core.as_object_mut() {
            object.insert("controllerPort".into(), serde_json::json!(server.port));
            object.insert("controllerSecret".into(), serde_json::json!("s3cret"));
        }
        f.models
            .core
            .set(&core, enhancements::coerce_core_settings)
            .unwrap();
        let results = dispatch(
            "network:unlock-test-all",
            &Value::Null,
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap();
        let rows = results.as_array().unwrap();
        assert_eq!(rows.len(), 10);
        let names: Vec<&str> = rows.iter().filter_map(|row| row["name"].as_str()).collect();
        assert_eq!(
            names,
            vec![
                "ChatGPT", "Gemini", "Claude", "Grok", "Netflix", "Disney+", "TikTok", "YouTube",
                "GitHub", "Spotify"
            ]
        );
        for row in rows {
            assert!(row["status"].is_string(), "{}", row);
            assert!(
                row["region"].is_null() || row["region"].is_string(),
                "{}",
                row
            );
        }
    }

    #[tokio::test]
    async fn provider_content_matches_the_electron_gate_shape() {
        let f = fixtures();
        // Kind validation first (the exact handler order).
        let error = dispatch(
            "profiles:get-provider-content",
            &serde_json::json!(["node", "a"]),
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap_err();
        assert_eq!(error.0, "PROTOCOL_ERROR:INVALID_ARGUMENT::外部资源类型无效");
        // Name parse second.
        let error = dispatch(
            "profiles:get-provider-content",
            &serde_json::json!(["proxy", ""]),
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap_err();
        assert_eq!(
            error.0,
            "PROTOCOL_ERROR:INVALID_ARGUMENT::name must be a non-empty string"
        );
        // The reader itself routes through the privileged Go service — the
        // same INTERNAL copy the Electron build surfaces with no client.
        let error = dispatch(
            "profiles:get-provider-content",
            &serde_json::json!(["proxy", "a"]),
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap_err();
        assert_eq!(
            error.0,
            "PROTOCOL_ERROR:INTERNAL::当前运行方式不支持读取外部资源内容"
        );
    }

    #[tokio::test]
    async fn inspect_active_config_unavailable_without_a_profile() {
        let f = fixtures();
        let inspection = dispatch(
            "profiles:inspect-active-config",
            &Value::Null,
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap();
        assert_eq!(inspection["profileName"], Value::Null);
        assert_eq!(inspection["sections"]["core"]["profileYaml"], "（未配置）");
        assert_eq!(
            inspection["sections"]["tun"]["notes"][0],
            "TUN 当前未启用；启用状态和完整 TUN 参数由应用管理。"
        );
    }

    #[tokio::test]
    async fn inspect_active_config_composes_overrides_and_models() {
        let temp = TempDir::new().unwrap();
        let icon_root = temp.path().to_path_buf().join("icon-cache");
        let profiles = Arc::new(ProfilesService::for_development(temp.path()));
        let profiles_for_import = profiles.clone();
        let imported = profiles_for_import
            .import(&serde_json::json!({
                "name": "Home",
                "document": "proxies: []\nrules:\n  - \"MATCH,A\"\nmixed-port: 1\nsecret: bad\n",
                "source": { "type": "manual" }
            }))
            .unwrap();
        let id = imported["id"].as_str().unwrap().to_string();
        profiles.activate(&id).unwrap();
        let f = Fixture {
            _temp: temp,
            paths: AppPaths {
                app_data_root: None,
                profile_root: None,
            },
            settings: SettingsStore::new(None),
            profiles,
            overrides: OverrideService::new(None),
            models: enhancements::ModelStores::new(None),
            usage: usage::UsageHistoryService::new(usage::UsageHistoryStore::in_memory()),
            kernel: kernel::KernelServices::new(),
            mihomo: mihomo::MihomoServices::new(None),
            desktop: icons::DesktopServices::new(icon_root),
            metadata: NetworkMetadataService::new(),
            startup: StartupService::new(crate::startup::ScheduledTaskStartupAdapter::with_runner(
                false,
                std::sync::Arc::new(|_c: String, _a: Vec<String>| {
                    Box::pin(async { Ok(crate::startup::RunResult::default()) })
                }),
                std::sync::Arc::new(|| false),
            )),
            substore: test_substore_service(),
            system_proxy: test_system_proxy_service(),
            tun: test_tun_coordinator(),
            updates: test_updates_service(),
        };
        // One global override the composition must apply (unified-delay is a
        // CORE_KEYS member, so the core excerpt proves the pipeline ran).
        f.overrides
            .create(&serde_json::json!({
                "name": "Port", "kind": "yaml", "scope": "global", "profileId": null,
                "content": "unified-delay: true\n"
            }))
            .unwrap();
        // DNS enhancement on: the composed effective config must carry it.
        f.models
            .dns
            .set(
                &serde_json::json!({ "enabled": true, "nameserver": ["tls://223.5.5.5"] }),
                enhancements::coerce_dns_enhancement,
            )
            .unwrap();
        let inspection = dispatch(
            "profiles:inspect-active-config",
            &Value::Null,
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap();
        assert_eq!(inspection["profileName"], "Home");
        let core = &inspection["sections"]["core"];
        assert!(
            core["effectiveYaml"]
                .as_str()
                .unwrap()
                .contains("unified-delay: true"),
            "{}",
            core["effectiveYaml"]
        );
        assert!(
            core["effectiveYaml"]
                .as_str()
                .unwrap()
                .contains("mixed-port: 7890"),
            "{}",
            core["effectiveYaml"]
        );
        // The section excerpt masks the secret (exercised by the unit test).
        assert!(
            core["effectiveYaml"]
                .as_str()
                .unwrap()
                .contains("secret: \"********\""),
            "{}",
            core["effectiveYaml"]
        );
        // The DNS excerpt carries the enhancement's nameserver.
        assert!(
            inspection["sections"]["dns"]["effectiveYaml"]
                .as_str()
                .unwrap()
                .contains("tls://223.5.5.5"),
            "{}",
            inspection["sections"]["dns"]["effectiveYaml"]
        );
        assert!(!core["effectiveYaml"]
            .as_str()
            .unwrap()
            .contains("（未配置）"));
        assert_eq!(
            inspection["sections"]["dns"]["notes"][0],
            "DNS 覆写已启用，应用字段优先，未知字段保留。"
        );
    }

    #[tokio::test]
    async fn a_document_the_core_rejects_is_never_imported() {
        let f = fixtures();
        f.profiles
            .set_semantic_validator(Arc::new(|_document, _target| {
                Box::pin(async { Err(IpcError::invalid_argument("proxy group [A] not found")) })
            }));
        let call = |channel: &'static str, payload: Value| {
            let f = &f;
            async move {
                dispatch(
                    channel,
                    &payload,
                    &f.paths,
                    &f.settings,
                    &f.profiles,
                    &f.overrides,
                    &f.models,
                    &f.usage,
                    &f.kernel,
                    &f.mihomo,
                    &f.desktop,
                    &f.metadata,
                    &f.startup,
                    &f.substore,
                    &f.system_proxy,
                    &f.tun,
                    &f.updates,
                )
                .await
            }
        };
        let error = call(
            "profiles:import",
            serde_json::json!([{ "name": "Home", "document": "port: 7890\n", "source": { "type": "manual" } }]),
        )
        .await
        .unwrap_err();
        assert!(error.0.contains("proxy group [A] not found"), "{}", error.0);
        assert_eq!(
            call("profiles:list", Value::Null).await.unwrap(),
            serde_json::json!([])
        );
        let validated = call("profiles:validate", serde_json::json!(["port: 7890\n"]))
            .await
            .unwrap();
        assert_eq!(validated["ok"], false);
    }

    struct ScriptedTun {
        restore_fails: bool,
    }

    impl crate::tun::TunMutationAdapter for ScriptedTun {
        fn recovery_required(&self) -> crate::tun::BoxFut<'_, bool> {
            Box::pin(async { false })
        }
        fn enable(
            &self,
            _intent: &crate::tun::MihomoOwnedTunIntent,
        ) -> crate::tun::BoxFut<'_, Result<crate::tun::TunEnableResult, IpcError>> {
            Box::pin(async { Ok(crate::tun::TunEnableResult::Active { readiness: None }) })
        }
        fn restore(
            &self,
        ) -> crate::tun::BoxFut<'_, Result<crate::tun::TunRestoreResult, IpcError>> {
            let fails = self.restore_fails;
            Box::pin(async move {
                Ok(if fails {
                    crate::tun::TunRestoreResult::RestoreFailed {
                        error_message: "controller unreachable".into(),
                    }
                } else {
                    crate::tun::TunRestoreResult::Restored
                })
            })
        }
    }

    #[tokio::test]
    async fn kernel_stop_takes_an_active_tun_down_first() {
        for restore_fails in [false, true] {
            kernel_stop_with_active_tun(restore_fails).await;
        }
    }

    async fn kernel_stop_with_active_tun(restore_fails: bool) {
        let mut f = fixtures();
        let harness = crate::kernel_process::tests::create_harness();
        crate::kernel_process::tests::start_to_running(&harness).await;
        f.kernel = kernel::KernelServices {
            supervisor: harness.supervisor,
            manager: Arc::new(kernel::KernelManagerService::new()),
            ready: None,
            privileged: None,
            tun: std::sync::OnceLock::new(),
        };
        f.tun = crate::tun::TunCoordinator::new(Arc::new(ScriptedTun { restore_fails }), true);
        f.tun
            .enable(
                &serde_json::json!({ "schemaVersion": 2, "device": "Mihomo", "stack": "mixed" }),
            )
            .await
            .unwrap();
        assert_eq!(f.tun.get_status().phase, "active");
        let status = dispatch(
            "kernel:stop",
            &Value::Null,
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap();
        assert_eq!(status["phase"], "stopped");
        // The next core starts without TUN, so the status must not claim it.
        assert_eq!(f.tun.get_status().phase, "configured");
    }

    #[tokio::test]
    async fn kernel_channels_flow_through_the_dispatch() {
        let f = fixtures();
        let status = dispatch(
            "kernel:get-status",
            &Value::Null,
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap();
        assert_eq!(status["phase"], "stopped");
        let error = dispatch(
            "kernel:start",
            &Value::Null,
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap_err();
        assert!(
            error
                .0
                .starts_with("PROTOCOL_ERROR:UNSUPPORTED::Kernel execution is disabled"),
            "{}",
            error.0
        );
        let status = dispatch(
            "kernel:get-status",
            &Value::Null,
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap();
        assert_eq!(status["phase"], "failed");
        let status = dispatch(
            "kernel:stop",
            &Value::Null,
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap();
        assert_eq!(status["phase"], "stopped");
        let state = dispatch(
            "kernel-manager:get-state",
            &Value::Null,
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap();
        assert_eq!(state["stableVersion"], "v1.19.30");
        // Supported mode (no privileged-service gate in this build): the
        // smart channel persists and the state clears its error.
        let state = dispatch(
            "kernel-manager:set-enabled",
            &serde_json::json!([true]),
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap();
        assert_eq!(state["channel"], "smart");
        assert_eq!(state["error"], Value::Null);
        let state = dispatch(
            "kernel-manager:set-channel",
            &serde_json::json!(["stable"]),
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap();
        assert_eq!(state["channel"], "stable");
        // The scripted seam (never the live GitHub API inside tests).
        let mut f = f;
        let sole = std::sync::Arc::get_mut(&mut f.kernel.manager).expect("sole manager owner");
        sole.fetch_versions = Some(std::sync::Arc::new(|| {
            Box::pin(async { Ok(vec!["v1.19.30".to_string()]) })
        }));
        let state = dispatch(
            "kernel-manager:list-versions",
            &Value::Null,
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap();
        assert_eq!(state["versions"], serde_json::json!(["v1.19.30"]));
        assert_eq!(state["versionsLoading"], false);
        // Invalid tags are rejected before any network work.
        let state = dispatch(
            "kernel-manager:install",
            &serde_json::json!(["latest"]),
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap();
        assert_eq!(state["error"], "无效的版本号：latest");
    }

    #[tokio::test]
    async fn runtime_summary_reflects_the_active_profile() {
        let f = fixtures();
        let summary = dispatch(
            "runtime:get-summary",
            &Value::Null,
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap();
        assert_eq!(summary["profileName"], "Murge Default");
        let imported = dispatch(
            "profiles:import",
            &serde_json::json!([{ "name": "Home", "document": "port: 7890\n", "source": { "type": "manual" } }]),
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo, &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        ).await
        .unwrap();
        dispatch(
            "profiles:activate",
            &serde_json::json!([imported["id"]]),
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap();
        let summary = dispatch(
            "runtime:get-summary",
            &Value::Null,
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap();
        assert_eq!(summary["profileName"], "Home");
        let external = dispatch(
            "runtime:get-external-ip",
            &Value::Null,
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap();
        assert_eq!(external, Value::Null);
    }

    #[tokio::test]
    async fn unknown_channels_fail_closed_with_unsupported() {
        let f = fixtures();
        let error = dispatch(
            "kernel:start",
            &Value::Null,
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap_err();
        assert!(
            error.0.starts_with("PROTOCOL_ERROR:UNSUPPORTED::"),
            "{}",
            error.0
        );
    }

    #[tokio::test]
    async fn non_string_arguments_fail_with_invalid_argument() {
        let f = fixtures();
        let error = dispatch(
            "profiles:get",
            &serde_json::json!([42]),
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap_err();
        assert!(error.0.contains("INVALID_ARGUMENT"), "{}", error.0);
    }

    #[tokio::test]
    async fn dns_set_patches_the_live_core_and_rolls_back_on_failure() {
        let mut f = fixtures();
        // No kernel running: the patch defers (Ok) and the model persists.
        let result = dispatch(
            "dns:set",
            &serde_json::json!([{ "enabled": true }]),
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap();
        assert_eq!(result["enhancement"]["enabled"], true);
        // Rollback path: force a live failure by pointing the controller at a
        // dead port through the core model, with a fake running kernel.
        let core = enhancements::coerce_core_settings(&f.models.core.get());
        f.models.core.set(
            &serde_json::json!({ "controllerPort": 1, "controllerSecret": core["controllerSecret"] }),
            enhancements::coerce_core_settings,
        )
        .unwrap();
        // The disabled supervisor is never "running", so the patch defers —
        // exercise the rollback via a running harness instead.
        let harness = crate::kernel_process::tests::create_harness();
        crate::kernel_process::tests::start_to_running(&harness).await;
        f.kernel = kernel::KernelServices {
            supervisor: harness.supervisor.clone(),
            manager: std::sync::Arc::new(kernel::KernelManagerService::new()),
            ready: None,
            privileged: None,
            tun: std::sync::OnceLock::new(),
        };
        let before = f.models.dns.get();
        let result = dispatch(
            "dns:set",
            &serde_json::json!([{ "enabled": true }]),
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await;
        // The controller points at port 1 (dead) — the patch fails and the
        // model must roll back to the pre-set value.
        assert!(result.is_err());
        assert_eq!(f.models.dns.get(), before);
    }

    #[tokio::test]
    async fn core_settings_set_patches_allow_lan_live_and_rolls_back_on_failure() {
        let mut f = fixtures();
        macro_rules! set_core {
            ($input:expr) => {
                dispatch(
                    "core-settings:set",
                    &serde_json::json!([$input]),
                    &f.paths,
                    &f.settings,
                    &f.profiles,
                    &f.overrides,
                    &f.models,
                    &f.usage,
                    &f.kernel,
                    &f.mihomo,
                    &f.desktop,
                    &f.metadata,
                    &f.startup,
                    &f.substore,
                    &f.system_proxy,
                    &f.tun,
                    &f.updates,
                )
                .await
            };
        }
        // No kernel running: allow-lan is only persisted.
        let mut core = enhancements::coerce_core_settings(&f.models.core.get());
        core["allowLan"] = serde_json::json!(true);
        let result = set_core!(core.clone()).unwrap();
        assert_eq!(result["allowLan"], true);

        // A running kernel whose controller is dead: the live PATCH fails and
        // the persisted switch rolls back.
        core["controllerPort"] = serde_json::json!(1);
        f.models
            .core
            .set(&core, enhancements::coerce_core_settings)
            .unwrap();
        let harness = crate::kernel_process::tests::create_harness();
        crate::kernel_process::tests::start_to_running(&harness).await;
        f.kernel = kernel::KernelServices {
            supervisor: harness.supervisor.clone(),
            manager: std::sync::Arc::new(kernel::KernelManagerService::new()),
            ready: None,
            privileged: None,
            tun: std::sync::OnceLock::new(),
        };
        let before = f.models.core.get();
        let mut off = core.clone();
        off["allowLan"] = serde_json::json!(false);
        assert!(set_core!(off).is_err());
        assert_eq!(f.models.core.get(), before);

        // Other core keys stay a plain persist even with a running kernel.
        let mut log_level = core.clone();
        log_level["logLevel"] = serde_json::json!("debug");
        let result = set_core!(log_level).unwrap();
        assert_eq!(result["logLevel"], "debug");
        assert_eq!(result["allowLan"], true);
    }

    #[tokio::test]
    async fn lan_readback_failure_restores_the_original_bind_address() {
        use crate::mihomo::mock_controller::MockServer;
        let (tx, rx) = std::sync::mpsc::channel();
        let writes = std::cell::Cell::new(0);
        let server = MockServer::start("test", move |method, path, body| {
            assert_eq!(path, "/configs");
            match method {
                "PATCH" => {
                    writes.set(writes.get() + 1);
                    tx.send(serde_json::from_str::<Value>(body).unwrap())
                        .unwrap();
                    (204, String::new())
                }
                "GET" if writes.get() == 1 => (503, String::new()),
                "GET" => (
                    200,
                    serde_json::json!({"allow-lan":false,"mode":"rule"}).to_string(),
                ),
                _ => (404, String::new()),
            }
        });
        let client = mihomo::MihomoClient::new(server.port, "test").unwrap();
        assert!(set_allow_lan(&client, true).await.is_err());
        let writes: Vec<_> = rx.try_iter().collect();
        assert_eq!(writes.len(), 2);
        assert_eq!(writes[0]["allow-lan"], true);
        assert_eq!(writes[1]["allow-lan"], false);
        assert_eq!(writes[1]["bind-address"], "127.0.0.1");
    }

    #[test]
    fn allow_lan_patch_pairs_the_bind_address() {
        assert_eq!(
            allow_lan_patch(true),
            serde_json::json!({ "allow-lan": true, "bind-address": "*" })
        );
        assert_eq!(
            allow_lan_patch(false),
            serde_json::json!({ "allow-lan": false, "bind-address": "127.0.0.1" })
        );
        assert!(mihomo::parse_config_patch(&allow_lan_patch(true)).is_ok());
        assert!(
            mihomo::parse_config_patch(&serde_json::json!({ "bind-address": "0.0.0.0" })).is_err()
        );
    }

    #[tokio::test]
    async fn inactive_refresh_and_save_validate_the_source_but_activation_validates_layers() {
        use serde_json::json;
        let source = "proxies: []\nrules:\n  - MATCH,DIRECT\n";
        let (url, _server) =
            crate::subscription::test_support::start_http_stub(200, vec![], source.into());
        let mut f = fixtures();
        Arc::get_mut(&mut f.profiles).unwrap().set_fetcher(
            crate::subscription::SubscriptionFetcher::for_testing(
                Arc::new(|_| Vec::new()),
                5000,
                1024 * 1024,
            ),
        );
        let active = f
            .profiles
            .import(&json!({"name":"primary","document":source,"activate":true}))
            .unwrap();
        let overrides = OverrideService::new(None);
        overrides
            .create(&json!({"name":"route","kind":"yaml","scope":"global",
            "content":"+rules:\n  - DOMAIN,example.invalid,Telegram\n"}))
            .unwrap();
        let models = enhancements::ModelStores::new(None);
        models
            .core
            .set(
                &json!({"controllerSecret":"a".repeat(64)}),
                enhancements::coerce_core_settings,
            )
            .unwrap();
        // Exercise production composition. Only the external -t subprocess is simulated.
        f.profiles
            .set_semantic_validator(Arc::new(move |yaml, target| {
                let result =
                    live_config::build_validation_profile(&yaml, &target, &overrides, &models)
                        .and_then(|effective| {
                            if effective.contains("Telegram") || effective.contains("BadGroup") {
                                return Err(crate::profile_check::explain_rule_error(
                                    IpcError::invalid_argument("stdout: proxy rules[0] not found"),
                                    &effective,
                                    &target,
                                ));
                            }
                            Ok(())
                        });
                Box::pin(async move { result })
            }));
        let meta = call_dispatch(&f, "profiles:import-from-url", json!(["other", url, false]))
            .await
            .unwrap();
        let id = meta["id"].as_str().unwrap();
        let validate = |id: &str| call_dispatch(&f, "profiles:validate", json!([source, id]));
        assert_eq!(validate(id).await.unwrap()["ok"], true);
        assert_eq!(
            validate(active["id"].as_str().unwrap()).await.unwrap()["ok"],
            false
        );
        let invalid = call_dispatch(
            &f,
            "profiles:replace-document",
            json!([id, "rules:\n  - MATCH,BadGroup\n"]),
        )
        .await
        .unwrap_err();
        assert!(invalid.0.contains("BadGroup") && invalid.0.contains("原始配置"));
        call_dispatch(
            &f,
            "profiles:replace-document",
            json!([id, "rules:\n  - MATCH,REJECT\n"]),
        )
        .await
        .unwrap();
        call_dispatch(&f, "profiles:update-from-source", json!([id]))
            .await
            .unwrap();
        assert_eq!(f.profiles.get(id).unwrap()["document"], source);
        let error = call_dispatch(&f, "profiles:activate", json!([id]))
            .await
            .unwrap_err();
        assert!(
            error.0.contains("Telegram") && error.0.contains("全局覆写"),
            "{}",
            error.0
        );
        assert_eq!(f.profiles.get_active().unwrap()["meta"]["id"], active["id"]);
    }

    #[tokio::test]
    async fn stale_network_scene_cannot_replace_a_manual_profile_switch() {
        use serde_json::json;
        let f = fixtures();
        let source = "proxies: []\nrules:\n  - MATCH,DIRECT\n";
        let first = f
            .profiles
            .import(&json!({"name":"a","document":source,"activate":true}))
            .unwrap();
        let revision = f.profiles.repository.activation();
        let second = f
            .profiles
            .import(&json!({"name":"b","document":source,"activate":true}))
            .unwrap();
        for expected in [
            json!({"revision":revision,"key":"unknown","automatic":true}),
            json!({"revision":f.profiles.repository.activation(),"key":"unknown","automatic":true}),
        ] {
            let error = call_dispatch(&f, "profiles:activate", json!([first["id"], expected]))
                .await
                .unwrap_err();
            assert!(error.0.contains("已取消切换"));
            assert_eq!(f.profiles.get_active().unwrap()["meta"]["id"], second["id"]);
        }
    }

    #[tokio::test]
    async fn url_import_activation_reloads_the_live_kernel() {
        use crate::system_proxy::{
            static_probe, FakeSystemProxyAdapter, InMemoryBackupStore, InMemoryBypassStore,
            SystemProxyService, Target,
        };
        use serde_json::json;
        let (base, _subscription) = crate::subscription::test_support::start_http_stub(
            200,
            vec![],
            "proxies: []\nrules: [MATCH,DIRECT]\n".into(),
        );
        let mut f = fixtures();
        f.profiles = Arc::new(
            ProfilesService::for_development(f._temp.path()).with_fetcher(
                crate::subscription::SubscriptionFetcher::for_testing(
                    Arc::new(|_| Vec::new()),
                    5000,
                    1024 * 1024,
                ),
            ),
        );
        let reloads = Arc::new(std::sync::atomic::AtomicUsize::new(0));
        let observed = reloads.clone();
        let server = crate::mihomo::mock_controller::MockServer::start(
            "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            move |method, path, _| match (method, path) {
                ("GET", "/configs") => (
                    200,
                    json!({"mode":"rule","tun":{"enable":false}}).to_string(),
                ),
                ("PUT", "/configs") => {
                    if observed.fetch_add(1, std::sync::atomic::Ordering::SeqCst) == 0 {
                        (204, String::new())
                    } else {
                        (400, json!({"message":"rejected replacement"}).to_string())
                    }
                }
                _ => (200, "{}".into()),
            },
        );
        f.models
            .core
            .set(
                &json!({"controllerPort":server.port,"controllerSecret":"a".repeat(64)}),
                enhancements::coerce_core_settings,
            )
            .unwrap();
        let harness = crate::kernel_process::tests::create_harness();
        crate::kernel_process::tests::start_to_running(&harness).await;
        f.kernel = kernel::KernelServices {
            supervisor: harness.supervisor,
            manager: Arc::new(kernel::KernelManagerService::new()),
            ready: None,
            privileged: None,
            tun: std::sync::OnceLock::new(),
        };
        let meta = dispatch(
            "profiles:import-from-url",
            &json!(["remote", base, true]),
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
        .unwrap();
        assert_eq!(f.profiles.get_active().unwrap()["meta"]["id"], meta["id"]);
        assert_eq!(reloads.load(std::sync::atomic::Ordering::SeqCst), 1);
        // The automatic worker uses the same transaction. Unchanged YAML
        // must not reload/bounce the live profile on its periodic checks.
        refresh_subscription(
            meta["id"].as_str().unwrap(),
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.kernel,
            &f.system_proxy,
            &f.mihomo,
        )
        .await
        .unwrap();
        assert_eq!(reloads.load(std::sync::atomic::Ordering::SeqCst), 1);
        // Reject the replacement and prevent the fallback restart. Both
        // the recovery callback and the final error path see this failure.
        let id = meta["id"].as_str().unwrap();
        let mut source = meta["source"].clone();
        source["serverUpdateHours"] = json!(8);
        source["fetchedAt"] = json!(42);
        f.profiles
            .repository
            .replace_from_source(id, "proxies: []\nrules: [MATCH,REJECT]\n", &source)
            .unwrap();
        let before = f.profiles.get_active().unwrap();
        let adapter = Arc::new(FakeSystemProxyAdapter::new());
        let proxy = SystemProxyService::new(
            adapter.clone(),
            static_probe(Target {
                host: "127.0.0.1".into(),
                port: 7890,
            }),
            Arc::new(InMemoryBackupStore::new()),
            Arc::new(InMemoryBypassStore::new()),
            "refresh-test".into(),
        );
        proxy.enable().await.unwrap();
        adapter.fail_restore(true);
        let rejected = refresh_subscription(
            id,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.kernel,
            &proxy,
            &f.mihomo,
        )
        .await;
        assert!(rejected.is_err());
        assert_eq!(reloads.load(std::sync::atomic::Ordering::SeqCst), 2);
        assert_eq!(f.profiles.get_active().unwrap(), before);
        adapter.fail_restore(false);
        proxy.disable().await.unwrap();
        f.kernel.stop().await.unwrap();
    }
    #[tokio::test]
    async fn profile_rollback_restores_document_and_pointer_before_recovery() {
        let f = fixtures();
        let old=f.profiles.import(&serde_json::json!({"name":"old","document":"proxies: []\nrules: [MATCH,DIRECT]\n","activate":true})).unwrap();
        let changed=f.profiles.import(&serde_json::json!({"name":"changed","document":"proxies: []\nrules: [MATCH,REJECT]\n"})).unwrap();
        let id = changed["id"].as_str().unwrap();
        let document = f.profiles.get(id).unwrap()["document"]
            .as_str()
            .unwrap()
            .to_owned();
        let previous = Some(old["id"].as_str().unwrap().to_owned());
        let rollback = profile_rollback(&f.profiles, &previous, Some((id, &document)));
        f.profiles
            .replace_document(id, "proxies: []\nrules: [MATCH,DIRECT]\n")
            .unwrap();
        f.profiles.activate(id).unwrap();
        rollback().await.unwrap();
        assert_eq!(f.profiles.get_active().unwrap()["meta"]["id"], old["id"]);
        assert_eq!(f.profiles.get(id).unwrap()["document"], document);
    }

    #[tokio::test]
    async fn invalid_history_arguments_never_clear_or_broaden_a_query() {
        use serde_json::json;
        let f = fixtures();
        f.usage
            .record_traffic(&json!({"timestamp":0,"upTotal":0,"downTotal":0}))
            .unwrap();
        for (op, args) in [
            ("rank", json!(["1h", "up", -1])),
            ("rank", json!(["7d", "up", 0])),
            ("rank", json!(["1h", "total", "5"])),
            ("hourly", json!([1.1])),
            ("hourly", json!([u64::MAX])),
            ("clear", json!([false])),
            ("clear", Value::Null),
        ] {
            let channel = format!("usage-history:{op}");
            let error = call_dispatch(&f, &channel, args).await.unwrap_err();
            assert_eq!(error.parts().0, crate::error::code::INVALID_ARGUMENT);
            assert!(error.parts().1.contains(&channel));
        }
        assert_eq!(f.usage.hourly(0).as_array().unwrap().len(), 1);
        call_dispatch(&f, "usage-history:clear", json!([]))
            .await
            .unwrap();
        assert_eq!(f.usage.hourly(0), json!([]));
    }

    async fn call_dispatch(f: &Fixture, channel: &str, payload: Value) -> IpcResult {
        dispatch(
            channel,
            &payload,
            &f.paths,
            &f.settings,
            &f.profiles,
            &f.overrides,
            &f.models,
            &f.usage,
            &f.kernel,
            &f.mihomo,
            &f.desktop,
            &f.metadata,
            &f.startup,
            &f.substore,
            &f.system_proxy,
            &f.tun,
            &f.updates,
        )
        .await
    }

    #[tokio::test]
    async fn policy_selection_rejects_stale_drawer_even_after_switching_back() {
        let f = fixtures();
        let add = |name| {
            f.profiles
                .import(&serde_json::json!({
                    "name": name, "document": "proxies: []\nrules: [MATCH,DIRECT]\n", "activate": true
                }))
                .unwrap()
        };
        let old = add("old");
        let id = old["id"].as_str().unwrap();
        let selection = serde_json::json!([
            "Route", "A", {"id": id, "revision": f.profiles.repository.activation()}
        ]);
        add("new");
        for back in [false, true] {
            if back {
                f.profiles.activate(id).unwrap();
            }
            let error = call_dispatch(&f, "mihomo:select-proxy", selection.clone())
                .await
                .unwrap_err();
            assert_eq!(error.parts().1, "当前配置已切换，请刷新后重试。");
            let probe =
                serde_json::json!(["Route", "A", {"timeout":5000}, selection[2]["revision"]]);
            let error = call_dispatch(&f, "mihomo:group-member-delay-test", probe)
                .await
                .unwrap_err();
            assert_eq!(error.parts().0, "PROFILE_CHANGED");
        }
    }

    fn override_input(name: &str) -> Value {
        serde_json::json!([{
            "name": name, "kind": "yaml", "scope": "global",
            "content": "rules:\n  - DOMAIN,example.com,DIRECT\n"
        }])
    }

    #[tokio::test]
    async fn override_writes_go_through_the_core_check_and_roll_back_on_rejection() {
        let f = fixtures();
        f.profiles
            .import(&serde_json::json!({
                "name": "active",
                "document": "proxies: []\nrules: [MATCH,DIRECT]\n",
                "activate": true
            }))
            .unwrap();
        // Accepted while no gate is attached (the check cannot run).
        let created = call_dispatch(&f, "overrides:create", override_input("kept"))
            .await
            .unwrap();
        assert_eq!(created["items"].as_array().unwrap().len(), 1);
        assert!(
            created.get("reloadError").is_none(),
            "no core running: nothing to reload"
        );

        let rejected = std::sync::Arc::new(std::sync::atomic::AtomicUsize::new(0));
        let seen = rejected.clone();
        f.profiles
            .set_semantic_validator(std::sync::Arc::new(move |_document, _id| {
                seen.fetch_add(1, std::sync::atomic::Ordering::SeqCst);
                Box::pin(async { Err(IpcError::invalid_argument("mihomo rejected the config")) })
            }));
        let error = call_dispatch(&f, "overrides:create", override_input("refused"))
            .await
            .unwrap_err();
        assert!(
            error.0.contains("mihomo rejected the config"),
            "{}",
            error.0
        );
        assert_eq!(rejected.load(std::sync::atomic::Ordering::SeqCst), 1);
        let items = f.overrides.items();
        assert_eq!(items.len(), 1, "the rejected override was rolled back");
        assert_eq!(items[0].name, "kept");

        // A write that changes nothing does not ask the core again.
        let id = items[0].id.clone();
        call_dispatch(&f, "overrides:move", serde_json::json!([id, "up"]))
            .await
            .unwrap();
        assert_eq!(rejected.load(std::sync::atomic::Ordering::SeqCst), 1);
    }
}
