//! Profile storage — byte-compatible port of
//! `src/main/profiles/profile-repository.ts` + `profile-source-store.ts`
//! (Phase 3A "profiles + source metadata" slice).
//!
//! Contract preserved exactly:
//! - Layout: `<rootDir>/<id>.yaml` (verbatim document) + `<id>.meta.json`
//!   (compact JSON) + `active.json` (active id or empty). Reads/writes are
//!   restricted to the root; an imported document can never escape it.
//! - Every write is atomic (temp `.tmp-<ms>-<uuid>` + fsync + rename) with
//!   0o600 permissions: a profile YAML can embed proxy credentials, so it must
//!   never be group/other-readable, and a crash mid-write can never leave a
//!   torn file that would silently deactivate the kernel's profile.
//! - Commit order on import: document, then meta, then (optionally) the
//!   activation pointer — a partially-imported profile is never listed.
//! - Names are unique case-insensitively; ids are restricted to
//!   `[A-Za-z0-9_-]+` (path-traversal safe); meta files that fail to parse are
//!   skipped by `list` instead of failing the whole list; deleting the active
//!   profile clears the pointer.
//! - Documents are NEVER re-serialized wholesale: supported edits are surgical
//!   scalar replacements that preserve unknown keys, their order and comments.
//! - Meta JSON is compact (`JSON.stringify` parity) with insertion-order keys
//!   (serde_json `preserve_order`), unknown meta fields survive rewrites.

use std::collections::{HashMap, HashSet};
use std::fs::{self, File, OpenOptions};
use std::io::Write;
use std::ops::Range;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};
use std::time::{SystemTime, UNIX_EPOCH};

use serde_json::{json, Map, Value};
use yaml_rust2::parser::{Event, Parser};
use yaml_rust2::scanner::{Marker, TScalarStyle};

use crate::error::IpcError;
use crate::redact::redact_credentials;

pub const DOC_EXTENSION: &str = ".yaml";
pub const META_EXTENSION: &str = ".meta.json";
pub const ACTIVE_FILE: &str = "active.json";

pub type ProfileResult<T> = Result<T, IpcError>;

/// Epoch milliseconds — shared clock for store timestamps.
pub fn epoch_millis_now() -> u64 {
    epoch_millis()
}

fn epoch_millis() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_millis() as u64)
        .unwrap_or(0)
}

/// Reject identifiers that could break out of the profile directory through
/// path traversal or separator tricks.
pub fn sanitize_id(id: &str) -> ProfileResult<()> {
    if id.is_empty()
        || !id
            .chars()
            .all(|c| c.is_ascii_alphanumeric() || c == '_' || c == '-')
    {
        return Err(IpcError::invalid_argument(
            "profile id contains invalid characters",
        ));
    }
    Ok(())
}

fn normalize_name(name: &str) -> String {
    name.trim().to_lowercase()
}

/// The profile directory repository. Sync by design: callers serialize access
/// through the service mutex (the TS version used a promise queue).
pub struct ProfileRepository {
    root_dir: PathBuf,
    activation: AtomicU64,
    id_generator: Box<dyn Fn() -> String + Send + Sync>,
    now: Box<dyn Fn() -> u64 + Send + Sync>,
}

impl ProfileRepository {
    pub fn new(root_dir: PathBuf) -> Self {
        ProfileRepository {
            root_dir,
            activation: AtomicU64::new(0),
            id_generator: Box::new(|| uuid::Uuid::new_v4().to_string()),
            now: Box::new(epoch_millis),
        }
    }

    /// Test constructor with an injectable clock and id generator.
    #[allow(dead_code)]
    pub fn with_injections(
        root_dir: PathBuf,
        id_generator: Box<dyn Fn() -> String + Send + Sync>,
        now: Box<dyn Fn() -> u64 + Send + Sync>,
    ) -> Self {
        ProfileRepository {
            root_dir,
            activation: AtomicU64::new(0),
            id_generator,
            now,
        }
    }

    /// Lexical path resolution mirroring TS `resolve()`: normalize `.`/`..`
    /// without following symlinks or requiring existence.
    fn lexical_resolve(&self, target: &Path) -> PathBuf {
        let combined = if target.is_absolute() {
            target.to_path_buf()
        } else {
            self.root_dir.join(target)
        };
        let mut out = PathBuf::new();
        for component in combined.components() {
            match component {
                std::path::Component::CurDir => {}
                std::path::Component::ParentDir => {
                    out.pop();
                }
                other => out.push(other.as_os_str()),
            }
        }
        out
    }

    fn assert_inside_root(&self, target: &Path) -> ProfileResult<()> {
        let root = self.lexical_resolve(Path::new(""));
        let resolved = self.lexical_resolve(target);
        if resolved != root && !resolved.starts_with(&root) {
            return Err(IpcError::invalid_argument(
                "path escapes the profile directory",
            ));
        }
        Ok(())
    }

    pub(crate) fn doc_path(&self, id: &str) -> ProfileResult<PathBuf> {
        sanitize_id(id)?;
        let path = self.root_dir.join(format!("{id}{DOC_EXTENSION}"));
        self.assert_inside_root(&path)?;
        Ok(path)
    }

    pub(crate) fn meta_path(&self, id: &str) -> ProfileResult<PathBuf> {
        sanitize_id(id)?;
        let path = self.root_dir.join(format!("{id}{META_EXTENSION}"));
        self.assert_inside_root(&path)?;
        Ok(path)
    }

    fn active_path(&self) -> PathBuf {
        self.root_dir.join(ACTIVE_FILE)
    }

    fn read_active(&self) -> Option<String> {
        self.checked_active_id().ok().flatten()
    }

