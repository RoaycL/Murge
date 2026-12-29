//! Hourly traffic is computed from the controller's cumulative counters. Rate
//! samples describe the current second, never the whole gap after a disconnect.
//! Persist only aggregates, never raw connections or destination addresses.

use std::collections::{BTreeMap, HashMap};
use std::fs;
use std::path::PathBuf;
use std::sync::Mutex;

use serde_json::{json, Map, Value};

use crate::error::IpcError;

pub const USAGE_BUCKET_MS: i64 = 3_600_000;
/// 63 days of hourly buckets: enough for the 流量用量 card's 上月 view on any
/// day of the current month (the previous month starts at most 62 days ago).
pub const USAGE_MAX_BUCKETS: usize = 24 * 63;
/// Per-process rows stay at 30 days: each bucket can hold up to 64 names.
pub const PROCESS_USAGE_MAX_BUCKETS: usize = 24 * 30;
const PROFILE_LIMIT: usize = 8;
/// Bound each new breakdown independently per hour. Unknowns and any excess
/// keys stay in the observed total, never charged to an arbitrary entry.
const BREAKDOWN_LIMIT: usize = 16;

fn valid_profile(id: &str) -> bool {
    id.len() <= 64 && crate::profiles::sanitize_id(id).is_ok()
}

/// Per-window bucketing config: grid granularity and slot count.
fn window_config(window: &str) -> Option<(i64, i64)> {
    match window {
        "1h" => Some((USAGE_BUCKET_MS, 1)),
        "24h" => Some((USAGE_BUCKET_MS, 24)),
        "7d" => Some((24 * USAGE_BUCKET_MS, 7)),
        "30d" => Some((24 * USAGE_BUCKET_MS, 30)),
        _ => None,
    }
}

/// Align a timestamp down to the start of its bucket for the given grid.
pub fn usage_bucket_start(time: i64, bucket_ms: i64) -> i64 {
    time - time.rem_euclid(bucket_ms)
}

/// Align a timestamp down to the start of its hourly storage bucket.
fn usage_hour_start(time: i64) -> i64 {
    usage_bucket_start(time, USAGE_BUCKET_MS)
}

// Old rate-integrated files can have fractional bytes. Never round-trip
// integer counters through a float, even when reloading legacy histories.
fn stored_bytes(value: &Value) -> Option<u64> {
    value.as_u64().or_else(|| {
        let n = is_non_negative(value)?;
        (n < u64::MAX as f64).then(|| n.round() as u64)
    })
}

fn is_non_negative(value: &Value) -> Option<f64> {
    let number = value.as_f64()?;
    if number.is_finite() && number >= 0.0 {
        Some(number)
    } else {
        None
    }
}

/// Coerce one unknown value into a valid bucket, or None when unusable.
pub fn coerce_usage_bucket(input: &Value) -> Option<Value> {
    let record = input.as_object()?;
    let bucket_start = is_non_negative(record.get("bucketStart")?)?;
    let bytes = |key| stored_bytes(record.get(key)?);
    let mut bucket = Map::new();
    bucket.insert("bucketStart".into(), json!(bucket_start.floor() as i64));
    bucket.insert("up".into(), json!(bytes("up")?));
    bucket.insert("down".into(), json!(bytes("down")?));
    bucket.insert(
        "count".into(),
        json!(match record.get("count").and_then(is_non_negative) {
            Some(count) => count.floor() as i64,
            None => 0,
        }),
    );
    if record.get("countType").and_then(Value::as_str) == Some("connections") {
        bucket.insert("countType".into(), json!("connections"));
    }
    // Proxy/DIRECT split (bytes) measured from connection deltas; buckets
    // written before the split existed simply lack it.
    for key in ["proxy", "direct"] {
        if let Some(value) = bytes(key) {
            bucket.insert(key.into(), json!(value));
        }
    }
    // Only profile IDs and total bytes are durable. The difference from the
    // controller total covers legacy records, transitions and excess IDs.
    if let Some(profiles) = record.get("profiles").and_then(Value::as_object) {
        let mut remaining = bytes("up")?.saturating_add(bytes("down")?);
        let mut clean = Map::new();
        for (id, value) in profiles.iter().take(PROFILE_LIMIT) {
            if let Some(total) = value
                .as_u64()
                .filter(|n| *n > 0 && *n <= remaining && valid_profile(id))
            {
                clean.insert(id.clone(), json!(total));
                remaining -= total;
            }
        }
        if !clean.is_empty() {
            bucket.insert("profiles".into(), Value::Object(clean));
        }
    }
    Some(Value::Object(bucket))
}

/// Coerce a persisted array into a valid bounded, sorted bucket list.
/// Non-coercible entries are dropped; the result is trimmed to the newest
/// `max_buckets` entries so a runaway file can never grow memory.
pub fn coerce_usage_buckets(input: &Value, max_buckets: usize) -> Vec<Value> {
    let Some(entries) = input.as_array() else {
        return Vec::new();
    };
    let mut buckets: Vec<Value> = entries.iter().filter_map(coerce_usage_bucket).collect();
    buckets.sort_by_key(|bucket| bucket["bucketStart"].as_i64().unwrap_or(0));
    if buckets.len() > max_buckets {
        buckets.drain(..buckets.len() - max_buckets);
    }
    buckets
}

/// Aggregate stored hourly buckets into a window slice: exactly `span` slots
/// ending at the current slot, gaps filled with zero buckets.
pub fn aggregate_usage_window(
    buckets: &[Value],
    window: &str,
    now: i64,
    max_buckets: usize,
) -> Result<Value, IpcError> {
    let Some((grid_ms, span)) = window_config(window) else {
        return Err(IpcError::invalid_argument(format!(
            "usage window must be one of 1h, 24h, 7d, 30d (got {window:?})"
        )));
    };
    let aligned_now = usage_bucket_start(now, grid_ms);
    let window_start = aligned_now - (span - 1) * grid_ms;

    // Windows contain at most 30 evenly spaced slots. Index them directly.
    let mut grouped = vec![[0u64; 3]; span as usize];
    for bucket in buckets {
        let Some(time) = bucket["bucketStart"]
            .as_i64()
            .filter(|t| (window_start..=now).contains(t))
        else {
            continue;
        };
        let slot = &mut grouped[((time - window_start) / grid_ms) as usize];
        for (value, key) in slot.iter_mut().zip(["up", "down", "count"]) {
            *value = value.saturating_add(bucket[key].as_u64().unwrap_or_default());
        }
    }
    let mut totals = [0u64; 3];
    let mut out = Vec::with_capacity(grouped.len());
    for (i, slot) in grouped.into_iter().enumerate() {
        for (sum, value) in totals.iter_mut().zip(slot) {
            *sum = sum.saturating_add(value);
        }
        let [up, down, count] = slot;
        out.push(json!({ "bucketStart": window_start + i as i64 * grid_ms, "up": up, "down": down, "count": count }));
    }
    let [totals_up, totals_down, totals_count] = totals;
    Ok(json!({
        "window": window,
        "bucketMs": grid_ms,
        "bucketCount": out.len(),
        "maxBuckets": max_buckets,
        "retentionHours": (max_buckets as i64 * USAGE_BUCKET_MS) / 3_600_000,
        "totals": { "up": totals_up, "down": totals_down, "total": totals_up.saturating_add(totals_down), "count": totals_count },
        "buckets": out
    }))
}

/// Rank a window's buckets by the chosen metric into a 1-based ordered list.
/// Zero-value buckets are omitted; the result is capped at `limit` when given.
pub fn rank_usage_buckets(
    buckets: &[Value],
    ranking: &str,
    limit: Option<usize>,
) -> Result<Vec<Value>, IpcError> {
    if !matches!(ranking, "down" | "up" | "total" | "count") {
        return Err(IpcError::invalid_argument(format!(
            "usage ranking must be one of down, up, total, count (got {ranking:?})"
        )));
    }
    let mut qualifying: Vec<_> = buckets
        .iter()
        .filter_map(|bucket| {
            let bytes = |key: &str| bucket[key].as_u64().unwrap_or_default();
            let value = if ranking == "total" {
                bytes("up").saturating_add(bytes("down"))
            } else {
                bytes(ranking)
            };
            (value > 0).then_some((bucket, value))
        })
        .collect();
    qualifying.sort_unstable_by_key(|(bucket, value)| {
        (std::cmp::Reverse(*value), bucket["bucketStart"].as_i64())
    });
    if let Some(limit) = limit.filter(|limit| *limit > 0) {
        qualifying.truncate(limit);
    }
    Ok(qualifying
        .iter()
        .enumerate()
        .map(|(index, (bucket, value))| {
            json!({
                "bucketStart": bucket["bucketStart"],
                "up": bucket["up"],
                "down": bucket["down"],
                "count": bucket["count"],
                "value": value,
                "rank": index + 1
            })
        })
        .collect())
}

/// Static capacity facts surfaced to the renderer.
pub fn usage_capacity(max_buckets: usize) -> Value {
    json!({
        "bucketMs": USAGE_BUCKET_MS,
        "maxBuckets": max_buckets,
        "retentionHours": (max_buckets as i64 * USAGE_BUCKET_MS) / 3_600_000
    })
}

// ---------------------------------------------------------------------------
// Store
// ---------------------------------------------------------------------------

pub const USAGE_HISTORY_FILE: &str = "usage-history.json";

