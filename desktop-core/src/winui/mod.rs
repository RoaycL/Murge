//! In-process bridge for the WinUI main thread. The existing Rust application
//! runs its service event loop on a dedicated Windows thread, without webviews.
use crate::{
    brand,
    error::{code, IpcError},
    lifecycle,
    mihomo::{self, MihomoClient},
    profile_service::ProfilesService,
};
use serde::Deserialize;
use serde_json::{json, Value};
use std::collections::{HashMap, VecDeque};
use std::ffi::{c_char, CString};
use std::io::Read;
use std::path::Path;
use std::sync::{mpsc, Arc, Mutex, OnceLock};

#[derive(Deserialize)]
#[serde(tag = "op", rename_all = "camelCase", deny_unknown_fields)]
enum Request {
    Brand {},
    AppData {},
    Start {},
    Installer {},
    Invoke {
        channel: String,
        payload: Vec<Value>,
    },
    Overview {},
    Connections {},
    ConnectionSnapshot {},
    Policies {},
    PolicySnapshot {},
    Rules {},
    Close {
        id: String,
    },
    Select {
        group: String,
        member: String,
        profile: Option<PolicyContext>,
    },
    Pin {
        group: String,
        member: String,
        profile: Option<PolicyContext>,
    },
}

#[derive(Deserialize, serde::Serialize)]
#[serde(deny_unknown_fields)]
struct PolicyContext {
    id: String,
    revision: u64,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Settings {
    controller_port: u16,
    controller_secret: String,
}

fn read_settings(path: &Path) -> Result<Settings, IpcError> {
    let file = std::fs::File::open(path).map_err(|e| {
        if e.kind() == std::io::ErrorKind::NotFound {
            IpcError::code(code::NOT_FOUND, "请先用现有桌面版启动内核，再刷新此页。")
        } else {
            IpcError::internal("无法读取桌面版的内核设置，请检查文件权限。")
        }
    })?;
    let invalid = || IpcError::internal("本地控制器设置无效，请在桌面版检查端口和密钥。");
    let mut data = Vec::new();
    file.take(1024 * 1024 + 1)
        .read_to_end(&mut data)
        .map_err(|_| invalid())?;
    if data.len() > 1024 * 1024 {
        return Err(invalid());
    }
    let settings: Settings = serde_json::from_slice(&data).map_err(|_| invalid())?;
    if settings.controller_port == 0
        || settings.controller_secret.len() != 64
        || !settings
            .controller_secret
            .bytes()
            .all(|b| b.is_ascii_hexdigit() && !b.is_ascii_uppercase())
    {
        return Err(invalid());
    }
    Ok(settings)
}

fn invalid_response() -> IpcError {
    IpcError::code(
        code::INVALID_UPSTREAM,
        "内核返回了不完整的数据，请刷新重试。",
    )
}

fn text<'a>(value: &'a Value, key: &str) -> &'a str {
    value[key].as_str().unwrap_or_default()
}

fn connection_row(connection: &Value) -> Result<Value, IpcError> {
    let meta = &connection["metadata"];
    let id = text(connection, "id");
    if id.is_empty()
        || connection
            .get("metadata")
            .is_some_and(|meta| !meta.is_object())
    {
        return Err(invalid_response());
    }
    let ip = text(meta, "destinationIP");
    let port = &meta["destinationPort"];
    let port = match port {
        Value::String(s) => s.clone(),
        Value::Number(n) => n.to_string(),
        _ => String::new(),
    };
    let host = text(meta, "host");
    let address = match (ip, port.as_str()) {
        ("", _) | (_, "") => ip.to_owned(),
        _ if ip.contains(':') => format!("[{ip}]:{port}"),
        _ => format!("{ip}:{port}"),
    };
    // The controller supplies the final hop first.
    let hops = connection["chains"]
        .as_array()
        .into_iter()
        .flatten()
        .rev()
        .filter_map(Value::as_str)
        .collect::<Vec<_>>();
    Ok(json!({
        "id": id, "host": if host.is_empty() { ip } else { host }, "address": address,
        "process": text(meta, "process"), "processPath": text(meta, "processPath"), "network": text(meta, "network"),
        "rule": format!("{} {}",text(connection, "rule"),text(connection, "rulePayload")).trim(),
        "ruleType": text(connection, "rule"), "rulePayload": text(connection, "rulePayload"),
        "chain": hops.join(" → "), "hops": hops, "start": text(connection,"start"),
        "upload": connection["upload"].as_i64().ok_or_else(invalid_response)?,
        "download": connection["download"].as_i64().ok_or_else(invalid_response)?,
    }))
}

