//! Daily, size-capped application / kernel / Sub-Store log files — the Rust
//! port of `src/main/logging/file-log-service.ts`.
//!
//! Contract parity:
//! - one file per kind per LOCAL day (`app-YYYY-MM-DD.log`, …);
//! - writes are serialized through a single ordered queue (the TS per-file
//!   promise chains preserve call order);
//! - every line is capped at 64 KiB (the `raw.slice(0, 64 * 1024)` guard)
//!   and redacted through the shared `redactLogText` passes;
//! - a file at the 10 MiB cap retains the newest 50% plus the truncation
//!   marker (`[LOG] Earlier entries were removed…`) instead of growing;
//! - files older than the 7-day retention window are removed on the first
//!   initialize after startup;
//! - failed writes are counted in memory, without logging back to a broken
//!   sink; a later write can recover without restarting the application.

use std::collections::HashMap;
use std::io;
use std::path::{Path, PathBuf};
use std::sync::{Arc, OnceLock};

use serde_json::Value;
use tokio::sync::{mpsc, oneshot, OwnedSemaphorePermit, Semaphore};

use crate::redact::redact_log_text;

const DEFAULT_MAX_FILE_BYTES: u64 = 10 * 1024 * 1024;
const DEFAULT_RETENTION_DAYS: i64 = 7;
const RETAIN_RATIO: f64 = 0.5;
const TRUNCATE_MARKER: &[u8] =
    b"\n[LOG] Earlier entries were removed because the file size limit was reached.\n";
const LINE_CAP: usize = 64 * 1024;
// Slow storage must not turn the controller's continuous /logs feed into
// an unbounded producer. Count payload bytes plus a minimum cost per record.
const STREAM_BUDGET: usize = 2 * 1024 * 1024;

/// The app log that [`diag!`](crate::diag) lines are copied into. Release
/// builds run under the Windows GUI subsystem, where stderr goes nowhere, so
/// without this every runtime diagnostic would be lost (the Electron build
/// routes `console.*` into the same file through its console bridge).
static DIAGNOSTIC_LOG: OnceLock<Arc<FileLogService>> = OnceLock::new();

/// Send every later [`diag!`](crate::diag) line to `service` as well. The
/// first call wins.
pub fn install_diagnostic_log(service: Arc<FileLogService>) {
    let _ = DIAGNOSTIC_LOG.set(service);
}

/// `"[module] message"` -> `("module", "message")`; an untagged line is filed
/// under `runtime`.
pub fn split_module_tag(line: &str) -> (&str, &str) {
    if let Some(rest) = line.strip_prefix('[') {
        if let Some((module, message)) = rest.split_once("] ") {
            if !module.is_empty() && !module.contains(['[', ']', '\n']) {
                return (module, message);
            }
        }
    }
    ("runtime", line)
}

/// Write one diagnostic line to stderr and, once installed, to the app log.
pub fn diagnostic(line: &str) {
    eprintln!("{line}");
    if let Some(service) = DIAGNOSTIC_LOG.get() {
        let (module, message) = split_module_tag(line);
        service.write_app(FileLogLevel::Warn, message, module);
    }
}

/// Write one line to the app log under `module` at `level`, without the
/// stderr copy. For high-volume sources (script `console.*`) whose lines are
/// user content rather than runtime faults.
pub fn app_log(level: FileLogLevel, module: &str, message: &str) {
    if let Some(service) = DIAGNOSTIC_LOG.get() {
        service.write_app(level, message, module);
    }
}

// Carry the originating operation through async controller writes without
// mixing concurrent requests on the same worker thread. Never log arguments.
tokio::task_local! {
    static TRIGGER: String;
}

pub async fn triggered<T>(source: &str, task: impl std::future::Future<Output = T>) -> T {
    let name = if source.len() <= 80
        && source
            .bytes()
            .all(|c| c.is_ascii_alphanumeric() || b":-_".contains(&c))
    {
        source
    } else {
        "unknown"
    };
    TRIGGER.scope(name.to_owned(), task).await
}

pub fn trigger() -> String {
    TRIGGER
        .try_with(Clone::clone)
        .unwrap_or_else(|_| "runtime".to_string())
}