    /// Destructive operations must distinguish an absent pointer from an
    /// unreadable one. Never infer the active ID from a best-effort list.
    pub(crate) fn checked_active_id(&self) -> ProfileResult<Option<String>> {
        let raw = match fs::read_to_string(self.active_path()) {
            Ok(raw) => raw,
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => return Ok(None),
            Err(error) => return Err(IpcError::internal(format!("无法确认当前配置：{error}"))),
        };
        let id = raw.trim();
        if id.is_empty() {
            return Ok(None);
        }
        sanitize_id(id)?;
        Ok(Some(id.to_owned()))
    }

    /// Atomic 0o600 write with fsync: crash leaves either the old or the new
    /// content, never a torn file. A failed write removes its temp file.
    fn write_bytes(&self, path: &Path, content: &str) -> ProfileResult<()> {
        if let Some(parent) = path.parent() {
            fs::create_dir_all(parent).map_err(|error| {
                IpcError::internal(format!("unable to create profile directory: {error}"))
            })?;
        }
        let temp = self
            .root_dir
            .join(format!(".tmp-{}-{}", epoch_millis(), uuid::Uuid::new_v4()));
        self.assert_inside_root(&temp)?;
        let open = || -> std::io::Result<File> {
            let mut options = OpenOptions::new();
            options.write(true).create(true).truncate(true);
            #[cfg(unix)]
            {
                use std::os::unix::fs::OpenOptionsExt;
                options.mode(0o600);
            }
            options.open(&temp)
        };
        let result = open().and_then(|mut handle| {
            handle.write_all(content.as_bytes())?;
            handle.flush()?;
            handle.sync_all()
        });
        match result {
            Ok(()) => fs::rename(&temp, path).map_err(|error| {
                let _ = fs::remove_file(&temp);
                IpcError::internal(format!("unable to finalize profile write: {error}"))
            }),
            Err(error) => {
                let _ = fs::remove_file(&temp);
                Err(IpcError::internal(format!(
                    "unable to write profile: {error}"
                )))
            }
        }
    }

    fn write_active(&self, id: Option<&str>) -> ProfileResult<()> {
        self.write_bytes(&self.active_path(), id.unwrap_or(""))?;
        self.activation.fetch_add(1, Ordering::Release);
        Ok(())
    }

    /// Invalidate in-flight node probes even after a quick A → B → A switch.
    pub(crate) fn activation(&self) -> u64 {
        self.activation.load(Ordering::Acquire)
    }

    /// Generate a fresh identifier not already present on disk.
    fn create_id(&self) -> String {
        loop {
            let id = (self.id_generator)();
            if !self.meta_path(&id).map(|p| p.exists()).unwrap_or(true) {
                return id;
            }
        }
    }

    fn read_meta(&self, id: &str) -> ProfileResult<Value> {
        let path = self.meta_path(id)?;
        let raw = fs::read_to_string(&path)
            .map_err(|_| IpcError::not_found(format!("profile {id} not found")))?;
        serde_json::from_str(&raw)
            .map_err(|_| IpcError::not_found(format!("profile {id} not found")))
    }

    /// All metas sorted by creation time, with the active flag from the
    /// pointer. Torn/unreadable meta files are skipped, not fatal.
    pub fn list(&self) -> ProfileResult<Vec<Value>> {
        fs::create_dir_all(&self.root_dir).map_err(|error| {
            IpcError::internal(format!("unable to create profile directory: {error}"))
        })?;
        let active_id = self.read_active();
        let entries = fs::read_dir(&self.root_dir).map_err(|error| {
            IpcError::internal(format!("unable to read profile directory: {error}"))
        })?;
        let mut metas: Vec<Value> = Vec::new();
        for entry in entries.flatten() {
            let name = entry.file_name().to_string_lossy().to_string();
            if !name.ends_with(META_EXTENSION) {
                continue;
            }
            let id = &name[..name.len() - META_EXTENSION.len()];
            let Ok(raw) = fs::read_to_string(self.meta_path(id).unwrap_or_default()) else {
                continue;
            };
            let Ok(mut meta) = serde_json::from_str::<Value>(&raw) else {
                continue;
            };
            if let Some(object) = meta.as_object_mut() {
                object.insert(
                    "active".into(),
                    Value::Bool(active_id.as_deref() == Some(id)),
                );
                metas.push(meta);
            }
        }
        metas.sort_by_key(|meta| meta["createdAt"].as_u64().unwrap_or(0));
        Ok(metas)
    }

    /// Metadata plus the verbatim document.
    pub fn get(&self, id: &str) -> ProfileResult<Value> {
        let meta = self.read_meta(id)?;
        let doc_path = self.doc_path(id)?;
        let document = fs::read_to_string(&doc_path).map_err(|error| {
            IpcError::internal(format!("unable to read profile document: {error}"))
        })?;
        let mut meta = meta;
        if let Some(object) = meta.as_object_mut() {
            object.insert(
                "active".into(),
                Value::Bool(self.read_active().as_deref() == Some(id)),
            );
        }
        Ok(json!({ "meta": meta, "document": document }))
    }

    /// The currently active profile, or null when none is active. A pointer to
    /// a deleted profile reads as null (NOT_FOUND is swallowed).
    pub fn get_active(&self) -> ProfileResult<Option<Value>> {
        let Some(active_id) = self.read_active() else {
            return Ok(None);
        };
        match self.get(&active_id) {
            Ok(profile) => Ok(Some(profile)),
            Err(error) if error.0.contains("NOT_FOUND") => Ok(None),
            Err(error) => Err(error),
        }
    }

    fn ensure_unique_name(&self, name: &str, exclude_id: Option<&str>) -> ProfileResult<()> {
        let normalized = normalize_name(name);
        for meta in self.list()? {
            let id = meta["id"].as_str().unwrap_or_default();
            let existing = meta["name"].as_str().unwrap_or_default();
            if exclude_id != Some(id) && normalize_name(existing) == normalized {
                return Err(IpcError::invalid_argument(format!(
                    "a profile named \"{name}\" already exists"
                )));
            }
        }
        Ok(())
    }

