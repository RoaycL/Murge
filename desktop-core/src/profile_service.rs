//! Profile service — Rust port of `src/main/profiles/profile-service.ts`
//! (Phase 3A "profiles + source metadata" slice).
//!
//! The validator is the only gate for activation and document edits: a profile
//! is never marked active and a rejected edit never leaves a half-edited
//! document on disk (validate the WOULD-BE state before writing). The raw
//! subscription URL lives ONLY in the source store (OS credential store in
//! production, memory in dev); renderer-visible metadata keeps the redacted
//! URL.
//!
//! Staging notes (fail-closed channels, never silent):
//! - `get-provider-content` reads provider caches through the privileged Go
//!   service — the Phase 3D slice.
//! - `inspect-active-config` composes the EFFECTIVE document (overrides +
//!   core/geodata/TUN runtime composition) — lands with those slices.
//! - Group order and provider catalog parse the active document directly; the
//!   enhanced-document composition arrives with the overrides slice. With all
//!   overrides disabled the enhanced document IS the raw document, so the
//!   staging point is behavior-identical until composition lands.

use std::sync::Mutex;

use serde_json::{json, Value};

use crate::error::IpcError;
use crate::profiles::{
    ConfigEdit, MemoryProfileSourceStore, ProfileRepository, ProfileResult, ProfileSourceStore,
};
use crate::redact::{is_redacted_url, redact_credentials};
use crate::subscription::SubscriptionFetcher;
use crate::validate::{throw_if_invalid, validate_document};

/// A new profile can be activated before it has an ID. Never infer the
/// validation scope from the presence or absence of an ID.
#[derive(Debug, PartialEq, Eq)]
pub enum ValidationTarget {
    Source,
    Live(Option<String>),
}

impl ValidationTarget {
    pub fn import(activate: bool) -> Self {
        if activate {
            Self::Live(None)
        } else {
            Self::Source
        }
    }

    pub fn save(id: &str, active: Option<&str>) -> Self {
        match active {
            Some(active) if active.eq_ignore_ascii_case(id) => Self::Live(Some(active.to_owned())),
            _ => Self::Source,
        }
    }
}

/// Both targets run the real core's `-t` check when available.
pub type SemanticValidator = std::sync::Arc<
    dyn Fn(
            String,
            ValidationTarget,
        ) -> futures_util::future::BoxFuture<'static, Result<(), IpcError>>
        + Send
        + Sync,
>;

/// The raw URL never travels separately from the response it belongs to.
/// Only the download step can construct this structurally checked input.
pub(crate) struct FetchedImport {
    name: String,
    url: String,
    fetched: crate::subscription::FetchSubscriptionResult,
}

/// A validated subscription download waiting to be committed.
pub struct FetchedSource {
    refresh_url: String,
    previous_document: String,
    fetched: crate::subscription::FetchSubscriptionResult,
    checked_source: bool,
}

/// The profile stays active throughout a refresh. Only a changed document
/// needs a rollback point for the consumer check and live reload.
#[derive(Debug)]
pub(crate) struct RefreshRollback {
    id: String,
    document: String,
    before: Value,
    published: Value,
}

pub struct ProfilesService {
    pub(crate) repository: ProfileRepository,
    source_store: Box<dyn ProfileSourceStore + Send + Sync>,
    /// Subscription transport: the running core's mixed-port first (attached
    /// by the production composition), direct as the fallback.
    fetcher: SubscriptionFetcher,
    /// Serializes mutations, mirroring the TS gateway's `runExclusive`.
    lock: Mutex<()>,
    /// Attached once by the Windows composition after the service client
    /// exists; absent in dev and on other platforms (structural checks only).
    semantic: std::sync::OnceLock<SemanticValidator>,
}

impl ProfilesService {
    /// Production constructor: real profile directory + OS credential store.
    pub fn for_paths(profile_root: &std::path::Path, service_name: &str) -> Self {
        ProfilesService {
            repository: ProfileRepository::new(profile_root.to_path_buf()),
            source_store: Box::new(crate::profiles::KeyringProfileSourceStore::new(
                service_name.to_string(),
            )),
            fetcher: SubscriptionFetcher::new(),
            lock: Mutex::new(()),
            semantic: std::sync::OnceLock::new(),
        }
    }

    /// Development/test constructor: ephemeral workspace + memory secrets.
    pub fn for_development(profile_root: &std::path::Path) -> Self {
        ProfilesService {
            repository: ProfileRepository::new(profile_root.to_path_buf()),
            source_store: Box::new(MemoryProfileSourceStore::default()),
            fetcher: SubscriptionFetcher::new(),
            lock: Mutex::new(()),
            semantic: std::sync::OnceLock::new(),
        }
    }

    /// Test builder: swap in a fetcher with an injected resolver/timeout.
    #[allow(dead_code)] // exercised by tests; production uses the default fetcher
    pub fn with_fetcher(mut self, fetcher: SubscriptionFetcher) -> Self {
        self.fetcher = fetcher;
        self
    }

    /// Test hook: replace the fetcher in place (Fixture-style composition).
    #[allow(dead_code)] // exercised by tests; production uses the default fetcher
    pub fn set_fetcher(&mut self, fetcher: SubscriptionFetcher) {
        self.fetcher = fetcher;
    }