/// Log a single bounded diagnostic, never an entire profile, request or URL.
/// Subscription tokens may be in *any* path component, not just the query.
pub fn detail(raw: &str) -> String {
    static URL: std::sync::LazyLock<regex::Regex> = std::sync::LazyLock::new(|| {
        regex::Regex::new(r#"(?i)[a-z][a-z0-9+.-]*://[^\s"'<>）]+"#).unwrap()
    });
    static SECRET: std::sync::LazyLock<regex::Regex> = std::sync::LazyLock::new(|| {
        regex::Regex::new(r#"(?i)\b(password|passwd|token|password_hash|authorization|secret|api[-_]?key|uuid|credential|private[-_]?key|cookie)["']?\s*[=:]"#).unwrap()
    });
    let mut clean = String::new();
    for line in raw.lines().take(6) {
        let safe = URL.replace_all(line, "[url]");
        let safe = if let Some(key) = SECRET.find(&safe) {
            format!("{}[redacted]", &safe[..key.end()])
        } else {
            safe.into_owned()
        };
        if !clean.is_empty() {
            clean.push_str(" | ");
        }
        clean.push_str(&safe);
        if clean.len() >= 1024 {
            break;
        }
    }
    redact_log_text(&clean)
        .chars()
        .filter(|c| !c.is_control())
        .take(512)
        .collect()
}

pub fn kernel_event(action: &str, fields: &str) {
    app_log(
        FileLogLevel::Info,
        "kernel",
        &format!("action={action} source={} {fields}", trigger()),
    );
}

pub fn kernel_result<T>(
    action: &str,
    fields: &str,
    started: std::time::Instant,
    result: &Result<T, crate::error::IpcError>,
) {
    let elapsed = started.elapsed().as_millis();
    match result {
        Ok(_) => kernel_event(action, &format!("{fields} result=ok elapsed_ms={elapsed}")),
        Err(error) => {
            let (code, message) = error.parts();
            app_log(FileLogLevel::Error, "kernel", &format!("action={action} source={} {fields} result=error elapsed_ms={elapsed} code={code} err={}", trigger(), detail(message)));
        }
    }
}

#[cfg(test)]
#[test]
fn diagnostic_detail_removes_path_credentials_and_line_breaks() {
    let text = detail("bad https://user:pass@host/private/key?x=hidden （HTTP 503）\r\nsecret: 'with spaces'\nsecond");
    assert!(text.contains("HTTP 503") && text.contains("second"));
    for private in ["user", "pass", "private", "hidden", "spaces", "\n", "\r"] {
        assert!(!text.contains(private));
    }
    assert_eq!(detail(&"文".repeat(4096)).chars().count(), 512);
}

/// The installed app log service (to flush before reading files back).
pub fn installed_service() -> Option<Arc<FileLogService>> {
    DIAGNOSTIC_LOG.get().cloned()
}

/// The directory the installed app log writes to.
pub fn log_directory() -> Option<PathBuf> {
    DIAGNOSTIC_LOG
        .get()
        .map(|service| service.directory.clone())
}

/// True once [`install_diagnostic_log`] ran (setup has started).
pub fn diagnostic_log_installed() -> bool {
    DIAGNOSTIC_LOG.get().is_some()
}

/// Wait up to two seconds until every diagnostic written so far is on disk.
/// For the exit path, where the process ends right after.
pub fn flush_diagnostics_blocking() {
    if let Some(service) = DIAGNOSTIC_LOG.get() {
        let service = service.clone();
        crate::desktop::block_on(async move {
            let _ = tokio::time::timeout(std::time::Duration::from_secs(2), service.flush()).await;
        });
    }
}

/// `eprintln!` that also reaches the app log file: `diag!("[tun] stop failed: {error}")`.
#[macro_export]
macro_rules! diag {
    ($($arg:tt)*) => {
        $crate::file_log::diagnostic(&format!($($arg)*))
    };
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum FileLogKind {
    App,
    Core,
    Substore,
}

impl FileLogKind {
    fn prefix(self) -> &'static str {
        match self {
            FileLogKind::App => "app",
            FileLogKind::Core => "core",
            FileLogKind::Substore => "substore",
        }
    }
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
#[allow(dead_code)] // the console-bridge surface; the shutdown slice constructs Warn/Error
pub enum FileLogLevel {
    Debug,
    Info,
    Warn,
    Error,
}

impl FileLogLevel {
    fn label(self) -> &'static str {
        match self {
            FileLogLevel::Debug => "DEBUG",
            FileLogLevel::Info => "INFO",
            FileLogLevel::Warn => "WARN",
            FileLogLevel::Error => "ERROR",
        }
    }
}

/// Epoch milliseconds — the injectable clock (the TS `options.now`).
type NowFn = Box<dyn Fn() -> i64 + Send + Sync>;

/// Fixed diagnostic fields only. Never serialize an I/O error, file path or log line.
#[derive(Clone, Debug, serde::Serialize)]
#[serde(rename_all = "camelCase")]
pub struct LogWriteFailure {
    failed_writes: u64,
    last_at: String,
    stream: &'static str,
    stage: &'static str,
    os_code: Option<i32>,
}

enum Request {
    Write {
        kind: FileLogKind,
        at: i64,
        data: Vec<u8>,
        permit: Option<OwnedSemaphorePermit>,
    },
    // Same FIFO as writes: producer scheduling cannot reorder a sequence number
    // relative to its send. An abandoned receiver does not stall later barriers.
    Flush(oneshot::Sender<Option<LogWriteFailure>>),
}

struct FileLogState {
    size: Option<u64>,
}

/// The bounded daily log files. Cheap to clone behind an `Arc`; every write
/// is fire-and-forget like the TS `void logs.writeX(...)` call sites.
pub struct FileLogService {
    directory: PathBuf,
    now: NowFn,
    tx: mpsc::UnboundedSender<Request>,
    stream_budget: Arc<Semaphore>,
}

impl FileLogService {
    pub fn new(directory: PathBuf) -> Arc<Self> {
        Self::with_options(
            directory,
            DEFAULT_MAX_FILE_BYTES,
            DEFAULT_RETENTION_DAYS,
            Box::new(now_millis),
        )
    }

    pub fn with_options(
        directory: PathBuf,
        max_file_bytes: u64,
        retention_days: i64,
        now: NowFn,
    ) -> Arc<Self> {
        let (tx, rx) = mpsc::unbounded_channel();
        // Do not hold an Arc to the sender in the consumer: the channel should
        // drain and close when the last user of the service goes away.
        crate::desktop::spawn(consumer_loop(
            directory.clone(),
            max_file_bytes,
            retention_days,
            rx,
        ));
        Arc::new(FileLogService {
            directory,
            now,
            tx,
            stream_budget: Arc::new(Semaphore::new(STREAM_BUDGET)),
        })
    }

    /// `[ISO] [LEVEL] [module] message` — the console-bridge + bootstrap line.
    pub fn write_app(&self, level: FileLogLevel, message: &str, module: &str) {
        let line = format!(
            "[{}] [{}] [{}] {}\n",
            self.iso_now(),
            level.label(),
            module,
            message
        );
        self.enqueue(FileLogKind::App, line);
    }

    /// The kernel `/logs` sink (`fileLogs.writeCore`): `time` parsed to an ISO
    /// stamp (invalid falls back to now), level from `type` ?? `level` ??
    /// `info` uppercased, body from `payload` ?? `message` trimmed end.
    fn core_line(&self, message: &Value) -> String {
        let time = message
            .get("time")
            .and_then(Value::as_str)
            .and_then(parse_iso_millis);
        let timestamp = self.iso(time.unwrap_or_else(|| (self.now)()));
        let level = message
            .get("type")
            .or_else(|| message.get("level"))
            .and_then(Value::as_str)
            .unwrap_or("info")
            .to_uppercase();
        let body = message
            .get("payload")
            .or_else(|| message.get("message"))
            .and_then(Value::as_str)
            .unwrap_or("")
            .trim_end();
        format!("[{timestamp}] [{level}] {body}\n")
    }

    pub fn write_core(&self, message: &Value) {
        self.enqueue(FileLogKind::Core, self.core_line(message));
    }

    /// Only the log socket waits for space. Neither the UI nor the usage
    /// streams can be held up by a slow disk or a burst of controller output.
    pub async fn write_stream(&self, message: &Value) {
        let data = log_bytes(&self.core_line(message));
        let cost = (data.capacity() + 128).min(STREAM_BUDGET) as u32;
        let permit = self
            .stream_budget
            .clone()
            .acquire_many_owned(cost)
            .await
            .expect("log budget is never closed");
        let _ = self.tx.send(Request::Write {
            kind: FileLogKind::Core,
            at: (self.now)(),
            data,
            permit: Some(permit),
        });
    }

    /// The Sub-Store worker sink (`fileLogs.writeSubStore`): stderr maps to
    /// the ERROR level, everything else to INFO.
    pub fn write_substore(&self, stream: &str, text: &str) {
        let level = if stream == "stderr" { "ERROR" } else { "INFO" };
        self.enqueue(
            FileLogKind::Substore,
            format!("[{}] [{}] {}\n", self.iso_now(), level, text.trim_end()),
        );
    }

    /// Wait for all earlier sends to be processed, not for fsync. The returned
    /// failure summary covers this process's lifetime, even after recovery.
    pub async fn flush(&self) -> Result<Option<LogWriteFailure>, &'static str> {
        let (reply, done) = oneshot::channel();
        self.tx
            .send(Request::Flush(reply))
            .map_err(|_| "log-writer-closed")?;
        tokio::time::timeout(std::time::Duration::from_secs(30), done)
            .await
            .map_err(|_| "log-flush-timeout")?
            .map_err(|_| "log-writer-closed")
    }

    #[allow(dead_code)] // tests + the diagnostics slice consume the daily path
    pub fn path_for(&self, kind: FileLogKind) -> PathBuf {
        daily_path(&self.directory, kind, (self.now)())
    }

    fn iso_now(&self) -> String {
        self.iso((self.now)())
    }

    /// The JS `toISOString()` shape: `YYYY-MM-DDTHH:MM:SS.mmmZ` (UTC, 3-digit
    /// millis).
    fn iso(&self, millis: i64) -> String {
        iso_utc(millis)
    }

    /// Render + cap + redact, then hand the bytes to the ordered queue.
    fn enqueue(&self, kind: FileLogKind, raw: String) {
        let _ = self.tx.send(Request::Write {
            kind,
            at: (self.now)(),
            data: log_bytes(&raw),
            permit: None,
        });
    }
}

fn log_bytes(raw: &str) -> Vec<u8> {
    let line = if raw.len() > LINE_CAP {
        raw.char_indices()
            .nth(LINE_CAP)
            .map_or(raw, |(end, _)| &raw[..end])
    } else {
        raw
    };
    redact_log_text(line).into_bytes()
}

fn now_millis() -> i64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_millis() as i64)
        .unwrap_or(0)
}

