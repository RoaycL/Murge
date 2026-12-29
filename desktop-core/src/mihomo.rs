//! Mihomo external-controller REST client — Rust port of
//! `src/main/services/mihomo-client.ts` (requests + typed error mapping),
//! `src/shared/schemas/mihomo.ts` (payload validation), the argument
//! validators from `src/shared/schemas/ipc.ts` for the mihomo channels,
//! `src/main/services/log-buffer.ts`, `src/main/profiles/proxy-selection-store.ts`,
//! `src/main/services/proxy-selection-gateway.ts` (selection attribution) and
//! the delay-test resolution of `src/main/services/mihomo-service.ts`
//! (group test URLs + provider-owner fallback).
//!
//! Error mapping mirrors the TS `request` helper verbatim (transport ->
//! UPSTREAM_UNREACHABLE, timeout -> UPSTREAM_TIMEOUT, 401 -> UNAUTHORIZED,
//! 504 -> UPSTREAM_TIMEOUT, 503 -> UPSTREAM_TEST_FAILED, other non-2xx ->
//! UPSTREAM_HTTP_ERROR, invalid JSON -> INVALID_UPSTREAM).
//!
//! Known differences:
//! - the controller endpoint is read from the coerced core-settings model
//!   (Electron production wires the kernel's materialized config; the Rust
//!   shell rebinds at the Phase 3D kernel slice);
//! - provider/group caches are per-process like the TS service (1s TTL);
//! - YAML merge keys (`<<`) are resolved one level deep for `url`/`name`
//!   lookups (the TS parser merges natively).

use std::collections::{HashMap, VecDeque};
use std::path::PathBuf;
use std::sync::Arc;
use std::sync::Mutex;
use std::time::{Duration, Instant};

use serde_json::{json, Map, Value};
use uuid::Uuid;

use crate::error::{code, IpcError};

/// The default connectivity probe (TS `DEFAULT_TEST_URL`): URLTest groups that
/// omit `url` measure member aliveness against THIS address, so per-node
/// probes must use the same destination to agree with the group.
pub const DEFAULT_TEST_URL: &str = "https://www.gstatic.com/generate_204";
const DEFAULT_TIMEOUT_MS: u64 = 10_000;
const PROVIDER_REFRESH_TIMEOUT_MS: u64 = 45_000;
/// Geo databases are tens of MB; give the kernel time to fetch all four.
const GEO_UPGRADE_TIMEOUT_MS: u64 = 120_000;
pub const DEFAULT_DELAY_TIMEOUT_MS: u64 = 5_000;

const LOG_LEVELS: [&str; 5] = ["silent", "error", "warning", "info", "debug"];
const DNS_TYPES: [&str; 7] = ["A", "AAAA", "CNAME", "TXT", "MX", "NS", "HTTPS"];

/// `encodeURIComponent` parity: percent-encode everything except the JS
/// unreserved set (`A-Za-z0-9-_.!~*'()`), uppercase hex like the JS runtime.
pub fn encode_uri_component(value: &str) -> String {
    let mut out = String::with_capacity(value.len());
    for byte in value.as_bytes() {
        let c = *byte;
        let keep = c.is_ascii_alphanumeric()
            || matches!(
                c,
                b'-' | b'_' | b'.' | b'!' | b'~' | b'*' | b'\'' | b'(' | b')'
            );
        if keep {
            out.push(c as char);
        } else {
            out.push_str(&format!("%{c:02X}"));
        }
    }
    out
}

fn invalid(message: impl Into<String>) -> IpcError {
    IpcError::code(code::INVALID_ARGUMENT, message)
}

fn invalid_upstream(label: &str, message: impl std::fmt::Display) -> IpcError {
    IpcError::code(
        code::INVALID_UPSTREAM,
        format!("Invalid {label} payload: {message}"),
    )
}

/// First-issue zod-style message helper: `Required` / `Expected X, received Y`.
fn type_of(value: &Value) -> &'static str {
    match value {
        Value::Null => "null",
        Value::Bool(_) => "boolean",
        Value::Number(_) => "number",
        Value::String(_) => "string",
        Value::Array(_) => "array",
        Value::Object(_) => "object",
    }
}

fn expect_string(label: &str, object: &Map<String, Value>, key: &str) -> Result<String, IpcError> {
    match object.get(key) {
        Some(Value::String(value)) => Ok(value.clone()),
        Some(other) => Err(invalid_upstream(
            label,
            format!("Expected string, received {}", type_of(other)),
        )),
        None => Err(invalid_upstream(label, "Required")),
    }
}

fn expect_number(label: &str, object: &Map<String, Value>, key: &str) -> Result<f64, IpcError> {
    match object.get(key) {
        Some(Value::Number(value)) => Ok(value.as_f64().unwrap_or_default()),
        Some(other) => Err(invalid_upstream(
            label,
            format!("Expected number, received {}", type_of(other)),
        )),
        None => Err(invalid_upstream(label, "Required")),
    }
}

fn expect_bool(label: &str, object: &Map<String, Value>, key: &str) -> Result<bool, IpcError> {
    match object.get(key) {
        Some(Value::Bool(value)) => Ok(*value),
        Some(other) => Err(invalid_upstream(
            label,
            format!("Expected boolean, received {}", type_of(other)),
        )),
        None => Err(invalid_upstream(label, "Required")),
    }
}

fn expect_object<'a>(
    label: &str,
    value: &'a Value,
    key: &str,
) -> Result<&'a Map<String, Value>, IpcError> {
    match value.get(key) {
        Some(Value::Object(object)) => Ok(object),
        Some(other) => Err(invalid_upstream(
            label,
            format!("Expected object, received {}", type_of(other)),
        )),
        None => Err(invalid_upstream(label, "Required")),
    }
}

fn expect_array<'a>(label: &str, value: &'a Value, key: &str) -> Result<&'a Vec<Value>, IpcError> {
    match value.get(key) {
        Some(Value::Array(array)) => Ok(array),
        Some(other) => Err(invalid_upstream(
            label,
            format!("Expected array, received {}", type_of(other)),
        )),
        None => Err(invalid_upstream(label, "Required")),
    }
}

// ---------------------------------------------------------------------------
// Payload parsers (shared/schemas/mihomo.ts)
// ---------------------------------------------------------------------------

pub fn parse_mihomo_version(input: &Value) -> Result<Value, IpcError> {
    let object = input
        .as_object()
        .ok_or_else(|| invalid_upstream("version", "Expected object, received null"))?;
    expect_bool("version", object, "meta")?;
    expect_string("version", object, "version")?;
    Ok(input.clone())
}

pub fn parse_mihomo_config(input: &Value) -> Result<Value, IpcError> {
    if !input.is_object() {
        return Err(invalid_upstream(
            "configs",
            format!("Expected object, received {}", type_of(input)),
        ));
    }
    // Every field is optional; `mode` must be one of the three live modes.
    if let Some(mode) = input.get("mode") {
        let mode = mode.as_str().unwrap_or_default();
        if !matches!(mode, "rule" | "global" | "direct") {
            return Err(invalid_upstream(
                "configs",
                format!(
                    "Invalid enum value. Expected 'rule' | 'global' | 'direct', received '{mode}'"
                ),
            ));
        }
    }
    Ok(input.clone())
}

fn validate_named_proxy(label: &str, proxy: &Value) -> Result<(), IpcError> {
    let object = proxy
        .as_object()
        .ok_or_else(|| invalid_upstream(label, "Expected object, received null"))?;
    expect_string(label, object, "name")?;
    expect_string(label, object, "type")?;
    Ok(())
}

pub fn parse_mihomo_proxies(input: Value) -> Result<Value, IpcError> {
    let proxies = expect_object("proxies", &input, "proxies")?;
    for proxy in proxies.values() {
        validate_named_proxy("proxies", proxy)?;
    }
    Ok(input)
}

pub fn parse_mihomo_rules(input: Value) -> Result<Value, IpcError> {
    let rules = expect_array("rules", &input, "rules")?;
    for rule in rules {
        let object = rule
            .as_object()
            .ok_or_else(|| invalid_upstream("rules", "Expected object, received null"))?;
        expect_number("rules", object, "index")?;
        expect_string("rules", object, "type")?;
        expect_string("rules", object, "payload")?;
        expect_string("rules", object, "proxy")?;
        expect_number("rules", object, "size")?;
    }
    Ok(input)
}

pub fn parse_mihomo_proxy_providers(input: Value) -> Result<Value, IpcError> {
    let providers = expect_object("proxy-providers", &input, "providers")?;
    for provider in providers.values() {
        validate_named_proxy("proxy-providers", provider)?;
    }
    Ok(input)
}

pub fn parse_mihomo_rule_providers(input: Value) -> Result<Value, IpcError> {
    let providers = expect_object("rule-providers", &input, "providers")?;
    for provider in providers.values() {
        validate_named_proxy("rule-providers", provider)?;
    }
    Ok(input)
}

pub fn parse_mihomo_delay_result(input: &Value) -> Result<Value, IpcError> {
    let object = input
        .as_object()
        .ok_or_else(|| invalid_upstream("delay-result", "Expected object, received null"))?;
    expect_number("delay-result", object, "delay")?;
    Ok(input.clone())
}

pub fn parse_mihomo_delay_map(input: &Value) -> Result<Value, IpcError> {
    let object = input
        .as_object()
        .ok_or_else(|| invalid_upstream("delay-map", "Expected object, received null"))?;
    for value in object.values() {
        if !value.is_number() {
            return Err(invalid_upstream(
                "delay-map",
                format!("Expected number, received {}", type_of(value)),
            ));
        }
    }
    Ok(input.clone())
}

pub fn parse_mihomo_dns_query(input: &Value) -> Result<Value, IpcError> {
    let object = input
        .as_object()
        .ok_or_else(|| invalid_upstream("dns-query", "Expected object, received null"))?;
    let status = expect_number("dns-query", object, "Status")?;
    if status < 0.0 || status.fract() != 0.0 {
        return Err(invalid_upstream(
            "dns-query",
            "Expected number to be an integer",
        ));
    }
    let questions = expect_array("dns-query", input, "Question")?;
    for question in questions {
        let object = question
            .as_object()
            .ok_or_else(|| invalid_upstream("dns-query", "Expected object, received null"))?;
        expect_string("dns-query", object, "name")?;
        let kind = expect_number("dns-query", object, "type")?;
        if kind < 0.0 || kind.fract() != 0.0 {
            return Err(invalid_upstream(
                "dns-query",
                "Expected number to be an integer",
            ));
        }
    }
    for flag in ["TC", "RD", "RA", "AD", "CD"] {
        expect_bool("dns-query", object, flag)?;
    }
    for section in ["Answer", "Authority", "Additional"] {
        if let Some(records) = object.get(section) {
            let records = records.as_array().ok_or_else(|| {
                invalid_upstream(
                    "dns-query",
                    format!("Expected array, received {}", type_of(records)),
                )
            })?;
            for record in records {
                let object = record.as_object().ok_or_else(|| {
                    invalid_upstream("dns-query", "Expected object, received null")
                })?;
                expect_string("dns-query", object, "name")?;
                let kind = expect_number("dns-query", object, "type")?;
                if kind < 0.0 || kind.fract() != 0.0 {
                    return Err(invalid_upstream(
                        "dns-query",
                        "Expected number to be an integer",
                    ));
                }
                let ttl = expect_number("dns-query", object, "TTL")?;
                if ttl < 0.0 || ttl.fract() != 0.0 {
                    return Err(invalid_upstream(
                        "dns-query",
                        "Expected number to be an integer",
                    ));
                }
                expect_string("dns-query", object, "data")?;
            }
        }
    }
    Ok(input.clone())
}

pub fn parse_mihomo_connections(mut input: Value) -> Result<Value, IpcError> {
    for key in ["downloadTotal", "uploadTotal", "memory"] {
        if input[key].as_i64().is_none_or(|n| n < 0) {
            return Err(invalid_upstream(
                "connections",
                format!("{key} must be a non-negative integer"),
            ));
        }
    }
    // An idle controller can emit an explicit null. An absent list is not a
    // valid empty snapshot: it must never close every connection in history.
    match input.get("connections") {
        Some(Value::Null) => input["connections"] = json!([]),
        Some(Value::Array(rows)) => {
            let mut ids = std::collections::HashSet::with_capacity(rows.len());
            for (i, row) in rows.iter().enumerate() {
                let id = row["id"].as_str().unwrap_or_default();
                if row.get("start").is_some_and(|v| !v.is_string())
                    || row.get("metadata").is_some_and(|v| !v.is_object())
                {
                    return Err(invalid_upstream("connections", format!("connections[{i}] expects a string start and object metadata when present")));
                }
                if id.trim().is_empty() || !ids.insert(id) {
                    return Err(invalid_upstream(
                        "connections",
                        format!("connections[{i}].id must be nonempty and unique"),
                    ));
                }
                for key in ["upload", "download"] {
                    if row[key].as_i64().is_none_or(|n| n < 0) {
                        return Err(invalid_upstream(
                            "connections",
                            format!("connections[{i}].{key} must be a non-negative integer"),
                        ));
                    }
                }
            }
        }
        _ => {
            return Err(invalid_upstream(
                "connections",
                "connections must be an array or null",
            ))
        }
    }
    Ok(input)
}

