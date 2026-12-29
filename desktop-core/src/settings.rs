//! Application settings — byte-compatible port of
//! `src/main/app-settings/service.ts` + `src/shared/app-settings.ts`.
//!
//! Contract preserved exactly:
//! - File: `<appDataRoot>/app-settings.json` (Phase 3A writes the real store;
//!   dev keeps an in-memory mirror so tests never touch user data).
//! - Read: missing file -> defaults; corrupt file -> quarantine to
//!   `app-settings.json.corrupt-<epoch-ms>` (evidence is never overwritten),
//!   then defaults.
//! - Parse: per-field type check against defaults (`parseAppSettings` mirror);
//!   `kernelEnabled` is a deprecated field always normalized to true;
//!   `delayTestUrl` accepts only absolute http(s) URLs on the READ path.
//! - Write: mkdir -p, temp file `.app-settings.json.<uuid>.tmp`, 2-space
//!   pretty JSON + trailing newline, atomic rename.
//! - Set: the patch merge mirrors the TS service field-for-field (unknown
//!   fields ignored, invalid values keep current, kernelEnabled forced true).

use std::fs;
use std::io::{self, Write};
use std::path::{Path, PathBuf};
use std::sync::{Mutex, MutexGuard};
use std::time::{SystemTime, UNIX_EPOCH};

use serde::{Deserialize, Serialize};
use uuid::Uuid;

use crate::paths::AppPaths;

pub const APP_SETTINGS_FILE: &str = "app-settings.json";

#[derive(Debug, Clone, Serialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct AppSettings {
    pub auto_start_kernel: bool,
    pub auto_check_update: bool,
    /// "包括 Beta 版本": the updater also offers Beta releases.
    pub update_include_beta: bool,
    pub system_proxy_desired: bool,
    pub tun_desired: bool,
    pub kernel_enabled: bool,
    pub kernel_channel: String,
    pub kernel_specific_version: String,
    pub delay_test_url_scope: String,
    pub delay_test_url: String,
    pub silent_launch: bool,
    pub close_to_tray: bool,
    pub close_on_node_switch: bool,
    pub close_on_profile_switch: bool,
    pub close_on_mode_switch: bool,
    pub proxy_guard: bool,
    pub sub_store_enabled: bool,
    pub sub_store_use_proxy: bool,
    /// 网关模式: keep Windows IPv4 forwarding on for the LAN and TUN adapters.
    pub lan_gateway: bool,
    /// Interface language: "system" (follow Windows), "zh-CN" or "en".
    pub language: String,
    /// The program that 打开文件 opens a profile's YAML with; empty = the
    /// system default app for the file.
    pub profile_editor: String,
    /// Tray menu sections the user switched off (ids of [`TRAY_SECTIONS`]).
    pub tray_hidden_sections: Vec<String>,
}

/// Tray menu sections the user can hide, in menu order. 显示主窗口, the
/// system proxy / TUN switches and 退出 always stay.
pub const TRAY_SECTIONS: [&str; 9] = [
    "copy-terminal-proxy",
    "outbound-mode",
    "groups",
    "network-quality",
    "processes",
    "configuration",
    "modules",
    "open-directory",
    "check-update",
];

/// Known section ids only, deduplicated, in menu order. `None` when the value
/// is not an array (the field keeps its current/default value).
fn parse_tray_sections(value: Option<&serde_json::Value>) -> Option<Vec<String>> {
    let items = value?.as_array()?;
    Some(
        TRAY_SECTIONS
            .iter()
            .filter(|section| items.iter().any(|item| item.as_str() == Some(section)))
            .map(|section| section.to_string())
            .collect(),
    )
}