    /// Route subscription fetches through the running core's mixed-port
    /// first (the current profile's nodes), direct as the fallback.
    pub fn attach_subscription_proxy(&self, source: crate::subscription::ProxyUrlSource) {
        self.fetcher.attach_proxy(source);
    }

    /// Attach the packaged-host mihomo `-t` gate after the service is composed.
    pub fn set_semantic_validator(&self, validator: SemanticValidator) {
        let _ = self.semantic.set(validator);
    }

    /// The semantic half of `validateDocument`: run the real core's config
    /// check on a document that already passes the structural validator.
    /// Callers run it BEFORE the synchronous write, which repeats the
    /// structural check, so a structural failure keeps its own wording.
    pub async fn check_semantics(
        &self,
        document: &str,
        target: ValidationTarget,
    ) -> ProfileResult<()> {
        match self.semantic_error(document, target).await? {
            Some(message) => Err(IpcError::invalid_argument(format!(
                "配置校验失败：{message}"
            ))),
            None => Ok(()),
        }
    }

    /// Re-check the ACTIVE profile as the core would now load it, after a
    /// change to a layer composed on top of every profile (local nodes,
    /// rules and groups, HTTPS 解密 / rewrite modules). `Ok` when no profile
    /// is active: the strict fallback config carries none of those layers.
    pub async fn check_active_semantics(&self) -> ProfileResult<()> {
        let active = self.get_active()?;
        let Some(document) = active["document"].as_str() else {
            return Ok(());
        };
        let id = active["meta"]["id"].as_str().filter(|id| !id.is_empty());
        self.check_semantics(document, ValidationTarget::Live(id.map(str::to_owned)))
            .await
    }

    /// The core's rejection message, if any (`None` without a gate or when
    /// the structural validator already rejects the document).
    ///
    /// Only a real rejection (`INVALID_ARGUMENT`, mihomo's own output) gates a
    /// write. A check that could not run — no binary resolved yet, a spawn the
    /// OS refused, the privileged service missing — is NOT the document's
    /// fault, so it is logged and the structural checks stay the only gate.
    /// An import must never fail because the core could not be asked.
    pub async fn semantic_error(
        &self,
        document: &str,
        target: ValidationTarget,
    ) -> ProfileResult<Option<String>> {
        let Some(validator) = self.semantic.get().cloned() else {
            return Ok(None);
        };
        if !validate_document(document)?.ok {
            return Ok(None);
        }
        let Err(error) = validator(document.to_string(), target).await else {
            return Ok(None);
        };
        let (code, message) = error.parts();
        if code == crate::error::code::INVALID_ARGUMENT {
            return Ok(Some(message.to_string()));
        }
        crate::diag!("[profiles] 跳过内核配置校验：{message}");
        Ok(None)
    }

    /// The would-be document of an edit, for the semantic gate.
    pub fn preview_edit(&self, id: &str, edits: &[ConfigEdit]) -> ProfileResult<String> {
        let _guard = self.guard();
        self.repository.preview_edit(id, edits)
    }

