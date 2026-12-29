//! Fixed diagnostic fields only. Log text, secrets and destinations never cross IPC.
use crate::{
    enhancements::ModelStores, kernel::KernelServices, paths::AppPaths, settings::SettingsStore,
    system_proxy::SystemProxyService, tun::TunCoordinator,
};
use serde_json::{json, Value};
use std::{
    io::{Read, Seek, SeekFrom},
    path::Path,
};

pub fn initialize() {
    crate::startup_timeline::initialize();
}
fn now() -> String {
    chrono::Utc::now().to_rfc3339_opts(chrono::SecondsFormat::Millis, true)
}

// Preserve first-rule priority even if a later rule matches earlier in the
// line. Build one classifier per export, not several regexes per warning.
fn error_classifier() -> impl Fn(&str) -> &'static str {
    const RULES: [(&str, &str); 7] = [
        (
            "controller-auth",
            "controller secret mismatch|PROTOCOL_ERROR:UNAUTHORIZED",
        ),
        (
            "controller-unreachable",
            "UPSTREAM_UNREACHABLE|controller unreachable",
        ),
        (
            "kernel-start",
            r"KERNEL_START|KERNEL_SPAWN|\[kernel\]|\[startup-restore\] kernel",
        ),
        ("tun", r"(?i)\[tun\]|TUN_|TUN mode"),
        ("system-proxy", r"\[system-proxy\]|SYSTEM_PROXY"),
        ("subscription", r"(?i)\[profiles\]|subscription|provider"),
        (
            "update",
            r"(?i)\[updates\]|Cannot download|ERR_CONNECTION_ABORTED",
        ),
    ];
    let set = regex::RegexSet::new(RULES.map(|(_, pattern)| pattern)).unwrap();
    move |line| {
        set.matches(line)
            .iter()
            .next()
            .map_or("other", |i| RULES[i].0)
    }
}

/// True means at least one daily log could not be read. Preserve the rest.
fn recent_errors(root: &Path) -> (Value, bool) {
    let pattern = regex::Regex::new(r"^app-\d{4}-\d{2}-\d{2}\.log$").unwrap();
    let Ok(entries) = std::fs::read_dir(root) else {
        return (json!([]), true);
    };
    let mut incomplete = false;
    let mut names = Vec::new();
    for entry in entries {
        let Ok(entry) = entry else {
            incomplete = true;
            continue;
        };
        let Ok(name) = entry.file_name().into_string() else {
            continue;
        };
        if pattern.is_match(&name) {
            names.push(name);
        }
    }
    names.sort();
    names.reverse();
    names.truncate(2);
    let warning = regex::Regex::new(r"\[(?:ERROR|WARN|WARNING)\]").unwrap();
    let classify = error_classifier();
    let mut categories: Vec<(&str, (usize, Option<String>))> = Vec::new();
    for name in names {
        let path = root.join(name);
        let Ok(info) = std::fs::symlink_metadata(&path) else {
            incomplete = true;
            continue;
        };
        if info.file_type().is_symlink() || !info.is_file() {
            continue;
        }
        let mut bytes = Vec::new();
        let read = std::fs::File::open(&path).and_then(|mut file| {
            file.seek(SeekFrom::Start(info.len().saturating_sub(256 * 1024)))?;
            file.take(256 * 1024).read_to_end(&mut bytes)
        });
        if read.is_err() {
            incomplete = true;
            continue;
        }
        for line in String::from_utf8_lossy(&bytes).lines() {
            if !warning.is_match(line) {
                continue;
            }
            // Only a fixed category and a parsed, re-encoded timestamp can
            // leave this function. Never copy the message or a raw capture.
            let category = classify(line);
            let at = line
                .strip_prefix('[')
                .and_then(|line| line.split_once(']'))
                .and_then(|(stamp, _)| chrono::DateTime::parse_from_rfc3339(stamp).ok())
                .map(|d| {
                    d.to_utc()
                        .to_rfc3339_opts(chrono::SecondsFormat::Millis, true)
                });
            let index = categories
                .iter()
                .position(|(name, _)| *name == category)
                .unwrap_or_else(|| {
                    categories.push((category, (0, None)));
                    categories.len() - 1
                });
            let entry = &mut categories[index].1;
            entry.0 += 1;
            if at > entry.1 {
                entry.1 = at;
            }
        }
    }
    let counts = categories.into_iter().map(|(category, (count, last_at))| {
        json!({"category": category, "count": count, "lastAt": last_at})
    }).collect();
    (Value::Array(counts), incomplete)
}