pub fn parse_mihomo_traffic(input: Value) -> Result<Value, IpcError> {
    for key in ["up", "down", "upTotal", "downTotal"] {
        if input[key].as_u64().is_none() {
            return Err(invalid_upstream(
                "traffic",
                format!("{key} must be a non-negative integer"),
            ));
        }
    }
    Ok(input)
}

/// Log stream frame: every field optional; `type` restricted to the 4 levels.
pub fn parse_mihomo_log(input: Value) -> Result<Value, IpcError> {
    if !input.is_object() {
        return Err(invalid_upstream(
            "log",
            format!("Expected object, received {}", type_of(&input)),
        ));
    }
    if let Some(kind) = input.get("type") {
        let kind = kind.as_str().unwrap_or_default();
        if !matches!(kind, "info" | "warning" | "error" | "debug") {
            return Err(invalid_upstream(
                "log",
                format!("Invalid enum value. Expected 'info' | 'warning' | 'error' | 'debug', received '{kind}'"),
            ));
        }
    }
    Ok(input)
}

// ---------------------------------------------------------------------------
// Renderer-argument validators (shared/schemas/ipc.ts)
// ---------------------------------------------------------------------------

/// A non-empty string check that does NOT rewrite the value (exact identifiers).
fn non_empty_string(value: &str) -> Result<(), IpcError> {
    if value.trim().is_empty() {
        return Err(invalid("must be a non-empty string"));
    }
    Ok(())
}

pub fn parse_mihomo_name(name: &Value) -> Result<String, IpcError> {
    match name.as_str() {
        Some(name) if !name.trim().is_empty() => Ok(name.to_string()),
        _ => Err(invalid("name must be a non-empty string")),
    }
}

pub fn parse_proxy_selection(group: &Value, name: &Value) -> Result<(String, String), IpcError> {
    let group = group
        .as_str()
        .ok_or_else(|| invalid("invalid proxy selection at group: must be a non-empty string"))?;
    let name = name
        .as_str()
        .ok_or_else(|| invalid("invalid proxy selection at name: must be a non-empty string"))?;
    non_empty_string(group)
        .map_err(|_| invalid("invalid proxy selection at group: must be a non-empty string"))?;
    non_empty_string(name)
        .map_err(|_| invalid("invalid proxy selection at name: must be a non-empty string"))?;
    Ok((group.to_string(), name.to_string()))
}

pub fn parse_connection_id(id: &Value) -> Result<String, IpcError> {
    id.as_str()
        .filter(|id| !id.trim().is_empty())
        .map(str::to_string)
        .ok_or_else(|| invalid("connection id must be a non-empty string"))
}

/// `undefined` (a missing array slot) means the default; otherwise a strict
/// `{ timeout?: int 1000..30000 }` object — the probe URL is owned by the
/// trusted main process and a renderer-supplied `url` is rejected.
pub fn parse_delay_options(input: Option<&Value>) -> Result<Option<i64>, IpcError> {
    let input = match input {
        None | Some(Value::Null) => return Ok(None),
        Some(Value::Object(object)) => object,
        Some(Value::Array(_)) => return Err(invalid("delay options must be an object")),
        Some(other) => {
            return Err(invalid(format!(
                "invalid delay options at options: Expected object, received {}",
                type_of(other)
            )))
        }
    };
    for key in input.keys() {
        if key != "timeout" {
            return Err(invalid(format!(
                "invalid delay options at {key}: Unrecognized key: \"{key}\""
            )));
        }
    }
    match input.get("timeout") {
        None => Ok(None),
        Some(Value::Number(number)) => {
            let timeout = number.as_i64().ok_or_else(|| {
                invalid("invalid delay options at timeout: Expected number to be an integer")
            })?;
            if !(1000..=30000).contains(&timeout) {
                return Err(invalid(
                    "invalid delay options at timeout: Number must be between 1000 and 30000"
                        .to_string(),
                ));
            }
            Ok(Some(timeout))
        }
        Some(other) => Err(invalid(format!(
            "invalid delay options at timeout: Expected number, received {}",
            type_of(other)
        ))),
    }
}

/// The renderer-sent controller PATCH: allowlisted keys only (`tun` is
/// deliberately excluded), each value type/range-checked, unknown keys fail.
pub fn parse_config_patch(input: &Value) -> Result<Value, IpcError> {
    let object = match input {
        Value::Object(object) => object,
        Value::Array(_) => return Err(invalid("config patch must be an object")),
        other => {
            return Err(invalid(format!(
                "invalid config patch at patch: Expected object, received {}",
                type_of(other)
            )))
        }
    };
    let mut parsed = Map::new();
    for (key, value) in object {
        match key.as_str() {
            "port" | "socks-port" | "mixed-port" => {
                let port = value.as_i64().ok_or_else(|| {
                    invalid(format!(
                        "invalid config patch at {key}: Expected number, received {}",
                        type_of(value)
                    ))
                })?;
                if !(0..=65535).contains(&port) {
                    return Err(invalid(format!(
                        "invalid config patch at {key}: Number must be between 0 and 65535"
                    )));
                }
                parsed.insert(key.clone(), json!(port));
            }
            "mode" => {
                let mode = value.as_str().ok_or_else(|| {
                    invalid(format!(
                        "invalid config patch at mode: Expected string, received {}",
                        type_of(value)
                    ))
                })?;
                if !matches!(mode, "rule" | "global" | "direct") {
                    return Err(invalid(format!(
                        "invalid config patch at mode: Invalid enum value. Expected 'rule' | 'global' | 'direct', received '{mode}'"
                    )));
                }
                parsed.insert(key.clone(), json!(mode));
            }
            "log-level" => {
                let level = value.as_str().ok_or_else(|| {
                    invalid(format!(
                        "invalid config patch at log-level: Expected string, received {}",
                        type_of(value)
                    ))
                })?;
                if !LOG_LEVELS.contains(&level) {
                    return Err(invalid(format!(
                        "invalid config patch at log-level: Invalid enum value. Expected 'silent' | 'error' | 'warning' | 'info' | 'debug', received '{level}'"
                    )));
                }
                parsed.insert(key.clone(), json!(level));
            }
            "allow-lan" | "ipv6" => {
                let flag = value.as_bool().ok_or_else(|| {
                    invalid(format!(
                        "invalid config patch at {key}: Expected boolean, received {}",
                        type_of(value)
                    ))
                })?;
                parsed.insert(key.clone(), json!(flag));
            }
            "bind-address" => {
                // Only the two values the runtime builders ever write: the
                // loopback default and every interface (allow-lan).
                match value.as_str() {
                    Some(address @ ("*" | "127.0.0.1")) => {
                        parsed.insert(key.clone(), json!(address));
                    }
                    _ => {
                        return Err(invalid(
                            "invalid config patch at bind-address: Expected '*' | '127.0.0.1'",
                        ))
                    }
                }
            }
            other => {
                return Err(invalid(format!(
                    "invalid config patch at {other}: Unrecognized key: \"{other}\""
                )))
            }
        }
    }
    Ok(Value::Object(parsed))
}

const DNS_LABEL: &str = "DNS name must be a valid ASCII hostname";

/// Hostname validation mirroring the TS regex set, then one of the seven
/// supported query types.
pub fn parse_dns_query(name: &Value, kind: &Value) -> Result<(String, String), IpcError> {
    let label_is_valid = |label: &str| -> bool {
        (1..=63).contains(&label.len())
            && label
                .bytes()
                .next()
                .map(|b| b.is_ascii_alphanumeric())
                .unwrap_or(false)
            && label
                .bytes()
                .last()
                .map(|b| b.is_ascii_alphanumeric())
                .unwrap_or(false)
            && label
                .bytes()
                .all(|b| b.is_ascii_alphanumeric() || b == b'-')
    };
    let valid = match name.as_str() {
        Some(name) => (1..=253).contains(&name.len()) && name.split('.').all(label_is_valid),
        None => false,
    };
    if !valid {
        return Err(invalid(DNS_LABEL));
    }
    match kind.as_str() {
        Some(kind) if DNS_TYPES.contains(&kind) => {
            Ok((name.as_str().unwrap().to_string(), kind.to_string()))
        }
        _ => Err(invalid("DNS query type is not supported")),
    }
}

/// Log-snapshot cursor: `undefined` -> 0, otherwise a non-negative safe integer.
pub fn parse_log_after_seq(value: Option<&Value>) -> Result<i64, IpcError> {
    match value {
        None | Some(Value::Null) => Ok(0),
        Some(value) => value
            .as_i64()
            .filter(|&seq| seq >= 0)
            .ok_or_else(|| invalid("log snapshot cursor must be a non-negative integer")),
    }
}

// ---------------------------------------------------------------------------
// Log buffer (main/services/log-buffer.ts)
// ---------------------------------------------------------------------------

/// Kernel log retention: `seq` is strictly monotonic for the service lifetime
/// (never reset, not even by clear) and eviction is FIFO once `capacity` is
/// reached. Capture is independent of who is subscribed.
pub struct MihomoLogBuffer {
    history: Mutex<LogHistory>,
    capacity: usize,
}

#[derive(Default)]
struct LogHistory {
    entries: VecDeque<Value>,
    last_seq: i64,
}

impl MihomoLogBuffer {
    pub fn new() -> Self {
        Self {
            history: Mutex::default(),
            capacity: 2000,
        }
    }

    pub fn append(&self, mut message: Value) -> i64 {
        // Allocate the sequence *inside* the same critical section as insertion.
        // Otherwise two writers can publish N+1 before N, skipping N forever.
        let mut history = self.history.lock().expect("log buffer mutex poisoned");
        history.last_seq += 1;
        if let Some(entry) = message.as_object_mut() {
            entry.insert("seq".into(), history.last_seq.into());
        }
        if history.entries.len() == self.capacity {
            history.entries.pop_front();
        }
        history.entries.push_back(message);
        history.last_seq
    }

    /// A cursor never advances past a message absent from this snapshot.
    /// The retained entries are a contiguous suffix, even after a clear.
    fn snapshot_with_cursor(&self, after_seq: i64) -> (Vec<Value>, i64) {
        let history = self.history.lock().expect("log buffer mutex poisoned");
        let count = (history.last_seq - after_seq.clamp(0, history.last_seq))
            .min(history.entries.len() as i64) as usize;
        let first = history.entries.len() - count;
        (
            history.entries.range(first..).cloned().collect(),
            history.last_seq,
        )
    }

    #[cfg(test)]
    pub fn snapshot(&self, after_seq: i64) -> Vec<Value> {
        self.snapshot_with_cursor(after_seq).0
    }

    pub fn clear(&self) -> i64 {
        let mut history = self.history.lock().expect("log buffer mutex poisoned");
        history.entries.clear();
        history.last_seq
    }
}

impl Default for MihomoLogBuffer {
    fn default() -> Self {
        Self::new()
    }
}

// ---------------------------------------------------------------------------
// Proxy selection store (main/profiles/proxy-selection-store.ts)
// ---------------------------------------------------------------------------

pub const PROXY_SELECTIONS_FILE: &str = "proxy-selections.json";

/// Durable cache of the user's node pick per policy group, keyed by profile
/// id: `{ [profileId]: { [groupName]: nodeName } }`. Writes are atomic
/// (temp + rename) and serialized; reads fail open to `{}`.
pub struct ProxySelectionStore {
    app_data_base: Option<PathBuf>,
    queue: Mutex<()>,
}

impl ProxySelectionStore {
    pub fn new(app_data_base: Option<PathBuf>) -> Self {
        ProxySelectionStore {
            app_data_base,
            queue: Mutex::new(()),
        }
    }

    fn file_path(&self) -> Option<PathBuf> {
        self.app_data_base
            .as_ref()
            .map(|base| base.join(PROXY_SELECTIONS_FILE))
    }

    // A missing file is a new store. An unreadable or truncated file is not:
    // treating it as empty in a read-modify-write would erase every other pick.
    fn read_all(&self) -> Result<Map<String, Value>, IpcError> {
        let Some(path) = self.file_path() else {
            return Ok(Map::new());
        };
        match std::fs::read(path) {
            Ok(bytes) => serde_json::from_slice(&bytes).map_err(|error| {
                IpcError::internal(format!("无法解析 {PROXY_SELECTIONS_FILE}：{error}"))
            }),
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => Ok(Map::new()),
            Err(error) => Err(IpcError::internal(format!(
                "无法读取 {PROXY_SELECTIONS_FILE}：{error}"
            ))),
        }
    }

    fn write(&self, all: &Map<String, Value>) -> Result<(), IpcError> {
        let Some(path) = self.file_path() else {
            return Ok(());
        };
        if let Some(parent) = path.parent() {
            std::fs::create_dir_all(parent)
                .map_err(|error| IpcError::internal(error.to_string()))?;
        }
        let tmp = path.with_file_name(format!(".{PROXY_SELECTIONS_FILE}.{}.tmp", Uuid::new_v4()));
        let mut body = serde_json::to_vec_pretty(all)
            .map_err(|error| IpcError::internal(error.to_string()))?;
        body.push(b'\n');
        std::fs::write(&tmp, body)
            .and_then(|_| std::fs::rename(&tmp, &path))
            .map_err(|error| {
                let _ = std::fs::remove_file(&tmp);
                IpcError::internal(format!("无法写入 {PROXY_SELECTIONS_FILE}：{error}"))
            })
    }