    fn guard(&self) -> std::sync::MutexGuard<'_, ()> {
        self.lock.lock().expect("profiles mutex poisoned")
    }

    pub fn list(&self) -> ProfileResult<Value> {
        let _guard = self.guard();
        Ok(json!(self.repository.list()?))
    }

    pub fn active_id(&self) -> ProfileResult<Option<String>> {
        let _guard = self.guard();
        self.repository.checked_active_id()
    }

    pub fn get(&self, id: &str) -> ProfileResult<Value> {
        let _guard = self.guard();
        self.repository.get(id)
    }

    /// The active profile (document + metadata) or null. The kernel config
    /// store consumes this at start time (Phase 3B wiring); staging keeps the
    /// method `#[allow(dead_code)]` until then.
    #[allow(dead_code)]
    pub fn get_active(&self) -> ProfileResult<Value> {
        let _guard = self.guard();
        Ok(self
            .repository
            .get_active()?
            .filter(|profile| !profile.is_null())
            .unwrap_or(Value::Null))
    }

    pub fn import(&self, request: &Value) -> ProfileResult<Value> {
        let _guard = self.guard();
        let name = string_arg(request, "name").unwrap_or_default();
        let document = string_arg(request, "document")
            .ok_or_else(|| IpcError::invalid_argument("profile import requires a document"))?;
        let source = request
            .get("source")
            .cloned()
            .unwrap_or_else(|| json!({ "type": "manual" }));
        let activate = request
            .get("activate")
            .and_then(Value::as_bool)
            .unwrap_or(false);
        // Validate BEFORE anything reaches disk (the import envelope is
        // redacted inside the repository).
        throw_if_invalid(&validate_document(&document)?)?;
        self.repository.import(&name, &document, &source, activate)
    }

    /// No persistence or runtime-dependent checks while waiting on the provider.
    pub(crate) async fn fetch_import(
        &self,
        name: String,
        url: String,
    ) -> ProfileResult<FetchedImport> {
        let fetched = crate::subscription::fetch_with_fallback(&self.fetcher, &url).await?;
        throw_if_invalid(&validate_document(&fetched.document)?)?;
        let name = if name.trim().is_empty() {
            fetched
                .suggested_name
                .clone()
                .or_else(|| crate::subscription::derive_fallback_subscription_name(&url))
                .unwrap_or_else(|| "远程订阅".to_string())
        } else {
            name.trim().to_string()
        };
        Ok(FetchedImport { name, url, fetched })
    }

    /// Under the runtime queue, check against the *current* layers. Publish
    /// metadata and secure the raw URL in one profile critical section.
    pub(crate) async fn commit_import(
        &self,
        import: FetchedImport,
        activate: bool,
    ) -> ProfileResult<Value> {
        let FetchedImport { name, url, fetched } = import;
        self.check_semantics(&fetched.document, ValidationTarget::import(activate))
            .await?;
        let guard = self.guard();
        let meta = self
            .repository
            .import(&name, &fetched.document, &fetched.source, false)?;
        let id = meta["id"]
            .as_str()
            .ok_or_else(|| IpcError::internal("导入的配置缺少标识"))?;
        if let Err(error) = self.source_store.set(id, &url) {
            self.repository.delete(id)?;
            return Err(error);
        }
        if activate {
            drop(guard);
            self.activate(id)
        } else {
            Ok(meta)
        }
    }

    /// `updateFromSource`: re-fetch a URL-backed profile's subscription and
    /// replace its stored document with the freshly validated one. The name,
    /// id and active pointer are untouched. The fetch prefers the private raw
    /// URL held in the source store; a REDACTED display URL is refused with
    /// actionable copy instead of a confusing network error.
    /// `update-from-source`, network half. It touches no state, so callers
    /// run it outside the runtime mode queue and then `commit_fetched`.
    pub async fn fetch_from_source(&self, id: &str) -> ProfileResult<FetchedSource> {
        let (refresh_url, previous_document, _) = {
            let _guard = self.guard();
            self.refresh_input(id)?
        }; // Never hold the profile mutex during a download or semantic check.
        let fetched = crate::subscription::fetch_with_fallback(&self.fetcher, &refresh_url).await?;
        // Validate BEFORE writing so a failed update cannot corrupt the doc.
        throw_if_invalid(&validate_document(&fetched.document)?)?;
        // An inactive refresh can run its source-only core check without
        // delaying unrelated mode changes. Live layers need the runtime gate.
        let checked_source =
            ValidationTarget::save(id, self.active_id()?.as_deref()) == ValidationTarget::Source;
        if checked_source {
            self.check_semantics(&fetched.document, ValidationTarget::Source)
                .await?;
        }
        Ok(FetchedSource {
            refresh_url,
            previous_document,
            fetched,
            checked_source,
        })
    }

    /// The write half: re-resolves the source so a profile edited or
    /// re-pointed while the fetch was in flight is never overwritten with the
    /// old subscription's content.
    pub(crate) async fn commit_fetched(
        &self,
        id: &str,
        fetched: FetchedSource,
        target: ValidationTarget,
    ) -> ProfileResult<(Value, Option<RefreshRollback>)> {
        // Re-evaluate against the active pointer held by the runtime gate.
        // A stored-only check never authorizes a live reload.
        if !fetched.checked_source || target != ValidationTarget::Source {
            self.check_semantics(&fetched.fetched.document, target)
                .await?;
        }
        // Address edits do not take the runtime queue. Compare and write under
        // the same lock they use, and return the exact document for rollback.
        let _guard = self.guard();
        let (url, previous_document, before) = self.refresh_input(id)?;
        if url != fetched.refresh_url || previous_document != fetched.previous_document {
            return Err(IpcError::invalid_argument(
                "订阅地址或配置已在更新期间变更，请确认后重试",
            ));
        }
        // Persist/migrate the private refresh address before replacing a
        // valid existing document. A secure-storage failure must leave that
        // document intact.
        self.source_store.set(id, &fetched.refresh_url)?;
        let meta = self.repository.replace_from_source(
            id,
            &fetched.fetched.document,
            &fetched.fetched.source,
        )?;
        let rollback = (previous_document != fetched.fetched.document).then(|| RefreshRollback {
            id: id.to_owned(),
            document: previous_document,
            before,
            published: meta.clone(),
        });
        Ok((meta, rollback))
    }

    pub(crate) fn restore_refresh(&self, rollback: &RefreshRollback) -> ProfileResult<()> {
        let _guard = self.guard();
        self.repository.restore_refresh(
            &rollback.id,
            &rollback.document,
            &rollback.before,
            &rollback.published,
        )
    }

    fn refresh_input(&self, id: &str) -> ProfileResult<(String, String, Value)> {
        let mut profile = self.repository.get(id)?;
        let source = &profile["meta"]["source"];
        if source["type"] != json!("url")
            || source["url"].as_str().map(str::is_empty).unwrap_or(true)
        {
            return Err(IpcError::invalid_argument(
                "该配置没有远程订阅地址，无法更新",
            ));
        }
        let display_url = source["url"].as_str().unwrap_or_default().to_string();
        let url = match self.source_store.get(id)? {
            Some(url) => url,
            // A NON-redacted display URL is still safe to fetch.
            None if !is_redacted_url(&display_url) => display_url,
            None => {
                return Err(IpcError::invalid_argument(
                    "缺少原始订阅地址，无法更新；请删除后重新添加该订阅",
                ))
            }
        };
        let Value::String(document) = profile["document"].take() else {
            return Err(IpcError::internal("profile document is not a string"));
        };
        Ok((url, document, profile["meta"].take()))
    }

    pub fn activate(&self, id: &str) -> ProfileResult<Value> {
        let _guard = self.guard();
        let profile = self.repository.get(id)?;
        let document = profile["document"].as_str().unwrap_or_default();
        throw_if_invalid(&validate_document(document)?)?;
        // Compensate a failed pointer write by restoring the prior active
        // profile — the app never points at a half-activated profile.
        let previous_active = self.repository.checked_active_id()?;
        match self.repository.activate(id) {
            Ok(meta) => Ok(meta),
            Err(error) => {
                if let Some(previous) = previous_active {
                    let _ = self.repository.activate(&previous);
                }
                Err(error)
            }
        }
    }

    pub fn delete(&self, id: &str) -> ProfileResult<Value> {
        let _guard = self.guard();
        // A stale confirmation can arrive after activation. Recheck inside
        // the same service lock that moves the pointer, before touching files
        // or the secure source. Windows profile filenames ignore ASCII case.
        if self
            .repository
            .checked_active_id()?
            .is_some_and(|active| active.eq_ignore_ascii_case(id))
        {
            return Err(IpcError::invalid_argument(
                "当前正在使用的配置不能删除，请先切换到其他配置。",
            ));
        }
        self.repository.delete(id)?;
        // Auxiliary per-profile secrets follow the profile in death. Proxy
        // selection cleanup rides the selection store slice (3B).
        self.source_store.delete(id)?;
        Ok(Value::Null)
    }

    pub fn rename(&self, id: &str, name: &str) -> ProfileResult<Value> {
        let _guard = self.guard();
        self.repository.rename(id, name)
    }

    pub fn edit_document(&self, id: &str, edits: &[ConfigEdit]) -> ProfileResult<Value> {
        let _guard = self.guard();
        // Validate the would-be document so a rejected edit never persists.
        let preview = self.repository.preview_edit(id, edits)?;
        throw_if_invalid(&validate_document(&preview)?)?;
        self.repository.edit_document(id, edits)
    }

    pub fn replace_document(&self, id: &str, document: &str) -> ProfileResult<Value> {
        let _guard = self.guard();
        throw_if_invalid(&validate_document(document)?)?;
        self.repository.replace_document(id, document)
    }

    pub fn get_source_url(&self, id: &str) -> ProfileResult<Value> {
        let _guard = self.guard();
        Ok(match self.source_store.get(id)? {
            Some(url) => Value::String(url),
            None => Value::Null,
        })
    }

    pub fn set_refresh(&self, id: &str, refresh: &Value) -> ProfileResult<Value> {
        let Some(hours) = refresh.get("hours").filter(|v| {
            v.is_null()
                || v.as_u64()
                    .is_some_and(|h| h <= crate::subscription::MAX_UPDATE_HOURS)
        }) else {
            return Err(IpcError::invalid_argument(
                "订阅更新周期应为 1 至 168 小时，0 表示手动更新，null 表示跟随服务端",
            ));
        };
        let remind = refresh["remind"]
            .as_bool()
            .ok_or_else(|| IpcError::invalid_argument("订阅提醒必须是布尔值"))?;
        let _guard = self.guard();
        self.repository
            .set_refresh(id, json!({"hours":hours, "remind":remind}))
    }

    pub fn set_source_url(&self, id: &str, url: &str) -> ProfileResult<Value> {
        let _guard = self.guard();
        let profile = self.repository.get(id)?;
        if profile["meta"]["source"]["type"] != Value::String("url".into()) {
            return Err(IpcError::invalid_argument("只有远程配置可以修改订阅地址"));
        }
        crate::subscription::parse_subscription_url(Some(url))?;
        let previous = self.source_store.get(id)?;
        if previous.as_deref() == Some(url) {
            return Ok(profile["meta"].clone());
        }
        self.source_store.set(id, url)?;
        // A different token on the same host can mean a different account.
        let source = json!({"type":"url","url":redact_credentials(url)});
        match self.repository.replace_source(id, &source) {
            Ok(meta) => Ok(meta),
            Err(error) => {
                let restored = match previous {
                    Some(previous) => self.source_store.set(id, &previous),
                    None => self.source_store.delete(id),
                };
                restored.map_err(|_| {
                    IpcError::internal("保存订阅信息失败，且无法恢复原地址，请重新设置订阅地址")
                })?;
                Err(error)
            }
        }
    }

    pub fn validate(&self, document: &str) -> ProfileResult<Value> {
        let result = validate_document(document)?;
        Ok(json!({ "ok": result.ok, "issues": result.issues }))
    }

    /// Ordered `proxy-groups` names from the active profile document.
    /// (Enhanced-document composition arrives with the overrides slice; with
    /// all overrides disabled this is the same input the TS gate parses.)
    pub fn get_active_group_order(&self) -> ProfileResult<Value> {
        let _guard = self.guard();
        let document = self.active_document()?;
        Ok(json!(crate::profile_parse::parse_proxy_group_order(
            &document
        )))
    }

    /// Declared provider catalog from the active profile document.
    /// `restoreProfileDocument`: write a previous document back (the edit
    /// rollback path of the profile auto-reload gateway). The active pointer
    /// is restored separately.
    pub fn restore_document(&self, id: &str, document: &str) -> ProfileResult<()> {
        let _guard = self.guard();
        self.repository.restore_document(id, document)
    }

    /// `deactivateProfile`: clear the active pointer (rollback of a first
    /// activation).
    pub fn deactivate(&self) -> ProfileResult<()> {
        let _guard = self.guard();
        self.repository.deactivate()
    }

    pub fn get_active_provider_catalog(&self) -> ProfileResult<Value> {
        let _guard = self.guard();
        let document = self.active_document()?;
        Ok(json!(crate::profile_parse::parse_provider_catalog(
            &document
        )))
    }

    fn active_document(&self) -> ProfileResult<String> {
        Ok(self
            .repository
            .get_active()?
            .and_then(|profile| profile["document"].as_str().map(str::to_string))
            .unwrap_or_default())
    }
}