async fn collect_logs(
    service: Option<&crate::file_log::FileLogService>,
    dir: Option<std::path::PathBuf>,
    warnings: &mut Vec<&'static str>,
) -> (Value, Option<crate::file_log::LogWriteFailure>) {
    let mut failure = None;
    if let Some(service) = service {
        match service.flush().await {
            Ok(None) => {}
            Ok(Some(last)) => {
                warnings.push("log-write-failed");
                failure = Some(last);
            }
            Err(reason) => warnings.push(reason),
        }
    }
    let (errors, incomplete) = match dir {
        Some(path) => tokio::task::spawn_blocking(move || recent_errors(&path))
            .await
            .unwrap_or_else(|_| (json!([]), true)),
        None => (json!([]), true),
    };
    if incomplete {
        warnings.push("app-log-summary-unavailable");
    }
    (errors, failure)
}

fn unavailable_host(ports: &Value) -> Value {
    json!({"startupTask":{"state":"unavailable","lastRunAt":null,"lastResult":null},"coreService":"unavailable",
        "tunAdapterPresent":null,"systemProxyRegistry":{"enabled":null,"target":"unavailable","port":null},"ports":ports})
}

#[cfg(any(windows, test))]
fn normalize_host(raw: &Value, ports: &Value) -> Value {
    let mut host = unavailable_host(ports);
    let task = raw["startupTask"]["state"].as_str().unwrap_or_default();
    if ["enabled", "disabled", "missing"].contains(&task) {
        host["startupTask"]["state"] = json!(task);
    }
    host["startupTask"]["lastRunAt"] = raw["startupTask"]["lastRunAt"]
        .as_str()
        .and_then(|at| chrono::DateTime::parse_from_rfc3339(at).ok())
        .map(|at| {
            json!(at
                .to_utc()
                .to_rfc3339_opts(chrono::SecondsFormat::Millis, true))
        })
        .unwrap_or(Value::Null);
    host["startupTask"]["lastResult"] = raw["startupTask"]["lastResult"]
        .as_i64()
        .map_or(Value::Null, |n| json!(n));
    let service = raw["coreService"].as_str().unwrap_or_default();
    if ["running", "stopped", "starting", "missing"].contains(&service) {
        host["coreService"] = json!(service);
    }
    host["tunAdapterPresent"] = raw["tunAdapterPresent"]
        .as_bool()
        .map_or(Value::Null, |b| json!(b));
    let registry = &raw["systemProxyRegistry"];
    host["systemProxyRegistry"]["enabled"] = registry["enabled"]
        .as_bool()
        .map_or(Value::Null, |b| json!(b));
    let target = registry["target"].as_str().unwrap_or_default();
    if ["loopback", "external", "none"].contains(&target) {
        host["systemProxyRegistry"]["target"] = json!(target);
    }
    host["systemProxyRegistry"]["port"] = registry["port"]
        .as_u64()
        .filter(|p| (1..=65535).contains(p))
        .map_or(Value::Null, |n| json!(n));
    host
}

