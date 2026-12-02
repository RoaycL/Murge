//! 机场：imported subscriptions used as proxy providers of the active config.
//!
//! A multi-airport setup (入口 → 机场 → 地区 → 节点) groups the nodes of
//! several subscriptions. Instead of copying a backup airport's URL into an
//! override as a `proxy-providers` entry, any imported subscription can be
//! marked as an airport: every config build injects its nodes as an
//! `inline` provider named after the profile, so a group can say
//! `use: [备用机场]` and filter it by region. The subscription keeps its own
//! refresh (UA, proxy, interval) in the 配置 page.
//!
//! The active subscription is available the same way under a fixed name
//! ([`ACTIVE_NAMES`]), injected only when a group uses it. A global override
//! can then keep the "current subscription is the main airport" trick without
//! `include-all-proxies`, which also picks up local nodes.

use std::collections::HashSet;
use std::sync::Arc;

use once_cell::sync::OnceCell;
use serde_json::{json, Map, Value};

use crate::override_apply::{parse_yaml_to_object, stringify_yaml};

/// Provider names that stand for the active subscription.
pub const ACTIVE_NAMES: [&str; 2] = ["当前订阅", "current-subscription"];

/// One stored profile: its display name and raw document.
pub struct ProfileDocument {
    pub name: String,
    pub document: String,
}

/// Reads a stored profile by id. Registered once at startup.
pub type ProfileReader = Arc<dyn Fn(&str) -> Option<ProfileDocument> + Send + Sync>;

static READER: OnceCell<ProfileReader> = OnceCell::new();

pub fn initialize(reader: ProfileReader) {
    let _ = READER.set(reader);
}

fn reader() -> Option<ProfileReader> {
    READER.get().cloned()
}

/// Every provider name used by a `use` list in the document's groups.
fn used_providers(config: &Map<String, Value>) -> HashSet<String> {
    config
        .get("proxy-groups")
        .and_then(Value::as_array)
        .map(|groups| {
            groups
                .iter()
                .filter_map(|group| group.get("use").and_then(Value::as_array))
                .flatten()
                .filter_map(Value::as_str)
                .map(str::to_string)
                .collect()
        })
        .unwrap_or_default()
}

/// The nodes a subscription lists directly (`proxies`).
fn listed_proxies(document: &str) -> Vec<Value> {
    parse_yaml_to_object(document)
        .and_then(|config| config.get("proxies").and_then(Value::as_array).cloned())
        .unwrap_or_default()
        .into_iter()
        .filter(|proxy| {
            proxy.get("name").and_then(Value::as_str).is_some()
                && proxy.get("type").and_then(Value::as_str).is_some()
        })
        .collect()
}

fn inline_provider(proxies: Vec<Value>) -> Value {
    json!({
        "type": "inline",
        "payload": proxies,
        "health-check": {
            "enable": true,
            "url": "https://www.gstatic.com/generate_204",
            "interval": 600,
        },
    })
}

/// The provider name a profile gets: its trimmed display name.
pub fn provider_name(profile_name: &str) -> String {
    profile_name.trim().to_string()
}

