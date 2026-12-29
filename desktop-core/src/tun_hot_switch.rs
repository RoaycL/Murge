//! TUN hot-switch adapter — Rust port of `main/tun/hot-switch-adapter.ts`
//! plus the data-plane readiness probe (`main/tun/data-plane-readiness.ts`)
//! and the `documentDnsEnabled` helper (`main/kernel/dns/apply-dns.ts`).
//!
//! Switches TUN on the ALREADY-RUNNING mihomo process through its loopback
//! controller: no process is stopped, no listener is rebound and the
//! system-proxy target never changes. The adapter itself is platform
//! independent (controller REST only) — the composition root selects it on
//! packaged Windows exactly like the TS build (`tunSupported =
//! !isDev && win32`); other builds keep the fail-closed gate.
//!
//! clash-party DNS-takeover parity (`!controlDns && tun && !profile.dns?.enable`
//! → clear `dns-hijack`): port-53 hijacking only makes sense when the kernel
//! also runs a live DNS module. The state cannot come from the controller
//! snapshot (mihomo's GET /configs does not expose the dns block), so the
//! caller supplies the authoritative flag read from the same enhanced
//! document the kernel was materialized from. Without a live DNS module the
//! switch then runs the caller's DNS takeover reload (managed DNS + hijack).

use serde_json::{json, Value};

use crate::error::{code, IpcError};
use crate::mihomo::MihomoClient;
use crate::tun::{
    BoxFut, MihomoOwnedTunIntent, TunEnableResult, TunMutationAdapter, TunRestoreResult,
};
use crate::tun_profile::{self, EMPTY_TUN_DEVICE};

const DEFAULT_READY_TIMEOUT_MS: u64 = 20_000;
const DEFAULT_PROBE_TIMEOUT_MS: i64 = 2_000;
const DEFAULT_RETRY_DELAY_MS: u64 = 150;

fn document_config(text: Option<&str>) -> Result<serde_json::Map<String, Value>, IpcError> {
    // Only a genuine no-profile result can use empty DNS and route inputs.
    match text {
        None => Ok(serde_json::Map::new()),
        Some(text) => crate::override_apply::parse_yaml_to_object(text)
            .ok_or_else(|| IpcError::invalid_argument("无法解析当前配置，未更改 TUN。")),
    }
}

/// Readiness is diagnostic only. Race both DIRECT probes, accepting the
/// first positive delay, and cancel outstanding work at the overall deadline.
async fn wait_for_tun_data_plane_ready(
    client: MihomoClient,
    deadline: std::time::Instant,
) -> Result<(), String> {
    use futures_util::{stream::FuturesUnordered, StreamExt};
    const URLS: [&str; 2] = [
        "https://www.msftconnecttest.com/connecttest.txt",
        "https://connectivitycheck.platform.hicloud.com/generate_204",
    ];
    tokio::time::timeout_at(deadline.into(), async {
        loop {
            let mut attempts: FuturesUnordered<_> = URLS
                .iter()
                .map(|url| client.delay_test("DIRECT", Some(url), DEFAULT_PROBE_TIMEOUT_MS))
                .collect();
            while let Some(result) = attempts.next().await {
                if result.is_ok_and(|probe| probe["delay"].as_u64().is_some_and(|ms| ms > 0)) {
                    return;
                }
            }
            tokio::time::sleep(std::time::Duration::from_millis(DEFAULT_RETRY_DELAY_MS)).await;
        }
    })
    .await
    .map_err(|_| "TUN data-plane readiness timed out".to_string())
}

/// Boxed-future aliases for the reader closures.
pub type BoxFutValue = BoxFut<'static, Value>;
pub type BoxFutDocument = BoxFut<'static, Result<Option<String>, IpcError>>;

/// The live controller client factory (the TS production `MihomoGateway` is
/// bound to the session controller; the Rust composition closes over the
/// managed core-settings state the same way the TS closure does).
pub type ControllerClientFactory =
    std::sync::Arc<dyn Fn() -> BoxFut<'static, Result<MihomoClient, IpcError>> + Send + Sync>;