fn policy_group(proxy: &Value) -> Value {
    json!({
        "name": proxy["name"], "type": proxy["type"], "current": text(proxy, "now"),
        "fixed": text(proxy, "fixed"), "members": proxy["all"], "icon": text(proxy, "icon")
    })
}

fn policy_groups(snapshot: &Value) -> Result<Value, IpcError> {
    let mut groups = Vec::new();
    for proxy in snapshot["proxies"]
        .as_object()
        .ok_or_else(invalid_response)?
        .values()
    {
        if proxy["hidden"] == true || !proxy["all"].is_array() {
            continue;
        }
        groups.push(policy_group(proxy));
    }
    Ok(Value::Array(groups))
}

async fn policy_snapshot(
    client: &MihomoClient,
    profiles: Option<&ProfilesService>,
) -> Result<Value, IpcError> {
    // A reload writes the pointer before applying the controller configuration.
    // Wait for that transaction, but never block a switch behind GET /proxies.
    for _ in 0..2 {
        let profile = if let Some(service) = profiles {
            let _gate = lifecycle::runtime_update_guard().await?;
            PolicyContext {
                id: service.active_id()?.unwrap_or_default(),
                revision: service.repository.activation(),
            }
        } else {
            PolicyContext {
                id: String::new(),
                revision: 0,
            }
        };
        let response = client.get_proxies().await;
        if profiles.is_some_and(|p| p.repository.activation() != profile.revision) {
            continue;
        }
        let snapshot = response?;
        let groups = policy_groups(&snapshot)?;
        // Share one bounded history per proxy, even for nodes used by many groups.
        let mut history = serde_json::Map::new();
        for (name, proxy) in snapshot["proxies"]
            .as_object()
            .ok_or_else(invalid_response)?
        {
            let Some(samples) = proxy["history"].as_array() else {
                continue;
            };
            let delays: Vec<_> = samples[samples.len().saturating_sub(10)..]
                .iter()
                .filter_map(|sample| sample["delay"].as_i64())
                .collect();
            if !delays.is_empty() {
                history.insert(name.clone(), json!(delays));
            }
        }
        return Ok(json!({ "groups": groups, "history": history, "profile": profile }));
    }
    Err(IpcError::invalid_argument("当前配置已切换，请刷新后重试。"))
}