fn string_arg(request: &Value, key: &str) -> Option<String> {
    request.get(key).and_then(Value::as_str).map(str::to_string)
}

#[cfg(test)]
mod tests {
    use super::*;
    use tempfile::TempDir;

    fn service() -> (TempDir, ProfilesService) {
        let temp = TempDir::new().unwrap();
        let service = ProfilesService::for_development(temp.path());
        (temp, service)
    }

    fn import_request(name: &str, document: &str) -> Value {
        json!({ "name": name, "document": document, "source": { "type": "manual" }, "activate": false })
    }

    async fn remote_fixture() -> (TempDir, ProfilesService, String) {
        let (base, _stub) = crate::subscription::test_support::start_http_stub(
            200,
            vec![],
            "proxies: []\nrules: [MATCH,DIRECT]\n".into(),
        );
        let temp = TempDir::new().unwrap();
        let service = ProfilesService::for_development(temp.path()).with_fetcher(
            crate::subscription::SubscriptionFetcher::for_testing(
                std::sync::Arc::new(|_| Vec::new()),
                5000,
                1024 * 1024,
            ),
        );
        let fetched = service.fetch_import("remote".into(), base).await.unwrap();
        let meta = service.commit_import(fetched, false).await.unwrap();
        (temp, service, meta["id"].as_str().unwrap().to_owned())
    }