/// RFC3339 parse → epoch millis (the `new Date(isoString)` accept set that
/// the producers emit: ISO with offset).
fn parse_iso_millis(value: &str) -> Option<i64> {
    chrono::DateTime::parse_from_rfc3339(value)
        .ok()
        .map(|parsed| parsed.timestamp_millis())
}

fn iso_utc(millis: i64) -> String {
    use chrono::TimeZone;
    match chrono::Utc.timestamp_millis_opt(millis).single() {
        Some(moment) => moment.format("%Y-%m-%dT%H:%M:%S%.3fZ").to_string(),
        None => "1970-01-01T00:00:00.000Z".to_string(),
    }
}

/// The LOCAL calendar date of `millis` (the TS `dateStamp`).
fn local_date_stamp(millis: i64) -> String {
    use chrono::TimeZone;
    match chrono::Local.timestamp_millis_opt(millis).single() {
        Some(moment) => moment.format("%Y-%m-%d").to_string(),
        None => "1970-01-01".to_string(),
    }
}

/// `Date.UTC(y, m - 1, d)` for the retention arithmetic — both sides of the
/// comparison use the same local-Y/M/D-as-UTC interpretation, so the day
/// difference is exact.
fn utc_millis_of_local_date(millis: i64) -> i64 {
    use chrono::{Datelike, TimeZone};
    match chrono::Local.timestamp_millis_opt(millis).single() {
        Some(moment) => {
            let (y, m, d) = (moment.year() as i64, moment.month(), moment.day());
            days_from_civil(y, m, d) * 86_400_000
        }
        None => 0,
    }
}