impl Default for AppSettings {
    fn default() -> Self {
        // Byte-for-byte mirror of DEFAULT_APP_SETTINGS (@shared/app-settings.ts).
        AppSettings {
            auto_start_kernel: true,
            auto_check_update: true,
            update_include_beta: false,
            system_proxy_desired: false,
            tun_desired: false,
            kernel_enabled: true,
            kernel_channel: "stable".into(),
            kernel_specific_version: String::new(),
            delay_test_url_scope: "group".into(),
            delay_test_url: String::new(),
            // 静默启动: login launches stay in the tray (default on).
            silent_launch: true,
            close_to_tray: true,
            close_on_node_switch: true,
            close_on_profile_switch: true,
            close_on_mode_switch: true,
            proxy_guard: true,
            sub_store_enabled: true,
            sub_store_use_proxy: false,
            lan_gateway: false,
            language: "system".into(),
            profile_editor: String::new(),
            tray_hidden_sections: Vec::new(),
        }
    }
}

/// Mirror of TS `parseDelayTestUrl`: absolute http(s) URLs only. Used on the
/// READ path — the TS set() stores the raw string.
pub fn parse_delay_test_url(value: Option<&serde_json::Value>) -> String {
    let Some(value) = value.and_then(|v| v.as_str()) else {
        return String::new();
    };
    let normalized = value.trim();
    if normalized.is_empty() {
        return String::new();
    }
    match url::Url::parse(normalized) {
        Ok(parsed) if parsed.scheme() == "http" || parsed.scheme() == "https" => {
            normalized.to_string()
        }
        _ => String::new(),
    }
}

fn is_valid_channel(value: Option<&serde_json::Value>) -> Option<String> {
    match value.and_then(|v| v.as_str()) {
        Some("stable") | Some("preview") | Some("smart") | Some("specific") => {
            value.map(|v| v.as_str().unwrap_or_default().to_string())
        }
        _ => None,
    }
}

fn is_valid_language(value: Option<&serde_json::Value>) -> Option<String> {
    match value.and_then(|v| v.as_str()) {
        Some(language @ ("system" | "zh-CN" | "en")) => Some(language.to_string()),
        _ => None,
    }
}

fn is_valid_scope(value: Option<&serde_json::Value>) -> Option<String> {
    match value.and_then(|v| v.as_str()) {
        Some("global") => Some("global".into()),
        _ => None, // 'group' or anything else falls back to the default scope
    }
}

/// Mirror of TS `parseAppSettings(raw)`: strict per-field salvage with
/// defaults. `kernelEnabled` is always true (deprecated field, migrated).
pub fn parse_app_settings(document: &serde_json::Value) -> AppSettings {
    let object = match document.as_object() {
        Some(object) => object,
        None => return AppSettings::default(),
    };
    let boolean =
        |key: &str, default: bool| object.get(key).and_then(|v| v.as_bool()).unwrap_or(default);
    let string = |key: &str, default: &str| {
        object
            .get(key)
            .and_then(|v| v.as_str())
            .map(|s| s.to_string())
            .unwrap_or_else(|| default.to_string())
    };
    let defaults = AppSettings::default();
    AppSettings {
        auto_start_kernel: boolean("autoStartKernel", defaults.auto_start_kernel),
        auto_check_update: boolean("autoCheckUpdate", defaults.auto_check_update),
        update_include_beta: boolean("updateIncludeBeta", defaults.update_include_beta),
        system_proxy_desired: boolean("systemProxyDesired", defaults.system_proxy_desired),
        tun_desired: boolean("tunDesired", defaults.tun_desired),
        kernel_enabled: true,
        kernel_channel: is_valid_channel(object.get("kernelChannel"))
            .unwrap_or_else(|| defaults.kernel_channel.clone()),
        kernel_specific_version: string("kernelSpecificVersion", &defaults.kernel_specific_version),
        delay_test_url_scope: is_valid_scope(object.get("delayTestUrlScope"))
            .unwrap_or_else(|| defaults.delay_test_url_scope.clone()),
        delay_test_url: parse_delay_test_url(object.get("delayTestUrl")),
        // 静默启动 toggle: on = login launch stays in the tray, off = the
        // main window pops up after login.
        silent_launch: boolean("silentLaunch", defaults.silent_launch),
        close_to_tray: boolean("closeToTray", defaults.close_to_tray),
        close_on_node_switch: boolean("closeOnNodeSwitch", defaults.close_on_node_switch),
        close_on_profile_switch: boolean("closeOnProfileSwitch", defaults.close_on_profile_switch),
        close_on_mode_switch: boolean("closeOnModeSwitch", defaults.close_on_mode_switch),
        proxy_guard: boolean("proxyGuard", defaults.proxy_guard),
        sub_store_enabled: boolean("subStoreEnabled", defaults.sub_store_enabled),
        sub_store_use_proxy: boolean("subStoreUseProxy", defaults.sub_store_use_proxy),
        lan_gateway: boolean("lanGateway", defaults.lan_gateway),
        language: is_valid_language(object.get("language"))
            .unwrap_or_else(|| defaults.language.clone()),
        profile_editor: string("profileEditor", &defaults.profile_editor)
            .trim()
            .to_string(),
        tray_hidden_sections: parse_tray_sections(object.get("trayHiddenSections"))
            .unwrap_or_default(),
    }
}