    #[tokio::test]
    async fn an_immediately_activated_import_must_pass_the_current_layers() {
        let (_temp, service, id) = remote_fixture().await;
        let url = service.get_source_url(&id).unwrap();
        let fetched = service
            .fetch_import("next".into(), url.as_str().unwrap().into())
            .await
            .unwrap();
        service.set_semantic_validator(std::sync::Arc::new(|_, target| {
            assert_eq!(target, ValidationTarget::Live(None));
            Box::pin(async { Err(IpcError::invalid_argument("incompatible override")) })
        }));
        let error = service.commit_import(fetched, true).await.unwrap_err();
        assert!(error.parts().1.contains("incompatible override"));
        assert_eq!(service.list().unwrap().as_array().unwrap().len(), 1);
    }

    #[tokio::test]
    async fn a_refresh_cannot_use_a_source_check_after_activation() {
        let (_temp, service, id) = remote_fixture().await;
        let old = "proxies: []\nrules:\n  - MATCH,REJECT\n";
        service.replace_document(&id, old).unwrap();
        service.set_semantic_validator(std::sync::Arc::new(|_, target| {
            Box::pin(async move {
                match target {
                    ValidationTarget::Source => Ok(()),
                    ValidationTarget::Live(_) => Err(IpcError::invalid_argument("missing target")),
                }
            })
        }));
        let fetched = service.fetch_from_source(&id).await.unwrap();
        service.activate(&id).unwrap();
        let target = ValidationTarget::save(&id, service.active_id().unwrap().as_deref());
        let error = service
            .commit_fetched(&id, fetched, target)
            .await
            .unwrap_err();
        assert!(error.0.contains("missing target"));
        assert_eq!(service.get_active().unwrap()["document"], old);
    }

    #[tokio::test]
    async fn a_fetch_never_resurrects_a_profile_deleted_while_downloading() {
        let (_temp, service, id) = remote_fixture().await;
        let fetched = service.fetch_from_source(&id).await.unwrap();
        service.delete(&id).unwrap();
        assert!(service
            .commit_fetched(&id, fetched, ValidationTarget::Source)
            .await
            .is_err());
        assert!(service.list().unwrap().as_array().unwrap().is_empty());
    }

    #[tokio::test]
    async fn rejected_reload_restores_subscription_schedule_but_keeps_user_preferences() {
        let (_temp, service, id) = remote_fixture().await;
        let old_document = "proxies: []\nrules: [MATCH,REJECT]\n";
        let mut source = service.get(&id).unwrap()["meta"]["source"].clone();
        source["serverUpdateHours"] = json!(12);
        source["fetchedAt"] = json!(1234);
        source["usage"] = json!({"upload": 912});
        service
            .repository
            .replace_from_source(&id, old_document, &source)
            .unwrap();
        service.activate(&id).unwrap();
        let mut old = service.get_active().unwrap();
        let downloaded = service.fetch_from_source(&id).await.unwrap();
        let (meta, undo) = service
            .commit_fetched(&id, downloaded, ValidationTarget::Live(Some(id.clone())))
            .await
            .unwrap();
        assert_ne!(meta["source"]["fetchedAt"], 1234);
        let undo = undo.unwrap();
        old["meta"]["refresh"] = json!({"hours": 4, "remind": true});
        service.set_refresh(&id, &old["meta"]["refresh"]).unwrap();
        // The recovery callback and the dispatch error path both restore.
        service.restore_refresh(&undo).unwrap();
        service.restore_refresh(&undo).unwrap();
        assert_eq!(service.get_active().unwrap(), old);
    }