/// Days since 1970-01-01 for a civil date (Howard Hinnant's algorithm) — the
/// `Date.UTC` equivalent without a timezone lookup.
fn days_from_civil(y: i64, m: u32, d: u32) -> i64 {
    let y = if m <= 2 { y - 1 } else { y };
    let era = if y >= 0 { y } else { y - 399 } / 400;
    let yoe = y - era * 400;
    let mp = (m as i64 + 9) % 12;
    let doy = (153 * mp + 2) / 5 + d as i64 - 1;
    let doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
    era * 146_097 + doe - 719_468
}

async fn consumer_loop(
    directory: PathBuf,
    max_file_bytes: u64,
    retention_days: i64,
    mut rx: mpsc::UnboundedReceiver<Request>,
) {
    let mut states: HashMap<PathBuf, FileLogState> = HashMap::new();
    let mut initialized = false;
    let mut failure: Option<LogWriteFailure> = None;
    while let Some(request) = rx.recv().await {
        match request {
            Request::Flush(reply) => {
                let _ = reply.send(failure.clone());
            }
            Request::Write {
                kind,
                at,
                data,
                permit: _permit,
            } => {
                let result = async {
                    if !initialized {
                        tokio::fs::create_dir_all(&directory)
                            .await
                            .map_err(|e| ("directory", e))?;
                        cleanup_expired(&directory, retention_days, at).await;
                        initialized = true;
                    }
                    let path = daily_path(&directory, kind, at);
                    let state = states
                        .entry(path.clone())
                        .or_insert(FileLogState { size: None });
                    append_limited(&path, &data, max_file_bytes, state)
                        .await
                        .map_err(|e| ("write", e))
                }
                .await;
                if let Err((stage, error)) = result {
                    // A directory may disappear, or a failed append may have
                    // partially written. Re-probe before the next record.
                    if error.kind() == io::ErrorKind::NotFound {
                        initialized = false;
                    }
                    states.clear();
                    failure = Some(LogWriteFailure {
                        failed_writes: failure
                            .as_ref()
                            .map_or(1, |f| f.failed_writes.saturating_add(1)),
                        last_at: iso_utc(at),
                        stream: kind.prefix(),
                        stage,
                        os_code: error.raw_os_error(),
                    });
                }
            }
        }
    }
}

