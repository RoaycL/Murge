//! Override application engine — Rust port of
//! `src/main/kernel/overrides/apply-overrides.ts` (YAML kind) and
//! `profile-kernel-config.ts` (`profileKernelConfigErrors` gate).
//!
//! The pipeline: parse the base document into an object model → apply each
//! enabled override in `order` → re-serialize. Every step fails OPEN at the
//! per-item level: a malformed YAML override leaves the current config intact
//! and adds a warning, so one bad override can never break the kernel start.
//!
//! The `js` kind runs through the sealed boa sandbox (`crate::js_sandbox`) —
//! the `node:vm` contract port (shadow console, no Node globals, hard
//! runaway-trap bound). YAML parsing and output go
//! through `crate::yaml_value`, which follows the Electron `yaml` package's
//! rules; output may still differ byte-wise (no 80-column folding), which is
//! semantically neutral for mihomo.

pub(crate) mod preview;

use std::collections::{HashMap, VecDeque};
use std::sync::Arc;

use serde_json::{Map, Value};
use yaml_rust2::Yaml;

use crate::error::IpcError;
use crate::override_model::{OverrideItem, KIND_JS, KIND_YAML};

/// The transformed document plus non-fatal diagnostics.
pub struct ApplyOverridesResult {
    pub text: String,
    pub warnings: Vec<String>,
}

/// Only local snapshots need provenance. No script or full config is retained.
#[derive(PartialEq)]
pub(crate) enum RuleOwner {
    Override {
        id: String,
        name: String,
        profile_id: Option<String>,
    },
    Unconfirmed,
}

pub(crate) type RuleOwners = Vec<Option<Arc<RuleOwner>>>;

fn owner(item: &OverrideItem) -> Arc<RuleOwner> {
    Arc::new(RuleOwner::Override {
        id: item.id.clone(),
        name: item.name.clone(),
        profile_id: item.profile_id.clone(),
    })
}

// JS can replace the array or mutate it in place. Check for an intact old
// array before matching individual lines: a prepend can duplicate a late rule.
fn trace_script(
    previous: &Map<String, Value>,
    next: &Map<String, Value>,
    item: &OverrideItem,
    owners: &mut RuleOwners,
) {
    fn rules(config: &Map<String, Value>) -> &[Value] {
        config
            .get("rules")
            .and_then(Value::as_array)
            .map(Vec::as_slice)
            .unwrap_or_default()
    }
    let before = rules(previous);
    let after = rules(next);
    if before == after {
        return;
    }
    let current = owner(item);
    let appended = after.starts_with(before);
    let prepended = after.ends_with(before);
    if appended || prepended {
        let extra = after.len() - before.len();
        let uncertain = Arc::new(RuleOwner::Unconfirmed);
        let at = |i: usize, offset: usize| match i.checked_sub(offset) {
            Some(j) if j < before.len() => owners.get(j).cloned().flatten(),
            _ => Some(current.clone()),
        };
        *owners = (0..after.len())
            .map(|i| {
                let source = at(i, if appended { 0 } else { extra });
                // If both placements fit, only the positions on which they
                // disagree must be read-only. None denotes a real profile row.
                if appended && prepended && source != at(i, extra) {
                    Some(uncertain.clone())
                } else {
                    source
                }
            })
            .collect();
        return;
    }
    // General reorder: consume surviving raw lines in occurrence order.
    let mut slots: HashMap<&str, VecDeque<usize>> = HashMap::new();
    for (i, rule) in before.iter().enumerate() {
        if let Some(line) = rule.as_str() {
            slots.entry(line).or_default().push_back(i);
        }
    }
    *owners = after
        .iter()
        .map(|rule| {
            let line = rule.as_str()?;
            match slots.get_mut(line).and_then(VecDeque::pop_front) {
                Some(index) => owners.get(index).cloned().flatten(),
                None => Some(current.clone()),
            }
        })
        .collect();
}

fn is_plain_object(value: &Value) -> bool {
    value.is_object()
}