/// The patch the renderer sends (`appSettings.set(patch)`), deserialized from
/// raw JSON so invalid values keep current state exactly like the TS service.
#[derive(Debug, Clone, Deserialize, Default)]
pub struct AppSettingsPatch(pub serde_json::Value);

fn epoch_millis() -> u128 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_millis())
        .unwrap_or(0)
}

/// The TS `AppSettingsGateway` analog: resolves the live settings snapshot at
/// call time through a captured store handle.
pub type SettingsGateway =
    std::sync::Arc<dyn Fn() -> futures_util::future::BoxFuture<'static, AppSettings> + Send + Sync>;

/// The settings store. A `Mutex` serializes read-modify-write cycles (the TS
/// version used a promise queue); dev mode keeps memory-only state.
pub struct SettingsStore {
    app_data_root: Option<PathBuf>,
    state: Mutex<MemoryState>,
    /// Order UI saves and their async effects, never runtime/disable requests.
    pub(crate) preference_queue: tokio::sync::Mutex<()>,
    listeners: crate::events::EventHub,
}

#[derive(Default)]
struct MemoryState {
    cached: Option<AppSettings>,
}

impl SettingsStore {
    pub fn new(app_data_root: Option<PathBuf>) -> Self {
        SettingsStore {
            app_data_root,
            state: Mutex::new(MemoryState { cached: None }),
            preference_queue: tokio::sync::Mutex::new(()),
            listeners: crate::events::EventHub::new(),
        }
    }

    /// Store for the current runtime mode: real paths in production, an
    /// in-memory store in dev (dev never persists real user data).
    pub fn for_environment(paths: &AppPaths) -> Self {
        SettingsStore::new(paths.app_data_root.clone())
    }

    fn file_path(&self) -> Option<PathBuf> {
        self.app_data_root
            .as_ref()
            .map(|root| root.join(APP_SETTINGS_FILE))
    }

    /// Read-through cache mirroring the TS `read()` semantics.
    pub fn get(&self) -> AppSettings {
        let mut state = self.state.lock().expect("settings mutex poisoned");
        if let Some(cached) = &state.cached {
            return cached.clone();
        }
        let settings = self.read_from_disk();
        state.cached = Some(settings.clone());
        settings
    }

    fn read_from_disk(&self) -> AppSettings {
        let Some(path) = self.file_path() else {
            return AppSettings::default();
        };
        let raw = match fs::read_to_string(&path) {
            Ok(raw) => raw,
            // ENOENT -> defaults, same as the TS service.
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => {
                return AppSettings::default()
            }
            Err(error) => {
                crate::diag!("[app-settings] unable to read persisted settings: {error}");
                return AppSettings::default();
            }
        };
        match serde_json::from_str::<serde_json::Value>(&raw) {
            Ok(document) if document.is_object() => parse_app_settings(&document),
            // Preserve the damaged document for support/recovery instead of
            // letting the next write overwrite the only evidence.
            _ => {
                self.quarantine(&path);
                AppSettings::default()
            }
        }
    }

