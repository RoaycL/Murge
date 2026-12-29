use super::*;
use mihomo::mock_controller::MockServer;
use std::ffi::CStr;
use std::sync::mpsc;

fn settings(server: &MockServer) -> Settings {
    Settings {
        controller_port: server.port.try_into().unwrap(),
        controller_secret: "fixture".into(),
    }
}

#[tokio::test]
async fn snapshot_uses_controller_totals_and_preserves_hop_boundaries() {
    let server = MockServer::start("fixture", |method, path, _| match (method, path) {
        ("GET", "/connections") => (
            200,
            json!({
                "uploadTotal": 5_000_000_000_i64, "downloadTotal": 401, "memory": 300,
                "connections": [{"id":"a", "upload":2, "download":3,
                    "rule":"RuleSet", "rulePayload":"A B",
                    "metadata":{"host":"example.test"}, "chains":["A → B", "Group"]}]
            })
            .to_string(),
        ),
        _ => (404, String::new()),
    });
    let snapshot = execute(Request::ConnectionSnapshot {}, settings(&server))
        .await
        .unwrap();
    assert_eq!(snapshot["upload"], 5_000_000_000_i64);
    assert_eq!(snapshot["download"], 401);
    assert_eq!(snapshot["rows"][0]["hops"], json!(["Group", "A → B"]));
    assert_eq!(snapshot["rows"][0]["ruleType"], "RuleSet");
    assert_eq!(snapshot["rows"][0]["rulePayload"], "A B");
    assert_eq!(
        snapshot["rows"],
        execute(Request::Connections {}, settings(&server))
            .await
            .unwrap()
    );
}

#[tokio::test]
async fn policy_snapshot_keeps_failures_distinct_from_untested_nodes() {
    let server = MockServer::start("fixture", |method, path, _| {
        if (method, path) != ("GET", "/proxies") {
            return (404, String::new());
        }
        let samples: Vec<_> = (0..12).rev().map(|delay| json!({"delay":delay})).collect();
        let snapshot = json!({"proxies":{
            "Route":{"name":"Route","type":"Selector","all":["A","B","C"]},
            "A":{"name":"A","type":"ss","history": samples},
            "B":{"name":"B","type":"ss","history":[{},{"delay":null}]},
            "C":{"name":"C","type":"ss","history":[]}
        }});
        (200, snapshot.to_string())
    });
    let result = execute(Request::PolicySnapshot {}, settings(&server))
        .await
        .unwrap();
    assert_eq!(result["groups"][0]["members"], json!(["A", "B", "C"]));
    assert_eq!(result["history"], json!({"A":[9,8,7,6,5,4,3,2,1,0]}));
}

#[tokio::test]
async fn policy_snapshot_retries_a_switch_during_the_controller_read_without_loading_yaml() {
    use std::sync::atomic::{AtomicBool, Ordering};
    let dir = tempfile::tempdir().unwrap();
    let profiles = Arc::new(ProfilesService::for_development(dir.path()));
    let add = |name, activate| {
        profiles.import(&json!({
            "name": name, "document": "proxies: []\nrules: [MATCH,DIRECT]\n", "activate": activate
        })).unwrap()["id"].as_str().unwrap().to_owned()
    };
    let _old = add("old", true);
    let new = add("new", false);
    let server = MockServer::start("fixture", {
        let service = profiles.clone();
        let next = new.clone();
        let switched = AtomicBool::new(false);
        move |method, path, _| {
            assert_eq!((method, path), ("GET", "/proxies"));
            let delay = if !switched.swap(true, Ordering::SeqCst) {
                service.activate(&next).unwrap();
                std::fs::remove_file(service.repository.doc_path(&next).unwrap()).unwrap();
                300
            } else {
                17
            };
            (
                200,
                json!({"proxies":{
                    "Route":{"name":"Route","type":"Selector","all":["A"]},
                    "A":{"name":"A","type":"ss","history":[{"delay":delay}]}
                }})
                .to_string(),
            )
        }
    });
    let client = MihomoClient::new(server.port, "fixture").unwrap();
    let result = policy_snapshot(&client, Some(&profiles)).await.unwrap();
    assert_eq!(result["profile"]["id"], new);
    assert_eq!(
        result["profile"]["revision"],
        profiles.repository.activation()
    );
    assert_eq!(result["history"]["A"], json!([17]));
}

