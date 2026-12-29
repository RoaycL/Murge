//! Override service — Rust port of
//! `src/main/kernel/overrides/override-service.ts` (Phase 3A overrides slice).
//!
//! Durable override store in the product-name-free app-data namespace.
//! Overrides are an ordered list; `order` always equals the array index, so
//! the list itself is the application order. Reads are served from an
//! in-memory copy loaded at first use; every mutation is serialized through a
//! mutex and persisted via temp-file + atomic rename (2-space pretty JSON +
//! trailing newline), so a crash mid-write never leaves a truncated document.
//!
//! Extends the CRUD surface with the #411 "预演/校验/回滚" capability: a
//! redacted preview, a structural + semantic validation, and a
//! last-known-good snapshot with a rollback. The last-known-good state is
//! captured whenever the effective override set produces a structurally valid
//! runtime config.
//!
//! Dev builds keep everything in memory (no real user data is touched).

use std::fs;
use std::path::PathBuf;
use std::sync::Mutex;

use serde_json::{json, Map, Value};

use crate::error::IpcError;
use crate::override_apply::{
    apply_overrides_to_document, chain_semantic_issues, validate_override_content,
};
use crate::override_model::{coerce_override_item, redact_override_content, OverrideItem};

/// Filename of the persisted overrides document (`override-service.ts`).
pub const OVERRIDES_FILE: &str = "overrides.json";

/// Resolves the base profile document an override set is previewed/validated
/// against (wired to the active profile by the composition slice).
pub type ResolveBaseDocument = Box<dyn Fn() -> Option<(String, Option<String>)> + Send + Sync>;

struct State {
    items: Option<Vec<OverrideItem>>,
    last_good: Option<LastKnownGood>,
}

struct LastKnownGood {
    captured_at: u64,
    snapshot: Vec<OverrideItem>,
}

/// See [`OverrideService::checkpoint`].
pub struct OverrideCheckpoint {
    items: Vec<OverrideItem>,
    last_good: Option<LastKnownGood>,
}

impl OverrideCheckpoint {
    pub fn items(&self) -> &[OverrideItem] {
        &self.items
    }
}

pub struct OverrideService {
    app_data_base: Option<PathBuf>,
    now: Box<dyn Fn() -> u64 + Send + Sync>,
    resolve_base_document: Option<ResolveBaseDocument>,
    state: Mutex<State>,
}

/// A failed endpoint does not invalidate the preview or the other reading.
/// This only reads the controller. Rebuilding the live config would run the
/// user's scripts a second time and would not tell us what is actually loaded.
pub(crate) async fn preview_readback(client: &crate::mihomo::MihomoClient, device: &str) -> Value {
    use tokio::time::{timeout, Duration};
    let budget = Duration::from_secs(2);
    let (config, rules) = tokio::join!(
        timeout(budget, client.get_config()),
        timeout(budget, client.get_rules())
    );
    let config = config.ok().and_then(Result::ok).unwrap_or_default();
    let rules = rules.ok().and_then(Result::ok).unwrap_or_default();
    crate::override_apply::preview::summary(&config, &rules["rules"], device)
}

impl OverrideService {
    pub fn new(app_data_base: Option<PathBuf>) -> Self {
        OverrideService {
            app_data_base,
            now: Box::new(crate::profiles::epoch_millis_now),
            resolve_base_document: None,
            state: Mutex::new(State {
                items: None,
                last_good: None,
            }),
        }
    }

    /// Wire the active-profile resolver (used by preview/validate).
    pub fn with_base_resolver(mut self, resolver: ResolveBaseDocument) -> Self {
        self.resolve_base_document = Some(resolver);
        self
    }

    fn file_path(&self) -> Option<PathBuf> {
        self.app_data_base
            .as_ref()
            .map(|base| base.join(OVERRIDES_FILE))
    }

