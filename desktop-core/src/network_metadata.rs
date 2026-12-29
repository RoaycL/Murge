//! Network (egress) metadata model + service — Rust port of
//! `src/shared/network-metadata.ts` + `src/main/services/network-metadata-
//! service.ts` (Phase 3C/3D "network-metadata" slice).
//!
//! Read-only: resolve the exit used by the running kernel for the chosen
//! provider. HTTP and HTTPS both go through the local proxy. A small bounded
//! in-memory cache keyed by provider id prevents duplicate round-trips;
//! NOTHING is ever persisted to disk. Every outcome flows through an explicit
//! state (`idle`/`fetching`/`ready`/`error`) so a kernel or provider failure
//! is surfaced instead of silently blanked.

use std::collections::HashMap;
use std::sync::Arc;
use std::time::Duration;

use serde_json::{json, Map, Value};
use tokio::sync::Mutex;

const DEFAULT_CACHE_MAX_ENTRIES: usize = 4;
const DEFAULT_CACHE_TTL_MS: u64 = 30 * 60_000;
const DEFAULT_TIMEOUT_MS: u64 = 5000;
const MAX_RESPONSE_BYTES: usize = 64 * 1024;

const FETCH_FAILURE: &str = "查询失败，请重试";
const KERNEL_NOT_RUNNING: &str = "内核未运行，无法查询出口信息";
const PARSE_FAILURE: &str = "数据源返回了无法解析的响应";

// ---------------------------------------------------------------------------
// Provider registry (the function-free wire shape + the parse table)
// ---------------------------------------------------------------------------

/// The serializable description of one provider (no function fields).
#[derive(Debug, Clone, PartialEq)]
pub struct NetworkMetadataProvider {
    pub id: &'static str,
    pub label: &'static str,
    pub description: &'static str,
    /// Fixed provider endpoint, never supplied by the renderer.
    pub endpoint: &'static str,
}

/// Internal provider definition: the parse maps a provider's JSON body into
/// the normalized fields; it is intentionally kept out of the serialized shape.
struct ProviderDef {
    provider: NetworkMetadataProvider,
    parse: fn(&Value) -> ParsedFields,
}

#[derive(Default)]
struct ParsedFields {
    ip: Option<String>,
    country: Option<String>,
    city: Option<String>,
    asn: Option<String>,
}

fn text(value: &Value) -> Option<String> {
    let raw = value.as_str()?;
    let trimmed = raw.trim();
    (!trimmed.is_empty()).then(|| trimmed.to_string())
}

fn record(value: &Value) -> Option<&Map<String, Value>> {
    value.as_object()
}

/// Normalize a provider-specific `as`/`asn` value into an `ASxxxx` prefix.
fn normalize_asn(value: &Value) -> Option<String> {
    let raw = match value {
        Value::Number(number) => Some(number.to_string()),
        other => text(other),
    }?;
    let token = raw.split_whitespace().next().unwrap_or_default();
    let upper = token.to_uppercase();
    if upper.len() > 2
        && upper.starts_with("AS")
        && upper[2..].bytes().all(|byte| byte.is_ascii_digit())
    {
        return Some(upper);
    }
    if !token.is_empty() && token.bytes().all(|byte| byte.is_ascii_digit()) {
        return Some(format!("AS{token}"));
    }
    None
}

fn parse_ipwhois(body: &Value) -> ParsedFields {
    let mut out = ParsedFields::default();
    let Some(obj) = record(body) else { return out };
    if obj.get("success") == Some(&Value::Bool(false)) {
        return ParsedFields::default();
    }
    let connection = record(obj.get("connection").unwrap_or(&Value::Null));
    out.ip = text(obj.get("ip").unwrap_or(&Value::Null));
    out.country = text(obj.get("country").unwrap_or(&Value::Null));
    out.city = text(obj.get("city").unwrap_or(&Value::Null));
    out.asn = connection.and_then(|connection| {
        normalize_asn(connection.get("asn").unwrap_or(&Value::Null))
            .or_else(|| normalize_asn(connection.get("isp").unwrap_or(&Value::Null)))
    });
    out
}

fn parse_ipapi(body: &Value) -> ParsedFields {
    let mut out = ParsedFields::default();
    let Some(obj) = record(body) else { return out };
    if obj.get("status").and_then(Value::as_str) != Some("success") {
        return ParsedFields::default();
    }
    out.ip = text(obj.get("query").unwrap_or(&Value::Null));
    out.country = text(obj.get("country").unwrap_or(&Value::Null));
    out.city = text(obj.get("city").unwrap_or(&Value::Null));
    out.asn = obj.get("as").and_then(normalize_asn);
    out
}