/// File-backed bounded usage-history store. Writes are atomic; reads are
/// coalesced so a stale or hand-edited file is a safe empty database. `None`
/// paths give the in-memory dev/test store.
pub struct UsageHistoryStore {
    file_path: Option<PathBuf>,
    /// Per-instance memory store (dev/tests); independent like the TS
    /// InMemoryUsageHistoryStore.
    memory: Mutex<Vec<Value>>,
    queue: Mutex<()>,
}

impl UsageHistoryStore {
    /// Resolve the database file under `<app-data>/usage-history/`.
    pub fn for_app_data_base(app_data_base: Option<PathBuf>) -> Self {
        UsageHistoryStore {
            file_path: app_data_base
                .map(|base| base.join("usage-history").join(USAGE_HISTORY_FILE)),
            memory: Mutex::new(Vec::new()),
            queue: Mutex::new(()),
        }
    }

    /// In-memory store for the dev build and unit tests.
    #[cfg(test)]
    pub fn in_memory() -> Self {
        UsageHistoryStore {
            file_path: None,
            memory: Mutex::new(Vec::new()),
            queue: Mutex::new(()),
        }
    }

    fn memory_guard(&self) -> std::sync::MutexGuard<'_, Vec<Value>> {
        self.memory.lock().expect("usage memory store poisoned")
    }

    /// Read always returns a valid, sorted, bounded list. Before 0.8.5 `count`
    /// meant one traffic sample (saturating around 3600/hour); keep the byte
    /// history but reset that legacy counter once — newly persisted buckets
    /// carry the explicit `countType: "connections"` marker.
    pub fn read(&self) -> Vec<Value> {
        let _serial = self.queue.lock().expect("usage store queue poisoned");
        let Some(path) = self.file_path.as_ref() else {
            return self.memory_guard().clone();
        };
        self.prune_stale_temps(path);
        let Some(parsed) = read_history(path, USAGE_HISTORY_FILE) else {
            return Vec::new();
        };
        coerce_usage_buckets(&parsed, USAGE_MAX_BUCKETS)
            .into_iter()
            .map(|mut bucket| {
                if bucket.get("countType").and_then(Value::as_str) != Some("connections") {
                    bucket["count"] = json!(0);
                    bucket["countType"] = json!("connections");
                }
                bucket
            })
            .collect()
    }

    /// Atomic write: temp file in the same directory, then rename (with the
    /// Windows-friendly retry loop against EPERM/EACCES/EBUSY).
    pub fn write(&self, buckets: &[Value]) -> Result<(), IpcError> {
        let _serial = self.queue.lock().expect("usage store queue poisoned");
        let Some(path) = self.file_path.as_ref() else {
            *self.memory_guard() = buckets.to_vec();
            return Ok(());
        };
        write_history(path, USAGE_HISTORY_FILE, buckets)
    }

    /// Remove temp files left behind by an interrupted write.
    fn prune_stale_temps(&self, path: &std::path::Path) {
        let Some(directory) = path.parent() else {
            return;
        };
        let Ok(entries) = fs::read_dir(directory) else {
            return;
        };
        let prefix = format!(".{USAGE_HISTORY_FILE}.");
        for entry in entries.flatten() {
            let name = entry.file_name();
            let name = name.to_string_lossy();
            if name.starts_with(&prefix) && name.ends_with(".tmp") {
                let _ = fs::remove_file(entry.path());
            }
        }
    }
}

// ---------------------------------------------------------------------------
// Per-process usage (shared/process-usage.ts + services/process-usage-store.ts)
// ---------------------------------------------------------------------------

/// Names are local-only; never persist executable paths, hosts or connection IDs.
pub const PROCESS_USAGE_MAX_NAMES: usize = 64;
pub const PROCESS_USAGE_OTHER: &str = "其他进程";
pub const PROCESS_USAGE_UNKNOWN: &str = "未知进程";
pub const PROCESS_USAGE_FILE: &str = "process-usage.json";

#[derive(Clone, Debug, PartialEq, serde::Serialize)]
pub struct ProcessUsageRow {
    pub name: String,
    pub up: u64,
    pub down: u64,
}

#[derive(Clone, Debug, PartialEq, serde::Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ProcessUsageBucket {
    pub bucket_start: i64,
    pub rows: Vec<ProcessUsageRow>,
    #[serde(skip_serializing_if = "BTreeMap::is_empty")]
    policies: BTreeMap<String, u64>,
    #[serde(skip_serializing_if = "BTreeMap::is_empty")]
    devices: BTreeMap<String, u64>,
}

// Only the outermost policy is used, matching the activity dashboard. Never
// fall back to a rule payload, endpoint or provider URL for missing labels.
fn valid_policy(name: &str) -> bool {
    !name.is_empty()
        && name.len() <= 96
        && name.trim() == name
        && !name.contains(['/', '\\', ':', '@', '?', '#', '.', '。'])
        && !name.chars().any(char::is_control)
}

fn device_key(source: &str) -> Option<String> {
    use sha2::{Digest, Sha256};
    use std::net::IpAddr;
    let address = source.parse::<IpAddr>().ok()?.to_canonical();
    if address.is_unspecified() || address.is_multicast() {
        return None;
    }
    if address.is_loopback() {
        return Some("loopback".into());
    }
    // Match DevicesPage's history ID. This identifies a source address,
    // not a physical device. Never write an address to usage history.
    let hash = match address {
        IpAddr::V4(ip) => Sha256::digest(ip.octets()),
        IpAddr::V6(ip) => Sha256::digest(ip.octets()),
    };
    Some(format!("{hash:X}")[..16].to_owned())
}

fn coerce_breakdown(
    source: &Value,
    mut remaining: u64,
    valid: fn(&str) -> bool,
) -> BTreeMap<String, u64> {
    let mut clean = BTreeMap::new();
    if let Some(entries) = source.as_object() {
        for (name, value) in entries.iter().take(BREAKDOWN_LIMIT) {
            if let Some(bytes) = value
                .as_u64()
                .filter(|n| *n > 0 && *n <= remaining && valid(name))
            {
                clean.insert(name.clone(), bytes);
                remaining -= bytes;
            }
        }
    }
    clean
}

fn add_observation(map: &mut BTreeMap<String, u64>, name: &str, bytes: u64) {
    if let Some(total) = map.get_mut(name) {
        *total = total.saturating_add(bytes);
    } else if map.len() < BREAKDOWN_LIMIT {
        map.insert(name.to_owned(), bytes);
    }
}

/// The executable's base name, or the unknown label for anything that is not a
/// short, printable name.
pub fn process_usage_name(value: Option<&str>) -> String {
    let trimmed = value.unwrap_or_default().trim();
    let name = trimmed.rsplit(['\\', '/']).next().unwrap_or_default();
    if !name.is_empty() && name.chars().count() <= 128 && !name.chars().any(|c| (c as u32) < 0x20) {
        name.to_string()
    } else {
        PROCESS_USAGE_UNKNOWN.to_string()
    }
}

pub fn coerce_process_usage_buckets(input: &Value, max_buckets: usize) -> Vec<ProcessUsageBucket> {
    let Some(items) = input.as_array() else {
        return Vec::new();
    };
    let skip = items.len().saturating_sub(max_buckets);
    let mut unique: std::collections::BTreeMap<i64, ProcessUsageBucket> = Default::default();
    for item in &items[skip..] {
        let Some(bucket_start) = item.get("bucketStart").and_then(Value::as_i64) else {
            continue;
        };
        if !(0..=9_007_199_254_740_991).contains(&bucket_start) {
            continue;
        }
        let Some(rows_in) = item.get("rows").and_then(Value::as_array) else {
            continue;
        };
        let mut rows = Vec::new();
        for row in rows_in.iter().take(PROCESS_USAGE_MAX_NAMES) {
            let Some(name) = row.get("name").and_then(Value::as_str) else {
                continue;
            };
            if process_usage_name(Some(name)) != name {
                continue;
            }
            let (Some(up), Some(down)) = (stored_bytes(&row["up"]), stored_bytes(&row["down"]))
            else {
                continue;
            };
            rows.push(ProcessUsageRow {
                name: name.to_string(),
                up,
                down,
            });
        }
        let observed = rows.iter().fold(0u64, |total, row| {
            total.saturating_add(row.up).saturating_add(row.down)
        });
        let policies = coerce_breakdown(&item["policies"], observed, valid_policy);
        let devices = coerce_breakdown(&item["devices"], observed, |id| {
            id == "loopback"
                || (id.len() == 16
                    && id
                        .bytes()
                        .all(|c| c.is_ascii_hexdigit() && !c.is_ascii_lowercase()))
        });
        unique.insert(
            bucket_start,
            ProcessUsageBucket {
                bucket_start,
                rows,
                policies,
                devices,
            },
        );
    }
    unique.into_values().collect()
}

/// Aggregate per-process bytes over a window, largest total first.
pub fn process_usage_window(
    buckets: &[ProcessUsageBucket],
    window: &str,
    now: i64,
) -> Result<Value, IpcError> {
    let (bucket_ms, span) = window_config(window).ok_or_else(|| {
        IpcError::invalid_argument(format!(
            "usage window must be one of 1h, 24h, 7d, 30d (got {window:?})"
        ))
    })?;
    let start = usage_bucket_start(now, bucket_ms) - (span - 1) * bucket_ms;
    let mut totals: HashMap<&str, (u64, u64)> = HashMap::new();
    let mut observed = 0u64;
    for bucket in buckets {
        if bucket.bucket_start < start || bucket.bucket_start > now {
            continue;
        }
        for row in &bucket.rows {
            // A checked total bounds every nonnegative per-process subtotal.
            observed = observed
                .checked_add(row.up)
                .and_then(|n| n.checked_add(row.down))
                .ok_or_else(|| {
                    IpcError::internal(format!(
                        "process usage exceeds u64 bytes in window {window}"
                    ))
                })?;
            let entry = totals.entry(&row.name).or_default();
            entry.0 += row.up;
            entry.1 += row.down;
        }
    }
    let mut entries: Vec<_> = totals.into_iter().collect();
    entries.sort_unstable_by_key(|&(name, (up, down))| (std::cmp::Reverse(up + down), name));
    Ok(json!({
        "window": window,
        "observedBytes": observed,
        "entries": entries.into_iter().map(|(name, (up, down))| json!({
            "name": name, "up": up, "down": down, "total": up + down
        })).collect::<Vec<_>>()
    }))
}