    /// Restoration is best-effort. Only filter the requested profile for display,
    /// never sanitize unrelated data before saving a different profile.
    pub fn get(&self, profile_id: &str) -> Value {
        let _serial = self.queue.lock().expect("selection queue mutex poisoned");
        match self.read_all().map(|mut all| all.remove(profile_id)) {
            Ok(Some(Value::Object(mut groups))) => {
                groups.retain(|_, node| node.as_str().is_some_and(|n| !n.is_empty()));
                Value::Object(groups)
            }
            Err(error) => {
                crate::diag!(
                    "[profiles] action=read-selections err={}",
                    crate::file_log::detail(error.parts().1)
                );
                json!({})
            }
            _ => json!({}),
        }
    }

    /// Remember `node` for `group` under `profile_id`.
    pub fn set(&self, profile_id: &str, group: &str, node: &str) -> Result<(), IpcError> {
        let _serial = self.queue.lock().expect("selection queue mutex poisoned");
        let mut all = self.read_all()?;
        let groups = all
            .entry(profile_id)
            .or_insert_with(|| json!({}))
            .as_object_mut()
            .ok_or_else(|| {
                IpcError::internal(format!("{PROXY_SELECTIONS_FILE} 中的策略组记录格式错误"))
            })?;
        groups.insert(group.to_string(), json!(node));
        self.write(&all)
    }

    /// Drop every remembered selection for a deleted profile.
    pub fn delete_profile(&self, profile_id: &str) -> Result<(), IpcError> {
        let _serial = self.queue.lock().expect("selection queue mutex poisoned");
        let mut all = self.read_all()?;
        if all.remove(profile_id).is_none() {
            return Ok(());
        }
        self.write(&all)
    }
}

// ---------------------------------------------------------------------------
// Client (main/services/mihomo-client.ts)
// ---------------------------------------------------------------------------

/// A reqwest builder for talking to services on this machine (the mihomo
/// controller, the local Sub-Store backend). Proxies are switched off
/// explicitly: reqwest otherwise honours `HTTP(S)_PROXY`/`ALL_PROXY` and, on
/// Windows, the system proxy in the registry. While our own system proxy is
/// on, that sends `127.0.0.1:<controller>` into mihomo's mixed-port, where it
/// is routed like any other request (e.g. `MATCH` → a remote node) and comes
/// back as HTTP 502. The registry bypass list does not save us either:
/// `127.*` is not an IP/CIDR pattern reqwest understands.
pub fn local_client_builder() -> reqwest::ClientBuilder {
    crate::outbound::direct_builder()
}

#[derive(Clone)]
pub struct MihomoClient {
    http: reqwest::Client,
    /// `http://127.0.0.1:{port}` (the TS production wiring hardcodes the host).
    base_url: String,
    secret: String,
}

impl MihomoClient {
    pub fn new(port: i64, secret: &str) -> Result<Self, IpcError> {
        let http = local_client_builder()
            .redirect(reqwest::redirect::Policy::none())
            .build()
            .map_err(|error| IpcError::internal(error.to_string()))?;
        Ok(MihomoClient {
            http,
            base_url: format!("http://127.0.0.1:{port}"),
            secret: secret.to_string(),
        })
    }

    /// Perform a controller request and map every failure mode to a typed
    /// ProtocolError. Returns `None` for 204/`empty_204` responses.
    async fn request(
        &self,
        method: &str,
        path: &str,
        body: Option<Value>,
        timeout_ms: u64,
        empty_204: bool,
    ) -> Result<Option<Value>, IpcError> {
        let url = format!("{}{}", self.base_url, path);
        let mut request = self.http.request(
            reqwest::Method::from_bytes(method.as_bytes()).expect("valid method"),
            &url,
        );
        if !self.secret.is_empty() {
            request = request.header("Authorization", format!("Bearer {}", self.secret));
        }
        if let Some(body) = &body {
            request = request.json(body);
        }
        // Headers can arrive well before the body. Preserve transport failures
        // instead of parsing an empty string when the response is interrupted.
        let transport_error = |error: reqwest::Error| {
            if error.is_timeout() {
                IpcError::code(
                    code::UPSTREAM_TIMEOUT,
                    format!("mihomo controller timed out after {timeout_ms}ms"),
                )
            } else {
                IpcError::code(
                    code::UPSTREAM_UNREACHABLE,
                    format!("mihomo controller unreachable: {}", error.without_url()),
                )
            }
        };
        let response = request
            .timeout(Duration::from_millis(timeout_ms))
            .send()
            .await
            .map_err(transport_error)?;
        let status = response.status().as_u16();
        if !(200..300).contains(&status) {
            if path == "/configs" && matches!(method, "PUT" | "PATCH") {
                let mut response = response;
                let mut bytes = Vec::new();
                while bytes.len() < 4096 {
                    let Ok(Some(chunk)) = response.chunk().await else {
                        break;
                    };
                    bytes.extend_from_slice(&chunk[..chunk.len().min(4096 - bytes.len())]);
                }
                let message = config_error_message(&bytes);
                let error = match status {
                    401 => code::UNAUTHORIZED,
                    504 => code::UPSTREAM_TIMEOUT,
                    _ => code::UPSTREAM_HTTP_ERROR,
                };
                return Err(IpcError::code(
                    error,
                    format!("{method} /configs HTTP {status}: {message}"),
                ));
            }
            return Err(match status {
                401 => IpcError::code(code::UNAUTHORIZED, "controller secret mismatch"),
                // 504: a group delay test reported every proxy as timed out; 503:
                // a single node test failed (unreachable or delay == 0).
                504 => IpcError::code(
                    code::UPSTREAM_TIMEOUT,
                    "mihomo delay test timed out with HTTP 504",
                ),
                503 => IpcError::code(
                    code::UPSTREAM_TEST_FAILED,
                    "mihomo delay test failed: HTTP 503",
                ),
                _ => IpcError::code(
                    code::UPSTREAM_HTTP_ERROR,
                    format!("mihomo request failed with HTTP {status}"),
                ),
            });
        }
        if status == 204 || empty_204 {
            return Ok(None);
        }
        let raw = response.bytes().await.map_err(transport_error)?;
        let parsed: Value = serde_json::from_slice(&raw).map_err(|error| {
            IpcError::code(
                code::INVALID_UPSTREAM,
                format!("mihomo returned invalid JSON: {error}"),
            )
        })?;
        Ok(Some(parsed))
    }

    pub async fn get_version(&self) -> Result<Value, IpcError> {
        let raw = self
            .request("GET", "/version", None, DEFAULT_TIMEOUT_MS, false)
            .await?;
        parse_mihomo_version(&raw.unwrap_or(Value::Null))
    }

    /// A short liveness probe: /version never waits on a config apply.
    pub async fn is_responsive(&self, timeout_ms: u64) -> bool {
        matches!(self.request("GET", "/version", None, timeout_ms, false).await,
            Ok(Some(version)) if parse_mihomo_version(&version).is_ok())
    }

    pub async fn get_config(&self) -> Result<Value, IpcError> {
        let raw = self
            .request("GET", "/configs", None, DEFAULT_TIMEOUT_MS, false)
            .await?;
        parse_mihomo_config(&raw.unwrap_or(Value::Null))
    }

    /// Serialize user intent with profile switches, TUN and shutdown. Only a
    /// confirmed transition invalidates the previous mode's connections.
    pub(crate) async fn apply_user_patch(
        &self,
        models: &crate::enhancements::ModelStores,
        patch: &Value,
        source: &str,
        close_stale: bool,
    ) -> Result<(), IpcError> {
        let _gate = crate::lifecycle::runtime_update_guard().await?;
        if patch_changes_mode(patch) {
            crate::file_log::app_log(
                crate::file_log::FileLogLevel::Info,
                "kernel",
                &format!("action=mode source={source} requested={}", patch["mode"]),
            );
        }
        let current = self.get_config().await?;
        let previous =
            if close_stale && patch_changes_mode(patch) && current["mode"] != patch["mode"] {
                Some(if current["mode"].is_string() {
                    self.connection_starts(None).await
                } else {
                    Err(invalid_upstream("configs", "unknown previous mode"))
                })
            } else {
                None
            };
        if !crate::live_config::apply_config_patch(self, models, &current, patch).await? {
            return Ok(());
        }
        if source == "tray" {
            crate::winui::notify("tray-mode-changed");
        } else {
            crate::winui::notify("route-changed");
        }
        let Some(previous) = previous else {
            return Ok(());
        };
        self.close_previous(previous).await.map_err(|error| {
            let message = match crate::i18n::current() {
                crate::i18n::Locale::ZhCn => "出站模式已切换，但未能清理旧连接。",
                crate::i18n::Locale::En => {
                    "The mode changed, but previous connections could not be closed."
                }
            };
            IpcError::internal(format!("{message} {}", error.extract_message()))
        })?;
        Ok(())
    }

    pub async fn patch_config(&self, patch: &Value) -> Result<Value, IpcError> {
        let current = self.get_config().await?;
        self.patch_config_from(&current, patch).await?;
        Ok(Value::Null)
    }

    pub(crate) async fn patch_config_from(
        &self,
        current: &Value,
        patch: &Value,
    ) -> Result<Value, IpcError> {
        let resolved = crate::live_config::protected_patch(current, patch);
        let started = std::time::Instant::now();
        let result = async {
            self.request(
                "PATCH",
                "/configs",
                Some(resolved.clone()),
                DEFAULT_TIMEOUT_MS,
                true,
            )
            .await?;
            let confirmed = self.get_config().await?;
            crate::live_config::verify_modes(&resolved, &confirmed)?;
            Ok(confirmed)
        }
        .await;
        let fields = patch
            .as_object()
            .into_iter()
            .flat_map(|map| map.keys().map(String::as_str))
            .collect::<Vec<_>>()
            .join(",");
        crate::file_log::kernel_result(
            "PATCH /configs",
            &format!(
                "fields={fields} mode_before={} mode={} find_process_mode={}",
                current["mode"], resolved["mode"], resolved["find-process-mode"]
            ),
            started,
            &result,
        );
        result
    }

    /// Apply a complete runtime document without replacing the process.
    /// No `force=true`: mihomo keeps the already-bound listeners.
    pub async fn reload_config_within(
        &self,
        payload: &str,
        timeout_ms: u64,
    ) -> Result<Value, IpcError> {
        let started = std::time::Instant::now();
        let fields = format!("bytes={} timeout_ms={timeout_ms}", payload.len());
        crate::file_log::kernel_event("PUT /configs", &format!("{fields} result=begin"));
        let result = self
            .request(
                "PUT",
                "/configs",
                Some(json!({ "payload": payload })),
                timeout_ms,
                true,
            )
            .await
            .map(|_| Value::Null);
        crate::file_log::kernel_result("PUT /configs", &fields, started, &result);
        if result.is_ok() {
            crate::winui::notify("route-changed");
        }
        result
    }

    pub async fn get_proxies(&self) -> Result<Value, IpcError> {
        let raw = self
            .request("GET", "/proxies", None, DEFAULT_TIMEOUT_MS, false)
            .await?;
        parse_mihomo_proxies(raw.unwrap_or(Value::Null))
    }

    pub async fn select_proxy(&self, group: &str, name: &str) -> Result<Value, IpcError> {
        self.request(
            "PUT",
            &format!("/proxies/{}", encode_uri_component(group)),
            Some(json!({ "name": name })),
            DEFAULT_TIMEOUT_MS,
            true,
        )
        .await?;
        Ok(Value::Null)
    }

    pub async fn get_rules(&self) -> Result<Value, IpcError> {
        let raw = self
            .request("GET", "/rules", None, DEFAULT_TIMEOUT_MS, false)
            .await?;
        parse_mihomo_rules(raw.unwrap_or(Value::Null))
    }

    pub async fn get_proxy_providers(&self) -> Result<Value, IpcError> {
        let raw = self
            .request("GET", "/providers/proxies", None, DEFAULT_TIMEOUT_MS, false)
            .await?;
        parse_mihomo_proxy_providers(raw.unwrap_or(Value::Null))
    }

    /// A provider PUT includes the remote download inside mihomo; do not abort
    /// a healthy download with the normal 10s budget.
    pub async fn refresh_proxy_provider(&self, name: &str) -> Result<Value, IpcError> {
        self.request(
            "PUT",
            &format!("/providers/proxies/{}", encode_uri_component(name)),
            None,
            PROVIDER_REFRESH_TIMEOUT_MS,
            true,
        )
        .await?;
        Ok(Value::Null)
    }

    pub async fn health_check_proxy_provider(&self, name: &str) -> Result<Value, IpcError> {
        self.request(
            "GET",
            &format!(
                "/providers/proxies/{}/healthcheck",
                encode_uri_component(name)
            ),
            None,
            DEFAULT_TIMEOUT_MS,
            true,
        )
        .await?;
        Ok(Value::Null)
    }