fn daily_path(directory: &Path, kind: FileLogKind, millis: i64) -> PathBuf {
    directory.join(format!(
        "{}-{}.log",
        kind.prefix(),
        local_date_stamp(millis)
    ))
}

async fn cleanup_expired(directory: &Path, retention_days: i64, now_millis: i64) {
    let today = utc_millis_of_local_date(now_millis);
    let max_age = retention_days * 86_400_000;
    let Ok(mut entries) = tokio::fs::read_dir(directory).await else {
        return;
    };
    while let Ok(Some(entry)) = entries.next_entry().await {
        let name = entry.file_name().to_string_lossy().to_string();
        let Some(stamp) = parse_log_file_stamp(&name) else {
            continue;
        };
        if today - stamp < max_age {
            continue;
        }
        let _ = tokio::fs::remove_file(entry.path()).await;
    }
}

/// `^(app|core|substore)-(\d{4})-(\d{2})-(\d{2})\.log$` → `Date.UTC` millis.
fn parse_log_file_stamp(name: &str) -> Option<i64> {
    let pattern = regex::Regex::new(r"^(app|core|substore)-(\d{4})-(\d{2})-(\d{2})\.log$")
        .expect("log file pattern compiles");
    let captures = pattern.captures(name)?;
    let year: i64 = captures.get(2)?.as_str().parse().ok()?;
    let month: u32 = captures.get(3)?.as_str().parse().ok()?;
    let day: u32 = captures.get(4)?.as_str().parse().ok()?;
    if !(1..=12).contains(&month) || !(1..=31).contains(&day) {
        return None;
    }
    Some(days_from_civil(year, month, day) * 86_400_000)
}

async fn append_limited(
    path: &Path,
    data: &[u8],
    max_file_bytes: u64,
    state: &mut FileLogState,
) -> io::Result<()> {
    if data.is_empty() {
        return Ok(());
    }
    if data.len() as u64 >= max_file_bytes {
        // A single line at/over the cap: keep only its tail.
        let start = data.len() - max_file_bytes as usize;
        tokio::fs::write(path, &data[start..]).await?;
        state.size = Some(max_file_bytes);
        return Ok(());
    }
    let size = match state.size {
        Some(size) => size,
        None => match tokio::fs::metadata(path).await {
            Ok(meta) => meta.len(),
            Err(e) if e.kind() == io::ErrorKind::NotFound => 0,
            Err(e) => return Err(e),
        },
    };
    if size.saturating_add(data.len() as u64) <= max_file_bytes {
        use tokio::io::AsyncWriteExt;
        // Only retry opening. A write or flush error can follow a partial
        // append; replaying the entire record would duplicate evidence.
        let mut attempt = 0;
        let mut file = loop {
            match tokio::fs::OpenOptions::new()
                .create(true)
                .append(true)
                .open(path)
                .await
            {
                Ok(file) => break file,
                Err(_) if attempt < 3 => {
                    attempt += 1;
                    tokio::time::sleep(std::time::Duration::from_millis(5 * attempt)).await;
                }
                Err(e) => return Err(e),
            }
        };
        file.write_all(data).await?;
        file.flush().await?;
        state.size = Some(size + data.len() as u64);
        return Ok(());
    }
    // Over the cap: retain the newest 50% budget around the incoming line and
    // prepend the truncation marker (the TS `readTail` + concat contract).
    let retain_budget = (max_file_bytes as f64 * RETAIN_RATIO).floor() as u64;
    let keep_bytes = retain_budget
        .saturating_sub(TRUNCATE_MARKER.len() as u64)
        .saturating_sub(data.len() as u64);
    let mut replacement = read_tail(path, keep_bytes).await?;
    replacement.extend_from_slice(TRUNCATE_MARKER);
    replacement.extend_from_slice(data);
    if replacement.len() as u64 > max_file_bytes {
        let start = replacement.len() - max_file_bytes as usize;
        replacement = replacement[start..].to_vec();
    }
    let replaced_len = replacement.len() as u64;
    tokio::fs::write(path, &replacement).await?;
    state.size = Some(replaced_len);
    Ok(())
}