#[cfg(windows)]
async fn host(device: &str, ports: &Value) -> Value {
    use tokio::io::AsyncReadExt;
    // All executable/script text is fixed. Untrusted device/brand strings are
    // environment values, never executable PowerShell interpolation.
    const SCRIPT: &str = r#"
$taskState='missing';$lastRun=$null;$lastResult=$null
try {$task=Get-ScheduledTask -TaskName $env:MURGE_DIAG_TASK -ErrorAction Stop;$taskState=if($task.Settings.Enabled){'enabled'}else{'disabled'};$info=Get-ScheduledTaskInfo -TaskName $env:MURGE_DIAG_TASK -ErrorAction Stop;if($info.LastRunTime.Year -gt 2000){$lastRun=$info.LastRunTime.ToUniversalTime().ToString('o')};$lastResult=[int]$info.LastTaskResult}catch{$taskState=if($_.FullyQualifiedErrorId -like '*NoMatching*'){'missing'}else{'unavailable'}}
$service='missing';try{$service=(Get-Service -Name $env:MURGE_DIAG_SERVICE -ErrorAction Stop).Status.ToString().ToLowerInvariant()}catch{$service=if($_.FullyQualifiedErrorId -like '*NoServiceFoundForGivenName*'){'missing'}else{'unavailable'}}
$adapter=$null;try{if($env:MURGE_DIAG_DEVICE){$null=Get-NetAdapter -Name $env:MURGE_DIAG_DEVICE -ErrorAction Stop;$adapter=$true}}catch{$adapter=if($_.FullyQualifiedErrorId -like '*NoMatching*' -or $_.FullyQualifiedErrorId -like '*NotFound*'){$false}else{$null}}
$registry=@{enabled=$null;target='unavailable';port=$null};try{$p=Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings' -ErrorAction Stop;$enabled=$p.ProxyEnable -eq 1;$target='none';$port=$null;if($enabled){$target='external';if($p.ProxyServer -match '^(?:http=|https=)?127\.0\.0\.1:(\d{1,5})$'){$port=[int]$Matches[1];if($port -gt 0 -and $port -le 65535){$target='loopback'}else{$port=$null}}};$registry=@{enabled=$enabled;target=$target;port=$port}}catch{}
@{startupTask=@{state=$taskState;lastRunAt=$lastRun;lastResult=$lastResult};coreService=$service;tunAdapterPresent=$adapter;systemProxyRegistry=$registry}|ConvertTo-Json -Depth 6 -Compress
"#;
    let Ok(brand) = crate::brand::load_brand() else {
        return unavailable_host(ports);
    };
    let service = crate::tun_service::tun_service_identity(&brand.app_id).service_name;
    let operation = async {
        let mut child = tokio::process::Command::new("powershell.exe")
            .args(["-NoProfile", "-NonInteractive", "-Command", SCRIPT])
            .env("MURGE_DIAG_TASK", brand.app_id)
            .env("MURGE_DIAG_SERVICE", service)
            .env("MURGE_DIAG_DEVICE", device)
            .creation_flags(0x08000000)
            .stdout(std::process::Stdio::piped())
            .stderr(std::process::Stdio::null())
            .kill_on_drop(true)
            .spawn()
            .ok()?;
        let mut bytes = Vec::new();
        child
            .stdout
            .take()?
            .take(16385)
            .read_to_end(&mut bytes)
            .await
            .ok()?;
        if bytes.len() > 16384 || !child.wait().await.ok()?.success() {
            return None;
        }
        serde_json::from_slice::<Value>(&bytes).ok()
    };
    let raw = tokio::time::timeout(std::time::Duration::from_secs(7), operation)
        .await
        .ok()
        .flatten()
        .unwrap_or_else(|| unavailable_host(ports));
    normalize_host(&raw, ports)
}

#[cfg(not(windows))]
async fn host(_: &str, ports: &Value) -> Value {
    unavailable_host(ports)
}

/// Only selectors with a single reported target have a meaningful current path.
/// Never infer a route from the first child, the group's name or a latency sample.
pub(crate) fn global_route(proxies: &Value) -> Value {
    let mut path = Vec::new();
    let mut name = "GLOBAL";
    let mut outcome = "unknown";
    while path.len() < 32 && !path.contains(&name) {
        path.push(name);
        let proxy = &proxies[name];
        let Some(kind) = proxy["type"].as_str() else {
            break;
        };
        match kind.to_ascii_lowercase().as_str() {
            "selector" | "urltest" | "fallback" | "smart" => {
                let Some(next) = proxy["now"].as_str().filter(|s| !s.is_empty()) else {
                    break;
                };
                name = next;
            }
            "loadbalance" | "relay" | "pass" | "" => break,
            _ if proxy["all"].is_array() || name == "GLOBAL" => break,
            kind => {
                outcome = match kind {
                    "direct" => "direct",
                    "reject" | "rejectdrop" => "reject",
                    _ => "node",
                };
                break;
            }
        }
    }
    json!({"path":path,"outcome":outcome})
}

/// Read the native TCP listener tables independently of PowerShell, which
/// can time out or fail to load the NetTCPIP provider. Export only port
/// numbers already requested by diagnostics and their owning PIDs.
#[cfg(windows)]
fn with_listeners(mut ports: Value, kernel_pid: Option<u64>) -> Value {
    use std::mem::{offset_of, size_of};
    use windows::Win32::{
        Foundation::{ERROR_INSUFFICIENT_BUFFER, NO_ERROR},
        NetworkManagement::IpHelper::{
            GetExtendedTcpTable, MIB_TCP6ROW_OWNER_PID, MIB_TCPROW_OWNER_PID,
            TCP_TABLE_OWNER_PID_LISTENER,
        },
        Networking::WinSock::{AF_INET, AF_INET6},
    };

    fn table(family: u16) -> Option<Vec<u32>> {
        let mut size = 16 * 1024u32;
        for _ in 0..4 {
            // Both MIB tables are a DWORD count followed by DWORD-aligned rows.
            let mut data = vec![0u32; (size as usize).div_ceil(4)];
            // SAFETY: the aligned, initialized buffer holds at least size bytes.
            // The API only writes into it during this call.
            let rc = unsafe {
                GetExtendedTcpTable(
                    Some(data.as_mut_ptr().cast()),
                    &mut size,
                    false,
                    u32::from(family),
                    TCP_TABLE_OWNER_PID_LISTENER,
                    0,
                )
            };
            if rc == NO_ERROR.0 {
                return Some(data);
            }
            if rc != ERROR_INSUFFICIENT_BUFFER.0 || size > 16 * 1024 * 1024 {
                break;
            }
        }
        None
    }

    let mut owners = std::collections::BTreeMap::<u16, std::collections::BTreeSet<u32>>::new();
    let mut complete = true;
    for (family, stride, port, pid) in [
        (
            AF_INET,
            size_of::<MIB_TCPROW_OWNER_PID>(),
            offset_of!(MIB_TCPROW_OWNER_PID, dwLocalPort),
            offset_of!(MIB_TCPROW_OWNER_PID, dwOwningPid),
        ),
        (
            AF_INET6,
            size_of::<MIB_TCP6ROW_OWNER_PID>(),
            offset_of!(MIB_TCP6ROW_OWNER_PID, dwLocalPort),
            offset_of!(MIB_TCP6ROW_OWNER_PID, dwOwningPid),
        ),
    ] {
        let Some(data) = table(family.0) else {
            complete = false;
            continue;
        };
        let count = data[0] as usize;
        let rows = data[1..].chunks_exact(stride / 4);
        if count > rows.len() {
            complete = false;
            continue;
        }
        for row in rows.take(count) {
            let number = u16::from_be(row[port / 4] as u16);
            owners.entry(number).or_default().insert(row[pid / 4]);
        }
    }
    if let Some(items) = ports.as_array_mut() {
        for item in items {
            let number = item["port"].as_u64().unwrap_or_default() as u16;
            let ids = owners.get(&number);
            if let Some(ids) = ids {
                item["ownerPids"] = json!(ids);
            }
            if let Some(pid) = kernel_pid {
                let owned = ids.is_some_and(|ids| ids.contains(&(pid as u32)));
                if owned || complete {
                    item["ownedByKernel"] = json!(owned);
                }
            }
        }
    }
    ports
}

fn diagnostic_ports(core: &Value, live: &Value) -> Value {
    let mut ports = vec![];
    for (label, key, upstream) in [
        ("mixed", "mixedPort", "mixed-port"),
        ("http", "httpPort", "port"),
        ("socks", "socksPort", "socks-port"),
        ("controller", "controllerPort", "external-controller"),
    ] {
        let saved = core[key].as_u64();
        let running = live[upstream].as_u64();
        for port in [saved, running.filter(|p| Some(*p) != saved)]
            .into_iter()
            .flatten()
        {
            if (1..=65535).contains(&port) {
                ports.push(json!({"label":label,"port":port,"ownerPids":[],"ownedByKernel":null}));
            }
        }
    }
    Value::Array(ports)
}

pub async fn collect(
    paths: &AppPaths,
    settings: &SettingsStore,
    models: &ModelStores,
    kernel: &KernelServices,
    proxy: &SystemProxyService,
    tun: &TunCoordinator,
) -> Value {
    let kernel = kernel.get_status_value();
    let proxy = proxy.get_status_value();
    let tun = tun.get_status_value();
    let settings = settings.get();
    let core = crate::enhancements::coerce_core_settings(&models.core.get());
    let config = crate::enhancements::coerce_tun_config(&models.tun_config.get());
    let live = if kernel["phase"] == "running" {
        match crate::mihomo::MihomoClient::new(
            core["controllerPort"].as_i64().unwrap_or(9090),
            core["controllerSecret"].as_str().unwrap_or_default(),
        ) {
            Ok(client) => {
                tokio::time::timeout(std::time::Duration::from_secs(2), client.get_config())
                    .await
                    .ok()
                    .and_then(Result::ok)
                    .unwrap_or_default()
            }
            Err(_) => Value::Null,
        }
    } else {
        Value::Null
    };
    let ports = diagnostic_ports(&core, &live);
    #[cfg(windows)]
    let ports = with_listeners(ports, kernel["pid"].as_u64());
    let host = host(
        live["tun"]["device"]
            .as_str()
            .or_else(|| config["device"].as_str())
            .unwrap_or_default(),
        &ports,
    )
    .await;
    let mut warnings = Vec::new();
    if kernel["phase"] == "running" && !live.is_object() {
        warnings.push("controller-readback-unavailable");
    }
    if host["coreService"] == "unavailable"
        || host["startupTask"]["state"] == "unavailable"
        || host["systemProxyRegistry"]["target"] == "unavailable"
    {
        warnings.push("host-inspection-unavailable");
    }
    let dir = crate::file_log::log_directory()
        .or_else(|| paths.app_data_root.as_ref().map(|root| root.join("logs")));
    let (errors, failure) = collect_logs(
        crate::file_log::installed_service().as_deref(),
        dir,
        &mut warnings,
    )
    .await;
    json!({"schemaVersion":1,"generatedAt":now(),"app":{"version":env!("CARGO_PKG_VERSION"),
        "platform":if cfg!(windows){"win32"}else if cfg!(target_os="macos"){"darwin"}else{"linux"},
        "arch":if cfg!(target_arch="x86_64"){"x64"}else if cfg!(target_arch="aarch64"){"arm64"}else{std::env::consts::ARCH}},
        "startup":crate::startup_timeline::snapshot(),
        "runtime":{"kernel":{"phase":kernel["phase"],"pid":kernel["pid"]},
        "mode":live["mode"].as_str().filter(|m| matches!(*m, "global"|"rule"|"direct")),
        "findProcessMode":live["find-process-mode"].as_str().filter(|m| crate::enhancements::FIND_PROCESS_MODES.contains(m)),
        "saved":{"enabled":core["enabled"].as_bool(),"mixedPort":core["mixedPort"].as_u64(),
            "httpPort":core["httpPort"].as_u64(),"socksPort":core["socksPort"].as_u64(),
            "controllerPort":core["controllerPort"].as_u64()},
        "ports":{"mixed":live["mixed-port"].as_u64(),"http":live["port"].as_u64(),
            "socks":live["socks-port"].as_u64(),
            "controller":if live.is_object() { core["controllerPort"].as_u64() } else { None }},
        "systemProxy":{"desired":settings.system_proxy_desired,"phase":proxy["phase"],"port":proxy["port"]},
        "tun":{"desired":settings.tun_desired,"phase":tun["phase"]}},"host":host,
        "recentErrors":errors,"collectionWarnings":warnings,"logWriteFailure":failure,
        "privacy":"No raw logs, configuration, subscription URLs, controller secrets, domains or destinations are included."})
}

#[cfg(test)]
mod tests {
    use super::*;

    #[cfg(windows)]
    #[test]
    fn windows_reports_each_listener_even_when_the_saved_port_differs() {
        let first = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        let second = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        let saved = first.local_addr().unwrap().port();
        let running = second.local_addr().unwrap().port();
        let ports = diagnostic_ports(&json!({"mixedPort":saved}), &json!({"mixed-port":running}));
        let pid = json!(std::process::id());
        let ports = with_listeners(ports, pid.as_u64());
        // Optional PowerShell fields can be unavailable without losing
        // listener ownership obtained from the native table.
        let report = normalize_host(&Value::Null, &ports);
        for (index, port) in [saved, running].iter().enumerate() {
            let row = &report["ports"][index];
            assert_eq!(row["port"], *port);
            assert_eq!(row["ownedByKernel"], true, "{row}");
            assert!(row["ownerPids"].as_array().unwrap().contains(&pid));
        }
    }

    #[test]
    fn inspection_tracks_both_ports_and_never_exposes_controller_address() {
        let rows = diagnostic_ports(
            &json!({"mixedPort":7890,"controllerPort":9090}),
            &json!({"mixed-port":7900,"port":0,"socks-port":65536,"external-controller":"private:123"}),
        );
        assert_eq!(rows.as_array().unwrap().len(), 3);
        assert_eq!(rows[1]["port"], 7900);
        assert!(!rows.to_string().contains("private"));
    }

    #[test]
    fn exit_follows_nested_groups_but_never_guesses_dynamic_or_cyclic_routes() {
        let mut data = json!({"GLOBAL":{"type":"Selector","now":"A"},
            "A":{"type":"URLTest","now":"leaf"},"leaf":{"type":"Direct"}});
        assert_eq!(
            global_route(&data),
            json!({"path":["GLOBAL","A","leaf"],"outcome":"direct"})
        );
        data["A"]["type"] = json!("LoadBalance");
        assert_eq!(global_route(&data)["outcome"], "unknown");
        data["A"] = json!({"type":"Selector","now":"GLOBAL"});
        assert_eq!(global_route(&data)["outcome"], "unknown");
        data["A"]["now"] = json!("MISSING");
        assert_eq!(global_route(&data)["outcome"], "unknown");
    }

    #[test]
    fn error_summary_preserves_categories_and_never_exposes_raw_log_data() {
        let root = tempfile::tempdir().unwrap();
        std::fs::write(root.path().join("app-2026-09-29.log"),"[2026-09-29T01:00:00.000Z] [ERROR] controller secret mismatch https://secret.example/?token=private\n[2026-09-29T01:01:00.000Z] [WARN] [tun] private.example 192.168.1.10").unwrap();
        let (result, incomplete) = recent_errors(root.path());
        assert!(!incomplete);
        let text = result.to_string();
        assert_eq!(result[0]["category"], "controller-auth");
        assert_eq!(result[0]["lastAt"], "2026-09-29T01:00:00.000Z");
        assert!(!text.contains("private"));
        assert!(!text.contains("secret.example"));
        assert!(!text.contains("192.168"));
    }
    #[test]
    fn summary_never_exports_malformed_timestamps_or_free_text() {
        let root = tempfile::tempdir().unwrap();
        std::fs::write(
            root.path().join("app-2026-09-29.log"),
            "[password=private] [WARN] [updates] token=private\n\
             [2026-09-29T08:00:00.000+08:00] [WARN] [tun] provider private\n\
             [2026-09-28T02:00:00Z] [ERROR] [tun] private",
        )
        .unwrap();
        let (result, incomplete) = recent_errors(root.path());
        assert!(!incomplete);
        assert_eq!(
            result,
            json!([
                {"category":"update", "count":1, "lastAt":null},
                {"category":"tun", "count":2, "lastAt":"2026-09-29T00:00:00.000Z"}
            ])
        );
    }

    #[tokio::test]
    async fn reports_lost_logs_without_secrets_and_recovers_on_the_next_write() {
        use crate::file_log::{FileLogLevel, FileLogService};
        let temp = tempfile::tempdir().unwrap();
        let dir = temp.path().join("private-location");
        std::fs::write(&dir, b"temporary conflict").unwrap();
        let service = FileLogService::new(dir.clone());
        service.write_app(FileLogLevel::Warn, "secret-message", "private-module");
        let mut warnings = vec![];
        let (errors, failure) = tokio::time::timeout(
            std::time::Duration::from_secs(3),
            collect_logs(Some(&service), Some(dir.clone()), &mut warnings),
        )
        .await
        .expect("failed directory creation must not strand the flush");
        assert_eq!(
            warnings,
            ["log-write-failed", "app-log-summary-unavailable"]
        );
        assert_eq!(errors, json!([]));
        let snapshot = json!(failure);
        assert_eq!(snapshot["failedWrites"], 1);
        assert_eq!(snapshot["stage"], "directory");
        assert_eq!(snapshot["stream"], "app");
        assert!(!snapshot.to_string().contains("private"));
        assert!(!snapshot.to_string().contains("secret"));

        std::fs::remove_file(&dir).unwrap();
        service.write_app(FileLogLevel::Warn, "controller unreachable", "kernel");
        warnings.clear();
        let (errors, failure) = collect_logs(Some(&service), Some(dir), &mut warnings).await;
        assert_eq!(warnings, ["log-write-failed"]);
        assert_eq!(json!(failure), snapshot); // process history, not a new failure
        assert_eq!(errors[0]["category"], "controller-unreachable");
        assert_eq!(errors[0]["count"], 1);
    }

    #[test]
    fn classification_priority_matches_electron() {
        let classify = error_classifier();
        assert_eq!(
            classify("[updates] PROVIDER [TuN] controller unreachable"),
            "controller-unreachable"
        );
        assert_eq!(classify("[system-proxy] TUN_mode"), "tun");
        assert_eq!(
            classify("PROTOCOL_ERROR:UNAUTHORIZED TUN_"),
            "controller-auth"
        );
        assert_eq!(
            classify("UPSTREAM_UNREACHABLE [kernel]"),
            "controller-unreachable"
        );
        assert_eq!(classify("[kernel] TUN_"), "kernel-start");
        assert_eq!(classify("provider failed"), "subscription");
        assert_eq!(classify("Cannot download"), "update");
    }

    #[test]
    fn native_host_values_are_allowlisted_before_export() {
        let host = normalize_host(
            &json!({"coreService":"startpending", "password":"private", "startupTask":{"state":"private","lastRunAt":"not a date","lastResult":"secret"}}),
            &json!([]),
        );
        assert_eq!(host["coreService"], "unavailable");
        assert_eq!(host["startupTask"]["state"], "unavailable");
        assert!(host["startupTask"]["lastRunAt"].is_null());
        assert!(!host.to_string().contains("private"));
    }

    #[tokio::test]
    async fn collect_returns_contract_fields_without_runtime_secrets() {
        crate::startup_timeline::mark("settings-ready");
        use crate::system_proxy::*;
        use std::sync::Arc;
        let paths = AppPaths {
            app_data_root: None,
            profile_root: None,
        };
        let settings = SettingsStore::new(None);
        let models = ModelStores::new(None);
        let proxy = SystemProxyService::new(
            Arc::new(FakeSystemProxyAdapter::new()),
            static_probe(Target {
                host: "127.0.0.1".into(),
                port: 7890,
            }),
            Arc::new(InMemoryBackupStore::new()),
            Arc::new(InMemoryBypassStore::new()),
            "diagnostic-test".into(),
        );
        let tun = TunCoordinator::new(Arc::new(crate::tun::GatedTunMutationAdapter), false);
        let report = collect(
            &paths,
            &settings,
            &models,
            &KernelServices::new(),
            &proxy,
            &tun,
        )
        .await;
        assert_eq!(report["schemaVersion"], 1);
        assert!(report["startup"]["marks"]
            .as_array()
            .unwrap()
            .iter()
            .any(|mark| mark["stage"] == "settings-ready" && mark["elapsedMs"].is_u64()));
        assert!(chrono::DateTime::parse_from_rfc3339(
            report["startup"]["processStartedAt"].as_str().unwrap()
        )
        .is_ok());
        assert!(report["runtime"]["kernel"].get("controllerUrl").is_none());
        assert!(report["runtime"]["tun"].get("errorMessage").is_none());
        assert!(report["host"]["ports"].is_array());
        assert_eq!(
            report["app"]["arch"],
            if cfg!(target_arch = "aarch64") {
                "arm64"
            } else {
                "x64"
            }
        );
    }
}