fn parse_ipinfo(body: &Value) -> ParsedFields {
    let mut out = ParsedFields::default();
    let Some(obj) = record(body) else { return out };
    out.ip = text(obj.get("ip").unwrap_or(&Value::Null));
    out.country = text(obj.get("country").unwrap_or(&Value::Null));
    out.city = text(obj.get("city").unwrap_or(&Value::Null));
    out.asn = obj
        .get("org")
        .and_then(normalize_asn)
        .or_else(|| obj.get("asn").and_then(normalize_asn));
    out
}

/// The shipped privacy-explicit providers, in display order.
static PROVIDER_DEFS: [ProviderDef; 3] = [
    ProviderDef {
        provider: NetworkMetadataProvider {
            id: "ipwhois",
            label: "ipwho.is",
            description: "通过内核查询出口 IP、国家、城市和 ASN（HTTPS）",
            endpoint: "https://ipwho.is/",
        },
        parse: parse_ipwhois,
    },
    ProviderDef {
        provider: NetworkMetadataProvider {
            id: "ipapi",
            label: "ip-api.com",
            description: "通过内核查询出口 IP、国家、城市和 ASN（HTTP 明文）",
            endpoint: "http://ip-api.com/json/",
        },
        parse: parse_ipapi,
    },
    ProviderDef {
        provider: NetworkMetadataProvider {
            id: "ipinfo",
            label: "ipinfo.io",
            description: "通过内核查询出口 IP、国家、城市和 ASN（HTTPS）",
            endpoint: "https://ipinfo.io/json",
        },
        parse: parse_ipinfo,
    },
];

/// The default provider id.
pub const DEFAULT_PROVIDER: &str = "ipwhois";

/// The function-free provider list, ready to cross IPC or be rendered.
pub fn provider_list() -> Vec<Value> {
    PROVIDER_DEFS
        .iter()
        .map(|def| {
            json!({
                "id": def.provider.id,
                "label": def.provider.label,
                "description": def.provider.description,
                "endpoint": def.provider.endpoint,
                "kind": "ip-geo",
            })
        })
        .collect()
}

/// Validate a provider id against the shipped provider set — the TS
/// `parseNetworkMetadataProviderId` schema copy, byte-verbatim.
pub fn parse_provider_id(input: &Value) -> Result<String, crate::error::IpcError> {
    let Some(id) = input.as_str() else {
        return Err(crate::error::IpcError::invalid_argument(
            "invalid network metadata provider: ipwhois, ipapi, ipinfo",
        ));
    };
    if get_provider(id).is_none() {
        return Err(crate::error::IpcError::invalid_argument(
            "invalid network metadata provider: ipwhois, ipapi, ipinfo",
        ));
    }
    Ok(id.to_string())
}

/// The drawer may already have the header reading for this route. Only
/// contact the requested providers, never fall back to all on invalid input.
pub fn parse_provider_ids(input: &Value) -> Result<Vec<String>, crate::error::IpcError> {
    let ids = input
        .as_array()
        .filter(|ids| !ids.is_empty() && ids.len() <= PROVIDER_DEFS.len())
        .ok_or_else(|| {
            crate::error::IpcError::invalid_argument(
                "expected a nonempty list of network metadata providers",
            )
        })?;
    ids.iter().map(parse_provider_id).collect()
}

/// Resolve a provider by id, or null when unknown.
pub fn get_provider(id: &str) -> Option<&'static NetworkMetadataProvider> {
    PROVIDER_DEFS
        .iter()
        .map(|def| &def.provider)
        .find(|provider| provider.id == id)
}

/// The human-facing label for a provider id, falling back to the raw id.
/// (The resolve-all rows already carry `label`; this port exists for
/// shared-model parity with the renderer helper.)
#[allow(dead_code)]
pub fn provider_display_name(provider_id: &str) -> String {
    get_provider(provider_id)
        .map(|provider| provider.label.to_string())
        .unwrap_or_else(|| provider_id.to_string())
}

/// Parse a provider JSON body into a normalized record, or null when the body
/// is unusable (an error payload or an unexpected shape). Every field is
/// defensively optional so a provider change can never crash the app.
pub fn parse_metadata_json(body: &Value, provider_id: &str, now: u64) -> Option<Value> {
    let def = PROVIDER_DEFS
        .iter()
        .find(|def| def.provider.id == provider_id)?;
    let parsed = (def.parse)(body);
    let ip = parsed.ip?.parse::<std::net::IpAddr>().ok()?;
    Some(json!({
        "ip": ip,
        "provider": provider_id,
        "country": parsed.country,
        "city": parsed.city,
        "asn": parsed.asn,
        "fetchedAt": now,
    }))
}