    fn quarantine(&self, path: &Path) {
        let target =
            path.with_file_name(format!("{}.corrupt-{}", APP_SETTINGS_FILE, epoch_millis()));
        match fs::rename(path, &target) {
            Ok(()) => crate::diag!(
                "[app-settings] quarantined invalid settings at {}",
                target.display()
            ),
            Err(error) => {
                crate::diag!("[app-settings] invalid settings could not be quarantined: {error}")
            }
        }
    }

    /// Renderer preferences are committed only after the file is replaced.
    /// In development the store has no file, so publishing is the commit.
    pub fn try_set(&self, patch: &AppSettingsPatch) -> io::Result<(AppSettings, AppSettings)> {
        let (state, before, next) = self.prepare(patch);
        self.write_to_disk(&next, true)?;
        Ok((before, self.publish(state, next)))
    }

    /// Runtime intents are best effort: a full disk must not prevent emergency
    /// disable or rollback. Never use this path to acknowledge a UI preference.
    pub fn set(&self, patch: &AppSettingsPatch) -> AppSettings {
        let (state, _, next) = self.prepare(patch);
        if let Err(error) = self.write_to_disk(&next, false) {
            crate::diag!("[app-settings] runtime intent not persisted: {error}");
        }
        self.publish(state, next)
    }

    // Keep a single lock across merge, write and publication.
    fn prepare(
        &self,
        patch: &AppSettingsPatch,
    ) -> (MutexGuard<'_, MemoryState>, AppSettings, AppSettings) {
        let state = self.state.lock().expect("settings mutex poisoned");
        let current = state
            .cached
            .clone()
            .unwrap_or_else(|| self.read_from_disk());
        let patch = patch.0.as_object().cloned().unwrap_or_default();
        let boolean =
            |key: &str, current: bool| patch.get(key).and_then(|v| v.as_bool()).unwrap_or(current);
        let string = |key: &str, current: &str| {
            patch
                .get(key)
                .and_then(|v| v.as_str())
                .map(|s| s.to_string())
                .unwrap_or_else(|| current.to_string())
        };
        let next = AppSettings {
            auto_start_kernel: boolean("autoStartKernel", current.auto_start_kernel),
            auto_check_update: boolean("autoCheckUpdate", current.auto_check_update),
            update_include_beta: boolean("updateIncludeBeta", current.update_include_beta),
            system_proxy_desired: boolean("systemProxyDesired", current.system_proxy_desired),
            tun_desired: boolean("tunDesired", current.tun_desired),
            kernel_enabled: true,
            kernel_channel: is_valid_channel(patch.get("kernelChannel"))
                .unwrap_or_else(|| current.kernel_channel.clone()),
            kernel_specific_version: string(
                "kernelSpecificVersion",
                &current.kernel_specific_version,
            ),
            delay_test_url_scope: is_valid_scope(patch.get("delayTestUrlScope"))
                .unwrap_or_else(|| current.delay_test_url_scope.clone()),
            // The TS set() stores the raw string; URL validation happens on
            // the next read (parseDelayTestUrl), exactly mirrored here.
            delay_test_url: string("delayTestUrl", &current.delay_test_url),
            silent_launch: boolean("silentLaunch", current.silent_launch),
            close_to_tray: boolean("closeToTray", current.close_to_tray),
            close_on_node_switch: boolean("closeOnNodeSwitch", current.close_on_node_switch),
            close_on_profile_switch: boolean(
                "closeOnProfileSwitch",
                current.close_on_profile_switch,
            ),
            close_on_mode_switch: boolean("closeOnModeSwitch", current.close_on_mode_switch),
            proxy_guard: boolean("proxyGuard", current.proxy_guard),
            sub_store_enabled: boolean("subStoreEnabled", current.sub_store_enabled),
            sub_store_use_proxy: boolean("subStoreUseProxy", current.sub_store_use_proxy),
            lan_gateway: boolean("lanGateway", current.lan_gateway),
            language: is_valid_language(patch.get("language"))
                .unwrap_or_else(|| current.language.clone()),
            profile_editor: string("profileEditor", &current.profile_editor)
                .trim()
                .to_string(),
            tray_hidden_sections: parse_tray_sections(patch.get("trayHiddenSections"))
                .unwrap_or_else(|| current.tray_hidden_sections.clone()),
        };
        (state, current, next)
    }