    /// Persist a new profile: document first, then meta, then the activation
    /// pointer. Source URLs are credential-redacted before persisting.
    pub fn import(
        &self,
        name: &str,
        document: &str,
        source: &Value,
        activate: bool,
    ) -> ProfileResult<Value> {
        fs::create_dir_all(&self.root_dir).map_err(|error| {
            IpcError::internal(format!("unable to create profile directory: {error}"))
        })?;
        self.ensure_unique_name(name, None)?;
        let id = self.create_id();
        let timestamp = (self.now)();

        let mut source = source.clone();
        if let Some(object) = source.as_object_mut() {
            if let Some(Value::String(url)) = object.get("url") {
                let redacted = redact_credentials(url);
                object.insert("url".into(), Value::String(redacted));
            }
        }

        let mut meta = Map::new();
        meta.insert("id".into(), Value::String(id.clone()));
        meta.insert("name".into(), Value::String(name.trim().to_string()));
        meta.insert("source".into(), source);
        meta.insert("size".into(), Value::Number(document.len().into()));
        meta.insert("createdAt".into(), Value::Number(timestamp.into()));
        meta.insert("updatedAt".into(), Value::Number(timestamp.into()));
        meta.insert("active".into(), Value::Bool(false));
        let mut meta = Value::Object(meta);

        self.write_bytes(&self.doc_path(&id)?, document)?;
        self.write_bytes(
            &self.meta_path(&id)?,
            &serde_json::to_string(&meta).expect("meta serializes"),
        )?;
        if activate {
            self.write_active(Some(&id))?;
            if let Some(object) = meta.as_object_mut() {
                object.insert("active".into(), Value::Bool(true));
            }
        }
        Ok(meta)
    }

    pub fn activate(&self, id: &str) -> ProfileResult<Value> {
        let profile = self.get(id)?;
        self.write_active(Some(id))?;
        let mut meta = profile["meta"].clone();
        if let Some(object) = meta.as_object_mut() {
            object.insert("active".into(), Value::Bool(true));
        }
        Ok(meta)
    }

    /// Clear the active pointer without deleting a stored profile.
    #[allow(dead_code)]
    pub fn deactivate(&self) -> ProfileResult<()> {
        self.write_active(None)
    }

    pub fn delete(&self, id: &str) -> ProfileResult<()> {
        let active_id = self.read_active();
        for path in [self.doc_path(id)?, self.meta_path(id)?] {
            if let Err(error) = fs::remove_file(path) {
                if error.kind() != std::io::ErrorKind::NotFound {
                    return Err(IpcError::internal(format!("删除本地配置文件失败：{error}")));
                }
            }
        }
        // Deleting the active profile clears the pointer so the app never
        // references a missing profile.
        if active_id.as_deref() == Some(id) {
            self.write_active(None)?;
        }
        Ok(())
    }

    pub fn rename(&self, id: &str, name: &str) -> ProfileResult<Value> {
        self.ensure_unique_name(name, Some(id))?;
        let profile = self.get(id)?;
        let mut meta = profile["meta"].clone();
        if let Some(object) = meta.as_object_mut() {
            object.insert("name".into(), Value::String(name.trim().to_string()));
            object.insert("updatedAt".into(), Value::Number((self.now)().into()));
        }
        self.write_bytes(
            &self.meta_path(id)?,
            &serde_json::to_string(&meta).expect("meta serializes"),
        )?;
        Ok(meta)
    }

    /// The document `edit_document` would write, WITHOUT persisting it — the
    /// service validates the preview before anything reaches disk.
    pub fn preview_edit(&self, id: &str, edits: &[ConfigEdit]) -> ProfileResult<String> {
        let profile = self.get(id)?;
        let document = profile["document"]
            .as_str()
            .ok_or_else(|| IpcError::internal("profile document is not a string"))?;
        apply_edits(document, edits)
    }

    /// Surgical scalar edits: only listed top-level keys change; unknown keys,
    /// their order and comments survive verbatim.
    pub fn edit_document(&self, id: &str, edits: &[ConfigEdit]) -> ProfileResult<Value> {
        let profile = self.get(id)?;
        let updated_document =
            apply_edits(profile["document"].as_str().unwrap_or_default(), edits)?;
        self.commit_document(id, profile, &updated_document, None)
    }

    /// Restore a trusted document snapshot after a failed live apply.
    pub fn restore_document(&self, id: &str, document: &str) -> ProfileResult<()> {
        self.replace_document(id, document).map(|_| ())
    }

    pub fn replace_document(&self, id: &str, document: &str) -> ProfileResult<Value> {
        self.commit_document(id, self.get(id)?, document, None)
    }

    fn commit_document(
        &self,
        id: &str,
        mut profile: Value,
        document: &str,
        source: Option<&Value>,
    ) -> ProfileResult<Value> {
        let mut meta = profile["meta"].take();
        if !meta.is_object() {
            return Err(IpcError::internal(format!("配置 {id} 的元数据格式错误")));
        }
        if let Some(source) = source {
            meta["source"] = source.clone();
        }
        meta["updatedAt"] = (self.now)().into();
        self.publish_document(id, profile, document, meta)
    }

    /// A failed reload must not advance fetchedAt or replace the provider's
    /// refresh interval. Preserve preferences, names and source edits made
    /// while awaiting the core. The recovery callback may already have run.
    pub(crate) fn restore_refresh(
        &self,
        id: &str,
        document: &str,
        before: &Value,
        published: &Value,
    ) -> ProfileResult<()> {
        let current = self.get(id)?;
        let mut meta = current["meta"].clone();
        if !meta.is_object() {
            return Err(IpcError::internal(format!("配置 {id} 的元数据格式错误")));
        }
        if meta["source"] == published["source"] {
            meta["source"] = before["source"].clone();
            if meta["updatedAt"] == published["updatedAt"] && meta["name"] == published["name"] {
                meta["updatedAt"] = before["updatedAt"].clone();
            }
        }
        if current["document"] == document && current["meta"] == meta {
            return Ok(());
        }
        self.publish_document(id, current, document, meta)
            .map(|_| ())
    }