async fn execute(request: Request, settings: Settings) -> Result<Value, IpcError> {
    let port = settings.controller_port;
    let client = MihomoClient::new(port.into(), &settings.controller_secret)?;
    let pin = matches!(&request, Request::Pin { .. });
    match request {
        Request::Brand {}
        | Request::AppData {}
        | Request::Invoke { .. }
        | Request::Start {}
        | Request::Installer {} => {
            unreachable!("not a controller operation")
        }
        Request::Overview {} => {
            let (version, config, stats) = tokio::try_join!(
                client.get_version(),
                client.get_config(),
                client.get_connections()
            )?;
            Ok(json!({
                "version": version["version"], "mode": config["mode"].as_str().ok_or_else(invalid_response)?,
                "httpPort": config["port"].as_i64().unwrap_or(-1),
                "socksPort": config["socks-port"].as_i64().unwrap_or(-1),
                "mixedPort": config["mixed-port"].as_i64().unwrap_or(-1), "controllerPort": port,
                "tun": config["tun"]["enable"].as_bool().unwrap_or(false),
                "connections": stats["connections"].as_array().ok_or_else(invalid_response)?.len(),
                "upload": stats["uploadTotal"], "download":stats["downloadTotal"], "memory":stats["memory"]
            }))
        }
        Request::Connections {} | Request::ConnectionSnapshot {} => {
            let snapshot = client.get_connections().await?;
            let rows = snapshot["connections"]
                .as_array()
                .ok_or_else(invalid_response)?
                .iter()
                .map(connection_row)
                .collect::<Result<Vec<_>, _>>()?;
            if matches!(request, Request::ConnectionSnapshot {}) {
                Ok(json!({
                    "rows": rows,
                    "upload": snapshot["uploadTotal"].as_i64().ok_or_else(invalid_response)?,
                    "download": snapshot["downloadTotal"].as_i64().ok_or_else(invalid_response)?,
                }))
            } else {
                Ok(Value::Array(rows))
            }
        }
        Request::Rules {} => {
            let snapshot = client.get_rules().await?;
            let rules = snapshot["rules"].as_array().ok_or_else(invalid_response)?;
            Ok(Value::Array(
                rules
                    .iter()
                    .enumerate()
                    .map(|(index, r)| {
                        json!({
                            "index": index + 1, "type": r["type"], "payload":r["payload"],
                            "proxy":r["proxy"], "hits": r["extra"]["hitCount"],
                            "lastHit": r["extra"]["hitAt"].as_str(),
                            "disabled": r["extra"]["disabled"].as_bool().unwrap_or(false)
                        })
                    })
                    .collect(),
            ))
        }
        Request::Policies {} => policy_groups(&client.get_proxies().await?),
        Request::PolicySnapshot {} => {
            let profiles = APP
                .get()
                .map(|app| app.state::<Arc<ProfilesService>>().as_ref());
            policy_snapshot(&client, profiles).await
        }
        Request::Select {
            group,
            member,
            profile,
        }
        | Request::Pin {
            group,
            member,
            profile,
        } => {
            let (group, member) = mihomo::parse_proxy_selection(&json!(group), &json!(member))?;
            let proxies = client.get_proxies().await?;
            let selected = &proxies["proxies"][&group];
            let kind = text(selected, "type");
            let can_choose = |proxy: &Value| {
                proxy["type"] == kind
                    && proxy["name"] == group
                    && proxy["hidden"] != true
                    && proxy["all"]
                        .as_array()
                        .is_some_and(|items| items.iter().any(|item| item == &member))
            };
            if matches!(group.as_str(), "." | "..")
                || !matches!(
                    (pin, kind),
                    (true, "URLTest" | "Fallback") | (false, "Selector")
                )
                || !can_choose(selected)
            {
                return Err(IpcError::invalid_argument(
                    "策略组或节点已不可用，请刷新后重新选择。",
                ));
            }
            if let Some(app) = APP.get() {
                crate::ipc::dispatch_from_app(
                    app,
                    "mihomo:select-proxy".into(),
                    json!([group, member, profile]),
                )
                .await?;
            } else {
                client.select_proxy(&group, &member).await?;
            }
            if pin {
                // An automatic group can be using a different live member
                // while retaining the user's choice in the fixed field.
                let snapshot = client.get_proxies().await.map_err(|_| {
                    IpcError::internal("已提交固定请求，无法回读策略组，请刷新核对。")
                })?;
                let confirmed = &snapshot["proxies"][&group];
                if !can_choose(confirmed) || confirmed["fixed"] != member {
                    return Err(IpcError::internal("无法确认节点是否已固定，请刷新核对。"));
                }
                return Ok(policy_group(confirmed));
            }
            if client.current_member(&group).await.as_deref() != Some(&member) {
                return Err(IpcError::internal(
                    "无法确认策略切换结果，请刷新核对当前节点。",
                ));
            }
            Ok(Value::Bool(true))
        }
        Request::Close { id } => {
            if !id
                .parse::<uuid::Uuid>()
                .is_ok_and(|uuid| uuid.to_string() == id)
            {
                return Err(IpcError::invalid_argument("连接标识无效，请刷新连接列表。"));
            }
            client.close_connection(&id).await?;
            let snapshot = client
                .get_connections()
                .await
                .map_err(|_| IpcError::internal("关闭请求已发送，请刷新确认连接是否已结束。"))?;
            if snapshot["connections"]
                .as_array()
                .ok_or_else(invalid_response)?
                .iter()
                .any(|c| text(c, "id").eq_ignore_ascii_case(&id))
            {
                return Err(IpcError::internal("连接仍然存在，请稍后刷新。"));
            }
            Ok(Value::Bool(true))
        }
    }
}