    pub async fn get_rule_providers(&self) -> Result<Value, IpcError> {
        let raw = self
            .request("GET", "/providers/rules", None, DEFAULT_TIMEOUT_MS, false)
            .await?;
        parse_mihomo_rule_providers(raw.unwrap_or(Value::Null))
    }

    pub async fn refresh_rule_provider(&self, name: &str) -> Result<Value, IpcError> {
        self.request(
            "PUT",
            &format!("/providers/rules/{}", encode_uri_component(name)),
            None,
            PROVIDER_REFRESH_TIMEOUT_MS,
            true,
        )
        .await?;
        Ok(Value::Null)
    }

    /// Re-download every geo database (GeoIP / GeoSite / MMDB / ASN).
    pub async fn upgrade_geo(&self) -> Result<Value, IpcError> {
        self.request("POST", "/upgrade/geo", None, GEO_UPGRADE_TIMEOUT_MS, true)
            .await?;
        Ok(Value::Null)
    }

    /// Reject any probe URL the controller must not be asked to fetch.
    fn assert_safe_test_url(url: &str) -> Result<(), IpcError> {
        let lower = url.to_ascii_lowercase();
        if lower.starts_with("http://") || lower.starts_with("https://") {
            return Ok(());
        }
        if url.parse::<url::Url>().is_err() {
            return Err(invalid(format!("invalid proxy test URL: {url}")));
        }
        Err(invalid("proxy test URL must be http or https"))
    }

    fn resolve_test_url(value: Option<&str>) -> String {
        match value.map(str::trim) {
            Some(url) if !url.is_empty() => url.to_string(),
            _ => DEFAULT_TEST_URL.to_string(),
        }
    }

    fn delay_timeout_ms(timeout: i64) -> u64 {
        (DEFAULT_TIMEOUT_MS as i64).max(timeout + 3000) as u64
    }

    pub async fn delay_test(
        &self,
        name: &str,
        url: Option<&str>,
        timeout: i64,
    ) -> Result<Value, IpcError> {
        let url = Self::resolve_test_url(url);
        Self::assert_safe_test_url(&url)?;
        let query = format!(
            "?timeout={}&url={}",
            encode_uri_component(&timeout.to_string()),
            encode_uri_component(&url)
        );
        let raw = self
            .request(
                "GET",
                &format!("/proxies/{}/delay{query}", encode_uri_component(name)),
                None,
                Self::delay_timeout_ms(timeout),
                false,
            )
            .await?;
        let mut parsed = parse_mihomo_delay_result(&raw.unwrap_or(Value::Null))?;
        parsed["url"] = json!(url);
        Ok(parsed)
    }

    /// Test a node through its proxy-provider endpoint so provider history is updated.
    pub async fn provider_delay_test(
        &self,
        provider: &str,
        name: &str,
        url: Option<&str>,
        timeout: i64,
    ) -> Result<Value, IpcError> {
        let url = Self::resolve_test_url(url);
        Self::assert_safe_test_url(&url)?;
        let query = format!(
            "?timeout={}&url={}",
            encode_uri_component(&timeout.to_string()),
            encode_uri_component(&url)
        );
        let raw = self
            .request(
                "GET",
                &format!(
                    "/providers/proxies/{}/{}/healthcheck{query}",
                    encode_uri_component(provider),
                    encode_uri_component(name)
                ),
                None,
                Self::delay_timeout_ms(timeout),
                false,
            )
            .await?;
        let mut parsed = parse_mihomo_delay_result(&raw.unwrap_or(Value::Null))?;
        parsed["url"] = json!(url);
        Ok(parsed)
    }

    pub async fn group_delay_test(
        &self,
        name: &str,
        url: Option<&str>,
        timeout: i64,
    ) -> Result<Value, IpcError> {
        let url = Self::resolve_test_url(url);
        Self::assert_safe_test_url(&url)?;
        let query = format!(
            "?timeout={}&url={}",
            encode_uri_component(&timeout.to_string()),
            encode_uri_component(&url)
        );
        let raw = self
            .request(
                "GET",
                &format!("/group/{}/delay{query}", encode_uri_component(name)),
                None,
                Self::delay_timeout_ms(timeout),
                false,
            )
            .await?;
        parse_mihomo_delay_map(&raw.unwrap_or(Value::Null))
    }

    pub async fn dns_query(&self, name: &str, kind: &str) -> Result<Value, IpcError> {
        let query = format!(
            "?name={}&type={}",
            encode_uri_component(name),
            encode_uri_component(kind)
        );
        let raw = self
            .request(
                "GET",
                &format!("/dns/query{query}"),
                None,
                DEFAULT_TIMEOUT_MS,
                false,
            )
            .await?;
        parse_mihomo_dns_query(&raw.unwrap_or(Value::Null))
    }

    pub async fn flush_dns_cache(&self) -> Result<Value, IpcError> {
        self.request("POST", "/cache/dns/flush", None, DEFAULT_TIMEOUT_MS, true)
            .await?;
        Ok(Value::Null)
    }

    pub async fn flush_fakeip_cache(&self) -> Result<Value, IpcError> {
        self.request(
            "POST",
            "/cache/fakeip/flush",
            None,
            DEFAULT_TIMEOUT_MS,
            true,
        )
        .await?;
        Ok(Value::Null)
    }

    pub async fn get_connections(&self) -> Result<Value, IpcError> {
        let raw = self
            .request("GET", "/connections", None, DEFAULT_TIMEOUT_MS, false)
            .await?;
        parse_mihomo_connections(raw.unwrap_or(Value::Null))
    }

    pub async fn close_connection(&self, id: &str) -> Result<Value, IpcError> {
        self.request(
            "DELETE",
            &format!("/connections/{}", encode_uri_component(id)),
            None,
            DEFAULT_TIMEOUT_MS,
            false,
        )
        .await?;
        Ok(Value::Null)
    }

    /// The member a group currently routes through (`GET /proxies/{group}`
    /// `now`), or `None` when it cannot be read.
    pub async fn current_member(&self, group: &str) -> Option<String> {
        let raw = self
            .request(
                "GET",
                &format!("/proxies/{}", encode_uri_component(group)),
                None,
                DEFAULT_TIMEOUT_MS,
                false,
            )
            .await
            .ok()??;
        raw.get("now").and_then(Value::as_str).map(str::to_string)
    }

    /// `DELETE /connections` — close every live connection.
    pub async fn close_all_connections(&self) -> Result<Value, IpcError> {
        self.request("DELETE", "/connections", None, DEFAULT_TIMEOUT_MS, false)
            .await?;
        Ok(Value::Null)
    }

    pub(crate) async fn connection_starts(
        &self,
        group: Option<&str>,
    ) -> Result<HashMap<String, String>, IpcError> {
        connection_starts(&self.get_connections().await?, group)
    }

    // Capture before the switch and intersect again after it succeeds. An ID
    // can be reused, and an old connection may already have ended by itself.
    pub(crate) async fn close_previous(
        &self,
        previous: Result<HashMap<String, String>, IpcError>,
    ) -> Result<(), IpcError> {
        let previous = previous?;
        if previous.is_empty() {
            return Ok(());
        }
        // The switch holds the runtime guard. Bound the entire cleanup,
        // including both snapshots, instead of spending one timeout per batch.
        tokio::time::timeout(
            std::time::Duration::from_millis(DEFAULT_TIMEOUT_MS),
            self.close_matching_connections(&previous),
        )
        .await
        .map_err(|_| {
            IpcError::code(
                code::UPSTREAM_TIMEOUT,
                format!("Closing previous connections timed out after {DEFAULT_TIMEOUT_MS}ms"),
            )
        })?
    }

    async fn close_matching_connections(
        &self,
        previous: &HashMap<String, String>,
    ) -> Result<(), IpcError> {
        let current = self.connection_starts(None).await?;
        let ids: Vec<_> = previous
            .iter()
            .filter(|(id, start)| current.get(*id) == Some(*start))
            .map(|(id, _)| id.as_str())
            .collect();
        if ids.is_empty() {
            return Ok(());
        }
        let mut failed = 0;
        for chunk in ids.chunks(16) {
            let results =
                futures_util::future::join_all(chunk.iter().map(|id| self.close_connection(id)))
                    .await;
            failed += results.iter().filter(|result| result.is_err()).count();
        }
        // A 204 can precede the actual close, and a failed DELETE may concern a
        // connection that ended on its own. Verify only the same lifetimes.
        let verified = self.connection_starts(None).await?;
        let remaining = ids
            .iter()
            .filter(|id| verified.get(**id) == previous.get(**id))
            .count();
        if remaining > 0 {
            return Err(IpcError::internal(format!(
                "{remaining}/{} previous connections remain, delete_errors={failed}",
                ids.len()
            )));
        }
        Ok(())
    }
}

// Selection and activation have already committed. Warn without prompting
// the caller to retry the mutation or rolling the profile pointer back.
pub(crate) fn cleanup_warning(scope: &str, error: &IpcError) {
    crate::file_log::app_log(
        crate::file_log::FileLogLevel::Warn,
        "kernel",
        &format!(
            "action=cleanup-connections switch={scope} code={} err={}",
            error.parts().0,
            crate::file_log::detail(error.parts().1)
        ),
    );
    crate::winui::notify(&format!("cleanup-warning:{scope}"));
}

/// Fail closed if the controller cannot identify a connection's lifetime.
fn connection_starts(
    snapshot: &Value,
    group: Option<&str>,
) -> Result<HashMap<String, String>, IpcError> {
    let rows = snapshot["connections"]
        .as_array()
        .ok_or_else(|| invalid_upstream("connections", "missing connections"))?;
    let mut starts = HashMap::new();
    for row in rows {
        if let Some(group) = group {
            if !row["chains"]
                .as_array()
                .is_some_and(|chain| chain.iter().any(|hop| hop == group))
            {
                continue;
            }
        }
        let id = row["id"].as_str().unwrap_or_default();
        let start = row["start"].as_str().unwrap_or_default();
        if id.is_empty() || start.trim().is_empty() {
            return Err(invalid_upstream(
                "connections",
                "missing connection id or start",
            ));
        }
        starts.insert(id.to_owned(), start.to_owned());
    }
    Ok(starts)
}

fn config_error_message(body: &[u8]) -> String {
    // Only the response's message, never the echoed request or a full YAML document.
    let raw = String::from_utf8_lossy(body);
    let parsed = serde_json::from_slice::<Value>(body).ok();
    let text = if let Some(value) = &parsed {
        value["message"]
            .as_str()
            .or_else(|| value["error"].as_str())
            .unwrap_or("no message")
    } else if raw.trim_start().starts_with(['{', '[', '<']) {
        "nonstandard controller error"
    } else {
        raw.lines().next().unwrap_or("no message")
    };
    crate::file_log::detail(text)
}

/// True when a `PATCH /configs` body switches the outbound mode.
pub fn patch_changes_mode(patch: &Value) -> bool {
    patch.get("mode").and_then(Value::as_str).is_some()
}

// ---------------------------------------------------------------------------
// Group test URLs (main/profiles/proxy-group-order.ts parseProxyGroupTestUrls)
// ---------------------------------------------------------------------------

/// Map every `proxy-groups` entry to its `url` (`null` when the group
/// intentionally omits one). Unparseable documents yield `{}`.
pub fn parse_proxy_group_test_urls(document: &str) -> Value {
    if document.trim().is_empty() {
        return json!({});
    }
    let Ok(docs) = crate::yaml_value::load_as_yaml(document) else {
        return json!({});
    };
    let Some(root) = docs.first() else {
        return json!({});
    };
    let Some(root_map) = root.as_hash() else {
        return json!({});
    };
    let Some(groups) = root_map
        .get(&yaml_rust2::Yaml::String("proxy-groups".to_string()))
        .and_then(|value| value.as_vec())
    else {
        return json!({});
    };
    let mut urls = Map::new();
    for value in groups {
        let Some(entry) = value.as_hash() else {
            continue;
        };
        let name = yaml_str(entry, "name").filter(|name| !name.is_empty());
        let Some(name) = name else { continue };
        let url = yaml_str(entry, "url")
            .map(|url| url.trim().to_string())
            .filter(|url| !url.is_empty());
        urls.insert(name, url.map(|url| json!(url)).unwrap_or(Value::Null));
    }
    Value::Object(urls)
}

/// Providers each `proxy-groups` entry draws from (`use`), `"*"` for
/// `include-all` / `include-all-providers` groups (parseProxyGroupProviders).
/// Provider node names are only unique within one provider, so the member
/// test needs this to probe the group's own copy of a shared name.
pub fn parse_proxy_group_providers(document: &str) -> Value {
    if document.trim().is_empty() {
        return json!({});
    }
    let Ok(docs) = crate::yaml_value::load_as_yaml(document) else {
        return json!({});
    };
    let Some(groups) = docs
        .first()
        .and_then(|root| root.as_hash())
        .and_then(|root| root.get(&yaml_rust2::Yaml::String("proxy-groups".to_string())))
        .and_then(|value| value.as_vec())
    else {
        return json!({});
    };
    let flag = |entry: &yaml_rust2::yaml::Hash, key: &str| {
        entry
            .get(&yaml_rust2::Yaml::String(key.to_string()))
            .and_then(|value| value.as_bool())
            == Some(true)
    };
    let mut providers = Map::new();
    for value in groups {
        let Some(entry) = value.as_hash() else {
            continue;
        };
        let Some(name) = yaml_str(entry, "name").filter(|name| !name.is_empty()) else {
            continue;
        };
        if flag(entry, "include-all") || flag(entry, "include-all-providers") {
            providers.insert(name, json!("*"));
            continue;
        }
        let uses: Vec<Value> = entry
            .get(&yaml_rust2::Yaml::String("use".to_string()))
            .and_then(|value| value.as_vec())
            .map(|items| {
                items
                    .iter()
                    .filter_map(|item| item.as_str())
                    .filter(|item| !item.is_empty())
                    .map(|item| json!(item))
                    .collect()
            })
            .unwrap_or_default();
        providers.insert(name, Value::Array(uses));
    }
    Value::Object(providers)
}