    #[tokio::test]
    async fn refresh_rollback_preserves_a_subsequent_source_edit() {
        let (_temp, service, id) = remote_fixture().await;
        let old_document = "proxies: []\nrules: [MATCH,REJECT]\n";
        service.replace_document(&id, old_document).unwrap();
        let downloaded = service.fetch_from_source(&id).await.unwrap();
        let (_, undo) = service
            .commit_fetched(&id, downloaded, ValidationTarget::Source)
            .await
            .unwrap();
        let url = "https://example.org/new";
        service.set_source_url(&id, url).unwrap();
        service.rename(&id, "Edited").unwrap();
        let edited = service.get(&id).unwrap();
        service.restore_refresh(&undo.unwrap()).unwrap();
        let restored = service.get(&id).unwrap();
        assert_eq!(restored["document"], old_document);
        assert_eq!(restored["meta"]["source"], edited["meta"]["source"]);
        assert_eq!(restored["meta"]["updatedAt"], edited["meta"]["updatedAt"]);
        assert_eq!(restored["meta"]["name"], "Edited");
        assert_eq!(service.get_source_url(&id).unwrap(), url);
    }

    #[tokio::test]
    async fn delayed_refresh_does_not_erase_an_edit_to_the_same_subscription() {
        let (_temp, service, id) = remote_fixture().await;
        // The runtime queue can delay the commit after the HTTP response.
        let fetched = service.fetch_from_source(&id).await.unwrap();
        let edited = "proxies: []\nrules: [MATCH,REJECT]\n";
        service.replace_document(&id, edited).unwrap();
        assert!(service
            .commit_fetched(&id, fetched, ValidationTarget::Source)
            .await
            .is_err());
        assert_eq!(service.get(&id).unwrap()["document"], edited);

        let retry = service.fetch_from_source(&id).await.unwrap();
        service
            .commit_fetched(&id, retry, ValidationTarget::Source)
            .await
            .unwrap();
        assert_eq!(
            service.get(&id).unwrap()["document"],
            "proxies: []\nrules: [MATCH,DIRECT]\n"
        );
    }

    #[test]
    fn import_validates_before_persisting() {
        let (_temp, service) = service();
        let error = service
            .import(&import_request("Bad", "\t- tab\n"))
            .unwrap_err();
        assert!(error.0.contains("INVALID_ARGUMENT"), "{}", error.0);
        assert!(error.0.contains("配置校验失败"), "{}", error.0);
        assert!(service.list().unwrap().as_array().unwrap().is_empty());
    }

    #[tokio::test]
    async fn semantic_gate_reports_the_core_rejection() {
        let (_temp, service) = service();
        // No gate attached (dev/other platforms): structural checks only.
        assert!(service
            .check_semantics("port: 7890\n", ValidationTarget::Source)
            .await
            .is_ok());
        service.set_semantic_validator(std::sync::Arc::new(
            |document: String, _target: ValidationTarget| {
                Box::pin(async move {
                    if document.contains("bad-rule") {
                        Err(IpcError::invalid_argument("rules[0] [bad-rule] error"))
                    } else {
                        Ok(())
                    }
                })
            },
        ));
        assert!(service
            .check_semantics("port: 7890\n", ValidationTarget::Source)
            .await
            .is_ok());
        let error = service
            .check_semantics("rules:\n  - bad-rule\n", ValidationTarget::Source)
            .await
            .unwrap_err();
        assert!(error.0.contains("配置校验失败"), "{}", error.0);
        assert!(error.0.contains("bad-rule"), "{}", error.0);
        // A structurally broken document keeps the structural wording.
        assert_eq!(
            service
                .semantic_error("\t- tab bad-rule\n", ValidationTarget::Source)
                .await
                .unwrap(),
            None
        );
    }

    #[tokio::test]
    async fn active_check_hands_the_gate_the_active_profile_and_its_id() {
        let (_temp, service) = service();
        type Calls = std::sync::Mutex<Vec<(String, ValidationTarget)>>;
        let seen: std::sync::Arc<Calls> = Default::default();
        let record = seen.clone();
        service.set_semantic_validator(std::sync::Arc::new(
            move |document: String, target: ValidationTarget| {
                record.lock().unwrap().push((document.clone(), target));
                Box::pin(async move {
                    if document.contains("reject-me") {
                        Err(IpcError::invalid_argument("proxy [WG] missing private-key"))
                    } else {
                        Ok(())
                    }
                })
            },
        ));
        // No active profile: the fallback config has no composed layers.
        service.check_active_semantics().await.unwrap();
        assert!(seen.lock().unwrap().is_empty());

        let meta = service
            .import(&import_request("Home", "port: 7890\n# reject-me\n"))
            .unwrap();
        let id = meta["id"].as_str().unwrap().to_string();
        service.activate(&id).unwrap();
        let error = service.check_active_semantics().await.unwrap_err();
        assert!(error.0.contains("missing private-key"), "{}", error.0);
        let calls = seen.lock().unwrap();
        assert_eq!(calls.len(), 1);
        assert!(calls[0].0.contains("port: 7890"));
        assert_eq!(calls[0].1, ValidationTarget::Live(Some(id)));
    }