const MAX_REQUEST: usize = 32 * 1024 * 1024;
static APP: OnceLock<crate::desktop::AppHandle> = OnceLock::new();
static STARTED: OnceLock<mpsc::Sender<bool>> = OnceLock::new();
static NOTIFY: OnceLock<extern "C" fn(*const c_char)> = OnceLock::new();

/// The managed delegate stays rooted for the lifetime of the process.
#[no_mangle]
pub extern "C" fn desktop_listen_v1(callback: extern "C" fn(*const c_char)) {
    let _ = NOTIFY.set(callback);
}

pub(crate) fn notify(message: &str) {
    if let (Some(callback), Ok(text)) = (NOTIFY.get(), CString::new(message)) {
        callback(text.as_ptr());
    }
}

/// The existing /traffic stream runs independently of navigation. Keep its
/// last minute in memory, not a second set of counters derived by the page.
#[derive(serde::Serialize)]
struct Rate {
    timestamp: i64,
    up: f64,
    down: f64,
    #[serde(skip)]
    totals: (u64, u64),
}

#[derive(Default)]
pub(crate) struct ActivityRates(VecDeque<Rate>);

impl ActivityRates {
    fn expire(&mut self, now: i64) {
        // A disconnected transport, sleep or clock rollback must not draw a
        // line between unrelated readings or keep reporting stale speeds.
        if self
            .0
            .back()
            .is_some_and(|last| !(0..5_000).contains(&now.saturating_sub(last.timestamp)))
        {
            self.0.clear();
        }
        while self
            .0
            .front()
            .is_some_and(|row| now.saturating_sub(row.timestamp) >= 60_000)
        {
            self.0.pop_front();
        }
    }

    fn observe(&mut self, frame: &Value) {
        let (Some(timestamp), Some(up), Some(down), Some(up_total), Some(down_total)) = (
            frame["timestamp"].as_i64(),
            frame["up"].as_f64(),
            frame["down"].as_f64(),
            frame["upTotal"].as_u64(),
            frame["downTotal"].as_u64(),
        ) else {
            return;
        };
        self.expire(timestamp);
        if self
            .0
            .back()
            .is_some_and(|last| up_total < last.totals.0 || down_total < last.totals.1)
        {
            self.0.clear();
        }
        if self.0.len() == 60 {
            self.0.pop_front();
        }
        self.0.push_back(Rate {
            timestamp,
            up,
            down,
            totals: (up_total, down_total),
        });
    }

    fn snapshot(&mut self, now: i64) -> Value {
        self.expire(now);
        json!(self.0)
    }
}

#[derive(Default)]
pub(crate) struct ConnectionHistory {
    active: HashMap<String, Value>,
    closed: VecDeque<Value>,
}

impl ConnectionHistory {
    fn observe(&mut self, snapshot: &Value) {
        let Some(rows) = snapshot["connections"].as_array() else {
            return;
        };
        let mut next = HashMap::with_capacity(rows.len());
        for row in rows {
            let id = text(row, "id");
            if id.is_empty()
                || row.get("metadata").is_some_and(|meta| !meta.is_object())
                || row["upload"].as_u64().is_none()
                || row["download"].as_u64().is_none()
            {
                return;
            }
            let mut current = row.clone();
            if let Some(old) = self
                .active
                .get(id)
                .filter(|old| text(old, "start") == text(row, "start"))
            {
                for key in ["upload", "download"] {
                    if row[key].as_u64() < old[key].as_u64() {
                        current[key] = old[key].clone();
                    }
                }
            }
            if next.insert(id.to_owned(), current).is_some() {
                return;
            }
        }
        // A transient omission followed by the very same lifetime is a
        // resumption. Keep the closed list disjoint from active connections.
        self.closed.retain(|old| {
            next.get(text(old, "id"))
                .is_none_or(|new| text(old, "start") != text(new, "start"))
        });
        for (id, row) in self.active.drain() {
            if next
                .get(&id)
                .is_none_or(|new| text(new, "start") != text(&row, "start"))
            {
                if let Ok(compact) = connection_row(&row) {
                    self.closed.push_front(compact);
                    self.closed.truncate(500);
                }
            }
        }
        self.active = next;
    }
}