/// Mask the last octet of an IPv4 address for a privacy-forward default
/// display. (Renderer-side TS helper; ported for parity, not called from Rust.)
#[allow(dead_code)]
pub fn mask_ip(ip: &str) -> String {
    if let Some(parts) = ip.strip_suffix(char::is_numeric) {
        let _ = parts;
    }
    let segments: Vec<&str> = ip.split('.').collect();
    if segments.len() == 4
        && segments.iter().all(|segment| {
            !segment.is_empty()
                && segment.len() <= 3
                && segment.bytes().all(|byte| byte.is_ascii_digit())
        })
    {
        return format!("{}.{}.{}.•••", segments[0], segments[1], segments[2]);
    }
    // IPv6 or unexpected: mask the trailing hextet.
    let parts: Vec<&str> = ip.split(':').collect();
    if parts.len() > 1 {
        let mut kept: Vec<String> = parts[..parts.len() - 1]
            .iter()
            .map(|segment| segment.to_string())
            .collect();
        kept.push("•••".to_string());
        return kept.join(":");
    }
    ip.to_string()
}

/// A compact display line. (The renderer keeps the TS helper; this port
/// exists for shared-model parity and is not called from Rust.)
#[allow(dead_code)]
pub fn display_text(metadata: &Value) -> String {
    let mut parts: Vec<String> = vec![metadata["ip"].as_str().unwrap_or_default().to_string()];
    let geo: Vec<String> = ["country", "city"]
        .iter()
        .filter_map(|key| metadata[*key].as_str())
        .filter(|value| !value.is_empty())
        .map(str::to_string)
        .collect();
    if !geo.is_empty() {
        parts.push(geo.join(" · "));
    }
    if let Some(asn) = metadata["asn"].as_str() {
        if !asn.is_empty() {
            parts.push(asn.to_string());
        }
    }
    parts.retain(|part| !part.is_empty());
    parts.join(" · ")
}

/// A privacy-safe single line for the clipboard (no hostnames or user data).
/// (Renderer-side TS helper; ported for parity, not called from Rust.)
#[allow(dead_code)]
pub fn copy_text(metadata: &Value) -> String {
    let ip = metadata["ip"].as_str().unwrap_or_default();
    let country = metadata["country"].as_str().unwrap_or_default();
    let city = metadata["city"].as_str().unwrap_or_default();
    let asn = metadata["asn"].as_str().unwrap_or_default();
    let mut line = ip.to_string();
    if !country.is_empty() {
        line.push_str(&format!(" ({country}"));
        if !city.is_empty() {
            line.push_str(&format!(", {city}"));
        }
        line.push(')');
    }
    if !asn.is_empty() {
        line.push_str(&format!(" {asn}"));
    }
    line
}

// ---------------------------------------------------------------------------
// Live HTTP proxy listener and bounded metadata fetch
// ---------------------------------------------------------------------------

fn proxy_port(config: &Value) -> Option<u16> {
    ["mixed-port", "port"].into_iter().find_map(|key| {
        u16::try_from(config[key].as_u64()?)
            .ok()
            .filter(|port| *port != 0)
    })
}

/// Fail closed. Only the kernel decides how the provider is reached. Do not
/// follow a redirect to another provider or fall back to a direct request.
async fn fetch_metadata_json_via_proxy(
    endpoint: &str,
    port: u16,
    timeout_ms: u64,
) -> Option<Value> {
    if port == 0 || timeout_ms == 0 {
        return None;
    }
    let client = crate::outbound::proxied_builder(&format!("http://127.0.0.1:{port}"))?
        .redirect(reqwest::redirect::Policy::none())
        .timeout(Duration::from_millis(timeout_ms))
        .build()
        .ok()?;
    let mut response = client
        .get(endpoint)
        .header(reqwest::header::ACCEPT, "application/json")
        .send()
        .await
        .ok()?;
    if !response.status().is_success()
        || response
            .content_length()
            .is_some_and(|len| len > MAX_RESPONSE_BYTES as u64)
    {
        return None;
    }
    // Limit decoded bytes as well: chunked replies have no Content-Length.
    let mut body = Vec::new();
    while let Some(chunk) = response.chunk().await.ok()? {
        if chunk.len() > MAX_RESPONSE_BYTES - body.len() {
            return None;
        }
        body.extend_from_slice(&chunk);
    }
    serde_json::from_slice(&body).ok()
}

// ---------------------------------------------------------------------------
// Service (state machine + bounded cache + single-flight)
// ---------------------------------------------------------------------------

type ResolveProxyPort =
    Box<dyn Fn() -> futures_util::future::BoxFuture<'static, Option<u16>> + Send + Sync>;