fn yaml_str(entry: &yaml_rust2::yaml::Hash, key: &str) -> Option<String> {
    entry
        .get(&yaml_rust2::Yaml::String(key.to_string()))
        .and_then(|value| value.as_str())
        .map(str::to_string)
}

// ---------------------------------------------------------------------------
// Service composition (main/services/mihomo-service.ts + selection gateway)
// ---------------------------------------------------------------------------

type ProviderOwners = HashMap<String, Vec<Value>>;

/// The service state the renderer-facing mihomo channels run through: the log
/// buffer, the durable selection store and the bounded provider/group caches.
pub struct MihomoServices {
    /// Shared with the push-stream pipeline (the /logs tap appends here).
    pub logs: Arc<MihomoLogBuffer>,
    pub selections: ProxySelectionStore,
    mutation: tokio::sync::Mutex<()>,
    provider_owners: Mutex<Option<(u64, Instant, ProviderOwners)>>,
    group_test_urls: Mutex<Option<(u64, Instant, Value)>>,
}

impl MihomoServices {
    pub fn new(app_data_base: Option<PathBuf>) -> Self {
        MihomoServices {
            logs: Arc::new(MihomoLogBuffer::new()),
            selections: ProxySelectionStore::new(app_data_base),
            mutation: tokio::sync::Mutex::new(()),
            provider_owners: Mutex::new(None),
            group_test_urls: Mutex::new(None),
        }
    }

    /// `mihomo:logs-snapshot` — retained history past `after_seq` plus the
    /// high-water mark.
    pub fn logs_snapshot(&self, after_seq: i64) -> Value {
        let (entries, last_seq) = self.logs.snapshot_with_cursor(after_seq);
        let mut reply = json!({ "lastSeq": last_seq });
        reply["entries"] = Value::Array(entries);
        reply
    }

    /// `mihomo:clear-logs` — the atomic high-water mark that was cleared.
    pub fn clear_logs(&self) -> i64 {
        self.logs.clear()
    }

    /// Provider-name index: node name -> every provider that currently lists
    /// it (first-seen order; duplicates across subscriptions are routine).
    async fn get_provider_owners(
        &self,
        revision: u64,
        client: &MihomoClient,
        node: &str,
    ) -> Result<Vec<Value>, IpcError> {
        // A group test asks once per member. Copy only that member's owners.
        if let Some((source, at, cached)) = self
            .provider_owners
            .lock()
            .expect("owners mutex poisoned")
            .as_ref()
        {
            if *source == revision && at.elapsed() < Duration::from_millis(1000) {
                return Ok(cached.get(node).cloned().unwrap_or_default());
            }
        }
        let providers = client.get_proxy_providers().await?;
        let mut owners: HashMap<String, Vec<Value>> = HashMap::new();
        if let Some(map) = providers.get("providers").and_then(Value::as_object) {
            for (provider_name, provider) in map {
                let test_url = provider
                    .get("testUrl")
                    .and_then(Value::as_str)
                    .map(|s| s.trim().to_string());
                let test_url = test_url.filter(|s| !s.is_empty());
                if let Some(proxies) = provider.get("proxies").and_then(Value::as_array) {
                    for proxy in proxies {
                        let Some(name) = proxy.get("name").and_then(Value::as_str) else {
                            continue;
                        };
                        let owner = json!({ "name": provider_name, "testUrl": test_url });
                        let list = owners.entry(name.to_string()).or_default();
                        if !list
                            .iter()
                            .any(|candidate| candidate["name"] == *provider_name)
                        {
                            list.push(owner);
                        }
                    }
                }
            }
        }
        let selected = owners.get(node).cloned().unwrap_or_default();
        *self.provider_owners.lock().expect("owners mutex poisoned") =
            Some((revision, Instant::now(), owners));
        Ok(selected)
    }

    /// Group -> explicit probe URL from the ACTIVE profile document (bounded
    /// 1s cache; the resolver itself fails open to `{}`).
    fn get_group_test_urls(&self, revision: u64, resolver: impl FnOnce() -> Value) -> Value {
        if let Some((source, at, cached)) = self
            .group_test_urls
            .lock()
            .expect("group urls mutex poisoned")
            .as_ref()
        {
            if *source == revision && at.elapsed() < Duration::from_millis(1000) {
                return cached.clone();
            }
        }
        let urls = resolver();
        *self
            .group_test_urls
            .lock()
            .expect("group urls mutex poisoned") = Some((revision, Instant::now(), urls.clone()));
        urls
    }

    /// Test one member of a group. The URL chain mirrors the TS service:
    /// global-scope setting wins; otherwise the profile's explicit group URL,
    /// then the owner group's testUrl, then the default probe. Leaf nodes are
    /// first probed through every provider that lists them (404 -> next
    /// candidate), nested groups through the plain proxy endpoint.
    #[allow(clippy::too_many_arguments)] // Mirrors the existing delay-test contract.
    pub async fn group_member_delay_test(
        &self,
        revision: u64,
        client: &MihomoClient,
        explicit_urls: &Value,
        group_providers: &Value,
        global_scope: bool,
        global_url: Option<&str>,
        group: &str,
        name: &str,
        timeout: i64,
    ) -> Result<Value, IpcError> {
        let snapshot = client.get_proxies().await?;
        let proxies = &snapshot["proxies"];
        let owner = &proxies[group];
        if !owner["all"]
            .as_array()
            .is_some_and(|members| members.iter().any(|item| item == name))
        {
            return Err(IpcError::code(
                code::NOT_FOUND,
                format!("策略组 {group} 中不存在成员 {name}"),
            ));
        }

        let global_url = global_url.map(str::trim).filter(|url| !url.is_empty());
        let group_url = match explicit_urls.get(group) {
            Some(value) => value.as_str(),
            None => owner["testUrl"]
                .as_str()
                .map(str::trim)
                .filter(|s| !s.is_empty()),
        };
        if !proxies[name]["all"].is_array() {
            let mut candidates = match self.get_provider_owners(revision, client, name).await {
                Ok(owners) => owners,
                Err(error) => {
                    // A controller/provider-list failure must not make a globally
                    // resolvable node untestable; UNAUTHORIZED still propagates.
                    if error.0.contains("UNAUTHORIZED") {
                        return Err(error);
                    }
                    Vec::new()
                }
            };
            // Provider node names are only unique within one provider: when
            // several subscriptions each carry a `hysteria2`, probing whichever
            // sorts first tests a different server and its 503 surfaces as this
            // member failing. Keep the providers this group draws from (plus
            // its own compatible provider for inline members) when known.
            if let Some(scope) = group_providers.get(group).and_then(Value::as_array) {
                let in_scope = |candidate: &Value| {
                    let provider = candidate["name"].as_str().unwrap_or_default();
                    provider == group || scope.iter().any(|item| item == provider)
                };
                if candidates.iter().any(in_scope) {
                    candidates.retain(in_scope);
                }
            }
            for candidate in candidates {
                let candidate_test_url = candidate["testUrl"].as_str();
                let candidate_url = if global_scope {
                    global_url
                } else {
                    group_url.or(candidate_test_url).or(global_url)
                };
                let candidate_name = candidate["name"].as_str().unwrap_or_default();
                match client
                    .provider_delay_test(candidate_name, name, candidate_url, timeout)
                    .await
                {
                    Ok(result) => return Ok(result),
                    Err(error) => {
                        // Only a real 404 means this provider no longer exposes
                        // the node; every other verdict surfaces immediately.
                        let is_not_found = error.0.contains("::NOT_FOUND::")
                            || (error.0.contains("UPSTREAM_HTTP_ERROR")
                                && error.0.contains("HTTP 404"));
                        if is_not_found {
                            continue;
                        }
                        return Err(error);
                    }
                }
            }
        }
        let resolved_url = if global_scope {
            global_url
        } else {
            group_url.or(global_url)
        };
        client.delay_test(name, resolved_url, timeout).await
    }

    /// The selection gateway: resolve the active profile id BEFORE the
    /// controller switch, PUT the selection, then persist it attributed to
    /// that profile. The shared mutation boundary serializes concurrent
    /// selections (and, later, profile activation).
    pub async fn select_proxy(
        &self,
        client: &MihomoClient,
        active_profile_id: Option<String>,
        group: &str,
        name: &str,
    ) -> Result<Value, IpcError> {
        self.select_proxy_with(client, active_profile_id, group, name, false)
            .await
    }

    /// [`Self::select_proxy`], optionally closing the connections that still
    /// run through `group` once the switch was accepted (切换节点时断开旧连接).
    pub async fn select_proxy_with(
        &self,
        client: &MihomoClient,
        active_profile_id: Option<String>,
        group: &str,
        name: &str,
        close_stale: bool,
    ) -> Result<Value, IpcError> {
        let _exclusive = self.mutation.lock().await;
        let previous = if close_stale {
            client.current_member(group).await
        } else {
            None
        };
        let pending = if previous.as_deref().is_some_and(|old| old != name) {
            Some(client.connection_starts(Some(group)).await)
        } else {
            None
        };
        client.select_proxy(group, name).await?;
        if previous.as_deref() != Some(name) {
            crate::winui::notify("route-changed");
        }
        if let Some(profile_id) = active_profile_id {
            if let Err(error) = self.selections.set(&profile_id, group, name) {
                crate::diag!(
                    "[profiles] action=save-selection profile_id={} code={} err={}",
                    crate::file_log::detail(&profile_id),
                    error.parts().0,
                    crate::file_log::detail(error.parts().1)
                );
                return Err(IpcError::internal(
                    "已切换节点，但未能保存选择。请检查应用数据目录中的 proxy-selections.json 及其读写权限。",
                ));
            }
        }
        // An automatic group's fixed member may not be its live route.
        if let Some(pending) = pending {
            match client.current_member(group).await {
                Some(current) if current == name => {
                    if let Err(error) = client.close_previous(pending).await {
                        cleanup_warning("node", &error);
                    }
                }
                None => cleanup_warning("node", &IpcError::internal("unknown new member")),
                _ => {}
            }
        } else if close_stale && previous.is_none() {
            cleanup_warning("node", &IpcError::internal("unknown previous member"));
        }
        Ok(Value::Null)
    }

    /// Replay every remembered selection for the active profile onto a fresh
    /// kernel. Best-effort per group; returns the restore count.
    pub async fn restore_selections(
        &self,
        client: &MihomoClient,
        active_profile_id: Option<String>,
    ) -> Result<i64, IpcError> {
        let Some(profile_id) = active_profile_id else {
            return Ok(0);
        };
        let _exclusive = self.mutation.lock().await;
        let remembered = self.selections.get(&profile_id);
        let Some(groups) = remembered.as_object() else {
            return Ok(0);
        };
        if groups.is_empty() {
            return Ok(0);
        }
        let profile = crate::file_log::detail(&profile_id);
        let snapshot = client.get_proxies().await.inspect_err(|error| {
            crate::diag!(
                "[profiles] action=restore-selections profile_id={profile} code={} err={}",
                error.parts().0,
                crate::file_log::detail(error.parts().1)
            );
        })?;
        let live = &snapshot["proxies"];
        let mut restored = 0i64;
        for (group, node) in groups {
            let Some(node) = node.as_str() else { continue };
            let Some(target) = live.get(group) else {
                continue;
            };
            // Automatic groups can currently use the desired node without
            // having it pinned. Only `fixed` proves the saved choice survived.
            let selected = match target["type"].as_str() {
                Some("Selector") => &target["now"],
                Some("URLTest" | "Fallback") => &target["fixed"],
                _ => continue,
            };
            if selected == node
                || !target["all"]
                    .as_array()
                    .is_some_and(|members| members.iter().any(|m| m == node))
            {
                continue;
            }
            match client.select_proxy(group, node).await {
                Ok(_) => restored += 1,
                Err(error) => crate::diag!(
                    "[profiles] action=restore-selection profile_id={profile} code={} err={}",
                    error.parts().0,
                    crate::file_log::detail(error.parts().1)
                ),
            }
        }
        Ok(restored)
    }
}

impl Default for MihomoServices {
    fn default() -> Self {
        Self::new(None)
    }
}

/// Bounded 1s group-test-url cache wrapper for the dispatch layer.
pub fn get_group_test_urls_cached(
    services: &MihomoServices,
    revision: u64,
    resolver: impl FnOnce() -> Value,
) -> Value {
    services.get_group_test_urls(revision, resolver)
}