fn parse_nodes(payload: &[Value]) -> Result<Value, IpcError> {
    let (source, draft) = match payload {
        [Value::String(source)] => (source, false),
        [Value::String(source), Value::Bool(draft)] => (source, *draft),
        _ => {
            return Err(IpcError::invalid_argument(
                "需要一段 YAML 或 JSON 节点配置。",
            ))
        }
    };
    let mut value = crate::yaml_value::parse_value(source)
        .map_err(|_| IpcError::invalid_argument("无法解析节点配置，请检查 YAML 或 JSON 格式。"))?;
    if let Some(proxies) = value.get_mut("proxies").filter(|v| v.is_array()) {
        value = proxies.take();
    }
    if value.is_object() {
        value = Value::Array(vec![value]);
    }
    let entries = value
        .as_array_mut()
        .filter(|a| !a.is_empty())
        .ok_or_else(|| IpcError::invalid_argument("未找到节点。"))?;
    for (index, node) in entries.iter_mut().enumerate() {
        let kind = text(node, "type").trim().to_owned();
        let name = text(node, "name").trim().to_owned();
        if kind.is_empty() || (!draft && name.is_empty()) {
            return Err(IpcError::invalid_argument(format!(
                "第 {} 个节点缺少 name 或 type。",
                index + 1
            )));
        }
        node["type"] = Value::String(kind);
        node["name"] = Value::String(name);
    }
    Ok(value)
}

pub(crate) fn ready(app: &crate::desktop::AppHandle) {
    let rates = Arc::new(Mutex::new(ActivityRates::default()));
    app.manage(rates.clone());
    let samples = rates.clone();
    app.state::<crate::events::MihomoStreams>().subscribe(
        crate::events::StreamKind::Traffic,
        Arc::new(move |frame| {
            if let Ok(mut rates) = samples.lock() {
                rates.observe(frame);
            }
        }),
    );
    app.state::<Arc<crate::kernel::KernelServices>>()
        .status_listeners()
        .subscribe(Arc::new(move |status| {
            if status["phase"] != "running" {
                if let Ok(mut rates) = rates.lock() {
                    rates.0.clear();
                }
                notify("route-changed");
            }
        }));
    let history = Arc::new(Mutex::new(ConnectionHistory::default()));
    app.manage(history.clone());
    app.state::<crate::events::MihomoStreams>().subscribe(
        crate::events::StreamKind::Connections,
        Arc::new(move |value| {
            if let Ok(mut guard) = history.lock() {
                guard.observe(value);
            }
        }),
    );
    if APP.set(app.clone()).is_ok() {
        if let Some(sender) = STARTED.get() {
            let _ = sender.send(true);
        }
    }
}

fn start() -> Result<Value, IpcError> {
    let (sender, receiver) = mpsc::channel();
    STARTED
        .set(sender.clone())
        .map_err(|_| IpcError::internal("桌面服务已启动。"))?;
    std::thread::Builder::new()
        .name("desktop-services".into())
        .spawn(move || {
            let _ = std::panic::catch_unwind(crate::run);
            let _ = sender.send(false);
        })
        .map_err(|e| IpcError::internal(format!("无法启动桌面服务线程：{e}")))?;
    if receiver.recv() != Ok(true) {
        return Err(IpcError::internal("桌面服务初始化失败，请检查应用日志。"));
    }
    let app = APP.get().expect("initialized before handshake");
    let settings = app.state::<Arc<crate::settings::SettingsStore>>().get();
    Ok(json!({
        "show": !lifecycle::tray_ready() || lifecycle::show_on_launch(lifecycle::launch_hidden(), settings.silent_launch),
        "tray": lifecycle::tray_ready()
    }))
}