/// Inject the airports into `config`. `read` resolves a profile id. Returns
/// the warnings for airports that could not be added.
pub fn apply_to_config(
    config: &mut Map<String, Value>,
    airports: &[String],
    active_id: Option<&str>,
    read: &dyn Fn(&str) -> Option<ProfileDocument>,
) -> Vec<String> {
    let mut warnings = Vec::new();
    let mut providers = config
        .get("proxy-providers")
        .and_then(Value::as_object)
        .cloned()
        .unwrap_or_default();
    let declared: HashSet<String> = providers.keys().cloned().collect();
    let mut added = false;
    let mut seen_ids = HashSet::new();

    for id in airports {
        if !seen_ids.insert(id.as_str()) {
            continue;
        }
        // A deleted profile simply drops out.
        let Some(profile) = read(id) else { continue };
        let name = provider_name(&profile.name);
        if name.is_empty() || ACTIVE_NAMES.contains(&name.as_str()) {
            warnings.push(format!(
                "机场「{}」的名称不能用作外部策略名，已跳过",
                profile.name
            ));
            continue;
        }
        if declared.contains(&name) || providers.contains_key(&name) {
            warnings.push(format!("机场「{name}」与配置里已有的外部策略重名，已跳过"));
            continue;
        }
        let proxies = listed_proxies(&profile.document);
        if proxies.is_empty() {
            warnings.push(format!(
                "机场「{name}」的订阅没有直接列出节点，无法用作机场"
            ));
            continue;
        }
        providers.insert(name, inline_provider(proxies));
        added = true;
    }

    let used = used_providers(config);
    let wanted: Vec<&str> = ACTIVE_NAMES
        .iter()
        .copied()
        .filter(|name| used.contains(*name) && !declared.contains(*name))
        .collect();
    if !wanted.is_empty() {
        match active_id.and_then(read) {
            Some(profile) => {
                let proxies = listed_proxies(&profile.document);
                if proxies.is_empty() {
                    warnings.push(format!(
                        "当前订阅「{}」没有直接列出节点，「{}」为空",
                        profile.name, wanted[0]
                    ));
                } else {
                    for name in wanted {
                        providers.insert(name.to_string(), inline_provider(proxies.clone()));
                    }
                    added = true;
                }
            }
            None => warnings.push("没有正在使用的订阅，「当前订阅」为空".into()),
        }
    }

    if added {
        config.insert("proxy-providers".into(), Value::Object(providers));
    }
    warnings
}

/// Document form of [`apply_to_config`]. Leaves the text untouched (no
/// re-serialization) when there is nothing to inject.
pub fn apply_to_document(
    document: &str,
    airports: &[String],
    active_id: Option<&str>,
    read: &dyn Fn(&str) -> Option<ProfileDocument>,
) -> (String, Vec<String>) {
    let mentions_active = ACTIVE_NAMES.iter().any(|name| document.contains(name));
    if airports.is_empty() && !mentions_active {
        return (document.to_string(), Vec::new());
    }
    let Some(mut config) = parse_yaml_to_object(document) else {
        return (document.to_string(), Vec::new());
    };
    let before = config.get("proxy-providers").cloned();
    let warnings = apply_to_config(&mut config, airports, active_id, read);
    if config.get("proxy-providers").cloned() == before {
        return (document.to_string(), warnings);
    }
    (stringify_yaml(Value::Object(config)), warnings)
}

