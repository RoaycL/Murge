//! Preview records only safe values and counts, never script output, provider
//! URLs, rule lines, credentials, custom keys or intermediate configuration.
use super::OverrideItem;
use serde_json::{json, Map, Value};
use std::collections::{BTreeMap, HashMap};

#[derive(Default)]
pub(super) struct Trace<'a> {
    pub(super) steps: Vec<Value>,
    final_values: Value,
    local_device: &'a str,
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

pub(crate) fn run(
    base: &str,
    items: &[OverrideItem],
    local_device: &str,
) -> (super::ApplyOverridesResult, Vec<Value>, Value) {
    let mut trace = Trace {
        local_device,
        ..Trace::default()
    };
    let result = super::apply(base, items, None, Some(&mut trace));
    (result, trace.steps, trace.final_values)
}

// A script can put arbitrary input into a device field. Only names already
// known to the application may cross this boundary as readable strings.
fn device(value: &Value, local: &str) -> Value {
    match value.as_str().filter(|s| !s.is_empty()) {
        Some(s)
            if s == crate::tun_profile::EMPTY_TUN_DEVICE
                || s == local
                || s == crate::tun_profile::default_device() =>
        {
            value.clone()
        }
        Some(_) => json!({"masked":true}),
        None => Value::Null,
    }
}

pub(crate) fn summary(config: &Value, rules: &Value, local_device: &str) -> Value {
    json!({
        "mode": choice(&config["mode"], &["rule", "global", "direct"]),
        "find-process-mode": choice(&config["find-process-mode"], &["strict", "always", "off"]),
        "tun.device": device(&config["tun"]["device"], local_device),
        "tun.enable": config["tun"]["enable"].as_bool(),
        "rules": rules.as_array().map(Vec::len)
    })
}

// An edit or reorder can keep the rule count unchanged. Match occurrences,
// not just unique values, and send positions and counts, never rule bodies.
fn rule_delta(before: Option<&Value>, after: Option<&Value>) -> Option<Value> {
    fn list(value: Option<&Value>) -> Option<&[Value]> {
        match value {
            Some(Value::Array(items)) => Some(items.as_slice()),
            None => Some(&[][..]),
            _ => None,
        }
    }
    let (old, new) = (list(before)?, list(after)?);
    let prefix = old.iter().zip(new).take_while(|(x, y)| x == y).count();
    if prefix == old.len() && prefix == new.len() {
        return None;
    }
    let old = &old[prefix..];
    let new = &new[prefix..];
    let suffix = old
        .iter()
        .rev()
        .zip(new.iter().rev())
        .take_while(|(x, y)| x == y)
        .count();
    let mut remaining = HashMap::<&str, usize>::new();
    for rule in &old[..old.len() - suffix] {
        *remaining.entry(rule.as_str()?).or_default() += 1;
    }
    let mut added = 0usize;
    for rule in &new[..new.len() - suffix] {
        match remaining.get_mut(rule.as_str()?) {
            Some(n) if *n > 0 => *n -= 1,
            _ => added += 1,
        }
    }
    let removed = remaining.values().sum::<usize>();
    Some(json!({"first":prefix + 1, "added":added, "removed":removed}))
}

impl Trace<'_> {
    pub(super) fn capture(&mut self, config: &Value) {
        self.final_values = summary(config, &config["rules"], self.local_device);
    }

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
                    &["enable", "stack", "device"]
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
            "tun.device" => |_| None,
            "tun.stack" => |v| choice(v, &["system", "mixed", "gvisor"]),
            _ => {
                self.other += 1;
                return;
            }
        };
        let display = |value: &Value| {
            if key == "tun.device" {
                Some(device(value, self.local_device))
            } else {
                summary(value)
            }
        };
        let mut field = json!({
            "key": key,
            "action": if before.is_none() { "add" } else if after.is_none() { "remove" } else { "change" },
            "before": before.and_then(display),
            "after": after.and_then(display),
        });
        if key == "rules" {
            if let Some(delta) = rule_delta(before, after) {
                field["delta"] = delta;
            }
        }
        self.fields.push(field);
    }

    pub(super) fn finish(&mut self, item: &OverrideItem, warnings: usize, skipped: bool) {
        let mut step = json!({"name":name(item), "kind":item.kind, "scope":item.scope,
           "otherChanges":self.other, "warnings":warnings, "skipped":skipped});
        step["fields"] = Value::Array(std::mem::take(&mut self.fields));
        self.steps.push(step);
        self.other = 0;
    }
}

fn choice(value: &Value, options: &[&str]) -> Option<Value> {
    let text = value.as_str()?;
    options
        .iter()
        .find(|s| s.eq_ignore_ascii_case(text))
        .map(|s| Value::from(*s))
}