/// Combine array leaves, deduplicating by stringified value.
fn merge_list(
    base: &Value,
    next: &Value,
    mode: &str,
    mut accepted: impl FnMut(Option<usize>),
) -> Value {
    let empty = Vec::new();
    let lhs = base.as_array().unwrap_or(&empty);
    let rhs = next.as_array().unwrap_or(&empty);
    let mut seen = std::collections::HashSet::new();
    let mut out: Vec<Value> = Vec::new();
    let ordered = if mode == "prepend" {
        [(rhs, false), (lhs, true)]
    } else {
        [(lhs, true), (rhs, false)]
    };
    for (list, original) in ordered {
        for (index, value) in list.iter().enumerate() {
            let key = serde_json::to_string(value).unwrap_or_default();
            if seen.insert(key) {
                accepted(original.then_some(index));
                out.push(value.clone());
            }
        }
    }
    Value::Array(out)
}

/// Deep-merge a YAML override object into the base config.
///
/// Plain objects merge recursively; arrays and scalars replace unless the key
/// uses the `+key` (prepend) or `key+` (append) modifier, in which case the
/// base list is combined with the override list. The modifier name is always
/// written back as the clean `key`, so `+rules` becomes `rules`.
pub fn merge_override_object(base: &mut Map<String, Value>, r#override: &Map<String, Value>) {
    merge_object(base, r#override, None);
}

fn merge_key(raw: &str) -> (&str, Option<&'static str>) {
    if let Some(key) = raw.strip_suffix('+') {
        (key, Some("append"))
    } else if let Some(key) = raw.strip_prefix('+') {
        (key, Some("prepend"))
    } else {
        (raw, None)
    }
}

fn merge_object(
    base: &mut Map<String, Value>,
    r#override: &Map<String, Value>,
    mut trace: Option<(&mut RuleOwners, &OverrideItem)>,
) {
    for (raw_key, value) in r#override.iter() {
        let (key, mode) = merge_key(raw_key);
        let key = key.to_owned();
        let source = trace.as_mut().filter(|_| key == "rules");
        if let Some(direction) = mode {
            let previous = base.get(&key).unwrap_or(&Value::Null);
            let merged = if let Some((owners, item)) = source {
                let current = owner(item);
                let mut updated = Vec::new();
                let merged = merge_list(previous, value, direction, |index| {
                    updated.push(match index {
                        Some(i) => owners.get(i).cloned().flatten(),
                        None => Some(current.clone()),
                    });
                });
                **owners = updated;
                merged
            } else {
                merge_list(previous, value, direction, |_| {})
            };
            base.insert(key, merged);
            continue;
        }

        if let Some((owners, item)) = source {
            **owners = vec![Some(owner(item)); value.as_array().map_or(0, Vec::len)];
        }
        let base_value = base.get(&key).cloned().unwrap_or(Value::Null);
        if is_plain_object(&base_value) && is_plain_object(value) {
            if let (Some(base_object), Some(override_object)) =
                (base_value.as_object(), value.as_object())
            {
                let mut merged = base_object.clone();
                merge_override_object(&mut merged, override_object);
                base.insert(key, Value::Object(merged));
            }
        } else {
            base.insert(key, value.clone());
        }
    }
}

/// Parse a YAML document into the object model. Returns None on parse errors,
/// duplicate keys or non-mapping roots (fail-open upstream).
pub fn parse_yaml_to_object(text: &str) -> Option<Map<String, Value>> {
    crate::yaml_value::parse_object(text)
}

/// Serialize the object model back to YAML (the runtime config text).
pub fn stringify_yaml(value: Value) -> String {
    crate::yaml_value::stringify(&value)
}

fn is_runnable(item: &OverrideItem) -> bool {
    item.enabled && !item.content.trim().is_empty()
}

/// Structural validation for a single override item, independent of any base
/// document. Returns Some(copy) when the item is malformed, None when
/// structurally acceptable.
pub fn validate_override_content(item: &OverrideItem) -> Option<String> {
    if item.content.trim().is_empty() {
        return Some("覆写内容为空".into());
    }
    if item.kind == KIND_YAML {
        return if parse_yaml_to_object(&item.content).is_some() {
            None
        } else {
            Some("YAML 覆写解析失败，需要是一个映射对象".into())
        };
    }
    if item.kind == KIND_JS {
        return crate::js_sandbox::validate_js_override(&item.content);
    }
    Some("未知的覆写类型".into())
}