    /// Metadata and YAML are separate files. If publishing metadata fails,
    /// restore the previous YAML before the service releases its profile lock.
    fn publish_document(
        &self,
        id: &str,
        profile: Value,
        document: &str,
        mut meta: Value,
    ) -> ProfileResult<Value> {
        let doc_path = self.doc_path(id)?;
        let meta_path = self.meta_path(id)?;
        meta["size"] = document.len().into();
        let encoded = serde_json::to_string(&meta).expect("meta serializes");
        let previous = profile["document"]
            .as_str()
            .ok_or_else(|| IpcError::internal("profile document is not a string"))?;
        if previous != document {
            self.write_bytes(&doc_path, document)?;
        }
        if let Err(error) = self.write_bytes(&meta_path, &encoded) {
            if previous != document {
                self.write_bytes(&doc_path, previous).map_err(|rollback| {
                    IpcError::internal(format!(
                        "配置 {id} 元数据写入失败（{}），还原原配置也失败（{}）。请检查磁盘空间和写入权限。",
                        error.extract_message(), rollback.extract_message()
                    ))
                })?;
            }
            return Err(IpcError::internal(format!(
                "配置 {id} 元数据写入失败，已保留原配置（{}）",
                error.extract_message()
            )));
        }
        Ok(meta)
    }

    /// Refresh preferences belong to the profile, not to provider-supplied
    /// metadata. A preference change never advances the document timestamp.
    pub fn set_refresh(&self, id: &str, refresh: Value) -> ProfileResult<Value> {
        let mut meta = self.read_meta(id)?;
        if meta["source"]["type"] != "url" {
            return Err(IpcError::invalid_argument("只有远程订阅可以设置自动更新"));
        }
        meta["refresh"] = refresh;
        self.write_bytes(
            &self.meta_path(id)?,
            &serde_json::to_string(&meta).expect("meta serializes"),
        )?;
        Ok(meta)
    }

    pub fn replace_source(&self, id: &str, source: &Value) -> ProfileResult<Value> {
        let profile = self.get(id)?;
        let mut meta = profile["meta"].clone();
        if let Some(object) = meta.as_object_mut() {
            object.insert("source".into(), source.clone());
            object.insert("updatedAt".into(), Value::Number((self.now)().into()));
        }
        self.write_bytes(
            &self.meta_path(id)?,
            &serde_json::to_string(&meta).expect("meta serializes"),
        )?;
        Ok(meta)
    }

    /// Replace document and source without changing the name, id or active pointer.
    pub fn replace_from_source(
        &self,
        id: &str,
        document: &str,
        source: &Value,
    ) -> ProfileResult<Value> {
        self.commit_document(id, self.get(id)?, document, Some(source))
    }
}

/// One supported scalar edit (`shared/profiles.ts` `ConfigEdit`).
#[derive(Debug, Clone)]
pub struct ConfigEdit {
    pub key: String,
    pub value: String,
}

// Keep byte ranges into the original YAML. Re-serializing a mapping would
// discard comments, quoting, line endings and unrelated formatting.
struct ScalarLayout {
    values: HashMap<String, Range<usize>>,
    insert: usize,
    flow: bool,
    empty: bool,
}

const PROXY_FIELDS: [&str; 2] = ["mode", "mixed-port"];

fn scalar_layout(document: &str, keys: &[&str]) -> Option<ScalarLayout> {
    let source = document.strip_prefix('\u{feff}').unwrap_or(document);
    if source.contains('\0')
        || source
            .split('\r')
            .skip(1)
            .any(|tail| !tail.starts_with('\n'))
    {
        return None;
    }
    // yaml-rust2 counts columns in characters, not UTF-8 bytes. Convert only
    // the first key and requested values, even in profiles with many rules.
    let offset = |mark: Marker| -> Option<usize> {
        let line = source
            .split_inclusive('\n')
            .take(mark.line() - 1)
            .map(str::len)
            .sum::<usize>();
        let col = source[line..]
            .lines()
            .next()?
            .char_indices()
            .nth(mark.col())?
            .0;
        Some(document.len() - source.len() + line + col)
    };
    let mut parser = Parser::new_from_str(source);
    let (Event::StreamStart, _) = parser.next_token().ok()? else {
        return None;
    };
    let (Event::DocumentStart, _) = parser.next_token().ok()? else {
        return None;
    };
    let (Event::MappingStart(0, None), mark) = parser.next_token().ok()? else {
        return None;
    };
    let mut insert = offset(mark)?;
    let flow = document[insert..].starts_with('{');
    if flow {
        insert += 1;
    }
    let mut values = HashMap::new();
    let mut seen = HashSet::new();
    loop {
        let (event, mark) = parser.next_token().ok()?;
        if event == Event::MappingEnd {
            break;
        }
        let Event::Scalar(key, _, _, None) = event else {
            return None;
        };
        if !flow && seen.is_empty() {
            insert = offset(mark)?;
            let prefix = &document[document.len() - source.len()..insert];
            if !prefix.rsplit('\n').next()?.trim().is_empty() {
                return None;
            }
        }
        let wanted = keys.contains(&key.as_str());
        if key == "<<" || !seen.insert(key.clone()) {
            return None;
        }
        let (event, mark) = parser.next_token().ok()?;
        if wanted {
            let Event::Scalar(value, style, 0, None) = event else {
                return None;
            };
            let quote = match style {
                TScalarStyle::Plain => "",
                TScalarStyle::SingleQuoted => "'",
                TScalarStyle::DoubleQuoted => "\"",
                _ => return None,
            };
            let start = offset(mark)?;
            // Reject empty, escaped or folded scalars rather than guessing
            // where a parser-normalized value ends in the original text.
            if value.is_empty() || !document[start..].starts_with(&format!("{quote}{value}{quote}"))
            {
                return None;
            }
            let start = start + quote.len();
            values.insert(key, start..start + value.len());
        } else if matches!(event, Event::MappingStart(..) | Event::SequenceStart(..)) {
            let mut depth = 1;
            while depth > 0 {
                match parser.next_token().ok()?.0 {
                    Event::MappingStart(..) | Event::SequenceStart(..) => depth += 1,
                    Event::MappingEnd | Event::SequenceEnd => depth -= 1,
                    Event::StreamEnd | Event::DocumentEnd => return None,
                    _ => {}
                }
            }
        }
    }
    if parser.next_token().ok()?.0 != Event::DocumentEnd
        || parser.next_token().ok()?.0 != Event::StreamEnd
    {
        return None;
    }
    Some(ScalarLayout {
        values,
        insert,
        flow,
        empty: seen.is_empty(),
    })
}