    #[tokio::test]
    async fn a_check_that_cannot_run_never_blocks_an_import() {
        // The TUN service missing, no binary resolved yet, a spawn the OS
        // refused: none of it is the document's fault, so the import stands.
        let (_temp, service) = service();
        service.set_semantic_validator(std::sync::Arc::new(
            |_document: String, _target: ValidationTarget| {
                Box::pin(async move {
                    Err(IpcError::code(
                        crate::error::code::KERNEL_SPAWN_FAILED,
                        "TUN 服务未安装",
                    ))
                })
            },
        ));
        assert_eq!(
            service
                .semantic_error("port: 7890\n", ValidationTarget::Source)
                .await
                .unwrap(),
            None
        );
        service
            .check_semantics("port: 7890\n", ValidationTarget::Source)
            .await
            .unwrap();
        service
            .import(&import_request("Home", "port: 7890\n"))
            .expect("a core that cannot be asked keeps the import working");
        assert_eq!(service.list().unwrap().as_array().unwrap().len(), 1);
    }

    #[test]
    fn import_then_list_and_get() {
        let (_temp, service) = service();
        let meta = service
            .import(&import_request("Home", "port: 7890\n"))
            .unwrap();
        assert_eq!(meta["name"], "Home");
        assert_eq!(service.list().unwrap().as_array().unwrap().len(), 1);
        let profile = service.get(meta["id"].as_str().unwrap()).unwrap();
        assert_eq!(profile["document"], "port: 7890\n");
    }

    #[test]
    fn activate_gates_on_validation() {
        let (_temp, service) = service();
        // Seed an INVALID meta+doc directly (bypassing import validation) to
        // prove activation refuses invalid documents.
        let meta = service
            .repository
            .import("Bad", "doc", &json!({"type":"manual"}), false)
            .unwrap();
        let id = meta["id"].as_str().unwrap().to_string();
        // Overwrite the doc with a duplicate-key document (structurally invalid).
        std::fs::write(
            service.repository.doc_path(&id).unwrap(),
            "port: 1\nport: 2\n",
        )
        .unwrap();
        let error = service.activate(&id).unwrap_err();
        assert!(error.0.contains("重复的顶层键"), "{}", error.0);
        assert_eq!(service.get_active().unwrap(), Value::Null);
    }

    #[test]
    fn activate_then_list_marks_active() {
        let (_temp, service) = service();
        let a = service.import(&import_request("A", "port: 1\n")).unwrap();
        let id = a["id"].as_str().unwrap().to_string();
        let meta = service.activate(&id).unwrap();
        assert_eq!(meta["active"], true);
        let list = service.list().unwrap();
        assert_eq!(list.as_array().unwrap()[0]["active"], true);
        assert!(service.get_active().unwrap().is_object());
    }

    #[test]
    fn delete_rechecks_activation_and_preserves_the_profile_and_source() {
        let (_temp, service) = service();
        let url = "https://example.com/source";
        let added = service
            .import(&json!({
                "name": "Remote", "document": "mode: rule\n",
                "source": { "type": "url", "url": url },
            }))
            .unwrap();
        let id = added["id"].as_str().unwrap();
        service.set_source_url(id, url).unwrap();
        // The UI opened a confirmation while Remote was still inactive.
        service.activate(id).unwrap();
        let error = service.delete(id).unwrap_err();
        assert_eq!(error.parts().0, crate::error::code::INVALID_ARGUMENT);
        assert_eq!(service.get_active().unwrap()["document"], "mode: rule\n");
        assert_eq!(service.get_source_url(id).unwrap(), url);

        let other = service
            .import(&import_request("Other", "port: 1\n"))
            .unwrap();
        service.activate(other["id"].as_str().unwrap()).unwrap();
        assert_eq!(service.delete(id).unwrap(), Value::Null);
        assert_eq!(service.get_active().unwrap()["meta"]["id"], other["id"]);
        assert!(service.get(id).is_err());
        assert_eq!(service.get_source_url(id).unwrap(), Value::Null);
    }

    #[test]
    fn delete_stops_when_the_active_pointer_is_unreadable() {
        let (temp, service) = service();
        let added = service.import(&import_request("A", "port: 1\n")).unwrap();
        let id = added["id"].as_str().unwrap();
        std::fs::create_dir(temp.path().join(crate::profiles::ACTIVE_FILE)).unwrap();
        let error = service.delete(id).unwrap_err();
        assert_eq!(error.parts().0, crate::error::code::INTERNAL);
        assert_eq!(service.get(id).unwrap()["document"], "port: 1\n");
    }

    #[test]
    fn delete_removes_profile_and_secret() {
        let (_temp, service) = service();
        let a = service
            .import(&json!({ "name": "A", "document": "mode: rule\n", "source": { "type": "url", "url": "https://old.example.com" } }))
            .unwrap();
        let id = a["id"].as_str().unwrap().to_string();
        service
            .set_source_url(&id, "https://example.com/sub?token=1")
            .unwrap();
        service.delete(&id).unwrap();
        assert!(service.list().unwrap().as_array().unwrap().is_empty());
        assert_eq!(service.get_source_url(&id).unwrap(), Value::Null);
    }