/// Apply every enabled override (already selected & ordered by the caller) to
/// a base profile document. With no runnable overrides the base text is
/// returned verbatim.
pub fn apply_overrides_to_document(base: &str, items: &[OverrideItem]) -> ApplyOverridesResult {
    apply_with_rule_owners(base, items, None)
}

pub(crate) fn apply_with_rule_owners(
    base: &str,
    items: &[OverrideItem],
    owners: Option<&mut RuleOwners>,
) -> ApplyOverridesResult {
    apply(base, items, owners, None)
}

fn apply(
    base: &str,
    items: &[OverrideItem],
    mut owners: Option<&mut RuleOwners>,
    mut trace: Option<&mut preview::Trace>,
) -> ApplyOverridesResult {
    let runnable: Vec<&OverrideItem> = items.iter().filter(|item| is_runnable(item)).collect();
    if runnable.is_empty() && trace.is_none() {
        return ApplyOverridesResult {
            text: base.to_string(),
            warnings: Vec::new(),
        };
    }

    let Some(config) = parse_yaml_to_object(base) else {
        // Base is unparseable — leave it verbatim and let the validator reject it.
        return ApplyOverridesResult {
            text: base.to_string(),
            warnings: vec!["基础配置文件无法解析，已跳过全部覆写".into()],
        };
    };
    let mut config = config;

    let mut warnings: Vec<String> = Vec::new();
    let mut ordered: Vec<&OverrideItem> = runnable;
    ordered.sort_by_key(|item| item.order);
    for item in ordered {
        let prior_warnings = warnings.len();
        if item.kind == KIND_YAML {
            let Some(r#override) = parse_yaml_to_object(&item.content) else {
                if let Some(changes) = trace.as_deref_mut() {
                    changes.finish(item, 1, true);
                }
                warnings.push(format!(
                    "覆写「{}」YAML 解析失败，已跳过",
                    preview::name(item)
                ));
                continue;
            };
            let before = trace.as_ref().map(|_| {
                r#override
                    .keys()
                    .map(|raw| merge_key(raw).0)
                    .map(|key| (key, config.get(key).cloned()))
                    .collect()
            });
            merge_object(
                &mut config,
                &r#override,
                owners.as_deref_mut().map(|v| (v, item)),
            );
            if let (Some(changes), Some(previous)) = (trace.as_deref_mut(), before) {
                changes.yaml(previous, &config);
            }
        } else {
            // JS kind: the sealed sandbox (see module doc).
            let result =
                crate::js_sandbox::run_js_override(&item.content, &Value::Object(config.clone()));
            if let Some(changes) = trace.as_deref_mut() {
                // Both exception text and console messages can contain the
                // entire configuration. Only fixed diagnostics cross IPC.
                if result.failed {
                    warnings.push(format!(
                        "覆写「{}」脚本执行失败，已跳过",
                        preview::name(item)
                    ));
                    changes.finish(item, 1, true);
                    continue;
                }
                if !result.warnings.is_empty() {
                    warnings.push(format!(
                        "覆写「{}」产生 {} 条脚本消息，已隐藏内容",
                        preview::name(item),
                        result.warnings.len()
                    ));
                }
            } else {
                warnings.extend(
                    result
                        .warnings
                        .into_iter()
                        .map(|message| format!("覆写「{}」：{}", item.name, message)),
                );
                if result.failed {
                    continue;
                }
            }
            config = match result.next {
                Value::Object(map) => {
                    if let Some(changes) = trace.as_deref_mut() {
                        changes.script(&config, &map);
                    }
                    if let Some(owners) = owners.as_deref_mut() {
                        trace_script(&config, &map, item, owners);
                    }
                    map
                }
                // run_js_override always returns an object here; the guard
                // keeps the merge chain object-typed regardless.
                _ => continue,
            };
        }
        if let Some(changes) = trace.as_deref_mut() {
            changes.finish(item, warnings.len() - prior_warnings, false);
        }
    }

    let config = Value::Object(config);
    if let Some(trace) = trace {
        trace.capture(&config);
        if trace.steps.is_empty() {
            return ApplyOverridesResult {
                text: base.to_owned(),
                warnings,
            };
        }
    }
    ApplyOverridesResult {
        text: stringify_yaml(config),
        warnings,
    }
}