/// An independent bounded database next to `usage-history.json`; older
/// aggregate files stay compatible. `None` gives the in-memory store.
pub struct ProcessUsageStore {
    file_path: Option<PathBuf>,
    memory: Mutex<Vec<ProcessUsageBucket>>,
    queue: Mutex<()>,
}

impl ProcessUsageStore {
    pub fn for_app_data_base(app_data_base: Option<PathBuf>) -> Self {
        ProcessUsageStore {
            file_path: app_data_base
                .map(|base| base.join("usage-history").join(PROCESS_USAGE_FILE)),
            memory: Mutex::new(Vec::new()),
            queue: Mutex::new(()),
        }
    }

    #[allow(dead_code)] // dev/test seam
    pub fn in_memory() -> Self {
        ProcessUsageStore {
            file_path: None,
            memory: Mutex::new(Vec::new()),
            queue: Mutex::new(()),
        }
    }

    pub fn read(&self) -> Vec<ProcessUsageBucket> {
        let _serial = self.queue.lock().expect("process usage queue poisoned");
        let Some(path) = self.file_path.as_ref() else {
            return self
                .memory
                .lock()
                .expect("process usage memory poisoned")
                .clone();
        };
        read_history(path, PROCESS_USAGE_FILE)
            .map(|parsed| coerce_process_usage_buckets(&parsed, PROCESS_USAGE_MAX_BUCKETS))
            .unwrap_or_default()
    }

    pub fn write(&self, buckets: &[ProcessUsageBucket]) -> Result<(), IpcError> {
        let _serial = self.queue.lock().expect("process usage queue poisoned");
        let Some(path) = self.file_path.as_ref() else {
            *self.memory.lock().expect("process usage memory poisoned") = buckets.to_vec();
            return Ok(());
        };
        write_history(path, PROCESS_USAGE_FILE, buckets)
    }
}

fn read_history(path: &std::path::Path, name: &str) -> Option<Value> {
    let bytes = match fs::read(path) {
        Ok(bytes) => bytes,
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => return None,
        Err(error) => {
            crate::diag!("[usage-history] action=read file={name} error={error}");
            return None;
        }
    };
    match serde_json::from_slice(&bytes) {
        Ok(data @ Value::Array(_)) => Some(data),
        Ok(_) => {
            crate::diag!("[usage-history] action=decode file={name} error=expected_array");
            None
        }
        Err(error) => {
            crate::diag!("[usage-history] action=decode file={name} error={error}");
            None
        }
    }
}

fn write_history(
    path: &std::path::Path,
    name: &str,
    data: &(impl serde::Serialize + ?Sized),
) -> Result<(), IpcError> {
    let fail =
        |error: std::io::Error| IpcError::internal(format!("unable to persist {name}: {error}"));
    if let Some(parent) = path.parent() {
        fs::create_dir_all(parent).map_err(fail)?;
    }
    let mut body = serde_json::to_vec(data)
        .map_err(|e| IpcError::internal(format!("serialize {name}: {e}")))?;
    body.push(b'\n');
    let tmp = path.with_file_name(format!(".{name}.{}.tmp", uuid::Uuid::new_v4()));
    let mut delays = [50, 100, 200, 400].into_iter();
    loop {
        match fs::write(&tmp, &body).and_then(|()| fs::rename(&tmp, path)) {
            Ok(()) => return Ok(()),
            Err(e) => {
                if matches!(
                    e.kind(),
                    std::io::ErrorKind::PermissionDenied | std::io::ErrorKind::Other
                ) {
                    if let Some(delay) = delays.next() {
                        std::thread::sleep(std::time::Duration::from_millis(delay));
                        continue;
                    }
                }
                let _ = fs::remove_file(&tmp);
                return Err(fail(e));
            }
        }
    }
}

struct Counters {
    missing: bool,
    start: String,
    upload: u64,
    download: u64,
}

#[derive(Default)]
struct UsageState {
    buckets: Vec<Value>,
    traffic: Option<(i64, u64, u64)>,
    profile: Option<String>,
    crossed_profile: bool,
    pid: Option<u64>,
    last_persist_at: i64,
    process_buckets: Vec<ProcessUsageBucket>,
    active: HashMap<String, Counters>,
    last_snapshot_at: Option<i64>,
    observed_clock: i64,
    process_dirty: bool,
    last_process_persist_at: i64,
    loaded: bool,
}

/// One lock commits the baseline, count, process ranking and DIRECT split together.
pub struct UsageHistoryService {
    max_buckets: usize,
    store: UsageHistoryStore,
    process_store: ProcessUsageStore,
    persist_interval_ms: i64,
    clock: Box<dyn Fn() -> i64 + Send + Sync>,
    state: Mutex<UsageState>,
}

impl UsageHistoryService {
    #[allow(dead_code)] // single-store seam used by tests
    pub fn new(store: UsageHistoryStore) -> Self {
        Self::with_stores(store, ProcessUsageStore::in_memory())
    }

    pub fn with_stores(store: UsageHistoryStore, process_store: ProcessUsageStore) -> Self {
        UsageHistoryService {
            max_buckets: USAGE_MAX_BUCKETS,
            store,
            process_store,
            persist_interval_ms: 10_000,
            clock: Box::new(epoch_millis_now),
            state: Mutex::new(UsageState::default()),
        }
    }

    #[cfg(test)]
    /// Injectable clock for window alignment (tests).
    pub fn with_clock(mut self, clock: Box<dyn Fn() -> i64 + Send + Sync>) -> Self {
        self.clock = clock;
        self
    }

    #[cfg(test)]
    /// Injectable persistence throttle (tests; 0 = persist every record).
    pub fn with_persist_interval_ms(mut self, persist_interval_ms: i64) -> Self {
        self.persist_interval_ms = persist_interval_ms;
        self
    }