/// `MihomoHotSwitchTunAdapter`. Generic over the persisted-TUN-model reader
/// (`T`) and the active-document DNS-enabled reader (`D`) so tests fake them.
pub struct MihomoHotSwitchTunAdapter<T, D>
where
    T: Fn() -> BoxFut<'static, Value> + Send + Sync + 'static,
    D: Fn() -> BoxFutDocument + Send + Sync + 'static,
{
    client_factory: ControllerClientFactory,
    read_tun_config: T,
    read_dns_enabled: D,
    ready_timeout_ms: u64,
    /// Windows top-level TUN uses mihomo's fixed 28.0.0.1/30 address. If
    /// another client still owns that adapter/address, applying tun.enable
    /// would make the shared core exit and leave an enabled system proxy with
    /// no listener.
    external_tun_in_use: ExternalTunProbe,
    /// Runs after TUN is on while the active profile has no usable DNS
    /// (`live_config::apply_tun_dns_takeover`).
    dns_takeover: DnsTakeover,
}

/// The live reload that installs the managed DNS once TUN is on.
pub type DnsTakeover = Box<dyn Fn() -> BoxFut<'static, ()> + Send + Sync>;

impl<T, D> MihomoHotSwitchTunAdapter<T, D>
where
    T: Fn() -> BoxFut<'static, Value> + Send + Sync + 'static,
    D: Fn() -> BoxFutDocument + Send + Sync + 'static,
{
    pub fn new(
        client_factory: ControllerClientFactory,
        read_tun_config: T,
        read_dns_enabled: D,
    ) -> Self {
        MihomoHotSwitchTunAdapter {
            client_factory,
            read_tun_config,
            read_dns_enabled,
            ready_timeout_ms: DEFAULT_READY_TIMEOUT_MS,
            external_tun_in_use: Box::new(|_| Box::pin(async { false })),
            dns_takeover: Box::new(|| Box::pin(async {})),
        }
    }

    /// The composition root supplies the takeover reload.
    pub fn with_dns_takeover(
        mut self,
        reload: impl Fn() -> BoxFut<'static, ()> + Send + Sync + 'static,
    ) -> Self {
        self.dns_takeover = Box::new(reload);
        self
    }

    /// The TS externalTunInUse probe: the composition root supplies the real
    /// network-interface scan (fixed TUN addresses / device-name match).
    pub fn with_external_tun_in_use(
        mut self,
        probe: impl for<'a> Fn(&'a str) -> BoxFut<'a, bool> + Send + Sync + 'static,
    ) -> Self {
        self.external_tun_in_use = Box::new(probe);
        self
    }

    #[cfg(test)]
    fn with_ready_timeout(mut self, ready_timeout_ms: u64) -> Self {
        self.ready_timeout_ms = ready_timeout_ms;
        self
    }

    async fn client(&self) -> Result<MihomoClient, IpcError> {
        (self.client_factory)().await
    }
}