type FetchViaProxy = Arc<
    dyn Fn(String, u16, u64) -> futures_util::future::BoxFuture<'static, Option<Value>>
        + Send
        + Sync,
>;

/// Keep source, phase and cache under one short lock. Each selection gets
/// its own queue so a slow request cannot hold up or overwrite a new choice
/// (including switching away and back to the same provider).
struct NetworkState {
    provider: &'static NetworkMetadataProvider,
    phase: &'static str,
    error: Option<&'static str>,
    queue: Arc<Mutex<()>>,
    cache: HashMap<&'static str, Value>,
}

pub struct NetworkMetadataService {
    state: Mutex<NetworkState>,
    fetch_json_via_proxy: FetchViaProxy,
    resolve_proxy_port: ResolveProxyPort,
    now: fn() -> u64,
    cache_max_entries: usize,
    cache_ttl_ms: u64,
    timeout_ms: u64,
}

impl NetworkMetadataService {
    /// Read the running kernel's live proxy listener rather than a saved
    /// setting which may not have been applied yet.
    pub fn for_app(app: crate::desktop::AppHandle) -> Self {
        Self::build(
            Box::new(move || {
                let app = app.clone();
                Box::pin(async move {
                    let kernel = app.state::<std::sync::Arc<crate::kernel::KernelServices>>();
                    if kernel.get_status_value()["phase"].as_str() != Some("running") {
                        return None;
                    }
                    let models = app.state::<std::sync::Arc<crate::enhancements::ModelStores>>();
                    let core = crate::enhancements::coerce_core_settings(&models.core.get());
                    let client = match crate::mihomo::MihomoClient::new(
                        core["controllerPort"].as_i64().unwrap_or(9090),
                        core["controllerSecret"].as_str().unwrap_or_default(),
                    ) {
                        Ok(client) => client,
                        Err(_) => return None,
                    };
                    let Ok(config) = client.get_config().await else {
                        return None;
                    };
                    proxy_port(&config)
                })
            }),
            Arc::new(|endpoint: String, port: u16, timeout: u64| {
                Box::pin(
                    async move { fetch_metadata_json_via_proxy(&endpoint, port, timeout).await },
                ) as futures_util::future::BoxFuture<'static, Option<Value>>
            }),
        )
    }

    /// Unmanaged constructor: no kernel composition (fixture/test default);
    /// resolve fails closed with the kernel-not-running copy.
    #[cfg_attr(not(test), allow(dead_code))]
    pub fn new() -> Self {
        Self::build(
            Box::new(|| Box::pin(async { None })),
            Arc::new(|endpoint: String, port: u16, timeout: u64| {
                Box::pin(
                    async move { fetch_metadata_json_via_proxy(&endpoint, port, timeout).await },
                ) as futures_util::future::BoxFuture<'static, Option<Value>>
            }),
        )
    }

    /// Test constructor: inject the proxy-port resolver.
    #[cfg_attr(not(test), allow(dead_code))]
    pub fn with_port_resolver(
        resolve_proxy_port: impl Fn() -> futures_util::future::BoxFuture<'static, Option<u16>>
            + Send
            + Sync
            + 'static,
    ) -> Self {
        Self::build(
            Box::new(resolve_proxy_port),
            Arc::new(|endpoint: String, port: u16, timeout: u64| {
                Box::pin(
                    async move { fetch_metadata_json_via_proxy(&endpoint, port, timeout).await },
                ) as futures_util::future::BoxFuture<'static, Option<Value>>
            }),
        )
    }

    fn build(resolve_proxy_port: ResolveProxyPort, fetch_json_via_proxy: FetchViaProxy) -> Self {
        NetworkMetadataService {
            state: Mutex::new(NetworkState {
                provider: get_provider(DEFAULT_PROVIDER).expect("default metadata provider"),
                phase: "idle",
                error: None,
                queue: Arc::default(),
                cache: HashMap::new(),
            }),
            fetch_json_via_proxy,
            resolve_proxy_port,
            now: || {
                std::time::SystemTime::now()
                    .duration_since(std::time::UNIX_EPOCH)
                    .map(|d| d.as_millis() as u64)
                    .unwrap_or(0)
            },
            cache_max_entries: DEFAULT_CACHE_MAX_ENTRIES,
            cache_ttl_ms: DEFAULT_CACHE_TTL_MS,
            timeout_ms: DEFAULT_TIMEOUT_MS,
        }
    }

    pub async fn get_providers(&self) -> Value {
        Value::Array(provider_list())
    }

    pub async fn get_state(&self) -> Value {
        let state = self.state.lock().await;
        let cached = self.fresh_cache(&state, state.provider.id);
        let phase = if state.phase == "ready" && cached.is_none() {
            "idle"
        } else {
            state.phase
        };
        snapshot(state.provider.id, phase, cached, state.error)
    }