    fn publish(&self, mut state: MutexGuard<'_, MemoryState>, next: AppSettings) -> AppSettings {
        state.cached = Some(next.clone());
        drop(state);
        // The TS appSettings.onChange fan-out (outside the store lock so a
        // listener may read the store again).
        if let Ok(value) = serde_json::to_value(&next) {
            self.listeners.emit(&value);
        }
        next
    }

    /// Subscribe to every applied `set` (the TS `onChange`).
    pub fn subscribe(&self, listener: crate::events::EventListener) -> i64 {
        self.listeners.subscribe(listener)
    }

    fn write_to_disk(&self, settings: &AppSettings, sync: bool) -> io::Result<()> {
        let Some(path) = self.file_path() else {
            return Ok(());
        };
        if let Some(parent) = path.parent() {
            fs::create_dir_all(parent)?;
        }
        let tmp = path.with_file_name(format!(".{}.{}.tmp", APP_SETTINGS_FILE, Uuid::new_v4()));
        let mut body = serde_json::to_vec_pretty(settings)?;
        body.push(b'\n');
        let mut file = fs::File::create_new(&tmp)?;
        let result = file.write_all(&body).and_then(|_| {
            if sync {
                file.sync_all()?;
            }
            Ok(())
        });
        drop(file);
        result
            .and_then(|_| fs::rename(&tmp, path))
            .inspect_err(|_| {
                let _ = fs::remove_file(tmp);
            })
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use tempfile::TempDir;

    fn store_in(temp: &TempDir) -> SettingsStore {
        SettingsStore::new(Some(temp.path().to_path_buf()))
    }

    #[test]
    fn failed_replace_never_publishes_or_leaks_into_a_later_save() {
        use std::sync::{mpsc, Arc};
        let temp = TempDir::new().unwrap();
        let store = store_in(&temp);
        let before = store.get();
        let (tx, rx) = mpsc::channel();
        store.subscribe(Arc::new(move |event| tx.send(event.clone()).unwrap()));

        // A directory cannot be atomically replaced by a regular file, even
        // when the test runs with elevated filesystem permissions.
        let target = temp.path().join(APP_SETTINGS_FILE);
        fs::create_dir(&target).unwrap();
        let patch = AppSettingsPatch(serde_json::json!({"closeToTray": false}));
        assert!(store.try_set(&patch).is_err());
        assert_eq!(store.get(), before);
        assert!(rx.try_recv().is_err());
        assert_eq!(fs::read_dir(temp.path()).unwrap().count(), 1);

        fs::remove_dir(target).unwrap();
        let edit = AppSettingsPatch(serde_json::json!({"language": "en"}));
        let (previous, saved) = store.try_set(&edit).unwrap();
        assert_eq!(previous, before);
        assert_eq!(saved.language, "en");
        assert_eq!(saved.close_to_tray, before.close_to_tray);
        assert_eq!(
            rx.try_recv().unwrap(),
            serde_json::to_value(&saved).unwrap()
        );
        assert_eq!(store_in(&temp).get(), saved);
    }

    #[test]
    fn switch_preferences_default_to_cleanup_and_persist_independently() {
        let temp = TempDir::new().unwrap();
        let store = store_in(&temp);
        let before = store.get();
        assert!(
            before.close_on_node_switch
                && before.close_on_profile_switch
                && before.close_on_mode_switch
        );
        for patch in [
            serde_json::json!({"closeOnProfileSwitch":false}),
            serde_json::json!({"closeOnNodeSwitch":false,"closeOnModeSwitch":false}),
            serde_json::json!({"closeOnNodeSwitch":true,"closeOnProfileSwitch":"invalid"}),
        ] {
            store.try_set(&AppSettingsPatch(patch)).unwrap();
        }
        let read = store_in(&temp).get();
        assert!(read.close_on_node_switch);
        assert!(!read.close_on_profile_switch && !read.close_on_mode_switch);
    }

    #[test]
    fn blocked_storage_rejects_preferences_but_not_runtime_disable() {
        let temp = TempDir::new().unwrap();
        let root = temp.path().join("data");
        let store = SettingsStore::new(Some(root.clone()));
        let before = store.get();
        fs::write(root, "not a directory").unwrap();
        let edit = AppSettingsPatch(serde_json::json!({"language": "en"}));
        assert!(store.try_set(&edit).is_err());
        assert_eq!(store.get(), before);
        store.set(&AppSettingsPatch(serde_json::json!({"tunDesired": true})));
        assert!(store.get().tun_desired);
        store.set(&AppSettingsPatch(serde_json::json!({"tunDesired": false})));
        assert!(!store.get().tun_desired);
    }

    #[test]
    fn missing_file_yields_defaults() {
        let temp = TempDir::new().unwrap();
        let store = store_in(&temp);
        assert_eq!(store.get(), AppSettings::default());
    }

    #[test]
    fn corrupt_file_is_quarantined_and_defaults_served() {
        let temp = TempDir::new().unwrap();
        let path = temp.path().join(APP_SETTINGS_FILE);
        fs::write(&path, "{ not json").unwrap();
        let store = store_in(&temp);
        assert_eq!(store.get(), AppSettings::default());
        // The damaged evidence must survive under the quarantine name.
        let quarantined = fs::read_dir(temp.path())
            .unwrap()
            .filter_map(Result::ok)
            .any(|entry| entry.file_name().to_string_lossy().contains(".corrupt-"));
        assert!(quarantined, "corrupt settings must be quarantined");
        assert!(!path.exists(), "original must move away");
    }

    #[test]
    fn write_is_two_space_pretty_with_trailing_newline() {
        let temp = TempDir::new().unwrap();
        let store = store_in(&temp);
        store.set(&AppSettingsPatch(
            serde_json::json!({ "silentLaunch": true }),
        ));
        let raw = fs::read_to_string(temp.path().join(APP_SETTINGS_FILE)).unwrap();
        assert!(raw.ends_with("\n"));
        assert!(raw.contains("\n  \"silentLaunch\": true"));
    }

    #[test]
    fn patch_merge_rejects_invalid_values_and_forces_kernel_enabled() {
        let temp = TempDir::new().unwrap();
        let store = store_in(&temp);
        let next = store.set(&AppSettingsPatch(serde_json::json!({
            "kernelChannel": "bogus",
            "kernelEnabled": false,
            "delayTestUrlScope": "weird",
            "proxyGuard": false
        })));
        assert_eq!(next.kernel_channel, "stable");
        assert!(next.kernel_enabled, "kernelEnabled is migrated to true");
        assert_eq!(next.delay_test_url_scope, "group");
        assert!(!next.proxy_guard);
    }

    #[test]
    fn language_defaults_to_system_and_accepts_only_shipped_locales() {
        let temp = TempDir::new().unwrap();
        let store = store_in(&temp);
        assert_eq!(store.get().language, "system");
        let next = store.set(&AppSettingsPatch(serde_json::json!({ "language": "en" })));
        assert_eq!(next.language, "en");
        let kept = store.set(&AppSettingsPatch(serde_json::json!({ "language": "fr" })));
        assert_eq!(kept.language, "en");
        let raw = fs::read_to_string(temp.path().join(APP_SETTINGS_FILE)).unwrap();
        assert!(raw.contains("\"language\": \"en\""));
        assert_eq!(
            parse_app_settings(&serde_json::json!({ "language": "klingon" })).language,
            "system"
        );
    }

    #[test]
    fn beta_updates_are_opt_in() {
        let temp = TempDir::new().unwrap();
        // The retired channel setting of 0.9.x builds is dropped.
        fs::write(
            temp.path().join(APP_SETTINGS_FILE),
            r#"{ "updateChannel": "experimental", "closeToTray": false }"#,
        )
        .unwrap();
        let store = store_in(&temp);
        assert!(!store.get().update_include_beta);
        assert!(!store.get().close_to_tray, "other settings are kept");
        let next = store.set(&AppSettingsPatch(
            serde_json::json!({ "updateIncludeBeta": true }),
        ));
        assert!(next.update_include_beta);
        let kept = store.set(&AppSettingsPatch(
            serde_json::json!({ "updateIncludeBeta": "yes" }),
        ));
        assert!(kept.update_include_beta);
        let raw = fs::read_to_string(temp.path().join(APP_SETTINGS_FILE)).unwrap();
        assert!(raw.contains("\"updateIncludeBeta\": true"));
        assert!(!raw.contains("updateChannel"));
    }

    #[test]
    fn delay_test_url_is_validated_on_read_not_on_set() {
        let temp = TempDir::new().unwrap();
        let store = store_in(&temp);
        // set() stores the raw string (TS parity).
        let set = store.set(&AppSettingsPatch(
            serde_json::json!({ "delayTestUrl": "ftp://example.com" }),
        ));
        assert_eq!(set.delay_test_url, "ftp://example.com");
        // ...while the parse path (next launch read) normalizes it away.
        let raw = fs::read_to_string(temp.path().join(APP_SETTINGS_FILE)).unwrap();
        let document: serde_json::Value = serde_json::from_str(&raw).unwrap();
        assert_eq!(parse_app_settings(&document).delay_test_url, "");
        let ok =
            parse_app_settings(&serde_json::json!({ "delayTestUrl": "https://example.com/speed" }));
        assert_eq!(ok.delay_test_url, "https://example.com/speed");
    }

    #[test]
    fn profile_editor_and_tray_sections_round_trip() {
        let temp = TempDir::new().unwrap();
        let store = store_in(&temp);
        assert_eq!(store.get().profile_editor, "");
        assert!(store.get().tray_hidden_sections.is_empty());
        let next = store.set(&AppSettingsPatch(serde_json::json!({
            "profileEditor": "  C:\\Tools\\Code.exe ",
            "trayHiddenSections": ["modules", "bogus", "groups", "groups"]
        })));
        assert_eq!(next.profile_editor, "C:\\Tools\\Code.exe");
        // Unknown ids dropped, duplicates merged, menu order kept.
        assert_eq!(next.tray_hidden_sections, vec!["groups", "modules"]);
        let kept = store.set(&AppSettingsPatch(
            serde_json::json!({ "trayHiddenSections": "groups" }),
        ));
        assert_eq!(kept.tray_hidden_sections, vec!["groups", "modules"]);
        let raw = fs::read_to_string(temp.path().join(APP_SETTINGS_FILE)).unwrap();
        let document: serde_json::Value = serde_json::from_str(&raw).unwrap();
        let parsed = parse_app_settings(&document);
        assert_eq!(parsed.tray_hidden_sections, vec!["groups", "modules"]);
        assert_eq!(parsed.profile_editor, "C:\\Tools\\Code.exe");
        let cleared = store.set(&AppSettingsPatch(
            serde_json::json!({ "profileEditor": "", "trayHiddenSections": [] }),
        ));
        assert_eq!(cleared.profile_editor, "");
        assert!(cleared.tray_hidden_sections.is_empty());
    }

    #[test]
    fn dev_store_is_memory_only() {
        let store = SettingsStore::new(None);
        let (_, next) = store
            .try_set(&AppSettingsPatch(
                serde_json::json!({ "closeToTray": false }),
            ))
            .unwrap();
        assert!(!next.close_to_tray);
        assert!(!store.get().close_to_tray);
    }

    #[test]
    fn parse_salvages_known_fields_and_defaults_the_rest() {
        let parsed = parse_app_settings(&serde_json::json!({
            "tunDesired": true,
            "kernelChannel": "specific",
            "kernelSpecificVersion": "v1.19.30",
            "autoStartKernel": "not-a-bool"
        }));
        assert!(parsed.tun_desired);
        assert_eq!(parsed.kernel_channel, "specific");
        assert_eq!(parsed.kernel_specific_version, "v1.19.30");
        assert!(
            parsed.auto_start_kernel,
            "invalid type falls back to default"
        );
    }
}