    #[test]
    fn set_source_url_requires_url_type() {
        let (_temp, service) = service();
        let a = service
            .import(&import_request("A", "mode: rule\n"))
            .unwrap();
        let id = a["id"].as_str().unwrap().to_string();
        let error = service
            .set_source_url(&id, "https://example.com")
            .unwrap_err();
        assert!(
            error.0.contains("只有远程配置可以修改订阅地址"),
            "{}",
            error.0
        );
    }

    #[test]
    fn refresh_settings_survive_downloads_without_changing_the_document_clock() {
        let (_temp, service) = service();
        let a = service
            .import(&import_request("S", "mode: rule\n"))
            .unwrap();
        let id = a["id"].as_str().unwrap();
        let prefs = json!({"hours":0,"remind":false});
        assert!(service.set_refresh(id, &prefs).is_err());
        let source = json!({"type":"url","url":"https://old.example.com", "expire": 1800000000, "serverUpdateHours": 24});
        let initial = service.repository.replace_source(id, &source).unwrap();
        for bad in [
            json!({}),
            json!({"hours":-1, "remind":true}),
            json!({"hours":169,"remind":true}),
            json!({"hours":12,"remind":"false"}),
        ] {
            assert!(service.set_refresh(id, &bad).is_err());
        }
        let meta = service.set_refresh(id, &prefs).unwrap();
        assert_eq!(meta["updatedAt"], initial["updatedAt"]);
        let next = service
            .repository
            .replace_from_source(id, "mode: rule\n", &source)
            .unwrap();
        assert_eq!(next["refresh"], prefs);
        let changed = service
            .set_source_url(id, "https://new.example.com/sub")
            .unwrap();
        assert_eq!(changed["refresh"], prefs);
        assert!(changed["source"]["expire"].is_null());
        assert!(changed["source"]["serverUpdateHours"].is_null());
    }

    #[test]
    fn set_source_url_redacts_but_keeps_raw_in_store() {
        let (_temp, service) = service();
        let a = service
            .import(&import_request("S", "mode: rule\n"))
            .unwrap();
        let id = a["id"].as_str().unwrap().to_string();
        // Promote to a url source through replace_source, then set the URL.
        service
            .repository
            .replace_source(
                &id,
                &json!({ "type": "url", "url": "https://old.example.com" }),
            )
            .unwrap();
        let meta = service
            .set_source_url(&id, "https://user:secret@example.com/sub?token=abc")
            .unwrap();
        assert!(!meta["source"]["url"].as_str().unwrap().contains("secret"));
        let raw = service.get_source_url(&id).unwrap();
        assert_eq!(
            raw,
            Value::String("https://user:secret@example.com/sub?token=abc".into())
        );
    }

    #[test]
    fn edit_document_validates_preview() {
        let (_temp, service) = service();
        let a = service
            .import(&import_request("A", "port: 1\nmode: rule\n"))
            .unwrap();
        let id = a["id"].as_str().unwrap().to_string();
        // A valid scalar edit succeeds and keeps other lines.
        let meta = service
            .edit_document(
                &id,
                &[ConfigEdit {
                    key: "mode".into(),
                    value: "global".into(),
                }],
            )
            .unwrap();
        assert!(meta["updatedAt"].as_u64().is_some());
        let profile = service.get(&id).unwrap();
        assert_eq!(profile["document"], "port: 1\nmode: global\n");
    }

    #[test]
    fn replace_document_gates_invalid() {
        let (_temp, service) = service();
        let a = service
            .import(&import_request("A", "mode: rule\n"))
            .unwrap();
        let id = a["id"].as_str().unwrap().to_string();
        let error = service.replace_document(&id, "rules: ['x'\n").unwrap_err();
        assert!(
            error.0.contains("存在未闭合的方括号或花括号"),
            "{}",
            error.0
        );
        // The stored document is untouched after a rejected replace.
        assert_eq!(service.get(&id).unwrap()["document"], "mode: rule\n");
    }

    #[test]
    fn validate_reports_issues_envelope() {
        let (_temp, service) = service();
        let result = service.validate("udp: true\nmode: rule\n").unwrap();
        assert_eq!(result["ok"], true);
        assert!(result["issues"]
            .as_array()
            .unwrap()
            .iter()
            .any(|i| i["severity"] == "warning"));
    }

    #[test]
    fn group_order_and_catalog_read_active_document() {
        let (_temp, service) = service();
        let document = "proxy-groups:\n  - name: A\n    type: select\nproxy-providers:\n  p:\n    url: https://x\n";
        let a = service.import(&import_request("A", document)).unwrap();
        service.activate(a["id"].as_str().unwrap()).unwrap();
        assert_eq!(service.get_active_group_order().unwrap(), json!(["A"]));
        let catalog = service.get_active_provider_catalog().unwrap();
        assert_eq!(catalog["proxy"][0]["name"], "p");
    }

    #[test]
    fn group_order_is_empty_without_active_profile() {
        let (_temp, service) = service();
        assert_eq!(service.get_active_group_order().unwrap(), json!([]));
        let catalog = service.get_active_provider_catalog().unwrap();
        assert_eq!(catalog["proxy"], json!([]));
        assert_eq!(catalog["rule"], json!([]));
    }
}