    fn guard(&self) -> std::sync::MutexGuard<'_, State> {
        self.state.lock().expect("overrides mutex poisoned")
    }

    fn reindex(items: Vec<OverrideItem>) -> Vec<OverrideItem> {
        items
            .into_iter()
            .enumerate()
            .map(|(index, item)| {
                if item.order == index as i64 {
                    item
                } else {
                    OverrideItem {
                        order: index as i64,
                        ..item
                    }
                }
            })
            .collect()
    }

    fn snapshot(items: &[OverrideItem]) -> Value {
        json!({ "items": items })
    }

    fn ensure_loaded(&self, state: &mut State) {
        if state.items.is_some() {
            return;
        }
        let loaded = self
            .file_path()
            .and_then(|path| fs::read_to_string(path).ok())
            .and_then(|raw| {
                let parsed: Value = serde_json::from_str(&raw).ok()?;
                let source = parsed.get("items")?;
                let items: Vec<OverrideItem> = source
                    .as_array()?
                    .iter()
                    .map(coerce_override_item)
                    .collect();
                Some(items)
            });
        state.items = Some(Self::reindex(loaded.unwrap_or_default()));
    }

    fn persist(&self, items: &[OverrideItem]) -> Result<(), IpcError> {
        let Some(path) = self.file_path() else {
            return Ok(());
        };
        if let Some(parent) = path.parent() {
            fs::create_dir_all(parent).map_err(|error| {
                IpcError::internal(format!("unable to create app-data directory: {error}"))
            })?;
        }
        let mut snapshot = Map::new();
        snapshot.insert("items".into(), json!(items));
        let mut body =
            serde_json::to_string_pretty(&Value::Object(snapshot)).expect("snapshot serializes");
        body.push('\n');
        let tmp = path.with_file_name(format!(".{OVERRIDES_FILE}.{}.tmp", uuid::Uuid::new_v4()));
        let write = fs::write(&tmp, body).and_then(|()| fs::rename(&tmp, &path));
        match write {
            Ok(()) => Ok(()),
            Err(error) => {
                let _ = fs::remove_file(&tmp);
                Err(IpcError::internal(format!(
                    "unable to persist overrides: {error}"
                )))
            }
        }
    }

    /// The current override list and recovery point (for a caller that may
    /// need to put both back: checking a candidate list against the core
    /// composes it, which can capture it as last-known-good).
    pub fn checkpoint(&self) -> OverrideCheckpoint {
        let mut state = self.guard();
        self.ensure_loaded(&mut state);
        OverrideCheckpoint {
            items: state.items.clone().unwrap_or_default(),
            last_good: state.last_good.as_ref().map(|good| LastKnownGood {
                captured_at: good.captured_at,
                snapshot: good.snapshot.clone(),
            }),
        }
    }

    /// The current override list.
    pub fn items(&self) -> Vec<OverrideItem> {
        let mut state = self.guard();
        self.ensure_loaded(&mut state);
        state.items.clone().unwrap_or_default()
    }

    /// Put a [`Self::checkpoint`] back, e.g. after the core rejected the
    /// change that replaced it.
    pub fn restore_checkpoint(&self, checkpoint: OverrideCheckpoint) -> Result<Value, IpcError> {
        let mut state = self.guard();
        self.ensure_loaded(&mut state);
        let items = Self::reindex(checkpoint.items);
        self.persist(&items)?;
        state.items = Some(items);
        state.last_good = checkpoint.last_good;
        Ok(Self::snapshot(state.items.as_ref().expect("loaded")))
    }

    pub fn list(&self) -> Result<Value, IpcError> {
        let mut state = self.guard();
        self.ensure_loaded(&mut state);
        Ok(Self::snapshot(state.items.as_ref().expect("loaded")))
    }

    pub fn create(&self, input: &Value) -> Result<Value, IpcError> {
        let (name, kind, scope, profile_id, content) =
            crate::override_apply::override_input(input)?;
        let mut state = self.guard();
        self.ensure_loaded(&mut state);
        let items = state.items.as_mut().expect("loaded");
        let order = items.len() as i64;
        items.push(OverrideItem {
            id: uuid::Uuid::new_v4().to_string(),
            name,
            kind,
            enabled: true,
            scope,
            profile_id,
            order,
            content,
            updated_at: (self.now)(),
        });
        self.persist(items)?;
        Ok(Self::snapshot(items))
    }

    pub fn update(&self, id: &str, input: &Value) -> Result<Value, IpcError> {
        let (name, kind, scope, profile_id, content) =
            crate::override_apply::override_input(input)?;
        let mut state = self.guard();
        self.ensure_loaded(&mut state);
        let items = state.items.as_mut().expect("loaded");
        let item = items
            .iter_mut()
            .find(|item| item.id == id)
            .ok_or_else(|| IpcError::invalid_argument("覆写不存在"))?;
        item.name = name;
        item.kind = kind;
        item.scope = scope;
        item.profile_id = profile_id;
        item.content = content;
        item.updated_at = (self.now)();
        self.persist(items)?;
        Ok(Self::snapshot(items))
    }

    pub fn remove(&self, id: &str) -> Result<Value, IpcError> {
        let mut state = self.guard();
        self.ensure_loaded(&mut state);
        let items = state.items.as_mut().expect("loaded");
        items.retain(|item| item.id != id);
        *items = Self::reindex(items.clone());
        self.persist(items)?;
        Ok(Self::snapshot(items))
    }

    pub fn set_enabled(&self, id: &str, enabled: bool) -> Result<Value, IpcError> {
        let mut state = self.guard();
        self.ensure_loaded(&mut state);
        let items = state.items.as_mut().expect("loaded");
        let item = items
            .iter_mut()
            .find(|item| item.id == id)
            .ok_or_else(|| IpcError::invalid_argument("覆写不存在"))?;
        item.enabled = enabled;
        item.updated_at = (self.now)();
        self.persist(items)?;
        Ok(Self::snapshot(items))
    }

    pub fn move_item(&self, id: &str, direction: &str) -> Result<Value, IpcError> {
        let mut state = self.guard();
        self.ensure_loaded(&mut state);
        let items = state.items.as_mut().expect("loaded");
        let index = items
            .iter()
            .position(|item| item.id == id)
            .ok_or_else(|| IpcError::invalid_argument("覆写不存在"))?;
        let target = if direction == "up" {
            index.checked_sub(1)
        } else {
            index.checked_add(1)
        };
        if let Some(target) = target.filter(|target| *target < items.len()) {
            items.swap(index, target);
            *items = Self::reindex(items.clone());
            self.persist(items)?;
        }
        Ok(Self::snapshot(items))
    }

    /// Enabled overrides that apply to a profile: global ones plus its own
    /// scoped ones, sorted by `order`.
    fn effective_overrides(&self, state: &State, profile_id: Option<&str>) -> Vec<OverrideItem> {
        let mut items: Vec<OverrideItem> = state
            .items
            .as_ref()
            .map(|items| {
                items
                    .iter()
                    .filter(|item| {
                        item.enabled
                            && (item.scope == "global"
                                || (item.scope == "profile"
                                    && item.profile_id.as_deref() == profile_id))
                    })
                    .cloned()
                    .collect()
            })
            .unwrap_or_default();
        items.sort_by_key(|item| item.order);
        items
    }

    /// Read-only preflight for inactive profiles. Never run a script or update
    /// the last-known-good document while inspecting another subscription.
    pub(crate) fn static_document(&self, document: &str, id: &str) -> Option<String> {
        let effective = {
            let mut state = self.guard();
            self.ensure_loaded(&mut state);
            self.effective_overrides(&state, Some(id))
        };
        if effective
            .iter()
            .any(|item| item.kind != crate::override_model::KIND_YAML)
        {
            return None;
        }
        let result = apply_overrides_to_document(document, &effective);
        result.warnings.is_empty().then_some(result.text)
    }

    /// Apply the effective overrides for a profile onto its base document.
    /// Used by the kernel config pipeline (Phase 3B composition wiring).
    #[allow(dead_code)]
    pub fn apply_for_profile(
        &self,
        base_document: &str,
        profile_id: Option<&str>,
    ) -> Result<String, IpcError> {
        let mut state = self.guard();
        self.ensure_loaded(&mut state);
        let effective = self.effective_overrides(&state, profile_id);
        let result = apply_overrides_to_document(base_document, &effective);
        self.maybe_capture_last_good(&mut state, &result.text);
        // 本地节点与规则 sit on top of every override.
        Ok(crate::local_edits::apply_global(&result.text, profile_id))
    }

    /// The overrides alone, without the local layer (the base the 本地节点与
    /// 规则 editor diffs against).
    pub(crate) fn apply_overrides_only(
        &self,
        base_document: &str,
        profile_id: Option<&str>,
    ) -> (String, crate::override_apply::RuleOwners) {
        let mut state = self.guard();
        self.ensure_loaded(&mut state);
        let effective = self.effective_overrides(&state, profile_id);
        let mut owners = Vec::new();
        let result = crate::override_apply::apply_with_rule_owners(
            base_document,
            &effective,
            Some(&mut owners),
        );
        (result.text, owners)
    }

    /// Redacted preview of what the effective override set does to the active
    /// profile document.
    pub fn preview(&self, local_device: &str) -> Result<Value, IpcError> {
        let mut state = self.guard();
        self.ensure_loaded(&mut state);
        let base = self
            .resolve_base_document
            .as_ref()
            .and_then(|resolve| resolve());
        let Some((document, profile_id)) = base else {
            return Ok(json!({
                "baseText": "",
                "appliedText": "",
                "warnings": ["当前没有活动的订阅，无法预演覆写"],
                "unavailable": true
            }));
        };
        let effective = self.effective_overrides(&state, profile_id.as_deref());
        drop(state);
        let (result, steps, summary) =
            crate::override_apply::preview::run(&document, &effective, local_device);
        Ok(json!({
            "steps": steps,
            "summary": summary,
            "baseText": redact_override_content(&crate::redact::redact_credentials(&document)),
            "appliedText": redact_override_content(&crate::redact::redact_credentials(&result.text)),
            "warnings": result.warnings,
            "unavailable": false
        }))
    }

    /// Validate the effective override set for the active profile: per-item
    /// structural checks plus a whole-chain semantics check.
    pub fn validate(&self) -> Result<Value, IpcError> {
        let mut state = self.guard();
        self.ensure_loaded(&mut state);
        let base = self
            .resolve_base_document
            .as_ref()
            .and_then(|resolve| resolve());
        let mut issues: Vec<Value> = Vec::new();
        let Some((document, profile_id)) = base else {
            issues.push(json!({ "itemName": null, "level": "error", "message": "当前没有活动的订阅，无法校验覆写" }));
            return Ok(json!({ "valid": false, "issues": issues }));
        };

        let effective = self.effective_overrides(&state, profile_id.as_deref());
        let active: Vec<&OverrideItem> = effective
            .iter()
            .filter(|item| item.enabled && !item.content.trim().is_empty())
            .collect();

        // Per-item structural checks.
        for item in &active {
            if let Some(message) = validate_override_content(item) {
                issues.push(json!({ "itemName": item.name, "level": "error", "message": message }));
            }
        }
        if active.is_empty() {
            issues.push(json!({ "itemName": null, "level": "warning", "message": "当前没有启用的覆写，将原样使用订阅配置" }));
        }

        // Whole-chain semantic check: overrides must not break a valid base.
        let applied = apply_overrides_to_document(&document, &effective);
        let introduced = chain_semantic_issues(&document, &applied.text);
        if !introduced.is_empty() {
            issues.push(json!({
                "itemName": null,
                "level": "error",
                "message": format!("覆写使运行时配置失效：{}", introduced.join("；"))
            }));
        } else if !crate::override_apply::profile_kernel_config_errors(&document).is_empty() {
            issues.push(json!({
                "itemName": null,
                "level": "warning",
                "message": "基础配置本身存在结构问题（与覆写无关）"
            }));
        }

        let valid = !issues.iter().any(|issue| issue["level"] == "error");
        if valid {
            self.maybe_capture_last_good(&mut state, &applied.text);
        }
        Ok(json!({ "valid": valid, "issues": issues }))
    }

    /// The last-known-good override snapshot, if one has been captured.
    pub fn last_known_good(&self) -> Result<Value, IpcError> {
        let mut state = self.guard();
        self.ensure_loaded(&mut state);
        Ok(match &state.last_good {
            Some(last_good) => json!({
                "capturedAt": last_good.captured_at,
                "snapshot": last_good.snapshot
            }),
            None => Value::Null,
        })
    }

    /// Restore the override list to its last-known-good state, if one exists.
    pub fn reset_to_last_good(&self) -> Result<Value, IpcError> {
        let mut state = self.guard();
        self.ensure_loaded(&mut state);
        let restore = state.last_good.as_ref().map(|good| good.snapshot.clone());
        if let Some(snapshot) = restore {
            let items = state.items.as_mut().expect("loaded");
            *items = Self::reindex(snapshot);
            self.persist(items)?;
        }
        Ok(Self::snapshot(state.items.as_ref().expect("loaded")))
    }

    /// Capture the current override list as last-known-good when the applied
    /// config is structurally valid.
    fn maybe_capture_last_good(&self, state: &mut State, applied_text: &str) {
        if crate::override_apply::profile_kernel_config_errors(applied_text).is_empty() {
            state.last_good = Some(LastKnownGood {
                captured_at: (self.now)(),
                snapshot: state.items.as_ref().expect("loaded").clone(),
            });
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    use tempfile::TempDir;

    fn service() -> (TempDir, OverrideService) {
        let temp = TempDir::new().unwrap();
        let service = OverrideService::new(Some(temp.path().to_path_buf()));
        (temp, service)
    }

    fn input(name: &str, kind: &str, content: &str) -> Value {
        json!({ "name": name, "kind": kind, "scope": "global", "profileId": null, "content": content })
    }

    #[test]
    fn create_list_update_round_trip_persists_two_space_json() {
        let (temp, service) = service();
        let snapshot = service
            .create(&input("First", "yaml", "mode: global\n"))
            .unwrap();
        assert_eq!(snapshot["items"].as_array().unwrap().len(), 1);
        assert_eq!(snapshot["items"][0]["enabled"], true);
        assert_eq!(snapshot["items"][0]["order"], 0);

        let id = snapshot["items"][0]["id"].as_str().unwrap().to_string();
        service
            .update(&id, &input("Renamed", "yaml", "mode: rule\n"))
            .unwrap();
        let snapshot = service.list().unwrap();
        assert_eq!(snapshot["items"][0]["name"], "Renamed");
        assert_eq!(snapshot["items"][0]["content"], "mode: rule\n");
        assert_eq!(snapshot["items"][0]["order"], 0);

        // Persisted format: 2-space pretty JSON + trailing newline.
        let raw = fs::read_to_string(temp.path().join(OVERRIDES_FILE)).unwrap();
        assert!(raw.ends_with("\n"));
        assert!(raw.contains("\n  \"items\": ["));
    }

    #[test]
    fn missing_file_starts_empty() {
        let (_temp, service) = service();
        assert_eq!(service.list().unwrap()["items"], json!([]));
    }

    #[test]
    fn corrupt_file_starts_empty_without_crashing() {
        let (temp, service) = service();
        fs::write(temp.path().join(OVERRIDES_FILE), "{ torn").unwrap();
        assert_eq!(service.list().unwrap()["items"], json!([]));
    }

    #[test]
    fn remove_and_set_enabled_reindex_orders() {
        let (_temp, service) = service();
        let a = service.create(&input("A", "yaml", "port: 1\n")).unwrap();
        let b = service.create(&input("B", "yaml", "port: 2\n")).unwrap();
        let c = service.create(&input("C", "yaml", "port: 3\n")).unwrap();
        let a_id = a["items"][0]["id"].as_str().unwrap().to_string();
        let b_id = b["items"][1]["id"].as_str().unwrap().to_string();
        let c_id = c["items"][2]["id"].as_str().unwrap().to_string();

        service.set_enabled(&b_id, false).unwrap();
        let snapshot = service.list().unwrap();
        assert_eq!(snapshot["items"][1]["enabled"], false);

        service.remove(&a_id).unwrap();
        let snapshot = service.list().unwrap();
        let items = snapshot["items"].as_array().unwrap();
        assert_eq!(items.len(), 2);
        assert_eq!(items[0]["name"], "B");
        assert_eq!(items[0]["order"], 0, "reindexed after removal");
        assert_eq!(items[1]["name"], "C");
        assert_eq!(items[1]["order"], 1);
        let _ = c_id;
    }

    #[test]
    fn move_up_down_swaps_and_reindexes() {
        let (_temp, service) = service();
        let a = service.create(&input("A", "yaml", "port: 1\n")).unwrap();
        let b = service.create(&input("B", "yaml", "port: 2\n")).unwrap();
        let a_id = a["items"][0]["id"].as_str().unwrap().to_string();
        let b_id = b["items"][1]["id"].as_str().unwrap().to_string();

        service.move_item(&b_id, "up").unwrap();
        let items = service.list().unwrap()["items"].as_array().unwrap().clone();
        assert_eq!(items[0]["name"], "B");
        assert_eq!(items[1]["name"], "A");

        service.move_item(&a_id, "down").unwrap();
        let items = service.list().unwrap()["items"].as_array().unwrap().clone();
        assert_eq!(items[0]["name"], "B");
        assert_eq!(items[1]["name"], "A");

        // Out-of-range moves are no-ops.
        service.move_item(&a_id, "down").unwrap();
        let items = service.list().unwrap()["items"].as_array().unwrap().clone();
        assert_eq!(items[1]["name"], "A");

        // The first item moving up is a no-op too (never an underflow).
        service.move_item(&b_id, "up").unwrap();
        let items = service.list().unwrap()["items"].as_array().unwrap().clone();
        assert_eq!(items[0]["name"], "B");
    }

    #[test]
    fn restore_checkpoint_puts_the_list_and_recovery_point_back() {
        let (temp, service) = service();
        service.create(&input("A", "yaml", "port: 1\n")).unwrap();
        service
            .apply_for_profile("proxies: []\nrules: [MATCH,DIRECT]\n", None)
            .unwrap();
        let good_before = service.last_known_good().unwrap();
        let checkpoint = service.checkpoint();
        let previous = checkpoint.items().to_vec();
        service.create(&input("B", "yaml", "port: 2\n")).unwrap();
        // Composing the candidate (as the core check does) captures it.
        service
            .apply_for_profile("proxies: []\nrules: [MATCH,DIRECT]\n", None)
            .unwrap();
        assert_ne!(service.last_known_good().unwrap(), good_before);
        service.restore_checkpoint(checkpoint).unwrap();
        assert_eq!(service.items(), previous);
        assert_eq!(service.last_known_good().unwrap(), good_before);
        let reopened = OverrideService::new(Some(temp.path().to_path_buf()));
        assert_eq!(reopened.items(), previous);
    }

    #[test]
    fn unknown_id_fails_with_chinese_copy() {
        let (_temp, service) = service();
        service.create(&input("A", "yaml", "port: 1\n")).unwrap();
        let error = service.set_enabled("nope", true).unwrap_err();
        assert!(error.0.contains("覆写不存在"), "{}", error.0);
        let error = service
            .update("nope", &input("x", "yaml", "y"))
            .unwrap_err();
        assert!(error.0.contains("覆写不存在"), "{}", error.0);
        let error = service.move_item("nope", "up").unwrap_err();
        assert!(error.0.contains("覆写不存在"), "{}", error.0);
    }

    #[test]
    fn preview_without_active_profile_is_unavailable() {
        let (_temp, service) = service();
        service.create(&input("A", "yaml", "port: 1\n")).unwrap();
        let preview = service.preview("").unwrap();
        assert_eq!(preview["unavailable"], true);
        assert_eq!(preview["warnings"][0], "当前没有活动的订阅，无法预演覆写");
    }

    #[test]
    fn preview_redacts_and_applies() {
        let (temp, service) = service();
        let document = "proxies:\n  - name: a\n    password: hunter2\nrules:\n  - MATCH,A\n";
        fs::write(temp.path().join("base.yaml"), document.as_bytes()).unwrap();
        service
            .create(&input("Port", "yaml", "port: 7891\n"))
            .unwrap();
        let service = service.with_base_resolver(Box::new(move || {
            let document = fs::read_to_string(temp.path().join("base.yaml")).ok()?;
            Some((document, Some("profile-1".to_string())))
        }));
        let preview = service.preview("").unwrap();
        assert_eq!(preview["unavailable"], false);
        assert!(
            !preview["baseText"].as_str().unwrap().contains("hunter2"),
            "{}",
            preview["baseText"]
        );
        assert!(
            preview["baseText"]
                .as_str()
                .unwrap()
                .contains("password: ***"),
            "{}",
            preview["baseText"]
        );
        // Redacted texts are DISPLAY-only (never re-parsed — `***` is not
        // valid YAML); assert their content directly.
        let applied = preview["appliedText"].as_str().unwrap();
        assert!(applied.contains("port: 7891"), "{applied}");
        assert!(applied.contains("MATCH,A"), "{applied}");
        assert!(applied.contains("password: ***"), "{applied}");
    }

    #[test]
    fn preview_reports_each_effective_step_without_leaking_values_or_console_output() {
        let (_temp, service) = service();
        service.create(&input("First", "yaml", "mode: global\nmixed-port: 7891\nfind-process-mode: strict\ntun:\n  enable: true\n  stack: mixed\n+rules: [a, b]\n")).unwrap();
        service
            .create(&input(
                "Second",
                "js",
                r#"function main(c) {
            console.log(c.secret);
            c.mode = 'rule';
            c.rules.reverse();
            delete c['mixed-port'];
            return c;
        }"#,
            ))
            .unwrap();
        service
            .create(&input("Third", "yaml", "mode: rule\n"))
            .unwrap();
        let service = service.with_base_resolver(Box::new(|| {
            Some(("mode: rule\nsecret: never-print-this\nurl: https://example.com/sub?token=never-print-this\nrules: [b, c]\n".to_owned(), Some("p1".to_owned())))
        }));
        let preview = service.preview("").unwrap();
        assert!(!preview.to_string().contains("never-print-this"));
        let steps = preview["steps"].as_array().unwrap();
        assert_eq!(steps.len(), 3);
        let change = |i: usize, key: &str| {
            steps[i]["fields"]
                .as_array()
                .unwrap()
                .iter()
                .find(|field| field["key"] == key)
                .unwrap()
        };
        assert_eq!(change(0, "rules")["after"], 3);
        assert_eq!(change(0, "mixed-port")["after"], 7891);
        assert_eq!(change(0, "find-process-mode")["after"], "strict");
        assert_eq!(change(0, "tun.enable")["after"], true);
        assert_eq!(change(0, "tun.stack")["after"], "mixed");
        assert_eq!(change(1, "rules")["action"], "change");
        assert_eq!(change(1, "mode")["before"], "global");
        assert_eq!(change(1, "mode")["after"], "rule");
        assert_eq!(change(1, "mixed-port")["action"], "remove");
        assert_eq!(steps[1]["warnings"], 1);
        assert_eq!(steps[2]["fields"], json!([]));
    }

    #[test]
    fn preview_attributes_changes_to_the_setting_that_actually_changed() {
        let (_temp, service) = service();
        service.create(&input("network", "yaml", "dns: {enable: true, nameserver: [new]}\ntun: {stack: mixed}\nsniffer: {force-domain: [new]}\n")).unwrap();
        service.create(&input("switches", "js", "function main(c) { c.dns.enable = false; delete c.tun.enable; c.sniffer.enable = true }")).unwrap();
        let service = service.with_base_resolver(Box::new(|| {
            Some(("dns: {enable: true, nameserver: [old]}\ntun: {enable: true, stack: system}\nsniffer: {force-domain: [old]}\n".into(), None))
        }));
        let preview = service.preview("").unwrap();
        let keys = |step: usize| {
            let mut keys: Vec<_> = preview["steps"][step]["fields"]
                .as_array()
                .unwrap()
                .iter()
                .map(|field| field["key"].as_str().unwrap())
                .collect();
            keys.sort_unstable();
            keys
        };
        assert_eq!(keys(0), ["dns", "sniffer", "tun.stack"]);
        assert_eq!(keys(1), ["dns.enable", "sniffer.enable", "tun.enable"]);
    }

    #[test]
    fn preview_distinguishes_same_count_replacements_reorders_and_device_changes() {
        let (_temp, service) = service();
        service
            .create(&input(
                "moved",
                "yaml",
                "tun: {device: Murge TUN}\nrules: [first, hidden, second, hidden]\n",
            ))
            .unwrap();
        service
            .create(&input(
                "changed",
                "js",
                "function main(c) { c.rules[3]='new'; c.tun.device='Local TUN'; c.mode='direct'; }",
            ))
            .unwrap();
        let service = service.with_base_resolver(Box::new(|| Some((
            "tun: {device: Mihomo, enable: true}\nrules: [first, second, hidden, hidden]\nmode: global\nfind-process-mode: strict\n".into(),
            None
        ))));
        let preview = service.preview("Local TUN").unwrap();
        let steps = &preview["steps"];
        let field = |i: usize, name: &str| {
            steps[i]["fields"]
                .as_array()
                .unwrap()
                .iter()
                .find(|f| f["key"] == name)
                .unwrap()
        };
        assert_eq!(
            field(0, "rules")["delta"],
            json!({"first":2,"added":0,"removed":0})
        );
        assert_eq!(
            field(1, "rules")["delta"],
            json!({"first":4,"added":1,"removed":1})
        );
        assert!(!steps.to_string().contains("hidden"));
        assert_eq!(field(0, "tun.device")["before"], "Mihomo");
        assert_eq!(field(0, "tun.device")["after"], "Murge TUN");
        assert_eq!(field(1, "tun.device")["after"], "Local TUN");
        assert_eq!(
            preview["summary"],
            json!({
                "mode":"direct","tun.device":"Local TUN","tun.enable":true,"rules":4,"find-process-mode":"strict"
            })
        );
    }

    #[test]
    fn preview_preserves_unmodified_text_and_hides_intermediate_script_data() {
        let (_temp, service) = service();
        let base = "# comment\nmode: global\nrules: []\n";
        let service = service.with_base_resolver(Box::new(move || Some((base.into(), None))));
        let preview = service.preview("").unwrap();
        assert_eq!(preview["appliedText"], base);
        assert_eq!(preview["summary"]["mode"], "global");
        assert_eq!(preview["summary"]["rules"], 0);
        service
            .create(&input(
                "script",
                "js",
                "function main(c) { c.tun={device:'private-name'}; c.rules=['private-rule']; }",
            ))
            .unwrap();
        service
            .create(&input(
                "reset",
                "js",
                "function main(c) { delete c.tun; delete c.rules; }",
            ))
            .unwrap();
        let preview = service.preview("").unwrap();
        assert!(!preview.to_string().contains("private-"));
        assert!(preview["summary"]["rules"].is_null());
        let rules = preview["steps"][1]["fields"]
            .as_array()
            .unwrap()
            .iter()
            .find(|f| f["key"] == "rules")
            .unwrap();
        assert_eq!(rules["delta"], json!({"first":1,"removed":1,"added":0}));
    }

    #[tokio::test]
    async fn preview_partial_readback_never_substitutes_preview_defaults_or_exports_controller_data(
    ) {
        use crate::mihomo::{mock_controller::MockServer, MihomoClient};
        for error in ["/rules", "/configs"] {
            let server = MockServer::start("s3cret", move |_, path, _| {
                match path {
                p if p==error => (500, "private-error".into()),
                "/configs" => (200, r#"{"mode":"global","secret":"private-key","tun":{"device":"private-device"}}"#.into()),
                "/rules" => (200, r#"{"rules":[{"index":0,"type":"Domain","payload":"private-domain","proxy":"private-node","size":1}]}"#.into()),
                _ => (404, String::new()),
            }
            });
            let client = MihomoClient::new(server.port, "s3cret").unwrap();
            let actual = preview_readback(&client, "").await;
            assert!(!actual.to_string().contains("private-"));
            if error == "/rules" {
                assert_eq!(actual["mode"], "global");
                assert_eq!(actual["tun.device"]["masked"], true);
                assert!(actual["rules"].is_null());
            } else {
                assert!(actual["mode"].is_null());
                assert_eq!(actual["rules"], 1);
            }
        }
    }

    #[test]
    fn preview_hides_failure_details_and_skips_partial_script_mutations() {
        let (_temp, service) = service();
        let name = "https://example.com/sub?token=never-print-this";
        service
            .create(&input(name, "yaml", "rules: [broken"))
            .unwrap();
        service
            .create(&input(
                "failure",
                "js",
                "function main(c) { c.mode = 'global'; throw new Error(c.secret) }",
            ))
            .unwrap();
        service
            .create(&input(
                "console",
                "js",
                "function main(c) { console.error(c.secret); c.mode = 'direct' }",
            ))
            .unwrap();
        let service = service.with_base_resolver(Box::new(|| {
            Some(("mode: rule\nsecret: never-print-this\n".into(), None))
        }));
        let preview = service.preview("").unwrap();
        assert!(!preview.to_string().contains("never-print-this"));
        let steps = &preview["steps"];
        assert_eq!(steps[0]["skipped"], true);
        assert_eq!(steps[1]["skipped"], true);
        assert_eq!(steps[1]["fields"], json!([]));
        assert!(preview["warnings"][1]
            .as_str()
            .unwrap()
            .contains("脚本执行失败"));
        assert_eq!(steps[2]["skipped"], false);
        assert_eq!(steps[2]["fields"][0]["before"], "rule");
        assert_eq!(steps[2]["fields"][0]["after"], "direct");
    }

    #[test]
    fn validate_reports_item_errors_and_chain_errors() {
        let (temp, service) = service();
        fs::write(temp.path().join("base.yaml"), "proxies: []\nrules: []\n").unwrap();
        let service = service.with_base_resolver(Box::new(move || {
            Some((
                fs::read_to_string(temp.path().join("base.yaml")).ok()?,
                Some("p".to_string()),
            ))
        }));
        // A structurally-broken YAML override surfaces a per-item error.
        service
            .create(&input("Broken", "yaml", "rules: [broken\n"))
            .unwrap();
        let validation = service.validate().unwrap();
        assert_eq!(validation["valid"], false);
        assert!(validation["issues"]
            .as_array()
            .unwrap()
            .iter()
            .any(|i| i["message"] == "YAML 覆写解析失败，需要是一个映射对象"));
    }

    #[test]
    fn validate_warns_when_nothing_is_enabled() {
        let (temp, service) = service();
        fs::write(temp.path().join("base.yaml"), "proxies: []\nrules: []\n").unwrap();
        let service = service.with_base_resolver(Box::new(move || {
            Some((
                fs::read_to_string(temp.path().join("base.yaml")).ok()?,
                Some("p".to_string()),
            ))
        }));
        let snapshot = service.create(&input("A", "yaml", "port: 1\n")).unwrap();
        let id = snapshot["items"][0]["id"].as_str().unwrap().to_string();
        service.set_enabled(&id, false).unwrap();
        let validation = service.validate().unwrap();
        assert_eq!(validation["valid"], true, "{}", validation);
        assert!(validation["issues"]
            .as_array()
            .unwrap()
            .iter()
            .any(|i| i["level"] == "warning"));
    }

    #[test]
    fn last_known_good_captures_and_rollbacks() {
        let (temp, service) = service();
        fs::write(temp.path().join("base.yaml"), "proxies: []\nrules: []\n").unwrap();
        let service = service.with_base_resolver(Box::new(move || {
            Some((
                fs::read_to_string(temp.path().join("base.yaml")).ok()?,
                Some("p".to_string()),
            ))
        }));
        // A valid set is captured as last-known-good by validate().
        service.create(&input("A", "yaml", "port: 7891\n")).unwrap();
        service.validate().unwrap();
        assert!(service.last_known_good().unwrap().is_object());

        // A subsequent bad edit is rolled back to the captured snapshot.
        let snapshot = service.list().unwrap();
        let id = snapshot["items"][0]["id"].as_str().unwrap().to_string();
        service
            .update(&id, &input("A", "yaml", "rules: [broken\n"))
            .unwrap();
        let restored = service.reset_to_last_good().unwrap();
        assert_eq!(restored["items"][0]["content"], "port: 7891\n");
    }

    #[test]
    fn scoping_and_order_via_preview() {
        // Scoping is exercised through preview(), whose resolver decides the
        // profile (keeps State private).
        let (temp, service) = service();
        fs::write(
            temp.path().join("base.yaml"),
            "proxies: []\nrules: []\nport: 0\n",
        )
        .unwrap();
        // Global override + a profile override for p1 + one for p2.
        service.create(&json!({ "name": "G", "kind": "yaml", "scope": "global", "profileId": null, "content": "port: 1\n" })).unwrap();
        service.create(&json!({ "name": "P", "kind": "yaml", "scope": "profile", "profileId": "p1", "content": "keep-alive: 30\n" })).unwrap();
        service.create(&json!({ "name": "Q", "kind": "yaml", "scope": "profile", "profileId": "p2", "content": "mode: global\n" })).unwrap();
        let service = service.with_base_resolver(Box::new(move || {
            Some((
                fs::read_to_string(temp.path().join("base.yaml")).ok()?,
                Some("p1".to_string()),
            ))
        }));
        let mut preview = service.preview("").unwrap();
        assert_eq!(preview["steps"].as_array().unwrap().len(), 2);
        assert_eq!(preview["steps"][0]["name"], "G");
        assert_eq!(preview["steps"][1]["name"], "P");
        assert_eq!(preview["steps"][1]["scope"], "profile");
        let applied_text = preview["appliedText"]
            .take()
            .as_str()
            .map(str::to_string)
            .unwrap_or_default();
        // appliedText is redacted display text; assert on the unredacted apply
        // path instead by re-running the engine through the public pipeline:
        // (keep-alive only enters via the p1 override, so its presence proves
        // scoping; `port: 1` proves the global override; mode stays `rule`
        // because the p2 override never ran).
        assert!(applied_text.contains("port: 1"), "{applied_text}");
        assert!(applied_text.contains("keep-alive: 30"), "{applied_text}");
        // The p2-scoped override never ran (the base has no `mode` key and
        // Q would have added `mode: global`).
        assert!(!applied_text.contains("mode: global"), "{applied_text}");
        assert!(!applied_text.contains("mode"), "{applied_text}");
    }
}