/// Extra fields only for the Mode and ports view. An inherited or aliased
/// value can be shown, but changing it might affect other YAML consumers.
pub(crate) fn proxy_fields(document: &str) -> Value {
    if let Some(layout) = scalar_layout(document, &PROXY_FIELDS) {
        let mut fields = json!({ "editable": true });
        for (key, range) in layout.values {
            fields[key] = Value::String(document[range].into());
        }
        return fields;
    }
    let mut fields = json!({ "editable": false });
    if let Some(map) = crate::yaml_value::parse_object(document) {
        for key in PROXY_FIELDS {
            match map.get(key) {
                Some(Value::String(value)) => fields[key] = Value::String(value.clone()),
                Some(Value::Number(value)) => fields[key] = Value::String(value.to_string()),
                _ => {}
            }
        }
    }
    fields
}

fn apply_edits(document: &str, edits: &[ConfigEdit]) -> ProfileResult<String> {
    let invalid =
        || IpcError::invalid_argument("无法安全修改此 YAML 结构，请在「配置」页编辑完整 YAML。");
    let mut keys = Vec::new();
    for edit in edits {
        let atom = |s: &str| {
            !s.is_empty()
                && s.bytes()
                    .all(|b| b.is_ascii_alphanumeric() || b"-_.".contains(&b))
        };
        let valid = match edit.key.as_str() {
            "mode" => matches!(edit.value.as_str(), "rule" | "global" | "direct"),
            "mixed-port" => edit.value.parse::<u16>().is_ok() && atom(&edit.value),
            key => atom(key) && atom(&edit.value),
        };
        if !valid || keys.contains(&edit.key.as_str()) {
            return Err(IpcError::invalid_argument(
                "invalid or duplicate profile scalar edit",
            ));
        }
        keys.push(edit.key.as_str());
    }
    if document.trim().is_empty() {
        return Ok(edits
            .iter()
            .map(|e| format!("{}: {}\n", e.key, e.value))
            .collect());
    }
    // A read-only form must remain read-only even for a partial edit.
    if keys.iter().any(|key| PROXY_FIELDS.contains(key)) {
        keys.extend(PROXY_FIELDS);
    }
    let mut layout = scalar_layout(document, &keys).ok_or_else(invalid)?;
    let mut changes = Vec::new();
    let mut added = String::new();
    let newline = if document.contains("\r\n") {
        "\r\n"
    } else {
        "\n"
    };
    let indent = document[..layout.insert]
        .rsplit('\n')
        .next()
        .unwrap_or_default()
        .trim_start_matches('\u{feff}');
    for ConfigEdit { key, value } in edits {
        if let Some(range) = layout.values.remove(key) {
            changes.push((range, value));
        } else if layout.flow {
            if !added.is_empty() {
                added.push_str(", ");
            }
            added.push_str(&format!("{key}: {value}"));
        } else {
            added.push_str(&format!(
                "# Added by {key} setting{newline}{indent}{key}: {value}{newline}{indent}"
            ));
        }
    }
    let mut updated = document.to_string();
    changes.sort_by_key(|(range, _)| std::cmp::Reverse(range.start));
    for (range, value) in changes {
        updated.replace_range(range, value);
    }
    if !added.is_empty() {
        if layout.flow && !layout.empty {
            added.push_str(", ");
        }
        updated.insert_str(layout.insert, &added);
    }
    Ok(updated)
}

/// The desktop core stores raw subscription URLs in the OS credential
/// store in production. Profile metadata exposes only the redacted URL.
pub trait ProfileSourceStore: Send + Sync {
    fn get(&self, id: &str) -> ProfileResult<Option<String>>;
    fn set(&self, id: &str, url: &str) -> ProfileResult<()>;
    fn delete(&self, id: &str) -> ProfileResult<()>;
}

/// In-memory store: development/test backend (never real user data).
#[derive(Default)]
pub struct MemoryProfileSourceStore {
    values: std::sync::Mutex<std::collections::HashMap<String, String>>,
}

impl ProfileSourceStore for MemoryProfileSourceStore {
    fn get(&self, id: &str) -> ProfileResult<Option<String>> {
        Ok(self
            .values
            .lock()
            .expect("source store mutex")
            .get(id)
            .cloned())
    }

    fn set(&self, id: &str, url: &str) -> ProfileResult<()> {
        self.values
            .lock()
            .expect("source store mutex")
            .insert(id.to_string(), url.to_string());
        Ok(())
    }

    fn delete(&self, id: &str) -> ProfileResult<()> {
        self.values.lock().expect("source store mutex").remove(id);
        Ok(())
    }
}

/// OS credential-store backend (`keyring` crate). Service name is the brand
/// appId; account is the profile id — the same isolation the Electron
/// safeStorage codec gave per-profile secrets.
pub struct KeyringProfileSourceStore {
    service: String,
}

impl KeyringProfileSourceStore {
    pub fn new(service: String) -> Self {
        KeyringProfileSourceStore { service }
    }

