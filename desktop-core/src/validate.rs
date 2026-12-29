//! Profile syntax and editor navigation use the same marked YAML events.
//! Count immediate children without copying node bodies or expanding aliases.
//! Only explicit validation and saving go on to the kernel semantic check.

use std::collections::{HashMap, HashSet};
use yaml_rust2::parser::{Event, Parser};
use yaml_rust2::scanner::TScalarStyle;

use crate::error::IpcError;

/// One validation issue (`shared/profiles.ts` `ValidationIssue`).
#[derive(Debug, Clone, serde::Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ValidationIssue {
    pub severity: &'static str,
    pub message: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub line: Option<usize>,
}

pub struct ValidationResult {
    pub ok: bool,
    pub issues: Vec<ValidationIssue>,
}

const OBSOLETE_TOP_LEVEL_KEYS: [(&str, &str); 2] = [
    (
        "global-client-fingerprint",
        "global-client-fingerprint 已被当前 mihomo 移除，不会生效；如有需要，请在具体代理节点中设置 client-fingerprint。",
    ),
    (
        "udp",
        "顶层 udp 不是当前 mihomo 的有效全局设置，不会生效；UDP 能力由具体代理节点与 TUN 配置决定。",
    ),
];

#[derive(serde::Serialize)]
pub(crate) struct Section {
    key: String,
    line: usize,
    count: Option<usize>,
}

#[derive(Default)]
struct Collection {
    anchor: usize,
    children: usize,
    keys: Option<HashSet<String>>,
}

fn error(line: usize, message: impl Into<String>) -> ValidationIssue {
    ValidationIssue {
        severity: "error",
        message: message.into(),
        line: Some(line),
    }
}

/// The editor needs partial results when the user is halfway through a mapping.
/// Do not send scalar values (possibly credentials) back as section captions.
pub(crate) fn analyze(document: &str) -> (ValidationResult, Vec<Section>) {
    let source = document.strip_prefix('\u{feff}').unwrap_or(document);
    let mut sections: Vec<Section> = Vec::new();
    let mut issues = Vec::new();
    let mut stack: Vec<Collection> = Vec::new();
    let mut counts = HashMap::new();
    let mut parser = Parser::new_from_str(source);
    let mut finished = false;
    loop {
        let (event, mark) = match parser.next_token() {
            Ok(pair) => pair,
            Err(e) => {
                let message = if e.info().contains("tab") {
                    "YAML 不允许使用制表符缩进".into()
                } else if e.info().starts_with("while parsing a flow") {
                    "存在未闭合的方括号或花括号".into()
                } else {
                    format!(
                        "YAML 语法错误（第 {} 列）：{}",
                        e.marker().col() + 1,
                        e.info()
                    )
                };
                issues.push(error(e.marker().line(), message));
                break;
            }
        };
        match event {
            Event::StreamEnd => break,
            Event::DocumentEnd => finished = true,
            Event::DocumentStart if finished => {
                // Mihomo and yaml_value only read the first document.
                issues.push(ValidationIssue {
                    severity: "warning",
                    message: "配置包含多个 YAML 文档，内核只读取第一份。".into(),
                    line: Some(mark.line()),
                });
                break;
            }
            Event::MappingEnd | Event::SequenceEnd => {
                let Some(collection) = stack.pop() else { break };
                let count = if collection.keys.is_some() {
                    collection.children / 2
                } else {
                    collection.children
                };
                if collection.anchor != 0 {
                    counts.insert(collection.anchor, count);
                }
                if stack.len() == 1 {
                    if let Some(section) = sections.last_mut() {
                        section.count = Some(count);
                    }
                }
            }
            Event::Scalar(..)
            | Event::Alias(..)
            | Event::MappingStart(..)
            | Event::SequenceStart(..) => {
                let top = stack.len() == 1;
                if let Some(parent) = stack.last_mut() {
                    parent.children += 1;
                    if let Some(keys) = &mut parent.keys {
                        if parent.children % 2 == 1 {
                            let Event::Scalar(ref key, style, _, ref tag) = event else {
                                issues.push(error(mark.line(), "配置中的键必须是标量"));
                                break;
                            };
                            let merge =
                                key == "<<" && style == TScalarStyle::Plain && tag.is_none();
                            if !merge && !keys.insert(key.clone()) {
                                let label = if top {
                                    "重复的顶层键"
                                } else {
                                    "重复的键"
                                };
                                issues.push(error(mark.line(), format!("{label}：{key}")));
                            }
                            if top {
                                sections.push(Section {
                                    key: key.clone(),
                                    line: mark.line(),
                                    count: None,
                                });
                            }
                        } else if top {
                            if let (Some(section), Event::Alias(id)) = (sections.last_mut(), &event)
                            {
                                section.count = counts.get(id).copied();
                            }
                        }
                    }
                }
                if let Event::MappingStart(anchor, _) | Event::SequenceStart(anchor, _) = event {
                    stack.push(Collection {
                        anchor,
                        keys: matches!(event, Event::MappingStart(..)).then(HashSet::new),
                        children: 0,
                    });
                }
            }
            _ => {}
        }
    }
    if let Some(offset) = source.find('\0') {
        issues.push(error(
            1 + source[..offset].matches('\n').count(),
            "YAML 文档含有空字符，请移除后重试。",
        ));
    }
    if issues.is_empty() && sections.is_empty() {
        issues.push(error(
            1,
            if source.trim().is_empty() {
                "配置文档为空"
            } else {
                "文档缺少顶层键"
            },
        ));
    }
    for section in &sections {
        if let Some((_, message)) = OBSOLETE_TOP_LEVEL_KEYS
            .iter()
            .find(|(name, _)| *name == section.key)
        {
            issues.push(ValidationIssue {
                severity: "warning",
                message: message.to_string(),
                line: Some(section.line),
            });
        }
    }
    let ok = !issues.iter().any(|issue| issue.severity == "error");
    (ValidationResult { ok, issues }, sections)
}

