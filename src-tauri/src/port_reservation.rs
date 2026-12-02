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

pub fn reserved_ports_message(ports: &[u16]) -> String {
    let list = ports
        .iter()
        .map(u16::to_string)
        .collect::<Vec<_>>()
        .join("、");
    format!(
        "端口 {list} 位于 Windows 保留端口范围内（通常由 Hyper-V、WSL 或 Docker 占用），内核无法监听。\
         请在「内核运行设置」中改用其他端口，或以管理员身份依次运行 net stop winnat 与 net start winnat 释放保留后重试。"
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
    use std::os::windows::process::CommandExt;
    const CREATE_NO_WINDOW: u32 = 0x0800_0000;
    let Ok(output) = std::process::Command::new("netsh.exe")
        .args([
            "interface",
            "ipv4",
            "show",
            "excludedportrange",
            "protocol=tcp",
        ])
        .creation_flags(CREATE_NO_WINDOW)
        .output()
    else {
        return Vec::new();
    };
    let text = String::from_utf8_lossy(&output.stdout);
    ports_in_ranges(&denied, &parse_excluded_ranges(&text))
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
    fn the_message_names_the_ports_and_the_fix() {
        let message = reserved_ports_message(&[9090, 7890]);
        assert!(message.contains("9090、7890"));
        assert!(message.contains("内核运行设置"));
        assert!(message.contains("net start winnat"));
    }
}