    fn guard(&self) -> std::sync::MutexGuard<'_, UsageState> {
        let mut state = self.state.lock().expect("usage service mutex poisoned");
        if !state.loaded {
            state.buckets = self.store.read();
            state.process_buckets = self.process_store.read();
            state.loaded = true;
        }
        state
    }

    fn sample_state(&self) -> std::sync::MutexGuard<'_, UsageState> {
        let mut state = self.guard();
        // Compare local clock readings under the same lock. A late frame by
        // itself never changes the ordering boundary for the next delivery.
        let now = (self.clock)();
        if now < state.observed_clock {
            if let Some((time, _, _)) = &mut state.traffic {
                *time = 0;
            }
            state.last_snapshot_at = state.last_snapshot_at.map(|_| 0);
            crate::diag!(
                "[usage-history] action=clock-adjustment previous_ms={} now_ms={now}",
                state.observed_clock
            );
        }
        state.observed_clock = now;
        state
    }

    /// A socket reconnect is not a restart. Only supervisor lifecycle events
    /// establish that the cumulative counters belong to another process.
    pub fn kernel_status(&self, status: &Value) {
        let pid = match status["phase"].as_str() {
            Some("running") => status["pid"].as_u64(),
            Some("stopped" | "failed") if status["pid"].is_null() => None,
            _ => return,
        };
        let mut state = self.state.lock().expect("usage service mutex poisoned");
        if state.pid != pid {
            state.pid = pid;
            state.traffic = None;
            state.active.clear();
            state.last_snapshot_at = None;
        }
    }

    /// A counter increment spanning a profile change belongs to neither profile
    /// with certainty. Keep it in the overall total, without guessing a split.
    pub fn set_profile(&self, id: Option<&str>) {
        let id = id.filter(|s| valid_profile(s));
        let mut state = self.state.lock().expect("usage service mutex poisoned");
        if state.profile.as_deref() != id {
            state.profile = id.map(str::to_owned);
            state.crossed_profile = state.traffic.is_some();
        }
    }

    /// The first frame establishes the baseline, including after clearing history.
    /// A restart can reset the counters; never multiply a rate by the outage.
    pub fn record_traffic(&self, frame: &Value) -> Result<(), IpcError> {
        let (Some(time), Some(up), Some(down)) = (
            frame["timestamp"].as_i64().filter(|t| *t >= 0),
            frame["upTotal"].as_u64(),
            frame["downTotal"].as_u64(),
        ) else {
            return Err(IpcError::invalid_argument(
                "traffic requires non-negative timestamp, upTotal and downTotal",
            ));
        };
        let mut state = self.sample_state();
        if state.traffic.is_some_and(|(last, _, _)| time < last) {
            return Ok(());
        }
        let (_, old_up, old_down) = state.traffic.unwrap_or((time, up, down));
        // A joint reset starts a new baseline. A single lagging direction
        // must not erase the other's increment or bill the same bytes twice.
        let reset = (up < old_up && down < old_down) || (up == 0 && down == 0);
        let (prev_up, prev_down) = if reset {
            (up, down)
        } else {
            (old_up, old_down)
        };
        state.traffic = Some((time, up.max(prev_up), down.max(prev_down)));
        let up = up.saturating_sub(prev_up);
        let down = down.saturating_sub(prev_down);
        let crossed = std::mem::take(&mut state.crossed_profile);
        let profile = state.profile.clone();
        let current = self.ensure_bucket(&mut state, time);
        add_bytes(current, "up", up);
        add_bytes(current, "down", down);
        if let Some(id) = profile.filter(|_| !crossed && (up > 0 || down > 0)) {
            let profiles = &mut current["profiles"];
            if profiles.get(&id).is_some()
                || profiles.as_object().map_or(0, Map::len) < PROFILE_LIMIT
            {
                add_bytes(profiles, &id, up.saturating_add(down));
            }
        }
        self.trim_to_bound(&mut state);
        self.maybe_persist(&mut state, time)
    }

    pub fn record_connection_snapshot(&self, snapshot: &Value, at: i64) -> Result<(), IpcError> {
        if at < 0 {
            return Err(IpcError::invalid_argument(
                "connection snapshot timestamp must be non-negative",
            ));
        }
        let rows = snapshot["connections"]
            .as_array()
            .ok_or_else(|| IpcError::invalid_argument("connections must be an array"))?;
        let mut state = self.sample_state();
        if state.last_snapshot_at.is_some_and(|last| at < last) {
            return Ok(());
        }
        let mut next = HashMap::with_capacity(rows.len());
        let mut added = 0i64;
        let mut split = [0u64; 2];
        // Validate and calculate before mutating any shared state. Out-of-order
        // counters retain their high water marks independently in each direction.
        let mut deltas = Vec::new();
        for (i, row) in rows.iter().enumerate() {
            let (Some(id), Some(upload), Some(download)) = (
                row["id"].as_str().filter(|id| !id.trim().is_empty()),
                row["upload"].as_u64(),
                row["download"].as_u64(),
            ) else {
                return Err(IpcError::invalid_argument(format!(
                    "connections[{i}] requires id, upload and download"
                )));
            };
            let start = row["start"].as_str().unwrap_or_default();
            let old = state.active.get(id).filter(|prior| prior.start == start);
            added += i64::from(old.is_none());
            let (prev_up, prev_down) = old.map_or((0, 0), |c| (c.upload, c.download));
            let counter = Counters {
                missing: false,
                start: start.to_owned(),
                upload: upload.max(prev_up),
                download: download.max(prev_down),
            };
            if next.insert(id.to_owned(), counter).is_some() {
                return Err(IpcError::invalid_argument(format!(
                    "connections[{i}] has duplicate id"
                )));
            }
            let up = upload.saturating_sub(prev_up);
            let down = download.saturating_sub(prev_down);
            if state.last_snapshot_at.is_none() || (up == 0 && down == 0) {
                continue;
            }
            let direct = row["chains"]
                .as_array()
                .is_some_and(|chain| chain.iter().any(|hop| hop == "DIRECT"));
            let bytes = &mut split[usize::from(direct)];
            *bytes = bytes.saturating_add(up).saturating_add(down);
            deltas.push((row, up, down));
        }
        // A single incomplete poll is not enough to retire a lifetime. Keep
        // its high-water mark pending until the next poll confirms departure.
        if rows.len() - added as usize != state.active.len() {
            for (id, mut old) in state.active.drain() {
                if !old.missing && !old.start.is_empty() {
                    old.missing = true;
                    next.entry(id).or_insert(old);
                }
            }
        }
        state.active = next;
        state.last_snapshot_at = Some(at);
        if added > 0 || !deltas.is_empty() {
            let current = self.ensure_bucket(&mut state, at);
            current["count"] = json!(current["count"].as_i64().unwrap_or(0).saturating_add(added));
            if split != [0, 0] {
                // A measured zero is distinct from an unknown legacy split.
                add_bytes(current, "proxy", split[0]);
                add_bytes(current, "direct", split[1]);
            }
            if !deltas.is_empty() {
                let hour = Self::process_hour(&mut state, at);
                for (row, up, down) in deltas {
                    let bytes = up.saturating_add(down);
                    if let Some(policy) = row["chains"]
                        .as_array()
                        .and_then(|hops| hops.last())
                        .and_then(Value::as_str)
                        .filter(|name| valid_policy(name))
                    {
                        add_observation(&mut hour.policies, policy, bytes);
                    }
                    if let Some(device) = row["metadata"]["sourceIP"].as_str().and_then(device_key)
                    {
                        add_observation(&mut hour.devices, &device, bytes);
                    }
                    Self::add_process_bytes(
                        hour,
                        process_usage_name(row["metadata"]["process"].as_str()),
                        up,
                        down,
                    );
                }
                if state.process_buckets.len() > PROCESS_USAGE_MAX_BUCKETS {
                    state.process_buckets.remove(0);
                }
            }
            self.trim_to_bound(&mut state);
        }
        self.maybe_persist(&mut state, at)
    }

    /// Per-process byte ranking for a window (`usage-history:process-ranking`).
    pub fn process_ranking(&self, window: &str) -> Result<Value, IpcError> {
        let state = self.guard();
        process_usage_window(&state.process_buckets, window, (self.clock)())
    }

    fn process_hour(state: &mut UsageState, time: i64) -> &mut ProcessUsageBucket {
        state.process_dirty = true;
        let start = usage_hour_start(time);
        let buckets = &mut state.process_buckets;
        let slot = buckets
            .binary_search_by_key(&start, |b| b.bucket_start)
            .unwrap_or_else(|index| {
                buckets.insert(
                    index,
                    ProcessUsageBucket {
                        bucket_start: start,
                        rows: Vec::new(),
                        policies: BTreeMap::new(),
                        devices: BTreeMap::new(),
                    },
                );
                index
            });
        &mut buckets[slot]
    }

    fn add_process_bytes(bucket: &mut ProcessUsageBucket, mut name: String, up: u64, down: u64) {
        let mut index = bucket.rows.iter().position(|row| row.name == name);
        if index.is_none() && bucket.rows.len() >= PROCESS_USAGE_MAX_NAMES - 1 {
            name = PROCESS_USAGE_OTHER.to_string();
            index = bucket.rows.iter().position(|row| row.name == name);
        }
        let index = index.unwrap_or_else(|| {
            bucket.rows.push(ProcessUsageRow {
                name,
                up: 0,
                down: 0,
            });
            bucket.rows.len() - 1
        });
        let row = &mut bucket.rows[index];
        row.up = row.up.saturating_add(up);
        row.down = row.down.saturating_add(down);
    }

    /// Aggregate the bounded database into a window slice (read-back).
    pub fn get_window(&self, window: &str) -> Result<Value, IpcError> {
        let state = self.guard();
        aggregate_usage_window(&state.buckets, window, (self.clock)(), self.max_buckets)
    }

    /// One clock reading and one committed sample for chart, period details and
    /// ranking. Restrict each slot to its sorted hourly slice and five top apps.
    pub fn analysis(&self, window: &str) -> Result<Value, IpcError> {
        let state = self.guard();
        let now = (self.clock)();
        let mut report = aggregate_usage_window(&state.buckets, window, now, self.max_buckets)?;
        let grid = report["bucketMs"].as_i64().expect("window grid");
        let mut profiles = json!({});
        let mut policies = json!({});
        let mut devices = json!({});
        for slot in report["buckets"].as_array_mut().expect("window buckets") {
            let start = slot["bucketStart"].as_i64().expect("window start");
            let end = start.saturating_add(grid).min(now.saturating_add(1));
            let records = &state.process_buckets;
            let from = records.partition_point(|r| r.bucket_start < start);
            let to = records.partition_point(|r| r.bucket_start < end);
            let mut apps = process_usage_window(&records[from..to], window, now)?;
            apps["entries"]
                .as_array_mut()
                .expect("process entries")
                .truncate(5);
            slot["apps"] = apps;
            for record in &records[from..to] {
                for (key, entries, total) in [
                    ("policies", &record.policies, &mut policies),
                    ("devices", &record.devices, &mut devices),
                ] {
                    for (name, &bytes) in entries {
                        add_bytes(&mut slot[key], name, bytes);
                        add_bytes(total, name, bytes);
                    }
                }
            }

            let index = |at| {
                state
                    .buckets
                    .partition_point(|r| r["bucketStart"].as_i64().unwrap_or_default() < at)
            };
            let mut detail = json!({});
            for hour in &state.buckets[index(start)..index(end)] {
                if let Some(ids) = hour["profiles"].as_object() {
                    for (id, amount) in ids {
                        let bytes = amount.as_u64().unwrap_or_default();
                        add_bytes(&mut detail, id, bytes);
                        add_bytes(&mut profiles, id, bytes);
                    }
                }
            }
            slot["profiles"] = detail;
        }
        report["profiles"] = profiles;
        report["policies"] = policies;
        report["devices"] = devices;
        report["apps"] = process_usage_window(&state.process_buckets, window, now)?;
        Ok(report)
    }

    /// Rank a window's buckets by the chosen metric (1-based ordered list).
    pub fn rank(
        &self,
        window: &str,
        ranking: &str,
        limit: Option<usize>,
    ) -> Result<Value, IpcError> {
        let state = self.guard();
        let snapshot =
            aggregate_usage_window(&state.buckets, window, (self.clock)(), self.max_buckets)?;
        let buckets = snapshot["buckets"].as_array().expect("window has buckets");
        Ok(Value::Array(rank_usage_buckets(buckets, ranking, limit)?))
    }

    /// Raw hourly buckets starting at or after `since` (epoch ms), oldest
    /// first. The 流量用量 card groups them into local days/hours itself so
    /// "today" and "this month" follow the user's own time zone.
    pub fn hourly(&self, since: i64) -> Value {
        let state = self.guard();
        let first = state
            .buckets
            .partition_point(|bucket| bucket["bucketStart"].as_i64().unwrap_or_default() < since);
        let now = (self.clock)();
        let end = state
            .buckets
            .partition_point(|bucket| bucket["bucketStart"].as_i64().unwrap_or_default() <= now);
        Value::Array(state.buckets[first.min(end)..end].to_vec())
    }

    /// Drop the whole bounded database and persist the empty list.
    pub fn clear(&self) -> Result<(), IpcError> {
        let mut state = self.guard();
        self.store.write(&[])?;
        if let Err(error) = self.process_store.write(&[]) {
            if let Err(rollback) = self.store.write(&state.buckets) {
                return Err(IpcError::internal(format!(
                    "clear: {error:?}; restore: {rollback:?}"
                )));
            }
            return Err(error);
        }
        let now = (self.clock)();
        *state = UsageState {
            pid: state.pid,
            profile: state.profile.take(),
            loaded: true,
            last_persist_at: now,
            last_process_persist_at: now,
            ..UsageState::default()
        };
        Ok(())
    }

    /// Static capacity facts surfaced to the renderer.
    pub fn get_capacity(&self) -> Value {
        usage_capacity(self.max_buckets)
    }

    /// Persist the current bounded database immediately (e.g. on quit).
    pub fn flush(&self) -> Result<(), IpcError> {
        let mut state = self.guard();
        self.store.write(&state.buckets)?;
        self.process_store.write(&state.process_buckets)?;
        let now = (self.clock)();
        state.last_persist_at = now;
        state.last_process_persist_at = now;
        state.process_dirty = false;
        Ok(())
    }

    fn trim_to_bound(&self, state: &mut UsageState) {
        while state.buckets.len() > self.max_buckets {
            state.buckets.remove(0);
        }
    }

    fn ensure_bucket<'s>(&self, state: &'s mut UsageState, time: i64) -> &'s mut Value {
        let bucket_start = usage_hour_start(time);
        let index = state.buckets.binary_search_by_key(&bucket_start, |bucket|
            bucket["bucketStart"].as_i64().unwrap_or_default()
        ).unwrap_or_else(|index| {
            state.buckets.insert(index, json!({
                "bucketStart": bucket_start, "up": 0, "down": 0, "count": 0, "countType": "connections"
            }));
            state.last_persist_at = 0;
            index
        });
        &mut state.buckets[index]
    }

    fn maybe_persist(&self, state: &mut UsageState, time: i64) -> Result<(), IpcError> {
        let due = |last| time < last || time.saturating_sub(last) >= self.persist_interval_ms;
        if due(state.last_persist_at) {
            self.store.write(&state.buckets)?;
            state.last_persist_at = time;
        }
        if state.process_dirty && due(state.last_process_persist_at) {
            self.process_store.write(&state.process_buckets)?;
            state.last_process_persist_at = time;
            state.process_dirty = false;
        }
        Ok(())
    }
}