pub fn profile_compatibility_diagnostics(document: &str) -> Vec<ValidationIssue> {
    analyze(document)
        .0
        .issues
        .into_iter()
        .filter(|issue| issue.severity == "warning")
        .collect()
}

pub fn validate_document(document: &str) -> Result<ValidationResult, IpcError> {
    Ok(analyze(document).0)
}

/// Format a failed validation as the user-facing error the TS service throws
/// (`配置校验失败：<issues joined by ；>`).
pub fn throw_if_invalid(result: &ValidationResult) -> Result<(), IpcError> {
    if result.ok {
        return Ok(());
    }
    let detail = result
        .issues
        .iter()
        .map(|issue| issue.message.as_str())
        .collect::<Vec<_>>()
        .join("；");
    Err(IpcError::invalid_argument(format!(
        "配置校验失败：{detail}"
    )))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn outline_follows_yaml_nodes_including_flow_alias_and_block_text() {
        let doc = "\u{feff}# comment [\r\n\"节点\": &items [{name: a}, {name: b}]\r\nproxies: *items\r\n'proxy-groups':\r\n  - name: main\r\n    proxies: [a, b]\r\ndns: {enable: true, hosts: {a: b}}\r\nnotes: |\r\n  rules: [\r\nrules: []\r\n";
        let (result, sections) = analyze(doc);
        assert!(result.ok, "{:?}", result.issues);
        assert_eq!(
            sections
                .iter()
                .map(|s| (s.key.as_str(), s.line, s.count))
                .collect::<Vec<_>>(),
            [
                ("节点", 2, Some(2)),
                ("proxies", 3, Some(2)),
                ("proxy-groups", 4, Some(1)),
                ("dns", 7, Some(2)),
                ("notes", 8, None),
                ("rules", 10, Some(0))
            ]
        );
        let (result, sections) = analyze(r#"{"proxies": [], "rules": ["MATCH,DIRECT"]}"#);
        assert!(result.ok);
        assert_eq!(sections[1].count, Some(1));
    }

    #[test]
    fn invalid_nested_key_points_at_the_second_occurrence() {
        let (result, sections) = analyze("dns:\n  enable: true\n  'enable': false\nrules: []");
        assert!(!result.ok);
        assert_eq!(result.issues[0].line, Some(3));
        assert_eq!(sections[1].line, 4);
        assert!(!analyze("port: 1\0\nrules: []").0.ok);
    }

    #[test]
    fn outline_counts_past_large_sections_and_warns_about_ignored_documents() {
        let doc = format!(
            "rules:\n{}dns: {{}}\n---\nport: 1",
            "  - MATCH,DIRECT\n".repeat(12_000)
        );
        let (result, sections) = analyze(&doc);
        assert_eq!(sections[0].count, Some(12_000));
        assert_eq!(sections[1].line, 12_002);
        assert_eq!(result.issues[0].line, Some(12_003));
        assert_eq!(result.issues[0].severity, "warning");
    }

    #[test]
    fn empty_document_is_rejected() {
        let result = validate_document("   ").unwrap();
        assert!(!result.ok);
        assert_eq!(result.issues[0].message, "配置文档为空");
        assert_eq!(result.issues[0].line, Some(1));
    }

    #[test]
    fn duplicate_top_level_key_is_rejected_with_line() {
        let result = validate_document("port: 1\nmode: rule\nport: 2\n").unwrap();
        assert!(!result.ok);
        assert!(result
            .issues
            .iter()
            .any(|i| i.message == "重复的顶层键：port" && i.line == Some(3)));
    }

    #[test]
    fn tab_indent_is_rejected() {
        let result = validate_document("proxies:\n\t- name: a\n").unwrap();
        assert!(!result.ok);
        assert!(result
            .issues
            .iter()
            .any(|i| i.message == "YAML 不允许使用制表符缩进" && i.line == Some(2)));
    }

    #[test]
    fn unbalanced_flow_is_rejected() {
        let result = validate_document("rules: ['a', 'b'\n").unwrap();
        assert!(!result.ok);
        assert!(result
            .issues
            .iter()
            .any(|i| i.message == "存在未闭合的方括号或花括号"));
    }

    #[test]
    fn missing_top_level_key_is_rejected() {
        let result = validate_document("- just\n- a list\n").unwrap();
        assert!(!result.ok);
        assert!(result.issues.iter().any(|i| i.message == "文档缺少顶层键"));
    }

    #[test]
    fn clean_document_passes_without_issues() {
        let result = validate_document("port: 7890\nmode: rule\nproxies: []\nrules: []\n").unwrap();
        assert!(
            result.ok,
            "{:?}",
            result.issues.iter().map(|i| &i.message).collect::<Vec<_>>()
        );
    }

    #[test]
    fn obsolete_keys_produce_warnings_not_errors() {
        let result = validate_document("udp: true\nmode: rule\n").unwrap();
        assert!(result.ok, "warnings never reject");
        assert!(result
            .issues
            .iter()
            .any(|i| i.severity == "warning" && i.message.contains("顶层 udp")));
        let result2 = validate_document("global-client-fingerprint: xx\nmode: rule\n").unwrap();
        assert!(result2.ok);
        assert!(result2
            .issues
            .iter()
            .any(|i| i.severity == "warning" && i.message.contains("global-client-fingerprint")));
    }

    #[test]
    fn invalid_error_uses_the_shared_copy() {
        let result = validate_document("   ").unwrap();
        let error = throw_if_invalid(&result).unwrap_err();
        assert_eq!(
            error.0,
            "PROTOCOL_ERROR:INVALID_ARGUMENT::配置校验失败：配置文档为空"
        );
    }
}