    fn entry(&self, id: &str) -> ProfileResult<keyring::Entry> {
        if !id
            .chars()
            .all(|c| c.is_ascii_alphanumeric() || c == '_' || c == '-')
        {
            return Err(IpcError::invalid_argument("invalid profile id"));
        }
        keyring::Entry::new(&self.service, id)
            .map_err(|error| IpcError::internal(format!("credential store unavailable: {error}")))
    }
}

impl ProfileSourceStore for KeyringProfileSourceStore {
    fn get(&self, id: &str) -> ProfileResult<Option<String>> {
        match self.entry(id)?.get_password() {
            Ok(value) => Ok(Some(value)),
            Err(keyring::Error::NoEntry) => Ok(None),
            Err(keyring::Error::PlatformFailure(_) | keyring::Error::NoStorageAccess(_)) => {
                Err(IpcError::internal("无法解密订阅地址"))
            }
            Err(error) => Err(IpcError::internal(format!(
                "credential store error: {error}"
            ))),
        }
    }

    fn set(&self, id: &str, url: &str) -> ProfileResult<()> {
        // keyring v3 set_password is an upsert on every supported backend.
        let entry = self.entry(id)?;
        entry.set_password(url).map_err(|error| match error {
            keyring::Error::PlatformFailure(_) | keyring::Error::NoStorageAccess(_) => {
                IpcError::unsupported("系统安全存储不可用，无法安全保存订阅地址")
            }
            other => IpcError::internal(format!("credential store error: {other}")),
        })
    }