    pub async fn select_provider(&self, id: &str) -> Result<Value, crate::error::IpcError> {
        let provider = get_provider(id).ok_or_else(|| {
            crate::error::IpcError::internal(format!("unknown network metadata provider: {id}"))
        })?;
        let mut state = self.state.lock().await;
        let cached = self.fresh_cache(&state, id);
        state.provider = provider;
        state.queue = Arc::default();
        state.phase = if cached.is_some() { "ready" } else { "idle" };
        state.error = None;
        Ok(snapshot(id, state.phase, cached, None))
    }

    pub async fn resolve(&self, force: bool) -> Value {
        let (provider, queue) = {
            let state = self.state.lock().await;
            (state.provider, state.queue.clone())
        };
        let _held = queue.lock().await;
        self.resolve_provider(provider, force, &queue).await
    }

    /// Concurrent requests in display order. The rows are independent, but
    /// only the selected provider can update the header's phase and error.
    pub async fn resolve_all(&self, force: bool, ids: Option<&[String]>) -> Value {
        let queue = self.state.lock().await.queue.clone();
        let _held = queue.lock().await;
        let queue = &queue;
        let selected = PROVIDER_DEFS
            .iter()
            .filter(|def| ids.is_none_or(|ids| ids.iter().any(|id| id == def.provider.id)));
        let requests = selected.map(|def| async move {
            let provider = &def.provider;
            let state = self.resolve_provider(provider, force, queue).await;
            json!({ "providerId": provider.id, "label": provider.label, "state": state })
        });
        let results = futures_util::future::join_all(requests).await;
        json!({ "results": results, "fetchedAt": (self.now)() })
    }

    async fn resolve_provider(
        &self,
        provider: &'static NetworkMetadataProvider,
        force: bool,
        queue: &Arc<Mutex<()>>,
    ) -> Value {
        let id = provider.id;
        {
            let mut state = self.state.lock().await;
            if !Arc::ptr_eq(queue, &state.queue) {
                return snapshot(id, "idle", None, None);
            }
            if !force {
                if let Some(cached) = self.fresh_cache(&state, id) {
                    return snapshot(id, "ready", Some(cached), None);
                }
            }
            if state.provider.id == id {
                state.phase = "fetching";
                state.error = None;
            }
        }
        let result = self.fetch(provider).await;
        let mut state = self.state.lock().await;
        if !Arc::ptr_eq(queue, &state.queue) {
            return snapshot(id, "idle", None, None);
        }
        let (phase, metadata, error) = match result {
            Ok(metadata) => {
                state.cache.insert(id, metadata.clone());
                if state.cache.len() > self.cache_max_entries {
                    if let Some(&oldest) = state
                        .cache
                        .iter()
                        .min_by_key(|(_, row)| row["fetchedAt"].as_u64().unwrap_or(0))
                        .map(|(id, _)| id)
                    {
                        state.cache.remove(oldest);
                    }
                }
                ("ready", Some(metadata), None)
            }
            Err(message) => {
                state.cache.remove(id);
                ("error", None, Some(message))
            }
        };
        if state.provider.id == id {
            state.phase = phase;
            state.error = error;
        }
        snapshot(id, phase, metadata, error)
    }

    async fn fetch(&self, provider: &NetworkMetadataProvider) -> Result<Value, &'static str> {
        let port = (self.resolve_proxy_port)()
            .await
            .ok_or(KERNEL_NOT_RUNNING)?;
        let body =
            (self.fetch_json_via_proxy)(provider.endpoint.to_string(), port, self.timeout_ms)
                .await
                .ok_or(FETCH_FAILURE)?;
        parse_metadata_json(&body, provider.id, (self.now)()).ok_or(PARSE_FAILURE)
    }

    fn fresh_cache(&self, state: &NetworkState, id: &str) -> Option<Value> {
        let cached = state.cache.get(id)?;
        ((self.now)().checked_sub(cached["fetchedAt"].as_u64()?)? <= self.cache_ttl_ms)
            .then(|| cached.clone())
    }
}

fn snapshot(id: &str, phase: &str, metadata: Option<Value>, error: Option<&str>) -> Value {
    json!({ "provider": id, "phase": phase, "metadata": metadata, "error": error })
}

#[cfg(test)]
mod tests {
    use super::*;

    const NOW: u64 = 1_700_000_000_000;