fn add_bytes(bucket: &mut Value, key: &str, bytes: u64) {
    bucket[key] = json!(bucket[key]
        .as_u64()
        .unwrap_or_default()
        .saturating_add(bytes));
}

pub fn epoch_millis_now() -> i64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|duration| duration.as_millis() as i64)
        .unwrap_or(0)
}

#[cfg(test)]
mod tests {
    use super::*;
    use tempfile::TempDir;

    fn bucket(start: i64, up: i64, down: i64, count: i64) -> Value {
        json!({ "bucketStart": start, "up": up, "down": down, "count": count, "countType": "connections" })
    }

    #[test]
    fn coerce_bucket_drops_invalid_entries_and_bounds() {
        assert!(coerce_usage_bucket(&json!({ "bucketStart": -1, "up": 0, "down": 0 })).is_none());
        assert!(coerce_usage_bucket(&json!({ "bucketStart": 1, "up": "x", "down": 0 })).is_none());
        let coerced = coerce_usage_bucket(
            &json!({ "bucketStart": 100.4, "up": 10.6, "down": 2, "count": 3.2 }),
        )
        .unwrap();
        assert_eq!(coerced["bucketStart"], 100);
        assert_eq!(coerced["up"], 11);
        assert_eq!(coerced["count"], 3);
        assert!(coerced.get("countType").is_none());
        let raw = json!([
            bucket(2, 1, 1, 1),
            bucket(1, 1, 1, 1),
            "junk",
            bucket(3, 1, 1, 1)
        ]);
        let coerced = coerce_usage_buckets(&raw, 2);
        assert_eq!(coerced.len(), 2, "newest retained");
        assert_eq!(
            coerced[0]["bucketStart"], 2,
            "sorted oldest-first within the bound"
        );
    }

    #[test]
    fn window_aggregation_fills_slots_and_totals() {
        let hour = USAGE_BUCKET_MS;
        let now = hour * 10;
        let buckets = vec![
            bucket(now, 5, 7, 2),
            bucket(now - hour, 1, 1, 1),
            bucket(now - hour * 30, 100, 100, 1),
        ];
        let snapshot = aggregate_usage_window(&buckets, "24h", now, 720).unwrap();
        assert_eq!(snapshot["bucketCount"], 24);
        assert_eq!(snapshot["buckets"][23]["up"], 5, "current slot is last");
        assert_eq!(snapshot["buckets"][22]["up"], 1);
        assert_eq!(snapshot["buckets"][0]["up"], 0, "gap slots are zero-filled");
        assert_eq!(
            snapshot["totals"]["up"], 6,
            "buckets outside the 24 slots are excluded"
        );
        assert_eq!(snapshot["totals"]["total"], 14);
        assert_eq!(snapshot["retentionHours"], 720);
        assert_eq!(snapshot["maxBuckets"], 720);
        // The far bucket folds into a DAY slot for the 7d window.
        let day_grid = aggregate_usage_window(&buckets, "7d", now, 720).unwrap();
        assert_eq!(day_grid["bucketMs"], 24 * hour);
        assert_eq!(day_grid["bucketCount"], 7);
        assert_eq!(
            day_grid["totals"]["up"], 106,
            "30h-old bucket folds into yesterday's day slot"
        );
        assert!(aggregate_usage_window(&buckets, "2h", now, 720).is_err());
    }

    #[test]
    fn ranking_orders_and_caps() {
        let hour = USAGE_BUCKET_MS;
        let now = hour * 3;
        let buckets = vec![
            bucket(now, 10, 1, 1),
            bucket(now - hour, 1, 9, 1),
            bucket(now - 2 * hour, 0, 0, 0),
        ];
        let snapshot = aggregate_usage_window(&buckets, "24h", now, 720).unwrap();
        let ranked =
            rank_usage_buckets(snapshot["buckets"].as_array().unwrap(), "total", None).unwrap();
        assert_eq!(ranked.len(), 2, "zero buckets omitted");
        assert_eq!(ranked[0]["rank"], 1);
        assert_eq!(
            ranked[0]["bucketStart"], now,
            "11 (up 10 + down 1) outranks 10"
        );
        assert_eq!(ranked[1]["bucketStart"], now - hour);
        assert_eq!(ranked[1]["rank"], 2);
        // A genuine tie ranks the EARLIER bucket first.
        let tied = vec![bucket(now, 10, 1, 0), bucket(now - hour, 10, 1, 0)];
        let tied_snapshot = aggregate_usage_window(&tied, "24h", now, 720).unwrap();
        let ranked =
            rank_usage_buckets(tied_snapshot["buckets"].as_array().unwrap(), "total", None)
                .unwrap();
        assert_eq!(
            ranked[0]["bucketStart"],
            now - hour,
            "tie 11 vs 11 -> earlier first"
        );
        assert_eq!(ranked[1]["bucketStart"], now);
        let ranked =
            rank_usage_buckets(snapshot["buckets"].as_array().unwrap(), "down", Some(1)).unwrap();
        assert_eq!(ranked.len(), 1);
        assert_eq!(ranked[0]["value"], 9);
        assert!(
            rank_usage_buckets(snapshot["buckets"].as_array().unwrap(), "bytes", None).is_err()
        );
    }

    #[test]
    fn capacity_facts() {
        assert_eq!(usage_capacity(720)["retentionHours"], 720);
        assert_eq!(usage_capacity(720)["bucketMs"], USAGE_BUCKET_MS);
    }

    #[test]
    fn store_round_trip_compact_and_legacy_count_reset() {
        let temp = TempDir::new().unwrap();
        let store = UsageHistoryStore::for_app_data_base(Some(temp.path().to_path_buf()));
        store.write(&[bucket(1, 5, 6, 2)]).unwrap();
        let raw = fs::read_to_string(temp.path().join("usage-history/usage-history.json")).unwrap();
        assert!(
            raw.starts_with("[{\"bucketStart\":1,"),
            "compact JSON: {raw}"
        );
        assert!(raw.ends_with("\n"));
        assert_eq!(store.read()[0]["count"], 2);
        // A legacy bucket without the marker resets its count.
        fs::write(
            temp.path().join("usage-history/usage-history.json"),
            "[{\"bucketStart\":1,\"up\":5,\"down\":6,\"count\":3600}]\n",
        )
        .unwrap();
        let read = store.read();
        assert_eq!(read[0]["count"], 0);
        assert_eq!(read[0]["countType"], "connections");
        // A corrupt file is an empty database, never an error.
        fs::write(
            temp.path().join("usage-history/usage-history.json"),
            "{oops",
        )
        .unwrap();
        assert!(store.read().is_empty());
    }