/// The hook used by the local layer: the registered profile reader.
pub fn apply_global(
    document: &str,
    airports: &[String],
    active_id: Option<&str>,
) -> (String, Vec<String>) {
    match reader() {
        Some(read) => apply_to_document(document, airports, active_id, read.as_ref()),
        None => (document.to_string(), Vec::new()),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const AIRPORT_B: &str = "proxies:\n  - name: B-HK\n    type: ss\n    server: b.example\n    port: 1\n    cipher: aes-128-gcm\n    password: x\n  - name: B-JP\n    type: ss\n    server: b.example\n    port: 2\n    cipher: aes-128-gcm\n    password: x\n";
    const ACTIVE_A: &str = "proxies:\n  - name: A-HK\n    type: ss\n    server: a.example\n    port: 1\n    cipher: aes-128-gcm\n    password: x\n";

    fn read(id: &str) -> Option<ProfileDocument> {
        match id {
            "b" => Some(ProfileDocument {
                name: " 备用机场 ".into(),
                document: AIRPORT_B.into(),
            }),
            "a" => Some(ProfileDocument {
                name: "主力".into(),
                document: ACTIVE_A.into(),
            }),
            "providers-only" => Some(ProfileDocument {
                name: "只有 provider".into(),
                document: "proxy-providers:\n  p:\n    type: http\n    url: https://x\n".into(),
            }),
            _ => None,
        }
    }

    fn config(text: &str) -> Map<String, Value> {
        parse_yaml_to_object(text).unwrap()
    }

    #[test]
    fn marked_subscriptions_become_inline_providers() {
        let mut cfg = config(
            "proxies: []\nproxy-groups:\n  - name: 备用\n    type: select\n    use: [备用机场]\n",
        );
        let warnings = apply_to_config(
            &mut cfg,
            &["b".into(), "b".into(), "gone".into()],
            Some("a"),
            &read,
        );
        assert!(warnings.is_empty(), "{warnings:?}");
        let provider = &cfg["proxy-providers"]["备用机场"];
        assert_eq!(provider["type"], "inline");
        let names: Vec<&str> = provider["payload"]
            .as_array()
            .unwrap()
            .iter()
            .map(|p| p["name"].as_str().unwrap())
            .collect();
        assert_eq!(names, ["B-HK", "B-JP"]);
        assert_eq!(provider["health-check"]["enable"], true);
        // The active subscription is not injected unless a group uses it.
        assert!(cfg["proxy-providers"].get("当前订阅").is_none());
    }

    #[test]
    fn the_active_subscription_is_injected_only_when_used() {
        let mut cfg = config("proxy-groups:\n  - name: 主力-香港\n    type: select\n    use: [当前订阅]\n    filter: HK\n");
        let warnings = apply_to_config(&mut cfg, &[], Some("a"), &read);
        assert!(warnings.is_empty(), "{warnings:?}");
        let payload = cfg["proxy-providers"]["当前订阅"]["payload"]
            .as_array()
            .unwrap();
        assert_eq!(payload[0]["name"], "A-HK");

        let mut english = config(
            "proxy-groups:\n  - name: g\n    type: select\n    use: [current-subscription]\n",
        );
        apply_to_config(&mut english, &[], Some("a"), &read);
        assert!(english["proxy-providers"]
            .get("current-subscription")
            .is_some());
        assert!(english["proxy-providers"].get("当前订阅").is_none());
    }

    #[test]
    fn declared_providers_win_and_unusable_airports_warn() {
        let mut cfg = config("proxy-providers:\n  备用机场:\n    type: http\n    url: https://keep\n  当前订阅:\n    type: http\n    url: https://mine\nproxy-groups:\n  - name: g\n    type: select\n    use: [当前订阅]\n");
        let warnings = apply_to_config(
            &mut cfg,
            &["b".into(), "providers-only".into()],
            Some("a"),
            &read,
        );
        assert_eq!(cfg["proxy-providers"]["备用机场"]["url"], "https://keep");
        assert_eq!(cfg["proxy-providers"]["当前订阅"]["url"], "https://mine");
        assert_eq!(warnings.len(), 2, "{warnings:?}");
        assert!(warnings[0].contains("重名"));
        assert!(warnings[1].contains("没有直接列出节点"));
    }

    #[test]
    fn untouched_documents_keep_their_text() {
        let text = "# comment\nproxies: []\n";
        assert_eq!(apply_to_document(text, &[], Some("a"), &read).0, text);
        assert_eq!(
            apply_to_document(text, &["gone".into()], Some("a"), &read).0,
            text
        );
        let used = "proxy-groups:\n  - name: g\n    type: select\n    use: [当前订阅]\n";
        let (out, warnings) = apply_to_document(used, &[], None, &read);
        assert_eq!(out, used);
        assert_eq!(warnings.len(), 1);
    }

    /// `MURGE_E2E_MIHOMO=<mihomo binary> cargo test --lib airports::tests::mihomo_accepts`
    /// runs `mihomo -t` on a 入口 → 机场 → 地区 document using both kinds.
    #[test]
    fn mihomo_accepts_injected_airports() {
        let Some(binary) = std::env::var_os("MURGE_E2E_MIHOMO") else {
            return;
        };
        let doc = "proxy-groups:\n  - {name: 入口, type: select, proxies: [主力-香港, 备用-香港]}\n  - {name: 主力-香港, type: select, use: [当前订阅], filter: HK}\n  - {name: 备用-香港, type: url-test, use: [备用机场], filter: HK}\nrules:\n  - MATCH,入口\n";
        let (text, warnings) = apply_to_document(doc, &["b".into()], Some("a"), &read);
        assert!(warnings.is_empty(), "{warnings:?}");
        let dir = std::env::temp_dir().join(format!("murge-airports-e2e-{}", uuid::Uuid::new_v4()));
        std::fs::create_dir_all(&dir).unwrap();
        std::fs::write(dir.join("config.yaml"), &text).unwrap();
        let output = std::process::Command::new(binary)
            .arg("-d")
            .arg(&dir)
            .arg("-t")
            .output()
            .unwrap();
        let log = String::from_utf8_lossy(&output.stdout).to_string();
        let _ = std::fs::remove_dir_all(&dir);
        assert!(
            output.status.success() && log.contains("test is successful"),
            "{log}\n{text}"
        );
    }
}