    #[test]
    fn provider_registry_lists_the_shipped_sources_function_free() {
        let providers = provider_list();
        let ids: Vec<&str> = providers.iter().filter_map(|p| p["id"].as_str()).collect();
        assert_eq!(ids, vec!["ipwhois", "ipapi", "ipinfo"]);
        for provider in &providers {
            assert_eq!(provider["kind"], "ip-geo");
            let scheme = if provider["id"] == "ipapi" {
                "http://"
            } else {
                "https://"
            };
            assert!(provider["endpoint"].as_str().unwrap().starts_with(scheme));
            let mut keys: Vec<&str> = provider
                .as_object()
                .unwrap()
                .keys()
                .map(String::as_str)
                .collect();
            keys.sort_unstable();
            assert_eq!(keys, vec!["description", "endpoint", "id", "kind", "label"]);
        }
        assert!(get_provider("ipapi").is_some());
        assert!(get_provider("nope").is_none());
        assert!(get_provider(DEFAULT_PROVIDER).is_some());
        assert_eq!(provider_display_name("ipwhois"), "ipwho.is");
        assert_eq!(provider_display_name("mystery"), "mystery");
    }

    #[test]
    fn parses_the_three_provider_bodies_like_the_ts_model() {
        let ipwhois = parse_metadata_json(
            &json!({ "ip": "203.0.113.5", "success": true, "country": "United States", "city": "New York", "connection": { "asn": 7922, "isp": "Comcast Cable" } }),
            "ipwhois",
            NOW,
        )
        .unwrap();
        assert_eq!(ipwhois["asn"], "AS7922");
        assert_eq!(ipwhois["country"], "United States");
        assert_eq!(ipwhois["fetchedAt"], NOW);
        let ipapi = parse_metadata_json(
            &json!({ "status": "success", "query": "198.51.100.9", "country": "Japan", "city": "Tokyo", "as": "AS4134 China Telecom Backbone" }),
            "ipapi",
            NOW,
        )
        .unwrap();
        assert_eq!(ipapi["asn"], "AS4134");
        assert_eq!(ipapi["ip"], "198.51.100.9");
        let ipinfo = parse_metadata_json(
            &json!({ "ip": "192.0.2.44", "country": "DE", "city": "Frankfurt", "org": "AS24940 Hetzner Online GmbH" }),
            "ipinfo",
            NOW,
        )
        .unwrap();
        assert_eq!(ipinfo["asn"], "AS24940");
        // Error or unusable bodies.
        assert!(parse_metadata_json(
            &json!({ "success": false, "message": "rate limited" }),
            "ipwhois",
            NOW
        )
        .is_none());
        assert!(parse_metadata_json(
            &json!({ "status": "fail", "message": "reserved range" }),
            "ipapi",
            NOW
        )
        .is_none());
        assert!(
            parse_metadata_json(&Value::String("not-an-object".into()), "ipinfo", NOW).is_none()
        );
        // Requires a resolvable IP.
        assert!(
            parse_metadata_json(&json!({ "success": true, "country": "US" }), "ipwhois", NOW)
                .is_none()
        );
        // Unknown provider.
        assert!(parse_metadata_json(&json!({ "ip": "1.2.3.4" }), "nope", NOW).is_none());
    }

    #[test]
    fn display_copy_and_masking_match_the_ts_outputs() {
        let metadata = parse_metadata_json(
            &json!({ "ip": "203.0.113.5", "success": true, "country": "United States", "city": "New York", "connection": { "asn": 7922 } }),
            "ipwhois",
            NOW,
        )
        .unwrap();
        assert_eq!(
            display_text(&metadata),
            "203.0.113.5 · United States · New York · AS7922"
        );
        assert_eq!(
            copy_text(&metadata),
            "203.0.113.5 (United States, New York) AS7922"
        );
        assert_eq!(mask_ip("203.0.113.5"), "203.0.113.•••");
        let masked = mask_ip("2001:db8::1");
        assert!(masked.ends_with("•••"), "{masked}");
        assert!(masked.starts_with("2001:db8::"), "{masked}");
        assert_eq!(mask_ip("unknown"), "unknown");
    }

    #[tokio::test]
    async fn state_machine_degrades_without_a_kernel() {
        fn always_none(
        ) -> impl Fn() -> futures_util::future::BoxFuture<'static, Option<u16>> + Send + Sync
        {
            || Box::pin(async { None })
        }
        let service = NetworkMetadataService::with_port_resolver(always_none());
        // Starts idle with the default provider.
        let state = service.get_state().await;
        assert_eq!(state["phase"], "idle");
        assert_eq!(state["provider"], "ipwhois");
        // Resolve without a kernel: the kernel-not-running copy.
        let state = service.resolve(false).await;
        assert_eq!(state["phase"], "error");
        assert_eq!(state["error"], KERNEL_NOT_RUNNING);
    }