    #[test]
    fn stale_temps_are_pruned_on_read() {
        let temp = TempDir::new().unwrap();
        let store = UsageHistoryStore::for_app_data_base(Some(temp.path().to_path_buf()));
        fs::create_dir_all(temp.path().join("usage-history")).unwrap();
        let stale = temp
            .path()
            .join("usage-history/.usage-history.json.stale.tmp");
        fs::write(&stale, "garbage").unwrap();
        store.write(&[bucket(1, 1, 1, 1)]).unwrap();
        assert!(store.read().len() == 1);
        assert!(!stale.exists(), "interrupted-write temp removed");
    }

    fn traffic(service: &UsageHistoryService, at: i64, up: u64, down: u64) {
        service
            .record_traffic(&json!({"timestamp": at, "upTotal": up, "downTotal": down}))
            .unwrap();
    }

    fn connections(service: &UsageHistoryService, at: i64, ids: &[&str]) {
        let rows: Vec<_> = ids
            .iter()
            .map(|id| json!({"id":id,"upload":0,"download":0}))
            .collect();
        service
            .record_connection_snapshot(&json!({"connections":rows}), at)
            .unwrap();
    }

    #[test]
    fn history_shows_unassigned_legacy_bytes_and_keeps_mid_hour_switches_separate() {
        let temp = TempDir::new().unwrap();
        let store = || UsageHistoryStore::for_app_data_base(Some(temp.path().to_owned()));
        store().write(&[bucket(0, 90, 10, 1)]).unwrap();
        let open = || UsageHistoryService::new(store()).with_clock(Box::new(|| 30));
        let service = open();
        service.set_profile(Some("old"));
        traffic(&service, 1, 10, 100);
        traffic(&service, 2, 15, 120);
        service.set_profile(Some("new"));
        traffic(&service, 3, 20, 150); // spanning both profiles
        traffic(&service, 4, 22, 154);
        service.flush().unwrap();
        let report = open().analysis("1h").unwrap();
        assert_eq!(report["totals"]["total"], 166);
        assert_eq!(report["profiles"], json!({"old":25,"new":6}));
        assert_eq!(report["buckets"][0]["profiles"], report["profiles"]);
        service.clear().unwrap();
        traffic(&service, 5, 22, 154);
        traffic(&service, 6, 22, 155);
        assert_eq!(
            service.analysis("1h").unwrap()["profiles"],
            json!({"new":1})
        );
    }

    #[test]
    fn profile_analysis_rejects_paths_limits_ids_and_never_overstates_total_bytes() {
        let mut raw = bucket(0, 10, 10, 1);
        raw["profiles"] = json!({"../a":1, "example.com":5, "bad":999, "a":10, "b":12});
        assert_eq!(
            coerce_usage_bucket(&raw).unwrap()["profiles"],
            json!({"a":10})
        );
        let service =
            UsageHistoryService::new(UsageHistoryStore::in_memory()).with_clock(Box::new(|| 1000));
        for i in 0..20 {
            service.set_profile(Some(&format!("id{i}")));
            traffic(&service, i * 2, i as u64 * 2, 0);
            traffic(&service, i * 2 + 1, i as u64 * 2 + 1, 0);
        }
        let report = service.analysis("24h").unwrap();
        assert_eq!(report["profiles"].as_object().unwrap().len(), PROFILE_LIMIT);
        assert_eq!(report["totals"]["up"], 39);
    }

    #[test]
    fn sampled_dimensions_survive_reload_without_private_destinations_or_device_addresses() {
        let temp = TempDir::new().unwrap();
        let hour = USAGE_BUCKET_MS;
        let open = || {
            UsageHistoryService::with_stores(
                UsageHistoryStore::in_memory(),
                ProcessUsageStore::for_app_data_base(Some(temp.path().to_owned())),
            )
            .with_clock(Box::new(move || hour + 50))
        };
        let service = open();
        let row = |name, policy, ip, total| {
            json!({
                "id":name, "start":"first", "chains":["private.node", policy], "download":total, "upload":0,
                "metadata":{"process":"C:/path/browser.exe", "sourceIP":ip, "host":"secret.host"}
            })
        };
        let snapshot =
            |time, value| service.record_connection_snapshot(&json!({"connections":value}), time);
        snapshot(1, json!([row("one", "Media", "192.168.0.1", 100)])).unwrap();
        let a = row("one", "Media", "::ffff:192.168.0.1", 120);
        assert!(snapshot(2, json!([a, a])).is_err());
        snapshot(3, json!([a])).unwrap();
        snapshot(4, json!([])).unwrap();
        snapshot(
            hour,
            json!([
                row("one", "Media", "192.168.0.1", 122),
                row("two", "DIRECT", "127.0.0.1", 7),
                row("three", "https://secret.host", "invalid", 3)
            ]),
        )
        .unwrap();
        service.flush().unwrap();
        let file =
            fs::read_to_string(temp.path().join("usage-history").join(PROCESS_USAGE_FILE)).unwrap();
        for private in ["192.168", "127.0", "secret.host", "private.node", "C:/path"] {
            assert!(!file.contains(private));
        }
        let history = open().analysis("24h").unwrap();
        assert_eq!(history["totals"]["total"], 0); // no controller frames
        assert_eq!(history["apps"]["observedBytes"], 32);
        assert_eq!(history["policies"], json!({"Media":22,"DIRECT":7}));
        assert_eq!(
            history["devices"],
            json!({"E3F3184A20444189":22,"loopback":7})
        );
        assert_eq!(history["buckets"][22]["policies"], json!({"Media":20}));
        assert_eq!(
            history["buckets"][23]["devices"],
            json!({"E3F3184A20444189":2,"loopback":7})
        );
        assert_eq!(
            open().analysis("7d").unwrap()["buckets"][6]["devices"],
            history["devices"]
        );
        service.clear().unwrap();
        assert_eq!(open().analysis("24h").unwrap()["devices"], json!({}));
    }

    #[test]
    fn dimension_bounds_and_missing_labels_never_redistribute_unattributed_bytes() {
        let service =
            UsageHistoryService::new(UsageHistoryStore::in_memory()).with_clock(Box::new(|| 100));
        connections(&service, 1, &[]);
        let rows: Vec<_> = (1..=32)
            .map(|index| {
                json!({
                    "id":index.to_string(), "chains":[format!("group{index}")],
                    "metadata":{"sourceIP": format!("10.0.0.{index}")},
                    "upload":10, "download":0
                })
            })
            .collect();
        service
            .record_connection_snapshot(&json!({"connections":rows}), 10)
            .unwrap();
        let history = service.analysis("1h").unwrap();
        assert_eq!(history["apps"]["observedBytes"], 320);
        for key in ["devices", "policies"] {
            let breakdown = history[key].as_object().unwrap();
            assert_eq!(breakdown.len(), BREAKDOWN_LIMIT);
            assert!(breakdown.values().all(|bytes| bytes == 10));
        }

        let raw = json!([
            {"bucketStart":0, "rows":[{"name":"app","up":1,"down":9}]},
            {"bucketStart":1, "rows":[{"name":"app","up":1,"down":9}],
            "policies":{"ok":7,"over":11,"private.test":1,"name\n":1},
            "devices":{"192.168.0.1":1,"loopback":9,"domain":1}}
        ]);
        let clean = coerce_process_usage_buckets(&raw, 24);
        assert!(clean[0].devices.is_empty() && clean[0].policies.is_empty());
        assert_eq!(clean[1].policies, BTreeMap::from([("ok".to_owned(), 7)]));
        assert_eq!(
            clean[1].devices,
            BTreeMap::from([("loopback".to_owned(), 9)])
        );
        assert_eq!(
            device_key("2001:db8::1").as_deref(),
            Some("1E03D7E1CA9DB508")
        );
    }

    #[test]
    fn hourly_analysis_uses_the_same_window_and_bounds_the_top_apps_per_slot() {
        let hour = USAGE_BUCKET_MS;
        let service = UsageHistoryService::new(UsageHistoryStore::in_memory())
            .with_clock(Box::new(move || hour + 20));
        connections(&service, 1, &[]);
        for (time, multiplier) in [(2, 1), (hour, 3)] {
            let rows: Vec<_> = (1..=8).map(|i| json!({
                "id": format!("c{i}"), "metadata": {"process":format!("/private/app{i}.exe")},
                "upload":i * multiplier, "download":0
            })).collect();
            service
                .record_connection_snapshot(&json!({"connections":rows}), time)
                .unwrap();
        }
        let report = service.analysis("24h").unwrap();
        let slots = &report["buckets"];
        assert_eq!(slots[22]["apps"]["observedBytes"], 36);
        assert_eq!(slots[23]["apps"]["observedBytes"], 72);
        assert_eq!(slots[23]["apps"]["entries"].as_array().unwrap().len(), 5);
        assert_eq!(slots[23]["apps"]["entries"][0]["name"], "app8.exe");
        assert_eq!(report["apps"]["entries"].as_array().unwrap().len(), 8);
        assert_eq!(report["apps"]["observedBytes"], 108);
        assert_eq!(
            service.analysis("7d").unwrap()["buckets"][6]["apps"]["observedBytes"],
            108
        );
        assert!(!report.to_string().contains("private"));
    }