/// The selection-gateway composition (ProxySelectionGateway::selectProxy):
/// resolve -> PUT -> record, under the shared mutation boundary.
pub async fn select_proxy_gateway(
    services: &MihomoServices,
    client: &MihomoClient,
    profile_id: Option<String>,
    group: &str,
    name: &str,
    close_stale: bool,
) -> Result<Value, IpcError> {
    services
        .select_proxy_with(client, profile_id, group, name, close_stale)
        .await
}

/// The service-layer member test (MihomoService::groupMemberDelayTest port).
#[allow(clippy::too_many_arguments)]
pub async fn group_member_delay_test_gateway(
    services: &MihomoServices,
    revision: u64,
    client: &MihomoClient,
    explicit_urls: &Value,
    group_providers: &Value,
    global_scope: bool,
    global_url: Option<&str>,
    group: &str,
    name: &str,
    timeout: i64,
) -> Result<Value, IpcError> {
    services
        .group_member_delay_test(
            revision,
            client,
            explicit_urls,
            group_providers,
            global_scope,
            global_url,
            group,
            name,
            timeout,
        )
        .await
}

/// Test-only mock controller shared with the dispatch tests (ipc.rs).
#[cfg(test)]
pub(crate) mod mock_controller {
    use std::io::{Read, Write};
    use std::net::TcpListener;

    /// A tiny HTTP/1.1 mock controller: one canned responder per route,
    /// Connection: close so each request is one connection.
    pub struct MockServer {
        pub port: i64,
        _handle: std::thread::JoinHandle<()>,
    }