async fn invoke(channel: String, payload: Vec<Value>) -> Result<Value, IpcError> {
    let app = APP
        .get()
        .ok_or_else(|| IpcError::internal("桌面服务尚未就绪。"))?;
    match channel.as_str() {
        "winui:tray-ready" | "winui:tray-model" | "winui:tray-activate" | "winui:tray-fallback" => {
            let tray = app
                .try_state::<Arc<crate::tray::TrayController>>()
                .ok_or_else(|| IpcError::internal("托盘尚未就绪"))?;
            match (channel.as_str(), payload.as_slice()) {
                ("winui:tray-ready", []) => tray.view.ready(),
                ("winui:tray-model", []) => return Ok(tray.view.model()),
                ("winui:tray-activate", [Value::String(id)]) => tray.activate(id).await?,
                ("winui:tray-fallback", []) => tray.view.fallback()?,
                _ => return Err(IpcError::invalid_argument("无效的托盘请求参数")),
            }
            Ok(Value::Null)
        }
        "winui:parse-nodes" => parse_nodes(&payload),
        "winui:node-yaml" => match payload.as_slice() {
            [config @ Value::Object(_)] => Ok(Value::String(crate::yaml_value::stringify(config))),
            _ => Err(IpcError::invalid_argument("需要一个节点配置对象。")),
        },
        "winui:activity" => {
            let profile = app
                .state::<Arc<crate::profile_service::ProfilesService>>()
                .get_active()?;
            let meta = &profile["meta"];
            let mut summary = crate::kernel::build_runtime_summary(meta["name"].as_str());
            summary["profileId"] = meta["id"].clone();
            summary["profileUpdatedAt"] = meta["updatedAt"].clone();
            summary["proxyPhase"] = json!(
                app.state::<Arc<crate::system_proxy::SystemProxyService>>()
                    .get_status()
                    .phase
            );
            summary["rates"] = app
                .state::<Arc<Mutex<ActivityRates>>>()
                .lock()
                .map_err(|_| IpcError::internal("无法读取实时速率。"))?
                .snapshot(crate::usage::epoch_millis_now());
            Ok(summary)
        }
        "profiles:get" if payload.get(1).and_then(Value::as_str) == Some("proxy") => {
            let mut profile =
                crate::ipc::dispatch_from_app(app, channel, Value::Array(payload)).await?;
            profile["proxy"] = crate::profiles::proxy_fields(text(&profile, "document"));
            Ok(profile)
        }
        "winui:yaml-outline" => {
            let [Value::String(document)] = payload.as_slice() else {
                return Err(IpcError::invalid_argument(
                    "winui:yaml-outline 需要完整的 YAML 文本",
                ));
            };
            let (result, sections) = crate::validate::analyze(document);
            Ok(json!({ "ok": result.ok, "issues": result.issues, "sections": sections }))
        }
        "winui:closed" => {
            let history = app.state::<Arc<Mutex<ConnectionHistory>>>();
            let guard = history
                .lock()
                .map_err(|_| IpcError::internal("无法读取已关闭连接。"))?;
            Ok(Value::Array(guard.closed.iter().cloned().collect()))
        }
        "winui:close" | "winui:quit" => {
            let dirty = match (channel.as_str(), payload.as_slice()) {
                (_, []) => false,
                ("winui:close", [Value::Bool(value)]) => *value,
                _ => {
                    return Err(IpcError::invalid_argument(
                        "关闭窗口时仅接受一个可选的布尔值",
                    ))
                }
            };
            let settings = app.state::<Arc<crate::settings::SettingsStore>>().get();
            if channel == "winui:close" && lifecycle::tray_ready() && settings.close_to_tray {
                notify("hide");
            } else if dirty {
                return Ok(json!({ "confirmQuit": true }));
            } else if let Some(tray) = app.try_state::<Arc<crate::tray::TrayController>>() {
                tray.quit().await;
            } else {
                lifecycle::begin_application_shutdown(app.clone(), false).await;
            }
            Ok(json!({ "confirmQuit": false }))
        }
        "mihomo:logs-snapshot" => {
            let mut snapshot =
                crate::ipc::dispatch_from_app(app, channel, Value::Array(payload)).await?;
            if let Some(entries) = snapshot["entries"].as_array_mut() {
                for entry in entries {
                    for key in ["payload", "message"] {
                        if let Some(line) = entry[key].as_str() {
                            entry[key] = Value::String(crate::redact::redact_log_text(line));
                        }
                    }
                }
            }
            Ok(snapshot)
        }
        _ => crate::ipc::dispatch_from_app(app, channel, Value::Array(payload)).await,
    }
}