    #[test]
    fn traffic_integrates_counter_deltas_not_elapsed_time_or_rate() {
        let t = USAGE_BUCKET_MS * 5;
        let service = UsageHistoryService::new(UsageHistoryStore::in_memory())
            .with_clock(Box::new(move || t));
        traffic(&service, t, 9000, 1000);
        traffic(&service, t + 2000, 11000, 2000);
        traffic(&service, t - 3000, 0, 0);
        traffic(&service, t + 200_000, 12000, 2500);
        assert_eq!(
            service.get_window("1h").unwrap()["totals"],
            json!({"up":3000, "down":1500, "total":4500, "count":0})
        );
        traffic(&service, t + 201_000, 0, 0);
        traffic(&service, t + 202_000, 1, 2);
        assert_eq!(service.get_window("1h").unwrap()["totals"]["total"], 4503);
    }

    #[test]
    fn invalid_frame_and_reordered_counters_never_change_the_baseline() {
        let s =
            UsageHistoryService::new(UsageHistoryStore::in_memory()).with_clock(Box::new(|| 10));
        let row = |start: &str, upload: u64, download: u64| {
            json!({
                "id":"x","start":start,"upload":upload,"download":download,"chains":["DIRECT"]
            })
        };
        let frame =
            |rows: Value, time| s.record_connection_snapshot(&json!({"connections":rows}), time);
        frame(json!([row("first", 100, 10)]), 1).unwrap();
        assert!(frame(json!([row("first", 999, 999), row("first", 30, 0)]), 9).is_err());
        assert!(frame(json!([row("first", 999, 999), {}]), 9).is_err());
        frame(json!([row("first", 70, 15)]), 2).unwrap();
        frame(json!([row("first", 110, 12)]), 3).unwrap();
        frame(json!([row("next", 7, 3)]), 4).unwrap();
        assert_eq!(s.hourly(0)[0]["direct"], 25);
        assert_eq!(s.hourly(0)[0]["count"], 2);
        assert_eq!(s.process_ranking("1h").unwrap()["observedBytes"], 25);
    }

    #[test]
    fn a_restarted_kernel_can_already_have_larger_totals() {
        let s = UsageHistoryService::new(UsageHistoryStore::in_memory());
        let status = |pid| s.kernel_status(&json!({"phase":"running","pid":pid}));
        status(1);
        traffic(&s, 1, 5, 5);
        status(1);
        traffic(&s, 2, 10, 10);
        status(2);
        traffic(&s, 3, 1_500, 1_500);
        traffic(&s, 4, 1_501, 1_501);
        assert_eq!(s.hourly(0)[0]["up"], 6);
        assert_eq!(s.hourly(0)[0]["down"], 6);
    }

    #[test]
    fn a_missing_poll_does_not_double_count_or_hide_a_measured_zero() {
        for (chain, proxy, direct) in [("DIRECT", 0, 60), ("proxy", 60, 0)] {
            let s = UsageHistoryService::new(UsageHistoryStore::in_memory());
            let observe = |at, up| {
                s.record_connection_snapshot(
                    &json!({"connections":[
                        {"id":"x","start":"s","upload":up,"download":0,"chains":[chain]}
                    ]}),
                    at,
                )
                .unwrap()
            };
            observe(1, 100);
            observe(2, 150);
            connections(&s, 3, &[]);
            observe(4, 160);
            let hour = &s.hourly(0)[0];
            assert_eq!(hour["count"], 1);
            assert_eq!(hour["direct"], direct);
            assert_eq!(hour["proxy"], proxy);
            connections(&s, 5, &[]);
            connections(&s, 6, &[]);
            assert!(s.guard().active.is_empty());
        }
    }

    #[test]
    fn local_clock_rollback_keeps_byte_baselines_without_showing_future_hours() {
        use std::sync::{
            atomic::{AtomicI64, Ordering},
            Arc,
        };
        let clock = Arc::new(AtomicI64::new(0));
        let read = clock.clone();
        let s = UsageHistoryService::new(UsageHistoryStore::in_memory())
            .with_clock(Box::new(move || read.load(Ordering::Relaxed)));
        let sample = |hour, bytes| {
            let at = hour * USAGE_BUCKET_MS;
            clock.store(at, Ordering::Relaxed);
            traffic(&s, at, bytes, 0);
            s.record_connection_snapshot(
                &json!({"connections":[{"id":"x","upload":bytes,"download":0}]}),
                at,
            )
            .unwrap();
        };
        sample(2, 100);
        sample(2, 104);
        sample(1, 110);
        assert_eq!(s.hourly(0).as_array().unwrap().len(), 1);
        assert_eq!(s.get_window("1h").unwrap()["totals"]["up"], 6);
        assert_eq!(s.process_ranking("1h").unwrap()["observedBytes"], 6);
        sample(2, 111);
        assert_eq!(s.get_window("24h").unwrap()["totals"]["up"], 11);
        assert_eq!(s.process_ranking("24h").unwrap()["observedBytes"], 11);
        assert_eq!(s.guard().process_buckets.len(), 2);
    }

    #[test]
    fn concurrent_delivery_commits_each_increment_once() {
        let s = UsageHistoryService::new(UsageHistoryStore::in_memory());
        traffic(&s, 0, 0, 0);
        connections(&s, 0, &[]);
        let barrier = std::sync::Barrier::new(8);
        std::thread::scope(|scope| {
            for i in 1..=8 {
                let (s, barrier) = (&s, &barrier);
                scope.spawn(move || {
                    barrier.wait();
                    for _ in 0..25 {
                        traffic(s, i, i as u64, 0);
                        s.record_connection_snapshot(
                            &json!({"connections":[{"id":"x","upload":i,"download":0}]}),
                            i,
                        )
                        .unwrap();
                    }
                });
            }
        });
        let hour = &s.hourly(0)[0];
        assert_eq!(hour["up"], 8);
        assert_eq!(hour["proxy"], 8);
        assert_eq!(hour["count"], 1);
    }

    #[test]
    fn a_single_regressing_direction_cannot_rebill_the_other_samples() {
        let s = UsageHistoryService::new(UsageHistoryStore::in_memory());
        traffic(&s, 1, 100, 10);
        traffic(&s, 2, 70, 15);
        traffic(&s, 3, 110, 12);
        traffic(&s, 4, 110, 16);
        assert_eq!(s.hourly(0)[0]["up"], 10);
        assert_eq!(s.hourly(0)[0]["down"], 6);
    }

    #[test]
    fn process_ranking_preserves_a_one_byte_lead_after_reload() {
        let dir = TempDir::new().unwrap();
        let open = || {
            UsageHistoryService::with_stores(
                UsageHistoryStore::in_memory(),
                ProcessUsageStore::for_app_data_base(Some(dir.path().to_owned())),
            )
            .with_clock(Box::new(|| 10))
        };
        let n = 1u64 << 53;
        let s = open();
        s.record_connection_snapshot(&json!({"connections":[]}), 1)
            .unwrap();
        s.record_connection_snapshot(
            &json!({"connections":[
                {"id":"a","metadata":{"process":"a.exe"},"upload":n,"download":0},
                {"id":"z","metadata":{"process":"z.exe"},"upload":n+1,"download":0}
            ]}),
            2,
        )
        .unwrap();
        s.flush().unwrap();
        let ranking = open().process_ranking("1h").unwrap();
        assert_eq!(ranking["entries"][0]["name"], "z.exe");
        assert_eq!(ranking["entries"][0]["total"], n + 1);
        assert_eq!(ranking["observedBytes"], 2 * n + 1);
        let invalid = json!([{"bucketStart":0, "rows":[{"name":"a.exe","up":u64::MAX,"down":1}]}]);
        assert!(
            process_usage_window(&coerce_process_usage_buckets(&invalid, 1), "1h", 10).is_err()
        );
    }

    #[test]
    fn large_counters_and_one_byte_ranking_survive_disk_round_trip() {
        let dir = TempDir::new().unwrap();
        let store = UsageHistoryStore::for_app_data_base(Some(dir.path().to_owned()));
        let n = 1i64 << 53;
        store
            .write(&[bucket(0, n, 0, 0), bucket(USAGE_BUCKET_MS, n + 1, 0, 0)])
            .unwrap();
        let s = UsageHistoryService::new(store).with_clock(Box::new(|| USAGE_BUCKET_MS));
        let top = s.rank("24h", "up", Some(1)).unwrap();
        assert_eq!(top[0]["bucketStart"], USAGE_BUCKET_MS);
        assert_eq!(top[0]["value"], n + 1);
        assert_eq!(s.get_window("24h").unwrap()["totals"]["up"], 2 * n + 1);
        traffic(&s, USAGE_BUCKET_MS, n as u64, 0);
        traffic(&s, USAGE_BUCKET_MS + 1, n as u64 + 1, 0);
        assert_eq!(s.hourly(USAGE_BUCKET_MS)[0]["up"], n + 2);
    }

    #[test]
    fn a_failed_second_clear_restores_disk_and_keeps_in_memory_totals() {
        let dir = TempDir::new().unwrap();
        let broken = dir.path().join("not-a-directory");
        fs::write(&broken, b"block writes").unwrap();
        let s = UsageHistoryService::with_stores(
            UsageHistoryStore::for_app_data_base(Some(dir.path().to_owned())),
            ProcessUsageStore::for_app_data_base(Some(broken)),
        );
        traffic(&s, 1, 10, 0);
        traffic(&s, 2, 11, 0);
        let error = s.clear().unwrap_err();
        assert!(error.parts().1.contains(PROCESS_USAGE_FILE));
        assert_eq!(s.hourly(0)[0]["up"], 1);
        assert_eq!(s.store.read()[0]["up"], 1);
        traffic(&s, 3, 12, 0);
        assert_eq!(s.hourly(0)[0]["up"], 2);
    }