/// Structural gate for a runtime profile config — Rust port of
/// `profileKernelConfigErrors`. YAML parse-error copy follows the Rust parser
/// (engine-specific wording, documented).
pub fn profile_kernel_config_errors(text: &str) -> Vec<String> {
    let mut errors: Vec<String> = Vec::new();
    if text.trim().is_empty() {
        return vec!["配置文档为空".into()];
    }

    let parsed = crate::yaml_value::load_as_yaml(text);
    let root = match parsed {
        Ok(docs) => docs.into_iter().next(),
        Err(error) => {
            errors.push(format!("YAML 解析错误: {error}"));
            return errors;
        }
    };
    let Some(Yaml::Hash(root)) = root else {
        errors.push("配置顶层必须是一个 YAML 映射".into());
        return errors;
    };

    let mut keys = std::collections::HashSet::new();
    for (key, _) in root.iter() {
        if let Yaml::String(key) = key {
            keys.insert(key.clone());
        }
    }

    let has_content = keys.contains("proxies")
        || keys.contains("proxy-groups")
        || keys.contains("proxy-providers")
        || keys.contains("rules");
    if !has_content {
        errors.push("文档缺少 proxies、proxy-groups、proxy-providers 或 rules 段".into());
    }

    errors.sort();
    errors.dedup();
    errors
}

/// Validate the effective override set's whole-chain semantics: overrides must
/// not break a previously-valid base config.
pub fn chain_semantic_issues(base_text: &str, applied_text: &str) -> Vec<String> {
    let base_errors = profile_kernel_config_errors(base_text);
    let applied_errors = profile_kernel_config_errors(applied_text);
    applied_errors
        .iter()
        .filter(|error| !base_errors.contains(error))
        .cloned()
        .collect()
}

/// Arg-coercion helper shared by dispatch handlers.
pub fn override_input(
    input: &Value,
) -> Result<(String, String, String, Option<String>, String), IpcError> {
    let object = input
        .as_object()
        .ok_or_else(|| IpcError::invalid_argument("override input must be an object"))?;
    let name = object
        .get("name")
        .and_then(Value::as_str)
        .ok_or_else(|| IpcError::invalid_argument("override input.name must be a string"))?;
    let kind = object
        .get("kind")
        .and_then(Value::as_str)
        .ok_or_else(|| IpcError::invalid_argument("override input.kind must be a string"))?;
    if kind != KIND_YAML && kind != KIND_JS {
        return Err(IpcError::invalid_argument(
            "override input.kind must be 'yaml' or 'js'",
        ));
    }
    let scope = object
        .get("scope")
        .and_then(Value::as_str)
        .ok_or_else(|| IpcError::invalid_argument("override input.scope must be a string"))?;
    if scope != SCOPE_CHECK.0 && scope != SCOPE_CHECK.1 {
        return Err(IpcError::invalid_argument(
            "override input.scope must be 'global' or 'profile'",
        ));
    }
    let profile_id = match object.get("profileId") {
        Some(Value::String(id)) if !id.trim().is_empty() => Some(id.clone()),
        _ => None,
    };
    let content = object
        .get("content")
        .and_then(Value::as_str)
        .ok_or_else(|| IpcError::invalid_argument("override input.content must be a string"))?;
    Ok((
        name.to_string(),
        kind.to_string(),
        scope.to_string(),
        profile_id,
        content.to_string(),
    ))
}

