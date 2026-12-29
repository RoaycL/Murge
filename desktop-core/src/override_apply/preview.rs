//! Preview records only safe values and counts, never script output, provider
//! URLs, rule lines, credentials, custom keys or intermediate configuration.
use super::OverrideItem;
use serde_json::{json, Map, Value};
use std::collections::BTreeMap;

#[derive(Default)]
pub(super) struct Changes {
    fields: Vec<Value>,
    other: usize,
}

pub(super) fn name(item: &OverrideItem) -> String {
    let name = crate::redact::redact_log_text(&item.name);
    if name.contains("://") {
        crate::redact::redact_credentials(&name)
    } else {
        name
    }
}

impl Changes {
    pub(super) fn script(&mut self, before: &Map<String, Value>, after: &Map<String, Value>) {
        for (key, value) in before {
            self.compare(key, Some(value), after.get(key));
        }
        for (key, value) in after {
            if !before.contains_key(key) {
                self.compare(key, None, Some(value));
            }
        }
    }

    // A YAML step can touch the same root multiple times (rules, +rules,
    // rules+). Compare its net effect and copy only the addressed roots.
    pub(super) fn yaml(
        &mut self,
        before: BTreeMap<&str, Option<Value>>,
        after: &Map<String, Value>,
    ) {
        for (key, previous) in before {
            self.compare(key, previous.as_ref(), after.get(key));
        }
    }

    fn compare(&mut self, key: &str, before: Option<&Value>, after: Option<&Value>) {
        if before == after {
            return;
        }
        let summary: fn(&Value) -> Option<Value> = match key {
            "mode" => |v| choice(v, &["rule", "global", "direct"]),
            "find-process-mode" => |v| choice(v, &["strict", "always", "off"]),
            "port" | "mixed-port" | "socks-port" | "tproxy-port" | "redir-port" => {
                |v| v.as_u64().filter(|n| *n <= 65535).map(Value::from)
            }
            "external-controller" => |v| {
                v.as_str()?
                    .rsplit_once(':')?
                    .1
                    .parse::<u16>()
                    .ok()
                    .map(Value::from)
            },
            "tun" | "dns" | "sniffer" => {
                // A changed root does not imply a changed switch. Show
                // unsupported settings as a separate, value-free root entry.
                let children: &[&str] = if key == "tun" {
                    &["enable", "stack"]
                } else {
                    &["enable"]
                };
                for &child in children {
                    self.compare(
                        &format!("{key}.{child}"),
                        before.and_then(|v| v.get(child)),
                        after.and_then(|v| v.get(child)),
                    );
                }
                let changed = |left: Option<&Value>, right: Option<&Value>| {
                    left.is_some_and(|value| match value.as_object() {
                        None => true,
                        Some(map) if map.is_empty() => right.is_none(),
                        Some(map) => map.iter().any(|(k, v)| {
                            !children.contains(&k.as_str())
                                && right.and_then(|r| r.get(k)) != Some(v)
                        }),
                    })
                };
                if !changed(before, after) && !changed(after, before) {
                    return;
                }
                |_| None
            }
            "tun.enable" | "dns.enable" | "sniffer.enable" | "ipv6" | "allow-lan"
            | "tcp-concurrent" | "unified-delay" => |v| v.as_bool().map(Value::from),
            "rules" | "proxies" | "proxy-groups" | "listeners" => {
                |v| v.as_array().map(|a| a.len().into())
            }
            "proxy-providers" | "rule-providers" | "hosts" | "sub-rules" => {
                |v| v.as_object().map(|a| a.len().into())
            }
            "log-level" => |v| choice(v, &["silent", "error", "warning", "info", "debug"]),
            "tun.stack" => |v| choice(v, &["system", "mixed", "gvisor"]),
            _ => {
                self.other += 1;
                return;
            }
        };
        self.fields.push(json!({
            "key": key,
            "action": if before.is_none() { "add" } else if after.is_none() { "remove" } else { "change" },
            "before": before.and_then(summary),
            "after": after.and_then(summary),
        }));
    }

    pub(super) fn finish(self, item: &OverrideItem, warnings: usize, skipped: bool) -> Value {
        json!({"name":name(item), "kind":item.kind, "scope":item.scope,
           "fields":self.fields, "otherChanges":self.other, "warnings":warnings, "skipped":skipped})
    }
}

fn choice(value: &Value, options: &[&str]) -> Option<Value> {
    let text = value.as_str()?;
    options
        .iter()
        .find(|s| s.eq_ignore_ascii_case(text))
        .map(|s| Value::from(*s))
}