    #[tokio::test]
    async fn drawer_requests_only_missing_sources_and_keeps_failures_independent() {
        let service = NetworkMetadataService::build(
            Box::new(|| Box::pin(async { Some(7890) })),
            Arc::new(|endpoint, _, _| {
                Box::pin(async move {
                    match endpoint.as_str() {
                        "http://ip-api.com/json/" => Some(json!({
                            "status":"success", "query":"198.51.100.7", "as":"AS64500 Example"
                        })),
                        "https://ipinfo.io/json" => None,
                        _ => panic!("drawer unexpectedly repeated the header lookup"),
                    }
                })
            }),
        );
        for bad in [json!([]), json!("ipinfo"), json!(["ipinfo", "unknown"])] {
            assert!(parse_provider_ids(&bad).is_err());
        }
        let ids = parse_provider_ids(&json!(["ipinfo", "ipapi", "ipapi"])).unwrap();
        let snapshot = service.resolve_all(true, Some(&ids)).await;
        let rows = snapshot["results"].as_array().unwrap();
        assert_eq!(rows.len(), 2);
        assert_eq!(rows[0]["providerId"], "ipapi");
        assert_eq!(rows[0]["state"]["metadata"]["asn"], "AS64500");
        assert_eq!(rows[1]["providerId"], "ipinfo");
        assert_eq!(rows[1]["state"]["phase"], "error");
        assert_eq!(service.get_state().await["phase"], "idle");
    }

    #[tokio::test]
    async fn cache_ttl_force_and_eviction_follow_the_ts_service() {
        let fetched = std::sync::atomic::AtomicUsize::new(0);
        let fetch_count = std::sync::Arc::new(fetched);
        let counter = fetch_count.clone();
        // A fake transport serving ipwhois-shaped JSON through the injected
        // fetch hook.
        let mut service = NetworkMetadataService::build(
            Box::new(|| Box::pin(async { Some(7890) })),
            Arc::new(move |_endpoint: String, _port: u16, _timeout: u64| {
                counter.fetch_add(1, std::sync::atomic::Ordering::SeqCst);
                Box::pin(async {
                    Some(
                        json!({ "ip": "203.0.113.5", "success": true, "country": "United States" }),
                    )
                }) as futures_util::future::BoxFuture<'static, Option<Value>>
            }),
        );
        service.now = || 0;
        service.cache_max_entries = 2;
        let state = service.resolve(false).await;
        assert_eq!(state["phase"], "ready", "{}", state);
        assert_eq!(state["metadata"]["ip"], "203.0.113.5");
        assert_eq!(fetch_count.load(std::sync::atomic::Ordering::SeqCst), 1);
        // Fresh cache serves without a second fetch.
        let state = service.resolve(false).await;
        assert_eq!(state["phase"], "ready");
        assert_eq!(fetch_count.load(std::sync::atomic::Ordering::SeqCst), 1);
        // Force bypasses the cache.
        let _ = service.resolve(true).await;
        assert_eq!(fetch_count.load(std::sync::atomic::Ordering::SeqCst), 2);
        // Whole-set resolve isolates rows (all three providers resolve).
        let snapshot = service.resolve_all(false, None).await;
        let results = snapshot["results"].as_array().unwrap();
        assert_eq!(results.len(), 3);
        for result in results {
            assert!(result["state"].is_object(), "{}", result);
        }
        // Unknown select throws.
        assert!(service.select_provider("nope").await.is_err());
        // Switching providers resets to idle (no cache for the new one).
        let state = service.select_provider("ipapi").await.unwrap();
        assert_eq!(state["phase"], "idle", "{}", state);
    }

    #[test]
    fn listener_and_ip_validation_reject_invalid_values() {
        assert_eq!(
            proxy_port(&json!({"mixed-port": 7890, "port": 8080})),
            Some(7890)
        );
        assert_eq!(
            proxy_port(&json!({"mixed-port": 0, "port": 8080})),
            Some(8080)
        );
        assert_eq!(proxy_port(&json!({"mixed-port": 65537, "port": -1})), None);
        assert_eq!(proxy_port(&json!({"port": 0})), None);
        for ip in ["not an address", "1.2.3.999", "2001:db8::zz", "1.2.3.4:80"] {
            assert!(parse_metadata_json(&json!({"ip": ip}), "ipwhois", NOW).is_none());
        }
        let v6 = parse_metadata_json(&json!({"ip":"2001:db8::1"}), "ipwhois", NOW).unwrap();
        assert_eq!(v6["ip"], "2001:db8::1");
    }