const SCOPE_CHECK: (&str, &str) = ("global", "profile");

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn parse_resolves_yaml_merge_keys() {
        let text = "a: &a {x: 1, y: 2}\nb: &b {y: 3, z: 4}\none:\n  <<: *a\n  y: 9\nmany:\n  <<: [*a, *b]\n";
        let data = parse_yaml_to_object(text).unwrap();
        assert_eq!(data["one"], json!({"x": 1, "y": 9}));
        assert_eq!(data["many"], json!({"x": 1, "y": 2, "z": 4}));
    }

    fn item(kind: &str, content: &str, order: i64) -> OverrideItem {
        OverrideItem {
            id: format!("id-{order}"),
            name: format!("override-{order}"),
            kind: kind.into(),
            enabled: true,
            scope: "global".into(),
            profile_id: None,
            order,
            content: content.into(),
            updated_at: 0,
        }
    }

    #[test]
    fn script_inserting_identical_rules_at_opposite_ends_keeps_the_old_block() {
        let items = [
            item("yaml", "+rules: ['MATCH,DIRECT']", 0),
            item(
                "js",
                "function main(c) { c.rules.unshift('DOMAIN,x,DIRECT'); }",
                1,
            ),
            item(
                "js",
                "function main(c) { c.rules.push('MATCH,DIRECT'); }",
                2,
            ),
        ];
        let mut owners = Vec::new();
        let result =
            apply_with_rule_owners("rules: ['DOMAIN,x,DIRECT']", &items, Some(&mut owners));
        assert!(result.warnings.is_empty(), "{:?}", result.warnings);
        assert_eq!(owner_ids(&owners), ["id-1", "id-0", "profile", "id-2"]);
    }

    fn owner_ids(owners: &RuleOwners) -> Vec<&str> {
        owners
            .iter()
            .map(|owner| match owner.as_deref() {
                Some(RuleOwner::Override { id, .. }) => id.as_str(),
                Some(RuleOwner::Unconfirmed) => "unconfirmed",
                None => "profile",
            })
            .collect()
    }

    #[test]
    fn traced_yaml_obeys_replacement_and_first_occurrence_in_both_directions() {
        let base = "rules:\n  - MATCH,OLD\n";
        let items = [
            item("yaml", "rules:\n  - MATCH,A\n  - MATCH,A\n  - MATCH,B\n", 0),
            item(
                "yaml",
                "rules+: ['MATCH,A', 'MATCH,C']\n+rules: ['MATCH,B']\n",
                1,
            ),
            item("yaml", "dns:\n  rules: [other]\n", 2),
            item("yaml", "rules: [invalid", 3),
        ];
        let mut owners = Vec::new();
        let result = apply_with_rule_owners(base, &items, Some(&mut owners));
        assert_eq!(result.text, apply_overrides_to_document(base, &items).text);
        assert_eq!(result.warnings.len(), 1);
        assert_eq!(
            parse_yaml_to_object(&result.text).unwrap()["rules"],
            json!(["MATCH,B", "MATCH,A", "MATCH,C"])
        );
        assert_eq!(owner_ids(&owners), ["id-1", "id-0", "id-1"]);
    }

    #[test]
    fn script_reordering_preserves_existing_occurrences_and_claims_only_new_lines() {
        let items = [
            item("yaml", "+rules: ['MATCH,A']\n", 0),
            item(
                "js",
                "function main(c) { c.rules.reverse(); c.rules.push('MATCH,A'); }",
                1,
            ),
            item(
                "js",
                "function main(c) { return {rules:[c.rules[1], c.rules[2], 'MATCH,C']}; }",
                2,
            ),
        ];
        let mut owners = Vec::new();
        let result = apply_with_rule_owners("rules: ['MATCH,B']\n", &items, Some(&mut owners));
        assert!(result.warnings.is_empty(), "{:?}", result.warnings);
        assert_eq!(
            parse_yaml_to_object(&result.text).unwrap()["rules"],
            json!(["MATCH,A", "MATCH,A", "MATCH,C"])
        );
        assert_eq!(owner_ids(&owners), ["id-0", "id-1", "id-2"]);
    }

    #[test]
    fn yaml_override_merges_scalars_and_objects() {
        let base = "port: 7890\nmode: rule\ndns:\n  enable: false\n";
        let result = apply_overrides_to_document(
            base,
            &[item(
                "yaml",
                "mode: global\ndns:\n  enable: true\n  ipv6: false\n",
                0,
            )],
        );
        assert!(result.warnings.is_empty(), "{:?}", result.warnings);
        let merged = parse_yaml_to_object(&result.text).unwrap();
        assert_eq!(merged["mode"], json!("global"));
        assert_eq!(merged["port"], json!(7890));
        assert_eq!(merged["dns"]["enable"], json!(true));
        assert_eq!(merged["dns"]["ipv6"], json!(false));
    }

    #[test]
    fn append_and_prepend_modifiers_dedupe() {
        let base = "rules:\n  - MATCH,A\n";
        let append =
            apply_overrides_to_document(base, &[item("yaml", "rules+:\n  - MATCH,B\n", 0)]);
        let rules = parse_yaml_to_object(&append.text).unwrap()["rules"].clone();
        assert_eq!(rules, json!(["MATCH,A", "MATCH,B"]));
        let prepend =
            apply_overrides_to_document(base, &[item("yaml", "+rules:\n  - MATCH,B\n", 0)]);
        let rules = parse_yaml_to_object(&prepend.text).unwrap()["rules"].clone();
        assert_eq!(rules, json!(["MATCH,B", "MATCH,A"]));
        // Exact duplicates are dropped.
        let dup = apply_overrides_to_document(base, &[item("yaml", "rules+:\n  - MATCH,A\n", 0)]);
        assert_eq!(
            parse_yaml_to_object(&dup.text).unwrap()["rules"],
            json!(["MATCH,A"])
        );
    }

    #[test]
    fn malformed_yaml_override_fails_open_with_warning() {
        let base = "mode: rule\n";
        let result = apply_overrides_to_document(base, &[item("yaml", "rules: [broken\n", 0)]);
        // The base IS parsed (so the text re-serializes), the bad item is
        // skipped with a warning, and the good keys survive.
        assert!(
            result.warnings.iter().any(|w| w.contains("YAML 解析失败")),
            "{:?}",
            result.warnings
        );
        assert_eq!(
            parse_yaml_to_object(&result.text).unwrap()["mode"],
            json!("rule")
        );
    }

    #[test]
    fn unparseable_base_skips_everything() {
        let result =
            apply_overrides_to_document("\t- not a map", &[item("yaml", "mode: global\n", 0)]);
        assert_eq!(result.text, "\t- not a map");
        assert!(result
            .warnings
            .iter()
            .any(|w| w.contains("基础配置文件无法解析")));
    }

    #[test]
    fn js_overrides_run_through_the_sealed_sandbox() {
        let base = "mode: rule\n";
        let result = apply_overrides_to_document(
            base,
            &[item("js", "function main(c) { c.mode = 'global' }", 0)],
        );
        assert!(result.warnings.is_empty(), "{:?}", result.warnings);
        assert_eq!(
            parse_yaml_to_object(&result.text).unwrap()["mode"],
            json!("global")
        );
    }

    #[test]
    fn a_failing_js_override_is_fail_open_with_the_wrapped_warning() {
        let base = "mode: rule\n";
        let result = apply_overrides_to_document(
            base,
            &[item(
                "js",
                "function main(c) { throw new Error('boom') }",
                0,
            )],
        );
        assert_eq!(
            parse_yaml_to_object(&result.text).unwrap()["mode"],
            json!("rule"),
            "config untouched"
        );
        assert_eq!(result.warnings.len(), 1, "{:?}", result.warnings);
        assert!(
            result.warnings[0].starts_with("覆写「override-0」：JS 覆写 main(config) 执行失败："),
            "{}",
            result.warnings[0]
        );
    }

    #[test]
    fn a_js_override_with_console_output_keeps_call_order_after_script_warnings() {
        let base = "mode: rule\n";
        let content = "function main(c) { console.log('hi'); throw new Error('x') }";
        let result = apply_overrides_to_document(base, &[item("js", content, 0)]);
        // TS: [...warnings, ...messages] — the script failure first, console after.
        assert_eq!(result.warnings.len(), 2, "{:?}", result.warnings);
        assert!(result.warnings[0].contains("JS 覆写 main(config) 执行失败："));
        assert!(result.warnings[1].ends_with("：hi"));
    }

    #[test]
    fn empty_content_and_disabled_items_are_not_runnable() {
        let base = "mode: rule\n";
        let result = apply_overrides_to_document(base, &[item("yaml", "   ", 0)]);
        assert_eq!(result.text, base);
        let mut disabled = item("yaml", "mode: global\n", 0);
        disabled.enabled = false;
        assert_eq!(apply_overrides_to_document(base, &[disabled]).text, base);
    }

    #[test]
    fn apply_order_follows_order_field() {
        let base = "mode: rule\n";
        let result = apply_overrides_to_document(
            base,
            &[
                item("yaml", "port: 1\n", 1),
                item("yaml", "port: 2\n", 0), // lower order runs first
            ],
        );
        // Ascending order; the LAST applied item wins.
        assert_eq!(
            parse_yaml_to_object(&result.text).unwrap()["port"],
            json!(1)
        );
    }

    #[test]
    fn validate_override_content_checks_yaml_mapping() {
        assert_eq!(
            validate_override_content(&item("yaml", "mode: rule\n", 0)),
            None
        );
        assert_eq!(
            validate_override_content(&item("yaml", "rules: [broken\n", 0)).as_deref(),
            Some("YAML 覆写解析失败，需要是一个映射对象")
        );
        assert_eq!(
            validate_override_content(&item("yaml", "  \n", 0)).as_deref(),
            Some("覆写内容为空")
        );
        assert_eq!(
            validate_override_content(&item("js", "function main() {}", 0)),
            None
        );
        assert_eq!(
            validate_override_content(&item("js", "const x = 1", 0)).as_deref(),
            Some("JS 覆写未定义 main(config) 函数")
        );
    }

    #[test]
    fn kernel_config_errors_gate_content_sections() {
        assert_eq!(profile_kernel_config_errors("   "), vec!["配置文档为空"]);
        assert_eq!(
            profile_kernel_config_errors("mode: rule\n"),
            vec!["文档缺少 proxies、proxy-groups、proxy-providers 或 rules 段"]
        );
        let good = "proxies: []\nrules: []\n";
        assert!(profile_kernel_config_errors(good).is_empty());
        assert_eq!(
            profile_kernel_config_errors("- list\n"),
            vec!["配置顶层必须是一个 YAML 映射"]
        );
    }

    #[test]
    fn chain_semantics_detect_introduced_errors_only() {
        let base = "proxies: []\nrules: []\n";
        let applied_broken = "proxies: []\nrules: []\nmode: rule\nmode: global\n";
        let introduced = chain_semantic_issues(base, applied_broken);
        assert!(
            introduced
                .iter()
                .any(|e| e.contains("重复") || e.contains("duplicate") || e.contains("解析")),
            "{:?}",
            introduced
        );
        // A base with pre-existing problems does not blame the overrides.
        let bad_base = "mode: rule\n";
        let applied_same_shape = "mode: rule\n";
        assert!(chain_semantic_issues(bad_base, applied_same_shape).is_empty());
    }

    #[test]
    fn stringify_round_trips_through_the_object_model() {
        let object = parse_yaml_to_object(
            "port: 7890\ndns:\n  nameserver:\n    - 223.5.5.5\n    - 8.8.8.8\n",
        )
        .unwrap();
        let text = stringify_yaml(Value::Object(object));
        let reparsed = parse_yaml_to_object(&text).unwrap();
        assert_eq!(reparsed["port"], json!(7890));
        assert_eq!(
            reparsed["dns"]["nameserver"],
            json!(["223.5.5.5", "8.8.8.8"])
        );
        assert!(!text.starts_with("---"), "no document header");
    }

    #[test]
    fn override_input_is_validated() {
        assert!(override_input(
            &json!({ "name": "n", "kind": "yaml", "scope": "global", "content": "x" })
        )
        .is_ok());
        assert!(
            override_input(&json!({ "kind": "yaml", "scope": "global", "content": "x" })).is_err()
        );
        assert!(override_input(
            &json!({ "name": "n", "kind": "lua", "scope": "global", "content": "x" })
        )
        .is_err());
        assert!(override_input(
            &json!({ "name": "n", "kind": "yaml", "scope": "zone", "content": "x" })
        )
        .is_err());
        assert!(override_input(
            &json!({ "name": "n", "kind": "yaml", "scope": "profile", "content": "x" })
        )
        .map(|(_, _, _, profile_id, _)| profile_id.is_none())
        .unwrap_or(false));
    }
}