impl<T, D> TunMutationAdapter for MihomoHotSwitchTunAdapter<T, D>
where
    T: Fn() -> BoxFut<'static, Value> + Send + Sync + 'static,
    D: Fn() -> BoxFutDocument + Send + Sync + 'static,
{
    fn recovery_required(&self) -> BoxFut<'_, bool> {
        Box::pin(async move {
            let Ok(client) = self.client().await else {
                return false;
            };
            matches!(client.get_config().await, Ok(current) if current["tun"]["enable"] == Value::Bool(true))
        })
    }

    fn get_active_runtime(&self) -> Option<u16> {
        // Runtime resolution is stable for one app lifetime, but this
        // interface is synchronous and the hot-switch composition no longer
        // consumes it — return None rather than cache secrets.
        None
    }

    fn enable(
        &self,
        intent: &MihomoOwnedTunIntent,
    ) -> BoxFut<'_, Result<TunEnableResult, IpcError>> {
        let intent = intent.clone();
        Box::pin(async move {
            let client = self.client().await?;
            let current = client.get_config().await?;
            let previous = current
                .get("tun")
                .cloned()
                .filter(Value::is_object)
                .unwrap_or_else(|| json!({ "enable": false }));
            let model = (self.read_tun_config)().await;
            let fallback = if intent.device == EMPTY_TUN_DEVICE {
                tun_profile::default_device()
            } else {
                intent.device
            };
            let device = tun_profile::resolve_device(Some(&model), &fallback);
            if current["tun"]["enable"] != Value::Bool(true)
                && (self.external_tun_in_use)(&device).await
            {
                return Ok(TunEnableResult::Conflict {
                    conflict_detail: "TUN_INTERFACE_IN_USE".to_string(),
                });
            }
            let data = document_config((self.read_dns_enabled)().await?.as_deref())?;
            let dns_enabled = !tun_profile::dns_takeover_needed(data.get("dns"));
            let stack = model["stack"].as_str().unwrap_or(&intent.stack);
            let mut next =
                tun_profile::runtime_tun_block(Some(&model), &device, stack, true, &data);
            // mihomo's PATCH keeps any omitted key and the block builder omits
            // empty route lists: send them explicitly so clearing a list in
            // settings clears it on the running core (hot-switch-adapter.ts).
            next.entry("route-address").or_insert(json!([]));
            next.entry("route-exclude-address").or_insert(json!([]));
            // Previous runtime-only fields carry over (the TS spread of the
            // rebuilt block over the previous one).
            if let Some(previous_object) = previous.as_object() {
                for (key, value) in previous_object {
                    next.entry(key.clone()).or_insert_with(|| value.clone());
                }
            }
            // clash-party parity: port-53 hijacking only exists when a live
            // DNS module can answer the hijacked queries. A profile without one
            // gets the managed DNS right after the switch (see below).
            if !dns_enabled {
                next.insert("dns-hijack".into(), json!([]));
            }
            let applied = client
                .patch_config_from(&current, &json!({ "tun": Value::Object(next) }))
                .await
                .and_then(|confirmed| {
                    if confirmed["tun"]["enable"] == true {
                        Ok(())
                    } else {
                        Err(IpcError::code(
                            code::INTERNAL,
                            "TUN_HOT_SWITCH_ENABLE_NOT_APPLIED",
                        ))
                    }
                });
            if let Err(error) = applied {
                // Restore both the previous TUN block and the original modes,
                // even if the failed PATCH itself changed one of them.
                let restored = client
                    .patch_config_from(&current, &json!({ "tun": previous }))
                    .await;
                return match restored {
                    Ok(config) if config["tun"]["enable"] == previous["enable"] => Err(error),
                    _ => Ok(TunEnableResult::RollbackRequired {
                        error_message: "TUN_HOT_SWITCH_ROLLBACK_UNCONFIRMED".to_string(),
                    }),
                };
            }

            // The profile has no usable DNS: TUN now takes DNS over with the
            // managed block (tun_profile.rs). mihomo cannot PATCH dns, so this
            // is the regular live reload of the TUN-on document. A failed
            // reload leaves TUN working on the system resolver.
            if !dns_enabled {
                (self.dns_takeover)().await;
            }

            // Route creation can trail the controller acknowledgement briefly.
            // Probe it in the background for diagnostics only: public test
            // endpoints must never turn a locally-confirmed TUN switch into a
            // 20-second UI block or a false rollback on a restricted network.
            let deadline =
                std::time::Instant::now() + std::time::Duration::from_millis(self.ready_timeout_ms);
            Ok(TunEnableResult::Active {
                readiness: Some(Box::pin(wait_for_tun_data_plane_ready(client, deadline))),
            })
        })
    }

    fn restore(&self) -> BoxFut<'_, Result<TunRestoreResult, IpcError>> {
        Box::pin(async move {
            let client = self.client().await?;
            let Ok(current) = client.get_config().await else {
                return Ok(TunRestoreResult::RestoreFailed {
                    error_message: "TUN_OPERATION_FAILED".to_string(),
                });
            };
            let mut tun = current
                .get("tun")
                .cloned()
                .filter(Value::is_object)
                .unwrap_or(Value::Null);
            if tun.is_null() {
                tun = json!({ "enable": false });
            } else {
                tun["enable"] = json!(false);
            }
            let confirmed = match client
                .patch_config_from(&current, &json!({ "tun": tun }))
                .await
            {
                Ok(confirmed) => confirmed,
                Err(error) => {
                    return Ok(TunRestoreResult::RestoreFailed {
                        error_message: machine_message(&error),
                    })
                }
            };
            if confirmed["tun"]["enable"] != Value::Bool(false) {
                return Ok(TunRestoreResult::RestoreFailed {
                    error_message: "TUN_HOT_SWITCH_DISABLE_NOT_APPLIED".to_string(),
                });
            }
            Ok(TunRestoreResult::Restored)
        })
    }
}