async fn read_tail(path: &Path, bytes: u64) -> io::Result<Vec<u8>> {
    use tokio::io::{AsyncReadExt, AsyncSeekExt};
    if bytes == 0 {
        return Ok(Vec::new());
    }
    let mut file = tokio::fs::File::open(path).await?;
    let size = file.metadata().await?.len();
    let read_size = size.min(bytes);
    file.seek(io::SeekFrom::Start(size - read_size)).await?;
    let mut buffer = vec![0u8; read_size as usize];
    file.read_exact(&mut buffer).await?;
    Ok(buffer)
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    const FIXED_NOW: i64 = 1_704_067_200_000; // 2024-01-01T00:00:00.000Z UTC

    #[test]
    fn diagnostic_lines_keep_their_module_tag() {
        assert_eq!(
            split_module_tag("[session-end] direct proxy restore: restored"),
            ("session-end", "direct proxy restore: restored")
        );
        assert_eq!(split_module_tag("no tag here"), ("runtime", "no tag here"));
        assert_eq!(split_module_tag("[] empty"), ("runtime", "[] empty"));
        assert_eq!(
            split_module_tag("[unclosed tag"),
            ("runtime", "[unclosed tag")
        );
    }

    fn fixed_clock() -> NowFn {
        Box::new(|| FIXED_NOW)
    }

    fn service_in(_name: &str) -> (tempfile::TempDir, Arc<FileLogService>) {
        let temp = tempfile::TempDir::new().unwrap();
        let service = FileLogService::with_options(
            temp.path().to_path_buf(),
            DEFAULT_MAX_FILE_BYTES,
            DEFAULT_RETENTION_DAYS,
            fixed_clock(),
        );
        (temp, service)
    }

    #[tokio::test]
    async fn log_socket_waits_for_storage_without_blocking_app_or_dropping_records() {
        let temp = tempfile::tempdir().unwrap();
        let service = FileLogService::new(temp.path().to_owned());
        let held = service
            .stream_budget
            .clone()
            .acquire_many_owned(STREAM_BUDGET as u32)
            .await
            .unwrap();
        let message = json!({"payload":"after storage recovers"});
        let mut pending = Box::pin(service.write_stream(&message));
        assert!(
            tokio::time::timeout(std::time::Duration::from_millis(10), &mut pending)
                .await
                .is_err()
        );
        service.write_app(FileLogLevel::Info, "not blocked", "app");
        assert!(service.flush().await.unwrap().is_none());
        assert!(!service.path_for(FileLogKind::Core).exists());
        drop(held);
        pending.await;
        assert!(service.flush().await.unwrap().is_none());
        assert!(std::fs::read_to_string(service.path_for(FileLogKind::Core))
            .unwrap()
            .contains("after storage recovers"));
        assert_eq!(service.stream_budget.available_permits(), STREAM_BUDGET);
    }

    #[tokio::test]
    async fn app_core_substore_lines_follow_the_ts_format() {
        let (_temp, service) = service_in("format");
        service.write_app(
            FileLogLevel::Info,
            "version=1.2.3 platform=linux arch=x64",
            "startup",
        );
        service.write_core(&json!({ "type": "info", "payload": "  message body  \n" }));
        service.write_core(&json!({
            "type": "warning",
            "time": "2023-06-05T04:05:06.789Z",
            "message": "from the message field"
        }));
        service.write_core(&json!({ "level": "error", "message": "no type" }));
        service.write_substore("stderr", "boom\n");
        service.write_substore("stdout", "ready");
        assert!(service.flush().await.unwrap().is_none());

        let app_path = service.path_for(FileLogKind::App);
        let app = std::fs::read_to_string(app_path).unwrap();
        assert_eq!(
            app,
            "[2024-01-01T00:00:00.000Z] [INFO] [startup] version=1.2.3 platform=linux arch=x64\n"
        );
        let core = std::fs::read_to_string(service.path_for(FileLogKind::Core)).unwrap();
        // The TS `trimEnd()` keeps LEADING whitespace — parity holds.
        assert_eq!(
            core,
            "[2024-01-01T00:00:00.000Z] [INFO]   message body\n\
             [2023-06-05T04:05:06.789Z] [WARNING] from the message field\n\
             [2024-01-01T00:00:00.000Z] [ERROR] no type\n"
        );
        let substore = std::fs::read_to_string(service.path_for(FileLogKind::Substore)).unwrap();
        assert_eq!(
            substore,
            "[2024-01-01T00:00:00.000Z] [ERROR] boom\n[2024-01-01T00:00:00.000Z] [INFO] ready\n"
        );
    }

    #[tokio::test]
    async fn lines_are_redacted_before_they_land() {
        let (_temp, service) = service_in("redact");
        let secret = "a".repeat(64);
        service.write_app(
            FileLogLevel::Info,
            &format!("dial Bearer abc123 secret={secret}"),
            "app",
        );
        assert!(service.flush().await.unwrap().is_none());
        let contents = std::fs::read_to_string(service.path_for(FileLogKind::App)).unwrap();
        assert!(contents.contains("Bearer [REDACTED]"), "{contents}");
        assert!(contents.contains("[REDACTED]"), "{contents}");
        assert!(!contents.contains(&secret), "{contents}");
    }

    #[tokio::test]
    async fn oversize_lines_are_capped_at_64_kib() {
        let (_temp, service) = service_in("cap");
        let payload = "x".repeat(200_000);
        service.write_core(&json!({ "type": "info", "payload": payload }));
        assert!(service.flush().await.unwrap().is_none());
        let path = service.path_for(FileLogKind::Core);
        let contents = std::fs::read_to_string(path).unwrap();
        // The `raw.slice(0, 64 * 1024)` cap covers the whole rendered line
        // (stamp + level prefix included), so the trailing newline is cut.
        assert_eq!(contents.len(), LINE_CAP);
        assert!(contents.starts_with("[2024-01-01T00:00:00.000Z] [INFO] "));
        assert!(contents.ends_with("xxxx"));
    }

    #[tokio::test]
    async fn file_cap_retains_the_tail_with_the_marker() {
        let temp = tempfile::TempDir::new().unwrap();
        let service = FileLogService::with_options(
            temp.path().to_path_buf(),
            200,
            DEFAULT_RETENTION_DAYS,
            fixed_clock(),
        );
        for index in 0..8 {
            service.write_app(
                FileLogLevel::Info,
                &format!("line-{index:0>10}-padding"),
                "app",
            );
        }
        assert!(service.flush().await.unwrap().is_none());
        let path = service.path_for(FileLogKind::App);
        let contents = tokio::fs::read(&path).await.unwrap();
        assert!(contents.len() as u64 <= 200, "{}", contents.len());
        let text = String::from_utf8(contents).unwrap();
        assert!(
            text.contains(
                "[LOG] Earlier entries were removed because the file size limit was reached."
            ),
            "{text}"
        );
        // The newest line survived the rotation.
        assert!(text.contains("line-0000000007"), "{text}");
        // A following append updates the cached size instead of re-reading.
        service.write_app(FileLogLevel::Info, "after", "app");
        assert!(service.flush().await.unwrap().is_none());
        let text = std::fs::read_to_string(path).unwrap();
        assert!(text.contains("after"), "{text}");
    }

    #[tokio::test]
    async fn retention_removes_files_older_than_the_window() {
        let temp = tempfile::TempDir::new().unwrap();
        let directory = temp.path().to_path_buf();
        // An 8-day-old file (retention: 7 days) and a same-day file.
        std::fs::write(directory.join("app-2023-12-24.log"), "old\n").unwrap();
        std::fs::write(directory.join("app-2024-01-01.log"), "today\n").unwrap();
        // A non-log file must survive untouched.
        std::fs::write(directory.join("app-2023-12-24.log.bak"), "keep\n").unwrap();
        let service = FileLogService::with_options(
            directory.clone(),
            DEFAULT_MAX_FILE_BYTES,
            7,
            fixed_clock(),
        );
        service.write_app(FileLogLevel::Info, "trigger initialize", "app");
        assert!(service.flush().await.unwrap().is_none());
        assert!(!directory.join("app-2023-12-24.log").exists());
        assert!(directory.join("app-2024-01-01.log").exists());
        assert!(directory.join("app-2023-12-24.log.bak").exists());
    }

    #[tokio::test]
    async fn flush_preserves_single_producer_order() {
        let (_temp, service) = service_in("order");
        for index in 0..50 {
            service.write_app(FileLogLevel::Info, &format!("entry-{index}"), "app");
        }
        assert!(service.flush().await.unwrap().is_none());
        let contents = std::fs::read_to_string(service.path_for(FileLogKind::App)).unwrap();
        let lines: Vec<&str> = contents.lines().collect();
        assert_eq!(lines.len(), 50);
        for (index, line) in lines.iter().enumerate() {
            assert!(line.contains(&format!("entry-{index}")), "{line}");
        }
    }

    #[tokio::test(flavor = "multi_thread", worker_threads = 2)]
    async fn parallel_flushes_observe_all_completed_producers() {
        let (_temp, service) = service_in("parallel");
        let mut producers = Vec::new();
        let start = Arc::new(tokio::sync::Barrier::new(4));
        for worker in 0..4 {
            let service = service.clone();
            let start = start.clone();
            producers.push(tokio::spawn(async move {
                start.wait().await;
                for line in 0..8 {
                    service.write_app(FileLogLevel::Info, &format!("w{worker}:{line}"), "test");
                }
                assert!(service.flush().await.unwrap().is_none());
            }));
        }
        for producer in producers {
            producer.await.unwrap();
        }
        let text = std::fs::read_to_string(service.path_for(FileLogKind::App)).unwrap();
        assert_eq!(text.lines().count(), 32);
        for worker in 0..4 {
            let actual: Vec<_> = text
                .lines()
                .filter_map(|line| line.split_once(&format!("w{worker}:")).map(|(_, n)| n))
                .collect();
            assert_eq!(actual, ["0", "1", "2", "3", "4", "5", "6", "7"]);
        }
        assert_eq!(
            Arc::strong_count(&service),
            1,
            "the consumer can't keep its own sender alive"
        );
    }

    #[tokio::test]
    async fn a_failed_append_is_not_acknowledged_as_written() {
        let (_temp, service) = service_in("append");
        let path = service.path_for(FileLogKind::App);
        std::fs::create_dir(&path).unwrap();
        service.write_app(FileLogLevel::Error, "not appended", "app");
        let failure = service.flush().await.unwrap().unwrap();
        assert_eq!(failure.stage, "write");
        assert_eq!(failure.failed_writes, 1);
        std::fs::remove_dir(&path).unwrap();
        service.write_app(FileLogLevel::Info, "now appended", "app");
        assert_eq!(service.flush().await.unwrap().unwrap().failed_writes, 1);
        assert!(std::fs::read_to_string(path)
            .unwrap()
            .contains("now appended"));
    }

    #[tokio::test]
    async fn burst_writes_land_every_line() {
        // A completed barrier must make the line visible without polling.
        for round in 0..300 {
            let temp = tempfile::TempDir::new().unwrap();
            let service = FileLogService::with_options(
                temp.path().to_path_buf(),
                DEFAULT_MAX_FILE_BYTES,
                DEFAULT_RETENTION_DAYS,
                fixed_clock(),
            );
            let secret = "a".repeat(64);
            service.write_app(
                FileLogLevel::Info,
                &format!("round-{round} dial Bearer abc123 secret={secret}"),
                "app",
            );
            assert!(service.flush().await.unwrap().is_none());
            let path = service.path_for(FileLogKind::App);
            let contents = std::fs::read_to_string(path).unwrap();
            assert!(
                contents.contains("Bearer [REDACTED]"),
                "round {round}: lost the line: {contents:?}"
            );
            assert!(!contents.contains(&secret), "round {round}: {contents:?}");
        }
    }

    #[test]
    fn log_file_stamp_parses_only_daily_files() {
        assert_eq!(
            parse_log_file_stamp("app-2024-01-01.log"),
            Some(1704067200000)
        );
        assert!(parse_log_file_stamp("core-2024-12-31.log").is_some());
        assert_eq!(parse_log_file_stamp("app-2024-13-01.log"), None);
        assert_eq!(parse_log_file_stamp("app-2024-01-01.log.bak"), None);
        assert_eq!(parse_log_file_stamp("unrelated.txt"), None);
    }
}