    // Both the simulated proxy and every target are local. Keeping the socket
    // open ensures the client must respect HTTP framing and its body timeout.
    async fn proxy_reply(endpoint: &str, reply: &str, timeout_ms: u64) -> (String, Option<Value>) {
        use tokio::io::{AsyncReadExt, AsyncWriteExt};
        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let port = listener.local_addr().unwrap().port();
        let serve = async {
            let (mut stream, _) = listener.accept().await.unwrap();
            let mut header = Vec::new();
            while !header.ends_with(b"\r\n\r\n") {
                assert!(header.len() < 4096);
                header.push(stream.read_u8().await.unwrap());
            }
            let _ = stream.write_all(reply.as_bytes()).await;
            (stream, String::from_utf8(header).unwrap())
        };
        let request = fetch_metadata_json_via_proxy(endpoint, port, timeout_ms);
        let (server, body) =
            tokio::join!(tokio::time::timeout(Duration::from_secs(3), serve), request);
        let (_stream, header) = server.expect("the explicit proxy must receive the request");
        if reply.starts_with("HTTP/1.1 302") {
            assert!(
                tokio::time::timeout(Duration::from_millis(30), listener.accept())
                    .await
                    .is_err()
            );
        }
        (header, body)
    }

    const TARGET: &str = "http://127.0.0.1:1/test";

    #[tokio::test]
    async fn proxy_fetch_decodes_chunks_and_tunnels_https_without_direct_fallback() {
        let json = r#"{"ip":"2001:db8::1"}"#;
        let reply = format!(
            "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n{:x}\r\n{json}\r\n0\r\n\r\n",
            json.len(),
        );
        let (header, body) = proxy_reply(TARGET, &reply, 2000).await;
        assert!(header.starts_with("GET http://127.0.0.1:1/test HTTP/1.1"));
        assert_eq!(body.unwrap()["ip"], "2001:db8::1");
        let (connect, body) = proxy_reply(
            "https://127.0.0.1:1/",
            "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\n\r\n",
            2000,
        )
        .await;
        assert!(connect.starts_with("CONNECT 127.0.0.1:1 HTTP/1.1"));
        assert!(body.is_none());
    }

    #[tokio::test]
    async fn proxy_fetch_rejects_errors_redirects_oversize_and_stalled_bodies() {
        for status in ["503 Unavailable", "302 Found"] {
            let reply = format!(
                "HTTP/1.1 {status}\r\nLocation: {TARGET}/other\r\nConnection: close\r\nContent-Length: 2\r\n\r\n{{}}"
            );
            assert!(proxy_reply(TARGET, &reply, 2000).await.1.is_none());
        }
        let json = format!("{{}}{}", " ".repeat(MAX_RESPONSE_BYTES));
        let reply = format!(
            "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n{:x}\r\n{json}\r\n0\r\n\r\n",
            json.len(),
        );
        assert!(proxy_reply(TARGET, &reply, 2000).await.1.is_none());
        let stalled = "HTTP/1.1 200 OK\r\nContent-Length: 3\r\n\r\n{}";
        assert!(proxy_reply(TARGET, stalled, 500).await.1.is_none());
    }

    #[tokio::test]
    async fn switching_away_and_back_discards_the_old_request_and_cache_write() {
        use std::sync::atomic::{AtomicUsize, Ordering};
        use tokio::sync::Notify;
        let started = Arc::new(Notify::new());
        let resume = Arc::new(Notify::new());
        let service = NetworkMetadataService::build(
            Box::new(|| Box::pin(async { Some(7890) })),
            Arc::new({
                let calls = AtomicUsize::new(0);
                let started = started.clone();
                let resume = resume.clone();
                move |_, _, _| {
                    let n = calls.fetch_add(1, Ordering::SeqCst);
                    let started = started.clone();
                    let resume = resume.clone();
                    Box::pin(async move {
                        if n == 0 {
                            started.notify_one();
                            resume.notified().await;
                            Some(json!({"ip":"203.0.113.1"}))
                        } else if n == 1 {
                            Some(json!({"ip":"203.0.113.2"}))
                        } else {
                            None
                        }
                    })
                }
            }),
        );
        let switch = async {
            started.notified().await;
            assert_eq!(service.get_state().await["phase"], "fetching");
            assert_eq!(
                service.select_provider("ipinfo").await.unwrap()["phase"],
                "idle"
            );
            service.select_provider("ipwhois").await.unwrap();
            assert_eq!(service.resolve(true).await["metadata"]["ip"], "203.0.113.2");
            resume.notify_one();
        };
        let (old, ()) = tokio::join!(service.resolve(true), switch);
        assert!(old["metadata"].is_null());
        assert_eq!(service.get_state().await["metadata"]["ip"], "203.0.113.2");
        let failure = service.resolve(true).await;
        assert_eq!(failure["error"], FETCH_FAILURE);
        assert!(service.get_state().await["metadata"].is_null());
    }
}