#[tokio::test]
async fn select_requires_a_visible_selector_and_confirmed_member() {
    for (kind, hidden, after, expected) in [
        ("Selector", false, "B", None),
        ("Selector", false, "A", Some(code::INTERNAL)),
        ("Selector", true, "B", Some(code::INVALID_ARGUMENT)),
        ("URLTest", false, "B", Some(code::INVALID_ARGUMENT)),
    ] {
        let (tx, rx) = mpsc::channel();
        let server = MockServer::start("fixture", move |method, path, body| {
            tx.send(format!("{method} {path} {body}").trim_end().to_owned())
                .unwrap();
            match (method, path) {
                ("GET", "/proxies") => (
                    200,
                    json!({"proxies":{"Route":{
                        "name":"Route", "type":kind, "hidden":hidden, "all":["A","B"], "now":"A"
                    }}})
                    .to_string(),
                ),
                ("PUT", "/proxies/Route") => (204, String::new()),
                ("GET", "/proxies/Route") => (200, json!({"now":after}).to_string()),
                _ => (404, String::new()),
            }
        });
        let request = Request::Select {
            group: "Route".into(),
            member: "B".into(),
            profile: None,
        };
        let result = execute(request, settings(&server)).await;
        let mut calls = vec!["GET /proxies"];
        if expected != Some(code::INVALID_ARGUMENT) {
            calls.extend([r#"PUT /proxies/Route {"name":"B"}"#, "GET /proxies/Route"]);
        }
        assert_eq!(rx.try_iter().collect::<Vec<_>>(), calls);
        match expected {
            Some(code) => assert_eq!(result.unwrap_err().parts().0, code),
            None => assert_eq!(result.unwrap(), Value::Bool(true)),
        }
    }
}

#[tokio::test]
async fn pin_confirms_the_fixed_member_even_when_now_differs() {
    for (kind, now, fixed, expected) in [
        ("URLTest", "A", "B", None),
        ("Fallback", "B", "B", None),
        ("Fallback", "B", "A", Some(code::INTERNAL)),
        ("URLTest", "B", "", Some(code::INTERNAL)),
        ("Selector", "B", "B", Some(code::INVALID_ARGUMENT)),
        ("LoadBalance", "A", "B", Some(code::INVALID_ARGUMENT)),
    ] {
        let (tx, rx) = mpsc::channel();
        let applied = std::sync::atomic::AtomicBool::new(false);
        let server = MockServer::start("fixture", move |method, path, body| {
            use std::sync::atomic::Ordering;
            tx.send(format!("{method} {path} {body}").trim_end().to_owned())
                .unwrap();
            match (method, path) {
                ("GET", "/proxies") => {
                    let changed = applied.load(Ordering::Relaxed);
                    (
                        200,
                        json!({"proxies":{"Route":{
                            "name":"Route", "type":kind, "all":["A","B"],
                            "now":if changed { now } else { "A" },
                            "fixed":if changed { fixed } else { "" }
                        }}})
                        .to_string(),
                    )
                }
                ("PUT", "/proxies/Route") => {
                    applied.store(true, Ordering::Relaxed);
                    (204, String::new())
                }
                _ => (404, String::new()),
            }
        });
        let request = Request::Pin {
            group: "Route".into(),
            member: "B".into(),
            profile: None,
        };
        let result = execute(request, settings(&server)).await;
        let mut calls = vec!["GET /proxies"];
        if expected != Some(code::INVALID_ARGUMENT) {
            calls.extend([r#"PUT /proxies/Route {"name":"B"}"#, "GET /proxies"]);
        }
        assert_eq!(rx.try_iter().collect::<Vec<_>>(), calls);
        match expected {
            Some(error) => assert_eq!(result.unwrap_err().parts().0, error),
            None => assert_eq!(
                result.unwrap(),
                json!({
                    "name":"Route", "type":kind, "members":["A","B"],
                    "current":now, "fixed":"B", "icon":""
                })
            ),
        }
    }
}

#[tokio::test]
async fn close_requires_the_target_to_disappear_not_just_a_204() {
    const ID: &str = "0ff85d64-fde7-42c9-b020-bbe06565f0c6";
    for (status, still_open) in [(200, false), (200, true), (503, false)] {
        let (tx, rx) = mpsc::channel();
        let server = MockServer::start("fixture", move |method, path, _| {
            tx.send(format!("{method} {path}")).unwrap();
            match (method, path) {
                ("DELETE", _) => (204, String::new()),
                ("GET", "/connections") => {
                    let id = if still_open { ID } else { "another-connection" };
                    (status, json!({
                        "downloadTotal":0, "uploadTotal":0, "memory":0, "connections":[{"id":id,"upload":0,"download":0}]
                    }).to_string())
                }
                _ => (404, String::new()),
            }
        });
        let result = execute(Request::Close { id: ID.into() }, settings(&server)).await;
        assert_eq!(
            rx.try_iter().collect::<Vec<_>>(),
            [
                format!("DELETE /connections/{ID}"),
                "GET /connections".into()
            ]
        );
        if still_open || status != 200 {
            assert_eq!(result.unwrap_err().parts().0, code::INTERNAL);
        } else {
            assert_eq!(result.unwrap(), Value::Bool(true));
        }
    }
}

#[tokio::test]
async fn rule_order_is_the_match_order_and_unknown_hits_are_not_zero() {
    let rules = json!({"rules":[
        {"index":9,"type":"Domain","payload":"example.org","proxy":"Route","size":1,"extra":{"hitCount":2,"hitAt":"2026-01-01T00:00:00Z","disabled":true}},
        {"index":2,"type":"Match","payload":"","proxy":"DIRECT","size":1}
    ]});
    let server = MockServer::start("fixture", move |_, path, _| match path {
        "/rules" => (200, rules.to_string()),
        _ => (404, String::new()),
    });
    let rules = execute(Request::Rules {}, settings(&server)).await.unwrap();
    assert_eq!(
        rules,
        json!([
            {"index":1,"type":"Domain","payload":"example.org","proxy":"Route","hits":2,"lastHit":"2026-01-01T00:00:00Z","disabled":true},
            {"index":2,"type":"Match","payload":"","proxy":"DIRECT","hits":null,"lastHit":null,"disabled":false}
        ])
    );
}

#[test]
fn invalid_settings_never_echo_controller_values() {
    let dir = tempfile::tempdir().unwrap();
    let path = dir.path().join("core-settings.json");
    let secret = "deadbeef".repeat(8);
    for port in [json!(0), json!(65536), json!(secret)] {
        let config = json!({"controllerPort":port,"controllerSecret":secret});
        std::fs::write(&path, config.to_string()).unwrap();
        let Err(error) = read_settings(&path) else {
            panic!("invalid port accepted")
        };
        assert_eq!(error.parts().0, code::INTERNAL);
        assert!(!error.0.contains(&secret));
    }
}

#[test]
fn abi_rejects_bad_buffers_and_unrecognized_requests_before_loading_settings() {
    let oversized = vec![0; MAX_REQUEST + 1];
    unsafe {
        assert!(desktop_call_v1(std::ptr::null(), 0).is_null());
        assert!(desktop_call_v1(oversized.as_ptr(), oversized.len()).is_null());
    }
    for input in [
        &b"\xff"[..],
        br#"{"op":"bogus"}"#,
        br#"{"op":"brand","unknown":true}"#,
        br#"{"op":"select","group":"Route"}"#,
    ] {
        // Copy the response before returning ownership to the DLL.
        let bytes = unsafe {
            let p = desktop_call_v1(input.as_ptr(), input.len());
            assert!(!p.is_null());
            let bytes = CStr::from_ptr(p).to_bytes().to_vec();
            desktop_free_v1(p);
            bytes
        };
        let response: Value = serde_json::from_slice(&bytes).unwrap();
        assert_eq!(response["error"]["code"], code::INVALID_ARGUMENT);
        assert!(response.get("data").is_none());
    }
}

#[test]
fn activity_rates_survive_readers_but_not_stalled_or_restarted_streams() {
    let mut rates = ActivityRates::default();
    let frame = |at: i64, total: u64| {
        json!({
            "timestamp": at, "up": total, "down": total * 2,
            "upTotal": total * 100, "downTotal": total * 200,
        })
    };
    for i in 1..=65 {
        rates.observe(&frame(i * 500, i as u64));
    }
    let first = rates.snapshot(32_500);
    assert_eq!(first.as_array().unwrap().len(), 60);
    assert_eq!(first[0], json!({"timestamp":3000, "up":6.0, "down":12.0}));
    for i in 66..=85 {
        rates.observe(&frame(i * 500, i as u64));
    }
    // Reopening a page reads both the earlier measurements and those
    // collected while it had no consumer. Reads do not consume frames.
    let second = rates.snapshot(42_500);
    assert_eq!(second[39], first[59]);
    assert_eq!(second[59]["up"], 85.0);
    assert_eq!(second, rates.snapshot(42_501));
    rates.observe(&frame(43_000, 1));
    assert_eq!(rates.0.len(), 1);
    rates.observe(&frame(100_000, 2));
    assert_eq!(rates.0.len(), 1);
    assert_eq!(rates.snapshot(105_000), json!([]));

    for i in 1..=35 {
        rates.observe(&frame(i * 2_000, i as u64));
    }
    assert_eq!(rates.snapshot(70_000).as_array().unwrap().len(), 30);
    assert_eq!(rates.snapshot(68_000), json!([]));
}

#[test]
fn closed_connections_ignore_incomplete_snapshots_and_keep_last_totals() {
    let mut history = ConnectionHistory::default();
    for bytes in [10, 99, 86] {
        history.observe(
            &json!({"connections":[{"id":"a","upload":bytes,"download":0,
            "metadata":{"host":"example.test"},"chains":["DIRECT","Test"]}]}),
        );
    }
    history.observe(&json!({"connections":[{}]}));
    history.observe(&json!({}));
    assert!(history.closed.is_empty());
    history.observe(&json!({"connections":[]}));
    history.observe(&json!({"connections":[]}));
    assert_eq!(history.closed.len(), 1);
    assert_eq!(history.closed[0]["upload"], 99);
    assert_eq!(history.closed[0]["chain"], "Test → DIRECT");
}

#[test]
fn node_import_rejects_partial_lists() {
    let draft = json!("type: ss\npassword: '123'\n");
    assert!(parse_nodes(std::slice::from_ref(&draft)).is_err());
    assert!(parse_nodes(&[draft.clone(), json!("true")]).is_err());
    let node = parse_nodes(&[draft, json!(true)]).unwrap();
    assert_eq!(node[0]["name"], "");
    assert_eq!(
        crate::yaml_value::parse_value(&crate::yaml_value::stringify(&node[0])).unwrap(),
        node[0]
    );
    for input in [
        "proxies:\n  - name: Test\n    type: direct",
        r#"{"name":"Test","type":"direct"}"#,
    ] {
        assert_eq!(parse_nodes(&[json!(input)]).unwrap()[0]["name"], "Test");
    }
    assert!(parse_nodes(&[json!("[{name: A, type: direct}, {name: B}]")]).is_err());
}

#[test]
fn closed_connections_distinguish_reuse_from_a_resumed_snapshot() {
    let mut history = ConnectionHistory::default();
    let row = |start: &str| json!({"connections":[{"id":"a", "start":start, "upload":7, "download":0, "metadata":{}}]});
    history.observe(&row("old"));
    history.observe(&json!({"connections":[]}));
    history.observe(&row("old"));
    assert!(history.closed.is_empty());
    history.observe(&row("new"));
    history.observe(&json!({"connections":[]}));
    assert_eq!(history.closed.len(), 2);
    assert_eq!(history.closed[0]["start"], "new");
    assert_eq!(history.closed[1]["start"], "old");
}