#[cfg(test)]
mod stress {
    use super::*;

    /// Reproduces the flush-visibility flake: 200 ordered writes, one flush,
    /// then read — repeated across sequential services like the suite does.
    /// `#[ignore]` by default: 20 rounds x 200 writes x the FD-pressure
    /// retry budget takes ~85s on a loaded host; run explicitly with
    /// `cargo test --lib stress -- --ignored` when touching the consumer.
    #[tokio::test]
    #[ignore]
    async fn flush_visibility_under_burst() {
        for round in 0..20 {
            let temp = tempfile::TempDir::new().unwrap();
            let service = FileLogService::with_options(
                temp.path().to_path_buf(),
                DEFAULT_MAX_FILE_BYTES,
                DEFAULT_RETENTION_DAYS,
                Box::new(|| 1_704_067_200_000),
            );
            for index in 0..200 {
                service.write_app(
                    FileLogLevel::Info,
                    &format!("stress-{round}-{index}"),
                    "app",
                );
            }
            assert!(service.flush().await.unwrap().is_none());
            let path = service.path_for(FileLogKind::App);
            let contents = std::fs::read_to_string(path).unwrap();
            let lines = contents.lines().count();
            assert_eq!(
                lines,
                200,
                "round {round} saw {lines} lines: missing {:?}",
                {
                    let present: Vec<&str> = contents.lines().collect();
                    (0..200)
                        .filter(|index| {
                            !present
                                .iter()
                                .any(|line| line.contains(&format!("stress-{round}-{index}")))
                        })
                        .take(5)
                        .collect::<Vec<_>>()
                }
            );
        }
    }
}