    fn delete(&self, id: &str) -> ProfileResult<()> {
        match self.entry(id)?.delete_credential() {
            Ok(()) | Err(keyring::Error::NoEntry) => Ok(()),
            Err(error) => Err(IpcError::internal(format!(
                "credential store error: {error}"
            ))),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use tempfile::TempDir;

    fn repo_in(temp: &TempDir) -> ProfileRepository {
        ProfileRepository::new(temp.path().to_path_buf())
    }

    fn url_source(url: Option<&str>) -> Value {
        match url {
            Some(url) => json!({ "type": "url", "url": url }),
            None => json!({ "type": "manual" }),
        }
    }

    #[test]
    fn import_then_list_then_get_round_trips() {
        let temp = TempDir::new().unwrap();
        let repo = repo_in(&temp);
        let meta = repo
            .import("Home", "port: 7890\n", &url_source(None), false)
            .unwrap();
        assert_eq!(meta["name"], "Home");
        assert_eq!(meta["active"], false);
        assert_eq!(meta["size"], 11);
        let list = repo.list().unwrap();
        assert_eq!(list.len(), 1);
        let profile = repo.get(meta["id"].as_str().unwrap()).unwrap();
        assert_eq!(profile["document"], "port: 7890\n");
    }

    #[test]
    fn import_meta_is_compact_json_with_insertion_order() {
        let temp = TempDir::new().unwrap();
        let repo = repo_in(&temp);
        let meta = repo
            .import("A", "mode: rule\n", &url_source(None), false)
            .unwrap();
        let raw = fs::read_to_string(
            temp.path()
                .join(format!("{}{META_EXTENSION}", meta["id"].as_str().unwrap())),
        )
        .unwrap();
        assert_eq!(raw, serde_json::to_string(&meta).unwrap());
        assert!(raw.starts_with("{\"id\":"));
    }

    #[test]
    fn names_are_unique_case_insensitively() {
        let temp = TempDir::new().unwrap();
        let repo = repo_in(&temp);
        repo.import("Home", "mode: rule\n", &url_source(None), false)
            .unwrap();
        let error = repo
            .import(" home ", "doc2", &url_source(None), false)
            .unwrap_err();
        assert!(error.0.contains("INVALID_ARGUMENT"), "{}", error.0);
        assert!(error
            .0
            .contains("a profile named \" home \" already exists"));
    }

    #[test]
    fn activate_sets_pointer_and_list_reflects_it() {
        let temp = TempDir::new().unwrap();
        let repo = repo_in(&temp);
        let a = repo
            .import("A", "mode: rule\n", &url_source(None), false)
            .unwrap();
        let b = repo.import("B", "doc", &url_source(None), false).unwrap();
        repo.activate(b["id"].as_str().unwrap()).unwrap();
        let list = repo.list().unwrap();
        let active: Vec<&Value> = list.iter().filter(|m| m["active"] == true).collect();
        assert_eq!(active.len(), 1);
        assert_eq!(active[0]["id"], b["id"]);
        let _ = a;
    }

    #[test]
    fn get_active_returns_null_for_missing_pointer() {
        let temp = TempDir::new().unwrap();
        let repo = repo_in(&temp);
        assert_eq!(repo.get_active().unwrap(), None);
    }

    #[test]
    fn get_active_returns_null_when_pointer_is_stale() {
        let temp = TempDir::new().unwrap();
        let repo = repo_in(&temp);
        let a = repo
            .import("A", "mode: rule\n", &url_source(None), false)
            .unwrap();
        repo.activate(a["id"].as_str().unwrap()).unwrap();
        // Simulate a pointer to a profile deleted out-of-band.
        fs::remove_file(
            temp.path()
                .join(format!("{}{META_EXTENSION}", a["id"].as_str().unwrap())),
        )
        .unwrap();
        fs::remove_file(
            temp.path()
                .join(format!("{}{DOC_EXTENSION}", a["id"].as_str().unwrap())),
        )
        .unwrap();
        assert_eq!(repo.get_active().unwrap(), None);
    }

    #[test]
    fn delete_clears_active_pointer() {
        let temp = TempDir::new().unwrap();
        let repo = repo_in(&temp);
        let a = repo
            .import("A", "mode: rule\n", &url_source(None), false)
            .unwrap();
        let id = a["id"].as_str().unwrap().to_string();
        repo.activate(&id).unwrap();
        repo.delete(&id).unwrap();
        assert_eq!(repo.get_active().unwrap(), None);
        assert!(repo.list().unwrap().is_empty());
    }

    #[test]
    fn delete_does_not_report_success_when_removal_fails() {
        let temp = TempDir::new().unwrap();
        let repo = repo_in(&temp);
        let doc = repo.doc_path("blocked").unwrap();
        fs::create_dir(&doc).unwrap();
        let error = repo.delete("blocked").unwrap_err();
        assert_eq!(error.parts().0, crate::error::code::INTERNAL);
        assert!(doc.is_dir());
    }

    #[test]
    fn edit_preserves_comments_unknown_keys_and_updates_size() {
        let temp = TempDir::new().unwrap();
        let repo = repo_in(&temp);
        let doc = "port: 7890 # keep me\nmode: rule\nsecret: abc\n";
        let a = repo.import("A", doc, &url_source(None), false).unwrap();
        let id = a["id"].as_str().unwrap().to_string();
        let meta = repo
            .edit_document(
                &id,
                &[ConfigEdit {
                    key: "mode".into(),
                    value: "global".into(),
                }],
            )
            .unwrap();
        let profile = repo.get(&id).unwrap();
        assert_eq!(
            profile["document"],
            "port: 7890 # keep me\nmode: global\nsecret: abc\n"
        );
        assert_eq!(meta["size"], profile["document"].as_str().unwrap().len());
    }

    #[test]
    fn edit_inserts_missing_top_level_key_with_marker_comment() {
        let temp = TempDir::new().unwrap();
        let repo = repo_in(&temp);
        let doc = "proxies: []\n";
        let a = repo.import("A", doc, &url_source(None), false).unwrap();
        let id = a["id"].as_str().unwrap().to_string();
        repo.edit_document(
            &id,
            &[ConfigEdit {
                key: "ipv6".into(),
                value: "false".into(),
            }],
        )
        .unwrap();
        let profile = repo.get(&id).unwrap();
        assert_eq!(
            profile["document"],
            "# Added by ipv6 setting\nipv6: false\nproxies: []\n"
        );
    }

    #[test]
    fn edit_on_empty_document_appends() {
        assert_eq!(
            apply_edits(
                "",
                &[ConfigEdit {
                    key: "mode".into(),
                    value: "rule".into()
                }]
            )
            .unwrap(),
            "mode: rule\n"
        );
    }

    fn edit(key: &str, value: &str) -> ConfigEdit {
        ConfigEdit {
            key: key.into(),
            value: value.into(),
        }
    }

    #[test]
    fn proxy_form_and_save_use_the_same_quoted_utf8_scalars() {
        let doc = "\u{feff}\"mode\" : 'Rule'   # 保持\r\nnested: {mode: direct}\r\n'mixed-port': \"7890\" # 端口\r\n";
        assert_eq!(
            proxy_fields(doc),
            json!({"mode":"Rule","mixed-port":"7890","editable":true})
        );
        let updated =
            apply_edits(doc, &[edit("mode", "global"), edit("mixed-port", "80")]).unwrap();
        assert_eq!(
            updated,
            doc.replace("'Rule'", "'global'")
                .replace("\"7890\"", "\"80\"")
        );
        assert_eq!(proxy_fields(&updated)["mixed-port"], "80");
    }

    #[test]
    fn proxy_form_does_not_confuse_flow_maps_with_nested_or_commented_keys() {
        let doc = "\u{feff}--- {note: '中文 # mode: rule', nested: [{mode: direct}], \"mode\": global} # 尾注";
        assert_eq!(proxy_fields(doc), json!({"mode":"global","editable":true}));
        let updated =
            apply_edits(doc, &[edit("mode", "rule"), edit("mixed-port", "1234")]).unwrap();
        assert_eq!(
            updated,
            doc.replace("{note", "{mixed-port: 1234, note")
                .replace("global", "rule")
        );
        assert_eq!(
            proxy_fields(&updated),
            json!({"mode":"rule","mixed-port":"1234","editable":true})
        );
        assert_eq!(
            apply_edits("{}", &[edit("mode", "direct")]).unwrap(),
            "{mode: direct}"
        );
    }

    #[test]
    fn proxy_insert_preserves_document_start_indentation_and_newlines() {
        let doc = "\u{feff}# header\r\n---\r\n  'proxies': []\r\n  mode: rule\r\n...\r\n";
        let updated = apply_edits(doc, &[edit("mixed-port", "0")]).unwrap();
        assert_eq!(
            updated,
            doc.replace(
                "'proxies'",
                "# Added by mixed-port setting\r\n  mixed-port: 0\r\n  'proxies'"
            )
        );
        assert_eq!(proxy_fields(&updated)["mixed-port"], "0");
    }

    #[test]
    fn inherited_aliased_or_escaped_modes_can_be_read_but_not_rewritten() {
        for doc in [
            "base: &b {mode: rule}\n<<: *b\n",
            "base: &b rule\nmode: *b\n",
            "mode: &m rule\nother: *m\n",
            "mode: \"r\\u0075le\"\n",
            "mode: |-\n  rule\n",
            "mode: rule\n---\nmode: direct\n",
        ] {
            assert_eq!(
                proxy_fields(doc),
                json!({"mode":"rule","editable":false}),
                "{doc}"
            );
            assert!(
                apply_edits(doc, &[edit("mode", "global")]).is_err(),
                "{doc}"
            );
        }
    }

    #[test]
    fn unsafe_proxy_edit_fails_before_preview_or_write() {
        let temp = TempDir::new().unwrap();
        let repo = repo_in(&temp);
        for (name, doc) in [
            ("duplicate", "mode: rule\n'mode': direct\n"),
            ("mapping", "mode: {other: rule}\n"),
            ("sequence", "mode: [global]\n"),
        ] {
            let meta = repo
                .import(name, doc, &json!({"type":"manual"}), false)
                .unwrap();
            let id = meta["id"].as_str().unwrap();
            let edits = [edit("mode", "global")];
            assert_eq!(proxy_fields(doc)["editable"], false);
            assert!(repo.preview_edit(id, &edits).is_err());
            assert!(repo.edit_document(id, &edits).is_err());
            assert_eq!(repo.get(id).unwrap()["document"], doc);
        }
        let doc = "mode: rule\n";
        assert!(apply_edits(doc, &[edit("mode", "global\nother: true")]).is_err());
        assert!(apply_edits(doc, &[edit("mode", "global"), edit("mode", "rule")]).is_err());
        assert!(apply_edits(doc, &[edit("mixed-port", "65536")]).is_err());
        assert!(apply_edits("mode: &v rule\n", &[edit("mixed-port", "80")]).is_err());
    }

    #[test]
    fn ids_are_sanitized_against_traversal() {
        let temp = TempDir::new().unwrap();
        let repo = repo_in(&temp);
        assert!(repo.get("../escape").is_err());
        assert!(repo.get("a/b").is_err());
        assert!(repo.get("").is_err());
    }

    #[test]
    fn import_redacts_source_url_credentials() {
        let temp = TempDir::new().unwrap();
        let repo = repo_in(&temp);
        let meta = repo
            .import(
                "Sub",
                "doc",
                &url_source(Some("https://user:secret@example.com/token123?token=abc")),
                false,
            )
            .unwrap();
        let url = meta["source"]["url"].as_str().unwrap();
        assert!(!url.contains("secret"), "{url}");
        assert!(!url.contains("user:"), "{url}");
        assert!(url.contains("token=***REDACTED***"), "{url}");
        assert!(url.contains("token123"), "{url}");
        // Long hex path segments are redacted like the TS fetcher does.
        let meta2 = repo
            .import(
                "Sub2",
                "doc",
                &url_source(Some(
                    "https://user:secret@example.com/a0123456789abcdef01234567",
                )),
                false,
            )
            .unwrap();
        let url2 = meta2["source"]["url"].as_str().unwrap();
        assert!(url2.contains("[UUID_REDACTED]"), "{url2}");
        assert!(!url2.contains("secret"), "{url2}");
    }

    #[test]
    fn memory_source_store_round_trips() {
        let store = MemoryProfileSourceStore::default();
        assert_eq!(store.get("x").unwrap(), None);
        store.set("x", "https://example.com/sub").unwrap();
        assert_eq!(
            store.get("x").unwrap().as_deref(),
            Some("https://example.com/sub")
        );
        store.delete("x").unwrap();
        assert_eq!(store.get("x").unwrap(), None);
    }

    #[test]
    fn replace_from_source_preserves_name_and_pointer() {
        let temp = TempDir::new().unwrap();
        let repo = repo_in(&temp);
        let a = repo
            .import(
                "Keep",
                "mode: rule\n",
                &url_source(Some("https://e.com/s")),
                true,
            )
            .unwrap();
        let id = a["id"].as_str().unwrap().to_string();
        let meta = repo
            .replace_from_source(
                &id,
                "mode: global\n",
                &json!({ "type": "url", "url": "https://e.com/s2" }),
            )
            .unwrap();
        assert_eq!(meta["name"], "Keep");
        assert_eq!(meta["source"]["url"], "https://e.com/s2");
        assert_eq!(meta["active"], true);
        assert_eq!(repo.get(&id).unwrap()["document"], "mode: global\n");
    }

    #[test]
    fn failed_subscription_metadata_publish_restores_the_exact_original_yaml() {
        let temp = TempDir::new().unwrap();
        let mut repo = repo_in(&temp);
        let original = "# user comment\r\nmode: rule\r\n";
        let meta = repo
            .import("Home", original, &url_source(Some("https://e.com/a")), true)
            .unwrap();
        let id = meta["id"].as_str().unwrap();
        let path = repo.meta_path(id).unwrap();
        let saved = path.with_extension("saved");
        // Replace the metadata destination with a directory after the read,
        // making the second rename fail even when tests run as administrator.
        repo.now = Box::new({
            let path = path.clone();
            let saved = saved.clone();
            move || {
                fs::rename(&path, &saved).unwrap();
                fs::create_dir(&path).unwrap();
                42
            }
        });
        let error = repo
            .replace_from_source(id, "mode: direct\n", &url_source(Some("https://e.com/b")))
            .unwrap_err();
        assert!(error.extract_message().contains("元数据写入失败"));
        fs::remove_dir(&path).unwrap();
        fs::rename(saved, path).unwrap();
        let restored = repo.get(id).unwrap();
        assert_eq!(restored["document"], original);
        assert_eq!(restored["meta"], meta);
    }

    #[test]
    fn torn_meta_files_are_skipped_by_list() {
        let temp = TempDir::new().unwrap();
        let repo = repo_in(&temp);
        repo.import("Good", "mode: rule\n", &url_source(None), false)
            .unwrap();
        fs::write(temp.path().join("bad.meta.json"), "{ torn").unwrap();
        let list = repo.list().unwrap();
        assert_eq!(list.len(), 1);
        assert_eq!(list[0]["name"], "Good");
    }

    #[test]
    fn profile_write_preserves_content_and_native_file_properties() {
        let temp = TempDir::new().unwrap();
        let repo = repo_in(&temp);
        let a = repo
            .import("A", "mode: rule\n", &url_source(None), false)
            .unwrap();
        let doc = temp
            .path()
            .join(format!("{}{DOC_EXTENSION}", a["id"].as_str().unwrap()));
        assert_eq!(fs::read_to_string(&doc).unwrap(), "mode: rule\n");
        let metadata = fs::metadata(&doc).unwrap();
        assert!(metadata.is_file());
        // POSIX mode bits have no Windows equivalent. Keep this test running
        // on both platforms and assert each platform's native file property.
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            assert_eq!(metadata.permissions().mode() & 0o777, 0o600);
        }
        #[cfg(windows)]
        {
            use std::os::windows::fs::MetadataExt;
            assert_eq!(
                metadata.file_attributes() & 0x400,
                0,
                "profile is not a reparse point"
            );
        }
    }
}
