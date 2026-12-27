//! Windows reserved-port preflight for the kernel's loopback listeners.
//!
//! Hyper-V / WSL / Docker (WinNAT) reserve dynamic TCP port ranges, and the
//! ranges move on reboots and Windows updates. A reserved port cannot be bound
//! by anyone (`bind` fails with WSAEACCES, 10013), yet mihomo only logs a
//! failed controller or mixed-port listen and keeps running. The service then
//! reports a live core whose controller never answers, and the start only
//! fails after the whole ready window with "controller unreachable". This
//! preflight turns that into an immediate, actionable error.
//!
//! An ordinary listener on the port is NOT reported: that fails with
//! WSAEADDRINUSE, and the privileged service reclaims those ports itself.
//! WSAEACCES alone is not trusted either (a socket of another account bound
//! with exclusive use can produce it); the port must also sit inside a range
//! `netsh` lists as excluded.

use regex::Regex;

/// The loopback ports a generated kernel profile asks mihomo to listen on:
/// `mixed-port`, `port`, `socks-port` and the `external-controller` port.
pub fn listener_ports(profile: &str) -> Vec<u16> {
    let simple = Regex::new(r#"(?m)^(?:mixed-port|port|socks-port):\s*['"]?(\d{1,5})['"]?\s*$"#)
        .expect("valid port regex");
    let controller = Regex::new(r#"(?m)^external-controller:\s*['"]?[^\s'"]*:(\d{1,5})['"]?\s*$"#)
        .expect("valid controller regex");
    let mut ports: Vec<u16> = Vec::new();
    for captures in simple
        .captures_iter(profile)
        .chain(controller.captures_iter(profile))
    {
        if let Ok(port) = captures[1].parse::<u16>() {
            if port != 0 && !ports.contains(&port) {
                ports.push(port);
            }
        }
    }
    ports
}

/// `netsh interface ipv4 show excludedportrange protocol=tcp` rows as
/// inclusive `(start, end)` ranges. Header lines are localized, so only rows
/// that start with two port numbers count.
#[cfg_attr(not(windows), allow(dead_code))]
pub fn parse_excluded_ranges(text: &str) -> Vec<(u16, u16)> {
    text.lines()
        .filter_map(|line| {
            let mut fields = line.split_whitespace();
            let start = fields.next()?.parse::<u16>().ok()?;
            let end = fields.next()?.parse::<u16>().ok()?;
            (start <= end).then_some((start, end))
        })
        .collect()
}

#[cfg_attr(not(windows), allow(dead_code))]
pub fn ports_in_ranges(ports: &[u16], ranges: &[(u16, u16)]) -> Vec<u16> {
    ports
        .iter()
        .copied()
        .filter(|port| {
            ranges
                .iter()
                .any(|(start, end)| start <= port && port <= end)
        })
        .collect()
}

/// A replacement for a reserved `original` port: the nearest port above it
/// (wrapping to 1024) that is outside every excluded range, not in `avoid`
/// (the other configured listeners) and that `is_free` accepts.
pub fn pick_replacement_port(
    original: u16,
    avoid: &[u16],
    ranges: &[(u16, u16)],
    is_free: impl Fn(u16) -> bool,
) -> Option<u16> {
    let above = (u32::from(original) + 1).max(1024)..=u32::from(u16::MAX);
    let below = 1024..u32::from(original).max(1024);
    above
        .chain(below)
        .filter_map(|port| u16::try_from(port).ok())
        .filter(|port| {
            !ranges
                .iter()
                .any(|(start, end)| start <= port && port <= end)
        })
        .filter(|port| !avoid.contains(port))
        .take(4096)
        .find(|port| is_free(*port))
}

/// Move every configured listener port that Windows reserves to a usable one.
/// `settings` is the coerced core settings; returns the updated settings and
/// the `(from, to)` moves, or `None` when nothing needed to move.
pub fn relocate_reserved_ports(
    settings: &serde_json::Value,
    reserved: &[u16],
) -> Option<(serde_json::Value, Vec<(u16, u16)>)> {
    let ranges = excluded_ranges();
    relocate_with(settings, reserved, &ranges, port_is_free)
}

const PORT_KEYS: [&str; 4] = ["mixedPort", "socksPort", "httpPort", "controllerPort"];

fn relocate_with(
    settings: &serde_json::Value,
    reserved: &[u16],
    ranges: &[(u16, u16)],
    is_free: impl Fn(u16) -> bool,
) -> Option<(serde_json::Value, Vec<(u16, u16)>)> {
    let mut updated = settings.clone();
    let mut taken: Vec<u16> = PORT_KEYS
        .iter()
        .filter_map(|key| settings[*key].as_u64())
        .filter_map(|port| u16::try_from(port).ok())
        .collect();
    let mut moves = Vec::new();
    for key in PORT_KEYS {
        let Some(port) = settings[key]
            .as_u64()
            .and_then(|port| u16::try_from(port).ok())
        else {
            continue;
        };
        if !reserved.contains(&port) {
            continue;
        }
        let replacement = pick_replacement_port(port, &taken, ranges, &is_free)?;
        taken.push(replacement);
        updated[key] = serde_json::json!(replacement);
        moves.push((port, replacement));
    }
    (!moves.is_empty()).then_some((updated, moves))
}

#[cfg(windows)]
fn excluded_ranges() -> Vec<(u16, u16)> {
    use std::os::windows::process::CommandExt;
    const CREATE_NO_WINDOW: u32 = 0x0800_0000;
    std::process::Command::new("netsh.exe")
        .args([
            "interface",
            "ipv4",
            "show",
            "excludedportrange",
            "protocol=tcp",
        ])
        .creation_flags(CREATE_NO_WINDOW)
        .output()
        .map(|output| parse_excluded_ranges(&String::from_utf8_lossy(&output.stdout)))
        .unwrap_or_default()
}

#[cfg(not(windows))]
fn excluded_ranges() -> Vec<(u16, u16)> {
    Vec::new()
}

/// Bindable right now on loopback (and on all interfaces, which allow-lan
/// listeners use).
fn port_is_free(port: u16) -> bool {
    std::net::TcpListener::bind(("127.0.0.1", port)).is_ok()
        && std::net::TcpListener::bind(("0.0.0.0", port)).is_ok()
}

pub fn ports_in_use_message(ports: &[u16]) -> String {
    let list = ports
        .iter()
        .map(u16::to_string)
        .collect::<Vec<_>>()
        .join("、");
    format!(
        "端口 {list} 已被其他程序占用（可能是另一个代理客户端，或 WSL / Docker 中运行的服务），自动换端口也没有成功，内核无法监听。\
         请退出占用这些端口的程序，或在「内核运行设置」中手动改用其他端口后重试。"
    )
}

pub fn reserved_ports_message(ports: &[u16]) -> String {
    let list = ports
        .iter()
        .map(u16::to_string)
        .collect::<Vec<_>>()
        .join("、");
    format!(
        "端口 {list} 被 Windows 保留（通常由 Hyper-V、WSL 或 Docker 占用），自动释放和自动换端口都没有成功，内核无法监听。\
         请在「内核运行设置」中手动改用其他端口，或以管理员身份依次运行 net stop winnat 与 net start winnat 后重试。"
    )
}

/// The subset of `ports` that Windows refuses to let anyone bind because it
/// is reserved. Always empty off Windows, and empty whenever the check
/// itself cannot be completed (the start then proceeds as before).
pub async fn reserved_ports(ports: Vec<u16>) -> Vec<u16> {
    tokio::task::spawn_blocking(move || reserved_ports_blocking(&ports))
        .await
        .unwrap_or_default()
}

#[cfg(windows)]
fn reserved_ports_blocking(ports: &[u16]) -> Vec<u16> {
    const WSAEACCES: i32 = 10013;
    let denied: Vec<u16> = ports
        .iter()
        .copied()
        .filter(|port| {
            matches!(
                std::net::TcpListener::bind(("127.0.0.1", *port)),
                Err(error) if error.raw_os_error() == Some(WSAEACCES)
            )
        })
        .collect();
    if denied.is_empty() {
        return Vec::new();
    }
    ports_in_ranges(&denied, &excluded_ranges())
}

#[cfg(not(windows))]
fn reserved_ports_blocking(_ports: &[u16]) -> Vec<u16> {
    Vec::new()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn reads_every_listener_port_from_a_generated_profile() {
        let profile = "port: 7891\nsocks-port: 7892\nmixed-port: 7890\nallow-lan: false\n\
                       external-controller: 127.0.0.1:9090\nsecret: abc\ndns:\n  listen: 127.0.0.1:1053\n";
        assert_eq!(listener_ports(profile), vec![7891, 7892, 7890, 9090]);
        assert_eq!(
            listener_ports("mixed-port: 7890\nexternal-controller: '0.0.0.0:7890'\n"),
            vec![7890]
        );
    }

    #[test]
    fn parses_localized_netsh_output() {
        let text = "\r\n协议 tcp 端口排除范围\r\n\r\n开始端口    结束端口\r\n----------    --------\r\n\
                    \x20     5357        5357\r\n      9050        9149\r\n     50000       50059     *\r\n\r\n* - 管理的端口排除。\r\n";
        let ranges = parse_excluded_ranges(text);
        assert_eq!(ranges, vec![(5357, 5357), (9050, 9149), (50000, 50059)]);
        assert_eq!(
            ports_in_ranges(&[7890, 9090, 50059], &ranges),
            vec![9090, 50059]
        );
    }

    #[test]
    fn a_replacement_skips_reserved_ranges_taken_ports_and_busy_ports() {
        let ranges = [(9050, 9149), (9151, 9151)];
        assert_eq!(
            pick_replacement_port(9090, &[], &ranges, |_| true),
            Some(9150)
        );
        assert_eq!(
            pick_replacement_port(9090, &[9150], &ranges, |_| true),
            Some(9152)
        );
        assert_eq!(
            pick_replacement_port(9090, &[], &ranges, |port| port != 9150),
            Some(9152)
        );
        assert_eq!(pick_replacement_port(65535, &[], &[], |_| true), Some(1024));
    }

    #[test]
    fn relocation_moves_only_reserved_ports_and_keeps_them_distinct() {
        let settings = serde_json::json!({
            "mixedPort": 7890, "socksPort": 7891, "httpPort": 7892,
            "controllerPort": 9090, "allowLan": false
        });
        let ranges = [(7850, 7949), (9050, 9149)];
        let (updated, moves) = relocate_with(&settings, &[7890, 9090], &ranges, |_| true).unwrap();
        assert_eq!(moves, vec![(7890, 7950), (9090, 9150)]);
        assert_eq!(updated["mixedPort"], 7950);
        assert_eq!(updated["controllerPort"], 9150);
        assert_eq!(updated["socksPort"], 7891);
        assert_eq!(updated["allowLan"], false);
        assert!(relocate_with(&settings, &[], &ranges, |_| true).is_none());
        assert!(relocate_with(&settings, &[9090], &ranges, |_| false).is_none());
    }

    #[test]
    fn the_message_names_the_ports_and_the_fix() {
        let message = reserved_ports_message(&[9090, 7890]);
        assert!(message.contains("9090、7890"));
        assert!(message.contains("内核运行设置"));
        assert!(message.contains("net start winnat"));
    }
}