fn machine_message(error: &IpcError) -> String {
    let (machine_code, _) = error.parts();
    machine_code.to_string()
}

/* -------------------------------------------------------------------------- */
/* Tests                                                                       */
/* -------------------------------------------------------------------------- */

type ExternalTunProbe = Box<dyn for<'a> Fn(&'a str) -> BoxFut<'a, bool> + Send + Sync>;

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    use std::sync::Mutex;

    type Log = Vec<String>;
    type SharedLog = std::sync::Arc<Mutex<Log>>;
    type Configs = std::sync::Arc<Mutex<Vec<Value>>>;

    fn factory(configs: Configs, log: SharedLog, fail_patches: bool) -> ControllerClientFactory {
        let server = crate::mihomo::mock_controller::MockServer::start(
            "s3cret",
            move |method, path, body| match (method, path) {
                ("GET", "/configs") => {
                    let mut configs = configs.lock().unwrap();
                    if configs.len() == 1 {
                        return (200, configs[0].to_string());
                    }
                    (200, configs.remove(0).to_string())
                }
                ("PATCH", "/configs") => {
                    log.lock().unwrap().push(body.to_string());
                    if fail_patches {
                        (500, "no".to_string())
                    } else {
                        (204, String::new())
                    }
                }
                ("PUT", "/configs") => {
                    log.lock().unwrap().push(format!("PUT {body}"));
                    (204, String::new())
                }
                ("GET", "/version") => (200, json!({ "version": "v0.0.0-test" }).to_string()),
                _ => (404, String::new()),
            },
        );
        let port = server.port;
        std::sync::Arc::new(move || {
            let port = port;
            Box::pin(async move { MihomoClient::new(port, "s3cret") })
                as BoxFut<'static, Result<MihomoClient, IpcError>>
        }) as ControllerClientFactory
    }

    fn model_reader(model: Value) -> impl Fn() -> BoxFut<'static, Value> {
        let shared = std::sync::Arc::new(model);
        move || {
            let shared = shared.clone();
            Box::pin(async move { (*shared).clone() }) as BoxFut<'static, Value>
        }
    }

    fn dns_reader(document: Option<&'static str>) -> impl Fn() -> BoxFutDocument {
        move || Box::pin(async move { Ok(document.map(str::to_string)) }) as BoxFutDocument
    }

    #[tokio::test]
    async fn readiness_uses_first_positive_probe_and_bounds_stalled_requests() {
        use std::time::Duration;
        use tokio::io::{AsyncReadExt, AsyncWriteExt};
        for delay in [19, 0] {
            let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
            let client =
                MihomoClient::new(listener.local_addr().unwrap().port().into(), "").unwrap();
            let server = tokio::spawn(async move {
                // Hold one request open. Only the competing request responds.
                let (_stalled, _) = listener.accept().await.unwrap();
                let (mut socket, _) = listener.accept().await.unwrap();
                let mut request = [0; 2048];
                let n = socket.read(&mut request).await.unwrap();
                assert!(request[..n].starts_with(b"GET /proxies/DIRECT/delay?"));
                let body = json!({"delay":delay}).to_string();
                socket.write_all(format!("HTTP/1.1 200 OK\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}", body.len()).as_bytes()).await.unwrap();
                std::future::pending::<()>().await;
            });
            let deadline = std::time::Instant::now() + Duration::from_millis(800);
            let result = tokio::time::timeout(
                Duration::from_secs(3),
                wait_for_tun_data_plane_ready(client, deadline),
            )
            .await
            .expect("controller requests exceeded readiness budget");
            server.abort();
            assert_eq!(result.is_ok(), delay > 0);
        }
    }

    #[tokio::test]
    async fn unreadable_or_invalid_active_profile_never_mutates_tun() {
        for (document, reason) in [
            (None, "profile read failed"),
            (Some("dns: ["), "无法解析当前配置"),
        ] {
            let log: SharedLog = std::sync::Arc::new(Mutex::new(Vec::new()));
            let configs = std::sync::Arc::new(Mutex::new(vec![json!({"tun":{
                "enable": false, "dns-hijack":["any:53"], "route-exclude-address":["203.0.113.7/32"]
            }})]));
            let adapter = MihomoHotSwitchTunAdapter::new(
                factory(configs, log.clone(), false),
                model_reader(crate::enhancements::coerce_tun_config(&Value::Null)),
                move || {
                    Box::pin(async move {
                        document
                            .map(|text| Some(text.to_owned()))
                            .ok_or_else(|| IpcError::internal("profile read failed"))
                    }) as BoxFutDocument
                },
            );
            let intent = MihomoOwnedTunIntent {
                schema_version: 2,
                device: "Murge TUN".into(),
                stack: "mixed".into(),
            };
            let error = TunMutationAdapter::enable(&adapter, &intent)
                .await
                .unwrap_err();
            assert!(error.extract_message().contains(reason), "{error:?}");
            assert!(log.lock().unwrap().is_empty());
        }
    }

    #[tokio::test]
    async fn external_tun_in_use_reports_a_conflict_before_any_patch() {
        let log: SharedLog = std::sync::Arc::new(Mutex::new(Vec::new()));
        let configs: Configs =
            std::sync::Arc::new(Mutex::new(vec![json!({ "tun": { "enable": false } })]));
        let adapter = MihomoHotSwitchTunAdapter::new(
            factory(configs, log.clone(), false),
            model_reader(json!({ "device": EMPTY_TUN_DEVICE, "stack": "mixed", "mtu": 1500 })),
            dns_reader(None),
        )
        .with_external_tun_in_use(|_| Box::pin(async { true }));
        let intent = MihomoOwnedTunIntent {
            schema_version: 2,
            device: EMPTY_TUN_DEVICE.into(),
            stack: "mixed".into(),
        };
        let result = TunMutationAdapter::enable(&adapter, &intent).await;
        match result {
            Ok(TunEnableResult::Conflict { conflict_detail }) => {
                assert_eq!(conflict_detail, "TUN_INTERFACE_IN_USE");
            }
            other => panic!("expected a conflict, got {other:?}"),
        }
        // The probe fires BEFORE any mutation: no PATCH reached the controller.
        let log = log.lock().unwrap();
        assert!(log.is_empty(), "{log:?}");
    }

    #[tokio::test]
    async fn enable_patches_the_live_tun_block_and_confirms() {
        let log: SharedLog = std::sync::Arc::new(Mutex::new(Vec::new()));
        let configs: Configs = std::sync::Arc::new(Mutex::new(vec![
            json!({ "mode":"global", "find-process-mode":"always", "tun": { "enable": false, "route-address":["192.0.2.0/24"] } }),
            json!({ "mode":"global", "find-process-mode":"always", "tun": { "enable": true } }),
        ]));
        let adapter = MihomoHotSwitchTunAdapter::new(
            factory(configs, log.clone(), false),
            model_reader(json!({
                "device": "Mihomo", "mtu": 1500, "dnsHijack": ["any:53"],
                "autoRoute": true, "autoDetectInterface": true, "strictRoute": false
            })),
            dns_reader(Some("dns:\n  enable: true\nproxies:\n  - server: 203.0.113.7\n  - server: 2001:db8::1\n")),
        )
        .with_ready_timeout(50);
        let intent = MihomoOwnedTunIntent {
            schema_version: 2,
            device: EMPTY_TUN_DEVICE.into(),
            stack: "mixed".into(),
        };
        let result = TunMutationAdapter::enable(&adapter, &intent).await.unwrap();
        assert!(
            matches!(result, TunEnableResult::Active { .. }),
            "{result:?}"
        );
        let patch: Value = serde_json::from_str(&log.lock().unwrap()[0]).unwrap();
        assert_eq!(patch["tun"]["enable"], json!(true));
        assert_eq!(patch["mode"], "global");
        assert_eq!(patch["find-process-mode"], "always");
        assert_eq!(patch["tun"]["route-address"], json!([]));
        assert_eq!(
            patch["tun"]["route-exclude-address"],
            json!(["203.0.113.7/32", "2001:db8::1/128"])
        );
        assert_eq!(patch["tun"]["device"], tun_profile::default_device());
        assert_eq!(patch["tun"]["dns-hijack"], json!(["any:53"]));
    }

    #[tokio::test]
    async fn enable_clears_hijack_when_the_document_dns_is_off() {
        let log: SharedLog = std::sync::Arc::new(Mutex::new(Vec::new()));
        let configs: Configs = std::sync::Arc::new(Mutex::new(vec![
            json!({ "tun": { "enable": false } }),
            json!({ "tun": { "enable": true } }),
        ]));
        let adapter = MihomoHotSwitchTunAdapter::new(
            factory(configs, log.clone(), false),
            model_reader(json!({
                "device": "Mihomo", "mtu": 1500, "dnsHijack": ["any:53"],
                "autoRoute": true, "autoDetectInterface": true, "strictRoute": false
            })),
            dns_reader(Some("rules:\n  - MATCH,DIRECT\n")),
        )
        .with_ready_timeout(50);
        let intent = MihomoOwnedTunIntent {
            schema_version: 2,
            device: "Murge TUN".into(),
            stack: "mixed".into(),
        };
        let _ = TunMutationAdapter::enable(&adapter, &intent).await.unwrap();
        let patch: Value = serde_json::from_str(&log.lock().unwrap()[0]).unwrap();
        assert_eq!(patch["tun"]["dns-hijack"], json!([]));
    }

    #[tokio::test]
    async fn enable_runs_the_dns_takeover_only_without_a_live_dns_module() {
        for (document, expected) in [
            ("rules:\n  - MATCH,DIRECT\n", 1usize),
            ("dns:\n  enable: true\n", 0usize),
        ] {
            let log: SharedLog = std::sync::Arc::new(Mutex::new(Vec::new()));
            let configs: Configs = std::sync::Arc::new(Mutex::new(vec![
                json!({ "tun": { "enable": false } }),
                json!({ "tun": { "enable": true } }),
            ]));
            let runs = std::sync::Arc::new(std::sync::atomic::AtomicUsize::new(0));
            let counter = runs.clone();
            let adapter = MihomoHotSwitchTunAdapter::new(
                factory(configs, log.clone(), false),
                model_reader(json!({ "device": "Mihomo", "mtu": 1500, "dnsHijack": ["any:53"] })),
                dns_reader(Some(document)),
            )
            .with_dns_takeover(move || {
                let counter = counter.clone();
                Box::pin(async move {
                    counter.fetch_add(1, std::sync::atomic::Ordering::SeqCst);
                })
            })
            .with_ready_timeout(50);
            let intent = MihomoOwnedTunIntent {
                schema_version: 2,
                device: "Murge TUN".into(),
                stack: "mixed".into(),
            };
            let result = TunMutationAdapter::enable(&adapter, &intent).await.unwrap();
            assert!(
                matches!(result, TunEnableResult::Active { .. }),
                "{result:?}"
            );
            assert_eq!(
                runs.load(std::sync::atomic::Ordering::SeqCst),
                expected,
                "{document}"
            );
        }
    }

    #[tokio::test]
    async fn enable_rolls_back_when_the_patch_fails() {
        let log: SharedLog = std::sync::Arc::new(Mutex::new(Vec::new()));
        let configs: Configs =
            std::sync::Arc::new(Mutex::new(vec![json!({ "tun": { "enable": false } })]));
        let adapter = MihomoHotSwitchTunAdapter::new(
            factory(configs, log.clone(), true),
            model_reader(json!({ "device": "Mihomo", "mtu": 1500, "dnsHijack": ["any:53"] })),
            dns_reader(None),
        );
        let intent = MihomoOwnedTunIntent {
            schema_version: 2,
            device: "Murge TUN".into(),
            stack: "mixed".into(),
        };
        // Patch AND rollback both fail → the UNCONFIRMED machine code.
        let result = TunMutationAdapter::enable(&adapter, &intent).await.unwrap();
        assert!(
            matches!(&result, TunEnableResult::RollbackRequired { error_message }
                if error_message == "TUN_HOT_SWITCH_ROLLBACK_UNCONFIRMED"),
            "{result:?}"
        );
    }

    #[tokio::test]
    async fn enable_rollback_success_carries_the_original_machine_code() {
        // Success at the HTTP layer but the read-back shows process matching
        // was lost. Rollback must carry the pre-switch modes, not the drift.
        let log: SharedLog = std::sync::Arc::new(Mutex::new(Vec::new()));
        let configs: Configs = std::sync::Arc::new(Mutex::new(vec![
            json!({ "mode":"direct", "find-process-mode":"always", "tun": { "enable": false } }),
            json!({ "mode":"direct", "find-process-mode":"off", "tun": { "enable": true } }),
            json!({ "mode":"direct", "find-process-mode":"always", "tun": { "enable": false } }),
        ]));
        let adapter = MihomoHotSwitchTunAdapter::new(
            factory(configs, log.clone(), false),
            model_reader(json!({ "device": "Mihomo", "mtu": 1500, "dnsHijack": ["any:53"] })),
            dns_reader(None),
        )
        .with_ready_timeout(50);
        let intent = MihomoOwnedTunIntent {
            schema_version: 2,
            device: "Murge TUN".into(),
            stack: "mixed".into(),
        };
        let error = TunMutationAdapter::enable(&adapter, &intent)
            .await
            .unwrap_err();
        assert!(error.extract_message().contains("find-process-mode"));
        let rollback: Value = serde_json::from_str(&log.lock().unwrap()[1]).unwrap();
        assert_eq!(
            rollback,
            json!({"mode":"direct", "find-process-mode":"always", "tun":{"enable":false}})
        );
    }

    #[tokio::test]
    async fn restore_disables_tun_and_reports_unapplied() {
        let log: SharedLog = std::sync::Arc::new(Mutex::new(Vec::new()));
        let configs: Configs = std::sync::Arc::new(Mutex::new(vec![
            json!({ "tun": { "enable": true } }),
            json!({ "tun": { "enable": false } }),
        ]));
        let adapter = MihomoHotSwitchTunAdapter::new(
            factory(configs, log.clone(), false),
            model_reader(Value::Null),
            dns_reader(None),
        );
        let result = TunMutationAdapter::restore(&adapter).await.unwrap();
        assert!(matches!(result, TunRestoreResult::Restored), "{result:?}");
        let patch: Value = serde_json::from_str(&log.lock().unwrap()[0]).unwrap();
        assert_eq!(patch["tun"]["enable"], json!(false));

        // A disable that did not stick is the NOT_APPLIED state.
        let log: SharedLog = std::sync::Arc::new(Mutex::new(Vec::new()));
        let configs: Configs = std::sync::Arc::new(Mutex::new(vec![
            json!({ "tun": { "enable": true } }),
            json!({ "tun": { "enable": true } }),
        ]));
        let adapter = MihomoHotSwitchTunAdapter::new(
            factory(configs, log, false),
            model_reader(Value::Null),
            dns_reader(None),
        );
        let result = TunMutationAdapter::restore(&adapter).await.unwrap();
        assert!(
            matches!(&result, TunRestoreResult::RestoreFailed { error_message }
                if error_message == "TUN_HOT_SWITCH_DISABLE_NOT_APPLIED"),
            "{result:?}"
        );
    }

    #[test]
    fn document_dns_enabled_matches_the_apply_fail_safe() {
        let document_dns_enabled = |text: Option<&str>| {
            !tun_profile::dns_takeover_needed(document_config(text).unwrap().get("dns"))
        };
        assert!(document_dns_enabled(Some("dns:\n  enable: true\n")));
        assert!(!document_dns_enabled(Some("dns:\n  enable: false\n")));
        assert!(!document_dns_enabled(Some("rules:\n  - MATCH,DIRECT\n")));
        assert!(document_config(Some("dns: [")).is_err());
        assert!(document_config(Some("- a sequence")).is_err());
        assert!(document_config(Some("")).is_err());
        assert!(!document_dns_enabled(None));
    }
}