    impl MockServer {
        pub fn start(
            secret: &'static str,
            handler: impl Fn(&str, &str, &str) -> (u16, String) + Send + 'static,
        ) -> Self {
            let listener = TcpListener::bind("127.0.0.1:0").expect("bind mock server");
            let port = listener.local_addr().unwrap().port() as i64;
            let handle = std::thread::spawn(move || {
                for stream in listener.incoming() {
                    let mut stream = stream.expect("accept");
                    let mut buffer = [0u8; 8192];
                    let mut raw = Vec::new();
                    loop {
                        let read = stream.read(&mut buffer).unwrap_or(0);
                        if read == 0 {
                            break;
                        }
                        raw.extend_from_slice(&buffer[..read]);
                        let head_end = raw.windows(4).position(|w| w == b"\r\n\r\n");
                        if let Some(head_end) = head_end {
                            let head = String::from_utf8_lossy(&raw[..head_end]).to_string();
                            let length = head
                                .lines()
                                .find_map(|line| {
                                    line.to_ascii_lowercase()
                                        .strip_prefix("content-length:")
                                        .and_then(|v| v.trim().parse::<usize>().ok())
                                })
                                .unwrap_or(0);
                            if raw.len() >= head_end + 4 + length {
                                break;
                            }
                        }
                    }
                    let text = String::from_utf8_lossy(&raw).to_string();
                    let mut parts = text.split("\r\n\r\n");
                    let head = parts.next().unwrap_or_default();
                    let body = parts.next().unwrap_or_default();
                    let mut head_lines = head.split_whitespace();
                    let method = head_lines.next().unwrap_or_default().to_string();
                    let path = head_lines.next().unwrap_or_default().to_string();
                    let auth_ok = !head
                        .lines()
                        .find_map(|line| line.strip_prefix("Authorization:"))
                        .map(|value| value.trim() != format!("Bearer {secret}"))
                        .unwrap_or(false)
                        || secret.is_empty();
                    let (status, payload) = if auth_ok {
                        handler(&method, &path, body)
                    } else {
                        (401, "Unauthorized".to_string())
                    };
                    let reason = match status {
                        200 => "OK",
                        204 => "No Content",
                        401 => "Unauthorized",
                        404 => "Not Found",
                        503 => "Service Unavailable",
                        504 => "Gateway Timeout",
                        _ => "Error",
                    };
                    let response = if status == 204 {
                        format!("HTTP/1.1 204 {reason}\r\nConnection: close\r\n\r\n")
                    } else {
                        format!(
                            "HTTP/1.1 {status} {reason}\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{payload}",
                            payload.len()
                        )
                    };
                    let _ = stream.write_all(response.as_bytes());
                }
            });
            MockServer {
                port,
                _handle: handle,
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use mock_controller::MockServer;

    fn client(port: i64) -> MihomoClient {
        MihomoClient::new(port, "s3cret").unwrap()
    }

    const PROXY_CHILD_ENV: &str = "MURGE_TEST_CONTROLLER_PROXY_CHILD";

    /// Regression: with a proxy configured for the process (here through
    /// `HTTP_PROXY`/`ALL_PROXY`; on Windows also our own system proxy in the
    /// registry), controller requests went into the proxy, mihomo routed
    /// `127.0.0.1:9090` to a remote node and the UI saw HTTP 502. Proxy env
    /// is process-wide, so the check runs in a child test process.
    #[test]
    fn controller_requests_ignore_configured_proxies() {
        let exe = std::env::current_exe().unwrap();
        let output = std::process::Command::new(exe)
            .args([
                "mihomo::tests::controller_requests_ignore_configured_proxies_child",
                "--exact",
                "--nocapture",
                "--test-threads=1",
            ])
            .env(PROXY_CHILD_ENV, "1")
            .env_remove("NO_PROXY")
            .env_remove("no_proxy")
            .output()
            .unwrap();
        let stdout = String::from_utf8_lossy(&output.stdout);
        assert!(
            output.status.success() && stdout.contains("1 passed"),
            "child failed:\n{stdout}\n{}",
            String::from_utf8_lossy(&output.stderr)
        );
    }

    #[test]
    fn controller_requests_ignore_configured_proxies_child() {
        if std::env::var_os(PROXY_CHILD_ENV).is_none() {
            return; // only meaningful inside the child spawned above
        }
        use std::sync::atomic::{AtomicUsize, Ordering};
        let proxy_hits = Arc::new(AtomicUsize::new(0));
        let hits = proxy_hits.clone();
        // Stands in for mihomo's mixed-port routing the request to a dead node.
        let proxy = MockServer::start("", move |_method, _path, _body| {
            hits.fetch_add(1, Ordering::SeqCst);
            (502, "bad gateway".to_string())
        });
        let controller = MockServer::start("s3cret", |_method, path, _body| match path {
            "/version" => (200, r#"{"meta":true,"version":"v1.19.30"}"#.to_string()),
            _ => (404, "{}".to_string()),
        });
        let proxy_url = format!("http://127.0.0.1:{}", proxy.port);
        for key in ["HTTP_PROXY", "http_proxy", "HTTPS_PROXY", "ALL_PROXY"] {
            std::env::set_var(key, &proxy_url);
        }
        let runtime = tokio::runtime::Builder::new_current_thread()
            .enable_all()
            .build()
            .unwrap();
        runtime.block_on(async {
            // Sanity: a default client really is pointed at the proxy, so
            // the assertion below is not vacuous.
            let status = reqwest::Client::new()
                .get(format!("http://127.0.0.1:{}/version", controller.port))
                .send()
                .await
                .unwrap()
                .status();
            assert_eq!(status.as_u16(), 502);
            let before = proxy_hits.load(Ordering::SeqCst);
            assert!(before > 0);

            let version = client(controller.port).get_version().await.unwrap();
            assert_eq!(version["version"], "v1.19.30");
            assert_eq!(proxy_hits.load(Ordering::SeqCst), before);

            // The "direct" route of direct-then-proxy fetches is direct too.
            let status = crate::outbound::direct_builder()
                .build()
                .unwrap()
                .get(format!("http://127.0.0.1:{}/version", controller.port))
                .header("Authorization", "Bearer s3cret")
                .send()
                .await
                .unwrap()
                .status();
            assert_eq!(status.as_u16(), 200);
            assert_eq!(proxy_hits.load(Ordering::SeqCst), before);
        });
    }

    #[tokio::test]
    async fn request_maps_success_paths_and_carries_the_secret() {
        let server = MockServer::start("s3cret", |method, path, _body| match path {
            "/version" if method == "GET" => {
                (200, r#"{"meta":true,"version":"v1.19.30"}"#.to_string())
            }
            "/configs" if method == "GET" => (
                200,
                r#"{"mode":"rule","mixed-port":7890,"extra":1}"#.to_string(),
            ),
            "/cache/dns/flush" if method == "POST" => (204, String::new()),
            _ => (404, String::new()),
        });
        let client = client(server.port);
        let version = client.get_version().await.unwrap();
        assert_eq!(version["version"], "v1.19.30");
        let config = client.get_config().await.unwrap();
        assert_eq!(config["mode"], "rule");
        assert_eq!(config["extra"], 1, "passthrough keeps unknown fields");
        client.flush_dns_cache().await.unwrap();
    }

    #[tokio::test]
    async fn config_errors_report_operation_and_safe_reason_without_echoing_config() {
        let server = mock_controller::MockServer::start("test", |_, _, _| {
            (400, json!({"message": "yaml: line 21: bad value https://example.test/secret-link", "payload":"private"}).to_string())
        });
        let client = MihomoClient::new(server.port, "test").unwrap();
        let error = client
            .reload_config_within("mode: rule", DEFAULT_TIMEOUT_MS)
            .await
            .unwrap_err()
            .extract_message();
        assert!(error.contains("PUT /configs HTTP 400") && error.contains("line 21"));
        assert!(!error.contains("secret-link") && !error.contains("private"));
    }

    #[tokio::test]
    async fn request_maps_error_statuses_to_typed_codes() {
        let server = MockServer::start("s3cret", |method, path, _body| match (method, path) {
            ("GET", "/configs") => (500, "boom".to_string()),
            ("GET", "/rules") => (503, String::new()),
            ("GET", "/proxies") => (504, String::new()),
            ("GET", "/providers/rules") => (401, String::new()),
            ("GET", "/version") => (200, "not json".to_string()),
            _ => (404, String::new()),
        });
        let client = client(server.port);
        let error = client.get_config().await.unwrap_err();
        assert_eq!(
            error.0,
            "PROTOCOL_ERROR:UPSTREAM_HTTP_ERROR::mihomo request failed with HTTP 500"
        );
        let error = client.get_rules().await.unwrap_err();
        assert_eq!(
            error.0,
            "PROTOCOL_ERROR:UPSTREAM_TEST_FAILED::mihomo delay test failed: HTTP 503"
        );
        let error = client.get_proxies().await.unwrap_err();
        assert_eq!(
            error.0,
            "PROTOCOL_ERROR:UPSTREAM_TIMEOUT::mihomo delay test timed out with HTTP 504"
        );
        let error = client.get_rule_providers().await.unwrap_err();
        assert_eq!(
            error.0,
            "PROTOCOL_ERROR:UNAUTHORIZED::controller secret mismatch"
        );
        let error = client.get_version().await.unwrap_err();
        assert!(
            error
                .0
                .starts_with("PROTOCOL_ERROR:INVALID_UPSTREAM::mihomo returned invalid JSON: "),
            "{}",
            error.0
        );
    }

    #[tokio::test]
    async fn request_reports_unreachable_controllers() {
        // Bind, learn the port, then drop the listener: nothing listens there.
        let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        let port = listener.local_addr().unwrap().port() as i64;
        drop(listener);
        let client = client(port);
        let error = client.get_config().await.unwrap_err();
        assert!(
            error.0.starts_with(
                "PROTOCOL_ERROR:UPSTREAM_UNREACHABLE::mihomo controller unreachable: "
            ),
            "{}",
            error.0
        );
    }

    #[tokio::test]
    async fn interrupted_controller_response_keeps_transport_error() {
        use tokio::io::{AsyncReadExt, AsyncWriteExt};
        for stalled in [false, true] {
            let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
            let client = client(listener.local_addr().unwrap().port().into());
            let server = tokio::spawn(async move {
                let (mut socket, _) = listener.accept().await.unwrap();
                assert!(socket.read(&mut [0; 2048]).await.unwrap() > 0);
                socket
                    .write_all(
                        b"HTTP/1.1 200 OK\r\nContent-Length: 80\r\nConnection: close\r\n\r\n{",
                    )
                    .await
                    .unwrap();
                if stalled {
                    std::future::pending::<()>().await;
                }
            });
            let error = client
                .request("GET", "/version", None, 500, false)
                .await
                .unwrap_err();
            server.abort();
            assert_eq!(
                error.parts().0,
                if stalled {
                    code::UPSTREAM_TIMEOUT
                } else {
                    code::UPSTREAM_UNREACHABLE
                }
            );
        }
    }

    #[tokio::test]
    async fn delay_tests_default_url_and_echo_it_back() {
        let server = MockServer::start("s3cret", |_method, path, _body| {
            assert!(
                path.starts_with("/proxies/%E9%A6%99%E6%B8%AF/delay?timeout=5000&url="),
                "{path}"
            );
            (200, r#"{"delay":123}"#.to_string())
        });
        let client = client(server.port);
        let result = client.delay_test("香港", None, 5000).await.unwrap();
        assert_eq!(result["delay"], 123);
        assert_eq!(result["url"], DEFAULT_TEST_URL);
    }

    #[test]
    fn encode_uri_component_matches_the_js_set() {
        assert_eq!(encode_uri_component("香港"), "%E9%A6%99%E6%B8%AF");
        assert_eq!(encode_uri_component("auto-a_1.0!~*'()"), "auto-a_1.0!~*'()");
        assert_eq!(encode_uri_component("a b&c=d"), "a%20b%26c%3Dd");
    }

    #[test]
    fn arg_validators_mirror_the_ipc_schema() {
        assert_eq!(parse_mihomo_name(&json!("A")).unwrap(), "A");
        assert_eq!(
            parse_mihomo_name(&json!(" ")).unwrap_err().0,
            "PROTOCOL_ERROR:INVALID_ARGUMENT::name must be a non-empty string"
        );
        assert_eq!(
            parse_proxy_selection(&json!(""), &json!("x")).unwrap_err().0,
            "PROTOCOL_ERROR:INVALID_ARGUMENT::invalid proxy selection at group: must be a non-empty string"
        );
        assert_eq!(
            parse_proxy_selection(&json!("G"), &json!("N")).unwrap(),
            ("G".into(), "N".into())
        );
        assert_eq!(
            parse_connection_id(&json!(" ")).unwrap_err().0,
            "PROTOCOL_ERROR:INVALID_ARGUMENT::connection id must be a non-empty string"
        );
        assert_eq!(parse_delay_options(None).unwrap(), None);
        assert_eq!(
            parse_delay_options(Some(&json!({"timeout": 5000}))).unwrap(),
            Some(5000)
        );
        assert_eq!(
            parse_delay_options(Some(&json!({"url": "http://x"}))).unwrap_err().0,
            "PROTOCOL_ERROR:INVALID_ARGUMENT::invalid delay options at url: Unrecognized key: \"url\""
        );
        assert_eq!(
            parse_delay_options(Some(&json!({"timeout": 999}))).unwrap_err().0,
            "PROTOCOL_ERROR:INVALID_ARGUMENT::invalid delay options at timeout: Number must be between 1000 and 30000"
        );
        assert!(parse_config_patch(&json!({"mixed-port": 7890, "allow-lan": true})).is_ok());
        assert_eq!(
            parse_config_patch(&json!({"tun": {}})).unwrap_err().0,
            "PROTOCOL_ERROR:INVALID_ARGUMENT::invalid config patch at tun: Unrecognized key: \"tun\""
        );
        assert_eq!(
            parse_config_patch(&json!({"log-level": "loud"})).unwrap_err().0,
            "PROTOCOL_ERROR:INVALID_ARGUMENT::invalid config patch at log-level: Invalid enum value. Expected 'silent' | 'error' | 'warning' | 'info' | 'debug', received 'loud'"
        );
        assert_eq!(
            parse_dns_query(&json!("a.b-c.example"), &json!("AAAA")).unwrap(),
            ("a.b-c.example".into(), "AAAA".into())
        );
        assert_eq!(
            parse_dns_query(&json!("-bad"), &json!("A")).unwrap_err().0,
            "PROTOCOL_ERROR:INVALID_ARGUMENT::DNS name must be a valid ASCII hostname"
        );
        assert_eq!(
            parse_dns_query(&json!("ok.example"), &json!("PTR"))
                .unwrap_err()
                .0,
            "PROTOCOL_ERROR:INVALID_ARGUMENT::DNS query type is not supported"
        );
        assert_eq!(parse_log_after_seq(None).unwrap(), 0);
        assert_eq!(
            parse_log_after_seq(Some(&json!(-1))).unwrap_err().0,
            "PROTOCOL_ERROR:INVALID_ARGUMENT::log snapshot cursor must be a non-negative integer"
        );
    }

    #[test]
    fn payload_parsers_validate_required_fields_and_passthrough() {
        assert!(parse_mihomo_version(&json!({"meta": true, "version": "v1"})).is_ok());
        assert_eq!(
            parse_mihomo_version(&json!({"meta": "yes", "version": "v1"})).unwrap_err().0,
            "PROTOCOL_ERROR:INVALID_UPSTREAM::Invalid version payload: Expected boolean, received string"
        );
        assert!(
            parse_mihomo_proxies(json!({"proxies": {"A": {"name": "A", "type": "ss"}}})).is_ok()
        );
        assert_eq!(
            parse_mihomo_proxies(json!({"proxies": {"A": {"name": 1}}})).unwrap_err().0,
            "PROTOCOL_ERROR:INVALID_UPSTREAM::Invalid proxies payload: Expected string, received number"
        );
        assert!(parse_mihomo_rules(json!({"rules": [{"index": 0, "type": "DOMAIN", "payload": "x", "proxy": "A", "size": 1}]})).is_ok());
        assert_eq!(
            parse_mihomo_rules(json!({"rules": [{"index": 0}]}))
                .unwrap_err()
                .0,
            "PROTOCOL_ERROR:INVALID_UPSTREAM::Invalid rules payload: Required"
        );
        assert_eq!(
            parse_mihomo_delay_map(&json!({"A": 120, "B": "x"})).unwrap_err().0,
            "PROTOCOL_ERROR:INVALID_UPSTREAM::Invalid delay-map payload: Expected number, received string"
        );
        let connections = parse_mihomo_connections(
            json!({"downloadTotal": 1, "uploadTotal": 2, "memory": 3, "connections": null}),
        )
        .unwrap();
        assert_eq!(
            connections["connections"],
            json!([]),
            "null normalizes to []"
        );
        assert!(parse_mihomo_dns_query(&json!({"Status": 0, "Question": [{"name": "a", "type": 1}], "TC": false, "RD": true, "RA": true, "AD": false, "CD": false})).is_ok());
    }

    #[test]
    fn log_buffer_keeps_monotonic_seqs_and_high_water_clears() {
        let buffer = MihomoLogBuffer::new();
        assert_eq!(buffer.append(json!({"payload": "a"})), 1);
        assert_eq!(buffer.append(json!({"payload": "b"})), 2);
        let entries = buffer.snapshot(0);
        assert_eq!(entries[0]["seq"], 1);
        assert_eq!(entries[1]["seq"], 2);
        assert_eq!(buffer.snapshot(1).len(), 1);
        assert_eq!(buffer.snapshot(2), Vec::<Value>::new());
        assert_eq!(buffer.clear(), 2, "high-water mark survives the clear");
        assert_eq!(buffer.snapshot(0), Vec::<Value>::new());
        assert_eq!(
            buffer.append(json!({"payload": "c"})),
            3,
            "numbering never resets"
        );
        assert_eq!(buffer.snapshot_with_cursor(3), (vec![], 3));
    }

    #[test]
    fn log_buffer_evicts_fifo_at_capacity() {
        let mut buffer = MihomoLogBuffer::new();
        buffer.capacity = 3;
        for index in 0..5 {
            buffer.append(json!({ "payload": index }));
        }
        let entries = buffer.snapshot(0);
        assert_eq!(entries.len(), 3);
        assert_eq!(entries[0]["payload"], 2, "oldest evicted first");
        assert_eq!(buffer.snapshot(3), &entries[1..]);
        assert_eq!(buffer.snapshot(i64::MIN), entries);
        assert!(buffer.snapshot(i64::MAX).is_empty());
    }

    #[test]
    fn concurrent_log_cursors_never_skip_an_unpublished_entry() {
        let services = MihomoServices::new(None);
        let start = std::sync::Barrier::new(5);
        std::thread::scope(|scope| {
            for _ in 0..4 {
                scope.spawn(|| {
                    start.wait();
                    for _ in 0..400 {
                        services.logs.append(json!({}));
                    }
                });
            }
            start.wait();
            let mut cursor = 0;
            for _ in 0..100 {
                let snapshot = services.logs_snapshot(cursor);
                for entry in snapshot["entries"].as_array().unwrap() {
                    cursor += 1;
                    assert_eq!(entry["seq"], cursor);
                }
                assert_eq!(snapshot["lastSeq"], cursor);
                std::thread::yield_now();
            }
        });
        let entries = services.logs.snapshot(0);
        assert_eq!(entries.len(), 1600);
        for (i, entry) in entries.iter().enumerate() {
            assert_eq!(entry["seq"], i + 1);
        }
    }

    #[test]
    fn selection_store_round_trips_and_fails_open() {
        let temp = tempfile::TempDir::new().unwrap();
        let base = temp.path().to_path_buf();
        let store = ProxySelectionStore::new(Some(base.clone()));
        assert_eq!(store.get("p1"), json!({}));
        store.set("p1", "香港", "Node-A").unwrap();
        store.set("p1", "美国", "Node-B").unwrap();
        store.set("p2", "全球", "Node-C").unwrap();
        assert_eq!(store.get("p1"), json!({"香港": "Node-A", "美国": "Node-B"}));
        store.delete_profile("p1").unwrap();
        assert_eq!(store.get("p1"), json!({}));
        assert_eq!(store.get("p2"), json!({"全球": "Node-C"}));
        // Restoring can skip a broken file. Saving must not replace it.
        let path = base.join(PROXY_SELECTIONS_FILE);
        for damaged in [r#"{"p2":{"全球":"Node-C"},"p3":"#, "[]"] {
            std::fs::write(&path, damaged).unwrap();
            assert_eq!(store.get("p2"), json!({}));
            assert!(store.set("p1", "香港", "Node-A").is_err());
            assert!(store.delete_profile("p2").is_err());
            assert_eq!(std::fs::read_to_string(&path).unwrap(), damaged);
        }
        std::fs::write(&path, r#"{"p1":42,"p2":{"bad":false,"ok":"Node-C"}}"#).unwrap();
        assert!(store.set("p1", "香港", "Node-A").is_err());
        assert_eq!(store.get("p2"), json!({"ok":"Node-C"}));
        store.set("p3", "全球", "Node-C").unwrap();
        let saved = store.read_all().unwrap();
        assert_eq!(saved["p1"], 42);
        assert_eq!(saved["p2"]["bad"], false);
    }

    #[test]
    fn group_test_url_parser_reads_proxy_groups() {
        let document = "proxy-groups:\n  - name: 香港\n    url: https://a.example\n  - name: 美国\n  - name: ''\n";
        let urls = parse_proxy_group_test_urls(document);
        assert_eq!(urls["香港"], "https://a.example");
        assert_eq!(urls["美国"], Value::Null, "omitted url -> null");
        assert_eq!(urls.get(""), None, "unnamed groups skipped");
        assert_eq!(parse_proxy_group_test_urls(""), json!({}));
        assert_eq!(parse_proxy_group_test_urls("::: broken"), json!({}));
    }

    #[tokio::test]
    async fn policy_member_uses_new_provider_and_test_url_immediately_after_switch() {
        let count = std::sync::atomic::AtomicU64::new(0);
        let server = MockServer::start("s3cret", move |_, path, _| {
            assert_eq!(path, "/providers/proxies");
            let calls = count.fetch_add(1, std::sync::atomic::Ordering::Relaxed) + 1;
            let provider = format!("P{calls}");
            (
                200,
                json!({"providers":{(provider.clone()): {
                    "name":provider, "type":"HTTP", "proxies":[{"name":"A"}]
                }}})
                .to_string(),
            )
        });
        let client = client(server.port);
        let services = MihomoServices::new(None);
        for revision in [1, 2] {
            let urls = services.get_group_test_urls(revision, || json!({"route":revision}));
            assert_eq!(urls["route"], revision);
            let owners = services
                .get_provider_owners(revision, &client, "A")
                .await
                .unwrap();
            assert_eq!(owners[0]["name"], format!("P{revision}"));
        }
    }

    #[tokio::test]
    async fn group_member_test_rejects_missing_members_verbatim() {
        let server = MockServer::start("s3cret", |_method, path, _body| {
            if path == "/proxies" {
                (
                        200,
                        r#"{"proxies":{"香港":{"name":"香港","type":"Selector","all":["A","B"],"now":"A"}}}"#
                            .to_string(),
                    )
            } else {
                (404, String::new())
            }
        });
        let services = MihomoServices::new(None);
        let client = client(server.port);
        let error = services
            .group_member_delay_test(
                0,
                &client,
                &json!({}),
                &json!({}),
                false,
                None,
                "香港",
                "不存在",
                5000,
            )
            .await
            .unwrap_err();
        assert_eq!(
            error.0,
            "PROTOCOL_ERROR:NOT_FOUND::策略组 香港 中不存在成员 不存在"
        );
    }

    #[tokio::test]
    async fn group_member_test_prefers_provider_healthcheck_and_group_url() {
        let server = MockServer::start("s3cret", |method, path, _body| {
            match path {
            "/proxies" => (
                200,
                r#"{"proxies":{
                    "香港":{"name":"香港","type":"Selector","all":["A"],"now":"A","testUrl":"https://group.example"},
                    "A":{"name":"A","type":"ss","history":[]}
                }}"#
                .to_string(),
            ),
            "/providers/proxies" if method == "GET" => (
                200,
                r#"{"providers":{"prov1":{"name":"prov1","type":"HTTP","proxies":[{"name":"A"}]}}}"#.to_string(),
            ),
            p if p.starts_with("/providers/proxies/prov1/") && method == "GET" => {
                assert!(p.contains("url=https%3A%2F%2Fgroup.example"), "{p}");
                (200, r#"{"delay":77}"#.to_string())
            }
            _ => (404, String::new()),
        }
        });
        let services = MihomoServices::new(None);
        let client = client(server.port);
        let result = services
            .group_member_delay_test(
                0,
                &client,
                &json!({}),
                &json!({}),
                false,
                None,
                "香港",
                "A",
                5000,
            )
            .await
            .unwrap();
        assert_eq!(result["delay"], 77);
        assert_eq!(
            result["url"], "https://group.example",
            "owner testUrl fills in when the profile omits one"
        );
    }

    #[test]
    fn group_provider_parser_reads_use_lists_and_include_all() {
        let document = "proxy-groups:\n  - {name: VMISS, type: select, use: [VMISS]}\n  - {name: Inline, type: select, proxies: [DIRECT]}\n  - {name: All, type: select, include-all: true}\n  - {name: Prov, type: select, include-all-providers: true}\n";
        let providers = parse_proxy_group_providers(document);
        assert_eq!(providers["VMISS"], json!(["VMISS"]));
        assert_eq!(providers["Inline"], json!([]));
        assert_eq!(providers["All"], "*");
        assert_eq!(providers["Prov"], "*");
        assert_eq!(parse_proxy_group_providers(""), json!({}));
        assert_eq!(parse_proxy_group_providers("::: broken"), json!({}));
    }

    #[tokio::test]
    async fn group_member_test_skips_same_named_nodes_in_other_providers() {
        // Two self-hosted subscriptions both ship `hysteria2`; the dead
        // CloudCone copy sorts first and used to fail every VMISS member.
        let server = MockServer::start("s3cret", |method, path, _body| {
            match path {
            "/proxies" => (
                200,
                r#"{"proxies":{"VMISS":{"name":"VMISS","type":"Selector","all":["hysteria2"],"now":"hysteria2"}}}"#
                    .to_string(),
            ),
            "/providers/proxies" if method == "GET" => (
                200,
                r#"{"providers":{
                    "CloudCone":{"name":"CloudCone","type":"Proxy","proxies":[{"name":"hysteria2"}]},
                    "VMISS":{"name":"VMISS","type":"Proxy","proxies":[{"name":"hysteria2"}]}
                }}"#
                .to_string(),
            ),
            p if p.starts_with("/providers/proxies/CloudCone/") => {
                (503, r#"{"message":"An error occurred in the delay test"}"#.to_string())
            }
            p if p.starts_with("/providers/proxies/VMISS/") => (200, r#"{"delay":151}"#.to_string()),
            _ => (404, String::new()),
        }
        });
        let services = MihomoServices::new(None);
        let client = client(server.port);
        let result = services
            .group_member_delay_test(
                0,
                &client,
                &json!({}),
                &json!({"VMISS": ["VMISS"]}),
                false,
                None,
                "VMISS",
                "hysteria2",
                5000,
            )
            .await
            .unwrap();
        assert_eq!(result["delay"], 151);
    }

    #[tokio::test]
    async fn group_member_test_falls_through_404_providers_to_the_plain_endpoint() {
        let server = MockServer::start("s3cret", |method, path, _body| {
            match (method, path) {
            ("GET", "/proxies") => (
                200,
                r#"{"proxies":{
                    "香港":{"name":"香港","type":"Selector","all":["A"],"now":"A"},
                    "A":{"name":"A","type":"ss"}
                }}"#
                .to_string(),
            ),
            (_, "/providers/proxies") => (
                200,
                r#"{"providers":{"prov1":{"name":"prov1","type":"HTTP","proxies":[{"name":"A"}]}}}"#.to_string(),
            ),
            (_, p) if p.starts_with("/providers/proxies/prov1/") && method == "GET" => (404, String::new()),
            (_, p) if p.starts_with("/proxies/A/delay") => (200, r#"{"delay":55}"#.to_string()),
            _ => (404, String::new()),
        }
        });
        let services = MihomoServices::new(None);
        let client = client(server.port);
        let result = services
            .group_member_delay_test(
                0,
                &client,
                &json!({}),
                &json!({}),
                false,
                None,
                "香港",
                "A",
                5000,
            )
            .await
            .unwrap();
        assert_eq!(result["delay"], 55);
    }

    #[tokio::test]
    async fn nested_group_members_test_through_the_proxy_endpoint() {
        let server = MockServer::start("s3cret", |method, path, _body| match (method, path) {
            ("GET", "/proxies") => (
                200,
                r#"{"proxies":{
                    "香港":{"name":"香港","type":"Selector","all":["内层"],"now":"内层"},
                    "内层":{"name":"内层","type":"URLTest","all":["A"],"now":"A"}
                }}"#
                .to_string(),
            ),
            (_, p) if p.starts_with("/proxies/%E5%86%85%E5%B1%82/delay") => {
                (200, r#"{"delay":88}"#.to_string())
            }
            _ => (404, String::new()),
        });
        let services = MihomoServices::new(None);
        let client = client(server.port);
        let result = services
            .group_member_delay_test(
                0,
                &client,
                &json!({}),
                &json!({}),
                false,
                None,
                "香港",
                "内层",
                5000,
            )
            .await
            .unwrap();
        assert_eq!(result["delay"], 88);
    }

    #[tokio::test]
    async fn select_proxy_records_the_attributed_selection() {
        let server = MockServer::start("s3cret", |method, path, body| match (method, path) {
            ("PUT", p) if p.starts_with("/proxies/%E9%A6%99%E6%B8%AF") => {
                assert!(
                    body == r#"{"name":"Node-A"}"# || body == r#"{"name":"Node-B"}"#,
                    "{body}"
                );
                (204, String::new())
            }
            _ => (404, String::new()),
        });
        let temp = tempfile::TempDir::new().unwrap();
        let services = MihomoServices::new(Some(temp.path().to_path_buf()));
        let client = client(server.port);
        services
            .select_proxy(&client, Some("profile-1".to_string()), "香港", "Node-A")
            .await
            .unwrap();
        assert_eq!(
            services.selections.get("profile-1"),
            json!({"香港": "Node-A"})
        );
        // Without an active profile the controller switch still happens.
        services
            .select_proxy(&client, None, "香港", "Node-B")
            .await
            .unwrap();
        assert_eq!(
            services.selections.get("profile-1"),
            json!({"香港": "Node-A"}),
            "unattributed pick not recorded"
        );
    }

    #[test]
    fn connection_starts_matches_any_hop_but_requires_a_lifetime() {
        let snapshot = json!({"connections": [
            {"id": "a", "start": "first", "chains": ["Node-A", "香港", "Proxy"]},
            {"id": "b", "chains": ["DIRECT"]},
            {"id": "c", "chains": ["Node-B", "日本"]},
            {"id": "d"},
        ]});
        let first = HashMap::from([("a".to_owned(), "first".to_owned())]);
        assert_eq!(connection_starts(&snapshot, Some("香港")).unwrap(), first);
        assert_eq!(connection_starts(&snapshot, Some("Proxy")).unwrap(), first);
        assert!(connection_starts(&snapshot, Some("美国"))
            .unwrap()
            .is_empty());
        assert!(connection_starts(&snapshot, Some("日本")).is_err());
        assert!(connection_starts(&snapshot, None).is_err());
        assert!(connection_starts(&Value::Null, None).is_err());
        assert!(patch_changes_mode(&json!({"mode": "global"})));
        assert!(!patch_changes_mode(&json!({"log-level": "info"})));
    }

    #[tokio::test]
    async fn previous_connection_cleanup_verifies_the_batch_after_delete() {
        let (tx, rx) = std::sync::mpsc::channel();
        let server = MockServer::start("s3cret", move |method, path, _| match (method, path) {
            ("DELETE", _) => {
                tx.send(path.to_string()).unwrap();
                (204, String::new())
            }
            ("GET", "/connections") => (
                200,
                json!({"uploadTotal":0,"downloadTotal":0,"memory":0,"connections":[
                    {"id":"old","start":"first","upload":0,"download":0},
                    {"id":"reused","start":"second","upload":0,"download":0},
                    {"id":"new","start":"second","upload":0,"download":0}
                ]})
                .to_string(),
            ),
            _ => (404, String::new()),
        });
        let client = client(server.port);
        let mut previous = HashMap::from([
            ("old".to_owned(), "first".to_owned()),
            ("gone".to_owned(), "first".to_owned()),
            ("reused".to_owned(), "first".to_owned()),
        ]);
        let error = client
            .close_previous(Ok(previous.clone()))
            .await
            .unwrap_err();
        assert!(error.extract_message().contains("1/1"));
        previous.remove("old");
        client.close_previous(Ok(previous)).await.unwrap();
        assert_eq!(rx.try_iter().collect::<Vec<_>>(), ["/connections/old"]);
    }

    #[tokio::test]
    async fn select_proxy_with_close_stale_closes_only_the_group_connections() {
        let deleted = Arc::new(Mutex::new(Vec::<String>::new()));
        let seen = deleted.clone();
        let active = std::cell::Cell::new("Node-A");
        let server = MockServer::start("s3cret", move |method, path, body| match (method, path) {
            ("GET", p) if p.starts_with("/proxies/%E9%A6%99%E6%B8%AF") => (
                200,
                json!({"name":"香港","type":"Selector","now":active.get()}).to_string(),
            ),
            ("PUT", p) if p.starts_with("/proxies/%E9%A6%99%E6%B8%AF") => {
                active.set(if body.contains("Node-A") {
                    "Node-A"
                } else {
                    "Node-B"
                });
                (204, String::new())
            }
            ("GET", p) if p.starts_with("/connections") => {
                let mut rows = vec![
                    json!({"id":"b","start":"first","chains":["DIRECT"],"upload":0,"download":0}),
                ];
                if seen.lock().unwrap().is_empty() {
                    rows.push(json!({"id":"a","start":"first","chains":["Node-B","香港"],"upload":1,"download":1}));
                }
                if active.get() == "Node-A" {
                    rows.push(json!({"id":"new","start":"second","chains":["Node-A","香港"],"upload":1,"download":1}));
                }
                (
                    200,
                    json!({"uploadTotal":1,"downloadTotal":1,"memory":0,"connections":rows})
                        .to_string(),
                )
            }
            ("DELETE", p) if p.starts_with("/connections/") => {
                seen.lock()
                    .unwrap()
                    .push(p.trim_start_matches("/connections/").to_string());
                (204, String::new())
            }
            _ => (404, String::new()),
        });
        let services = MihomoServices::new(None);
        let client = client(server.port);
        // Re-selecting the current member closes nothing.
        services
            .select_proxy_with(&client, None, "香港", "Node-A", true)
            .await
            .unwrap();
        assert!(deleted.lock().unwrap().is_empty());
        // Off: the switch happens, nothing is closed.
        services
            .select_proxy_with(&client, None, "香港", "Node-B", false)
            .await
            .unwrap();
        assert!(deleted.lock().unwrap().is_empty());
        services
            .select_proxy_with(&client, None, "香港", "Node-A", true)
            .await
            .unwrap();
        let closed: Vec<String> = deleted
            .lock()
            .unwrap()
            .iter()
            .map(|id| id.split('?').next().unwrap_or_default().to_string())
            .collect();
        assert_eq!(closed, vec!["a"]);
    }

    #[tokio::test]
    async fn restore_selections_replays_only_live_selectable_groups() {
        let applied = std::sync::Arc::new(Mutex::new(Vec::new()));
        let observed = applied.clone();
        let server = MockServer::start("s3cret", move |method, path, body| {
            match (method, path) {
            ("GET", "/proxies") => (
                200,
                r#"{"proxies":{
                    "香港":{"name":"香港","type":"Selector","all":["Node-A","Node-B"],"now":"Node-B"},
                    "auto":{"name":"auto","type":"URLTest","all":["Node-A"],"now":"Node-A","fixed":""},
                    "backup":{"name":"backup","type":"Fallback","all":["Node-A","Node-B"],"now":"Node-B","fixed":"Node-A"},
                    "规则":{"name":"规则","type":"Rule","all":["Node-A"],"now":"Node-A"},
                    "消失":{"name":"消失","type":"Selector","all":["X"],"now":"X"}
                }}"#
                .to_string(),
            ),
            ("PUT", p) => {
                assert_eq!(body, r#"{"name":"Node-A"}"#);
                observed.lock().unwrap().push(p.to_string());
                (204, String::new())
            }
            _ => (404, String::new()),
        }
        });
        let temp = tempfile::TempDir::new().unwrap();
        let services = MihomoServices::new(Some(temp.path().to_path_buf()));
        services.selections.set("p", "香港", "Node-A").unwrap();
        services.selections.set("p", "规则", "Node-A").unwrap();
        services.selections.set("p", "消失", "Node-A").unwrap();
        services.selections.set("p", "auto", "Node-A").unwrap();
        services.selections.set("p", "backup", "Node-A").unwrap();
        let client = client(server.port);
        let restored = services
            .restore_selections(&client, Some("p".to_string()))
            .await
            .unwrap();
        assert_eq!(restored, 2);
        let mut applied = applied.lock().unwrap();
        applied.sort();
        assert_eq!(*applied, ["/proxies/%E9%A6%99%E6%B8%AF", "/proxies/auto"]);
    }
}