fn call(input: &[u8]) -> Result<Value, IpcError> {
    let request: Request =
        serde_json::from_slice(input).map_err(|_| IpcError::invalid_argument("无效的桌面请求"))?;
    match request {
        Request::Brand {} => {
            return Ok(json!(
                brand::load_brand()
                    .map_err(IpcError::internal)?
                    .product_name
            ))
        }
        Request::AppData {} => {
            return Ok(json!(crate::paths::AppPaths::probe()
                .app_data_root
                .unwrap_or_default()))
        }
        Request::Start {} => return start(),
        Request::Installer {} => {
            return Ok(json!(
                crate::installer_cli::run_from_args(std::env::args()).unwrap_or(1)
            ))
        }
        Request::Invoke { channel, payload } => {
            return crate::desktop::block_on(invoke(channel, payload))
        }
        _ => {}
    }
    if let Some(app) = APP.get() {
        let (port, secret) = crate::current_controller(app);
        let settings = Settings {
            controller_port: u16::try_from(port)
                .map_err(|_| IpcError::internal("控制器端口无效。"))?,
            controller_secret: secret,
        };
        return crate::desktop::block_on(execute(request, settings));
    }
    // Controller-only smoke tests never initialize the desktop runtime.
    let brand = brand::load_brand().map_err(IpcError::internal)?;
    let root = std::env::var_os("APPDATA")
        .map(std::path::PathBuf::from)
        .filter(|path| path.is_absolute())
        .ok_or_else(|| IpcError::internal("无法定位用户应用数据目录。"))?;
    let settings = read_settings(&root.join(brand.app_id).join("core-settings.json"))?;
    tokio::runtime::Builder::new_current_thread()
        .enable_all()
        .build()
        .map_err(|_| IpcError::internal("无法初始化内核运行环境。"))?
        .block_on(execute(request, settings))
}

/// Input is borrowed for this call only. Returns UTF-8 JSON, owned by Rust.
///
/// # Safety
/// The caller must pass a readable buffer of `len` bytes for the duration of the call.
#[no_mangle]
pub unsafe extern "C" fn desktop_call_v1(input: *const u8, len: usize) -> *mut c_char {
    if input.is_null() || len == 0 || len > MAX_REQUEST {
        return std::ptr::null_mut();
    }
    std::panic::catch_unwind(|| {
        let input = unsafe { std::slice::from_raw_parts(input, len) };
        let response = match call(input) {
            Ok(data) => json!({"data": data}),
            Err(e) => {
                let (code, message) = e.parts();
                json!({"error": {"code": code, "message": message}})
            }
        };
        CString::new(response.to_string())
            .expect("JSON escapes embedded NULs")
            .into_raw()
    })
    .unwrap_or(std::ptr::null_mut())
}

/// # Safety
/// Pass only a pointer returned by desktop_call_v1, at most once.
#[no_mangle]
pub unsafe extern "C" fn desktop_free_v1(response: *mut c_char) {
    if !response.is_null() {
        drop(unsafe { CString::from_raw(response) });
    }
}

#[cfg(test)]
mod tests;