    #[test]
    fn service_buckets_roll_hourly_and_bound() {
        let store = UsageHistoryStore::in_memory();
        let hour = USAGE_BUCKET_MS;
        let clock = std::sync::Arc::new(std::sync::atomic::AtomicI64::new(hour * 5));
        let tick = clock.clone();
        let t = |value: i64| clock.store(value, std::sync::atomic::Ordering::SeqCst);
        let service = UsageHistoryService::new(store)
            .with_clock(Box::new(move || {
                tick.load(std::sync::atomic::Ordering::SeqCst)
            }))
            .with_persist_interval_ms(0);
        traffic(&service, hour * 5, 0, 0);
        t(hour * 6);
        traffic(&service, hour * 6, 72_000, 0);
        let window = service.get_window("24h").unwrap();
        assert_eq!(window["buckets"].as_array().unwrap().len(), 24);
        assert_eq!(window["totals"]["up"], 72000);
        assert_eq!(service.get_window("1h").unwrap()["totals"]["up"], 72000);
        // Bound: over-filling drops the oldest.
        for i in 0..(USAGE_MAX_BUCKETS + 5) {
            let time = hour * (6 + i as i64 + 1);
            t(time);
            traffic(&service, time, 72_000 + (i as u64 + 1) * 3600, 0);
        }
        // The oldest buckets were dropped by the bound; each of the newest 24
        // slots holds 1 B/s integrated over its full hour.
        assert_eq!(
            service.get_window("24h").unwrap()["totals"]["up"],
            24 * 3600
        );
        assert_eq!(service.get_window("1h").unwrap()["totals"]["up"], 3600);
    }

    #[test]
    fn service_counts_new_connections_only() {
        let service = UsageHistoryService::new(UsageHistoryStore::in_memory())
            .with_clock(Box::new(|| USAGE_BUCKET_MS * 7))
            .with_persist_interval_ms(0);
        let at = USAGE_BUCKET_MS * 7;
        connections(&service, at, &["a", "b"]);
        connections(&service, at + 1000, &["a", "b", "c"]);
        connections(&service, at + 2000, &["c"]);
        let window = service.get_window("1h").unwrap();
        assert_eq!(
            window["totals"]["count"], 3,
            "only newly observed ids count"
        );
        service.clear().unwrap();
        assert_eq!(service.get_window("1h").unwrap()["totals"]["count"], 0);
        assert_eq!(service.get_capacity()["maxBuckets"], USAGE_MAX_BUCKETS);
    }

    #[test]
    fn service_persists_and_reloads_from_store() {
        let temp = TempDir::new().unwrap();
        let hour = USAGE_BUCKET_MS;
        let t = hour * 9;
        {
            let service = UsageHistoryService::new(UsageHistoryStore::for_app_data_base(Some(
                temp.path().to_path_buf(),
            )))
            .with_clock(Box::new(move || t))
            .with_persist_interval_ms(0);
            traffic(&service, t, 1000, 0);
            traffic(&service, t + 1000, 1100, 0);
            service.flush().unwrap();
        }
        let reloaded = UsageHistoryService::new(UsageHistoryStore::for_app_data_base(Some(
            temp.path().to_path_buf(),
        )))
        .with_clock(Box::new(move || t + 1000));
        let window = reloaded.get_window("1h").unwrap();
        assert_eq!(window["totals"]["up"], 100, "persisted buckets reload");
    }

    #[test]
    fn connection_deltas_split_hourly_buckets_into_proxy_and_direct() {
        let at = USAGE_BUCKET_MS * 7;
        let service = UsageHistoryService::new(UsageHistoryStore::in_memory())
            .with_clock(Box::new(move || at + 5000))
            .with_persist_interval_ms(0);
        let snapshot = |proxied: i64, direct: i64| {
            json!({"connections": [
                {"id": "p", "upload": 0, "download": proxied, "chains": ["香港 01", "节点选择"], "metadata": {}},
                {"id": "d", "upload": direct, "download": 0, "chains": ["DIRECT"], "metadata": {}}
            ]})
        };
        // Baseline first, then only the growth counts.
        service
            .record_connection_snapshot(&snapshot(500, 70), at)
            .unwrap();
        service
            .record_connection_snapshot(&snapshot(800, 100), at + 1000)
            .unwrap();
        let hourly = service.hourly(at);
        let bucket = &hourly.as_array().unwrap()[0];
        assert_eq!(bucket["bucketStart"], at);
        assert_eq!(bucket["proxy"], 300);
        assert_eq!(bucket["direct"], 30);
        // Older buckets are filtered by `since`; the split survives coercion.
        assert_eq!(service.hourly(at + USAGE_BUCKET_MS), json!([]));
        let coerced = coerce_usage_bucket(bucket).unwrap();
        assert_eq!(coerced["proxy"], 300);
        assert_eq!(
            coerce_usage_bucket(&json!({"bucketStart": 0, "up": 1, "down": 2}))
                .unwrap()
                .get("proxy"),
            None
        );
    }

    #[test]
    fn process_usage_counts_byte_deltas_after_the_baseline_snapshot() {
        let at = USAGE_BUCKET_MS * 5;
        let service = UsageHistoryService::new(UsageHistoryStore::in_memory())
            .with_clock(Box::new(move || at + 5000))
            .with_persist_interval_ms(0);
        let snapshot = |up: i64, down: i64, other: Option<i64>| {
            let mut connections = vec![
                json!({"id": "a", "upload": up, "download": down, "metadata": {"process": "C:\\Apps\\game.exe"}}),
            ];
            if let Some(bytes) = other {
                connections
                    .push(json!({"id": "b", "upload": bytes, "download": 0, "metadata": {}}));
            }
            json!({"connections": connections})
        };
        // The first snapshot only sets the baseline (persisted active bytes
        // from before a restart must not count twice).
        service
            .record_connection_snapshot(&snapshot(100, 1000, None), at)
            .unwrap();
        service
            .record_connection_snapshot(&snapshot(150, 1600, Some(40)), at + 1000)
            .unwrap();
        // A counter that goes backwards contributes nothing.
        service
            .record_connection_snapshot(&snapshot(120, 1600, Some(40)), at + 2000)
            .unwrap();
        let ranking = service.process_ranking("1h").unwrap();
        assert_eq!(ranking["observedBytes"], 50 + 600 + 40);
        assert_eq!(ranking["entries"][0]["name"], "game.exe");
        assert_eq!(ranking["entries"][0]["up"], 50);
        assert_eq!(ranking["entries"][0]["down"], 600);
        assert_eq!(ranking["entries"][1]["name"], PROCESS_USAGE_UNKNOWN);
        assert_eq!(ranking["entries"][1]["total"], 40);
        assert_eq!(service.get_window("1h").unwrap()["totals"]["count"], 2);
        service.clear().unwrap();
        assert_eq!(service.process_ranking("1h").unwrap()["observedBytes"], 0);
    }

    #[test]
    fn process_usage_persists_and_coerces() {
        let temp = TempDir::new().unwrap();
        let at = USAGE_BUCKET_MS * 3;
        let base = Some(temp.path().to_path_buf());
        {
            let service = UsageHistoryService::with_stores(
                UsageHistoryStore::for_app_data_base(base.clone()),
                ProcessUsageStore::for_app_data_base(base.clone()),
            )
            .with_clock(Box::new(move || at))
            .with_persist_interval_ms(0);
            service
                .record_connection_snapshot(&json!({"connections": []}), at)
                .unwrap();
            service
                .record_connection_snapshot(&json!({"connections": [{"id": "x", "upload": 7, "download": 3, "metadata": {"process": "a.exe"}}]}), at)
                .unwrap();
            service.flush().unwrap();
        }
        let reloaded = UsageHistoryService::with_stores(
            UsageHistoryStore::for_app_data_base(base.clone()),
            ProcessUsageStore::for_app_data_base(base),
        )
        .with_clock(Box::new(move || at));
        assert_eq!(
            reloaded.process_ranking("24h").unwrap()["entries"][0]["total"],
            10
        );
        let coerced = coerce_process_usage_buckets(
            &json!([{"bucketStart": 1, "rows": [{"name": "C:/x/y.exe", "up": 1, "down": 1}, {"name": "ok.exe", "up": -1, "down": 0}, {"name": "z.exe", "up": 1.4, "down": 0}]}, {"bucketStart": -5, "rows": []}]),
            10,
        );
        assert_eq!(coerced.len(), 1);
        assert_eq!(
            coerced[0].rows,
            vec![ProcessUsageRow {
                name: "z.exe".into(),
                up: 1,
                down: 0
            }]
        );
        assert_eq!(process_usage_name(Some("  /usr/bin/curl ")), "curl");
        assert_eq!(process_usage_name(None), PROCESS_USAGE_UNKNOWN);
        assert!(process_usage_window(&[], "nope", 0).is_err());
    }

    #[test]
    fn rank_channel_shape() {
        let service = UsageHistoryService::new(UsageHistoryStore::in_memory())
            .with_clock(Box::new(|| USAGE_BUCKET_MS * 2))
            .with_persist_interval_ms(0);
        let at = USAGE_BUCKET_MS * 2;
        connections(&service, at, &["a", "b", "c"]);
        let ranked = service.rank("1h", "count", None).unwrap();
        assert_eq!(ranked.as_array().unwrap().len(), 1);
        assert_eq!(ranked[0]["value"], 3);
        assert_eq!(ranked[0]["rank"], 1);
        assert!(service.rank("1h", "nope", None).is_err());
    }
}
