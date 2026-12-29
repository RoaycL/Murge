//! Shared mihomo WebSocket streams with reconnect and in-process fan-out.
//! The controller endpoint is shared with the REST client. Subscribers record
//! logs, usage samples and connection history even when the corresponding
//! WinUI pages are closed. The kernel supervisor also uses `EventHub` to
//! publish status transitions.

use std::sync::atomic::{AtomicBool, AtomicI64, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use futures_util::StreamExt;
use serde_json::{json, Value};
use tokio_tungstenite::tungstenite;

use crate::error::{code, IpcError};
use crate::mihomo::{
    parse_mihomo_connections, parse_mihomo_log, parse_mihomo_traffic, MihomoLogBuffer,
};

/// A typed listener registry — the Rust mirror of the TS `Set<listener>` +
/// unsubscribe contract used by every stream and status emitter.
#[derive(Clone, Default)]
pub struct EventHub {
    // Shared inner state: clones of a hub are THE SAME hub (the streams and
    // the service must fan out to one listener set).
    inner: Arc<EventHubInner>,
}

#[derive(Default)]
struct EventHubInner {
    listeners: Mutex<Vec<(i64, EventListener)>>,
    next_id: AtomicI64,
}

pub type EventListener = Arc<dyn Fn(&Value) + Send + Sync>;

impl EventHub {
    pub fn new() -> Self {
        Self::default()
    }

    /// Register a listener; returns the unsubscribe handle.
    pub fn subscribe(&self, listener: EventListener) -> i64 {
        let id = self.inner.next_id.fetch_add(1, Ordering::Relaxed) + 1;
        self.inner
            .listeners
            .lock()
            .expect("event hub mutex poisoned")
            .push((id, listener));
        id
    }

    #[allow(dead_code)] // lifecycle API exercised by tests; prod uses hub teardown on close
    pub fn unsubscribe(&self, id: i64) {
        self.inner
            .listeners
            .lock()
            .expect("event hub mutex poisoned")
            .retain(|(entry, _)| *entry != id);
    }

    /// Fan a value out to every listener (registration order, like the TS Set).
    pub fn emit(&self, value: &Value) {
        self.emit_while(value, || true);
    }

    fn emit_while(&self, value: &Value, active: impl Fn() -> bool) {
        let listeners = self
            .inner
            .listeners
            .lock()
            .expect("event hub mutex poisoned")
            .clone();
        for (_, listener) in listeners {
            if !active() {
                break;
            }
            listener(value);
        }
    }

    #[cfg(test)]
    pub fn listener_count(&self) -> usize {
        self.inner
            .listeners
            .lock()
            .expect("event hub mutex poisoned")
            .len()
    }
}

#[derive(Clone, Copy, PartialEq, Eq)]
pub enum StreamKind {
    Traffic,
    Connections,
    Logs,
}

impl StreamKind {
    fn source(self) -> &'static str {
        match self {
            StreamKind::Traffic => "traffic",
            StreamKind::Connections => "connections",
            StreamKind::Logs => "logs",
        }
    }
}

/// The controller endpoint the push streams bind (`ws://127.0.0.1:{port}`).
#[derive(Clone, PartialEq)]
pub struct ControllerEndpoint {
    pub port: i64,
    pub secret: String,
}

pub struct StreamOptions {
    /// Maximum reconnect attempts before giving up (0 = reconnect forever).
    pub max_retries: i64,
    pub backoff_ms: u64,
    pub max_backoff_ms: u64,
    /// Random jitter multiplier applied to each backoff, e.g. 0.2 = +/-20%.
    pub jitter: f64,
    /// A socket open for this long is considered "stable": the reconnect
    /// backoff counter resets, so a connect-then-drop cycle cannot collapse
    /// into a reconnect storm.
    pub stable_reset_ms: u64,
}

impl Default for StreamOptions {
    fn default() -> Self {
        // The production streams retry FOREVER while listeners remain.
        StreamOptions {
            max_retries: 0,
            backoff_ms: 250,
            max_backoff_ms: 5000,
            jitter: 0.2,
            stable_reset_ms: 10_000,
        }
    }
}

/// Exponential backoff: cap the base delay before applying jitter.
pub fn backoff_delay(attempt: i64, options: &StreamOptions) -> u64 {
    // Clamp before narrowing: production streams can retry indefinitely.
    let exponent = attempt.clamp(0, u64::BITS as i64) as u32;
    let multiplier = 2u64.saturating_pow(exponent);
    let base = options
        .backoff_ms
        .saturating_mul(multiplier)
        .min(options.max_backoff_ms);
    let factor = if options.jitter <= 0.0 {
        1.0
    } else {
        1.0 + (pseudo_random_unit() * 2.0 - 1.0) * options.jitter
    };
    (base as f64 * factor).round() as u64
}

/// A tiny deterministic-enough unit sampler (the TS uses Math.random; the
/// exact sequence is not observable in the protocol).
fn pseudo_random_unit() -> f64 {
    let nanos = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.subsec_nanos())
        .unwrap_or(0);
    (nanos % 10_000) as f64 / 10_000.0
}

struct StreamShared {
    kind: StreamKind,
    url: String,
    secret: String,
    options: StreamOptions,
    /// Parsed-value listeners (the forwarder subscribes one per stream).
    listeners: EventHub,
    /// The service-wide stream-error hub (`onStreamError`).
    errors: EventHub,
    /// The /logs retention tap: every VALID message is retained regardless of
    /// who is subscribed (mihomo's /logs is a live tail with no replay).
    logs: Option<Arc<MihomoLogBuffer>>,
    closed: AtomicBool,
    attempt: AtomicI64,
    parse_failures: AtomicI64,
}

impl StreamShared {
    fn parse(&self, raw: &str) -> Result<Value, IpcError> {
        let parsed = serde_json::from_str(raw).map_err(|error| {
            IpcError::code(
                code::INVALID_UPSTREAM,
                format!("mihomo returned invalid JSON: {error}"),
            )
        })?;
        match self.kind {
            StreamKind::Traffic => {
                let mut sample = parse_mihomo_traffic(parsed)?;
                sample["timestamp"] = json!(now_millis());
                Ok(sample)
            }
            StreamKind::Connections => parse_mihomo_connections(parsed),
            StreamKind::Logs => parse_mihomo_log(parsed),
        }
    }

    fn publish(&self, mut value: Value) {
        if self.closed.load(Ordering::Acquire) {
            return;
        }
        self.parse_failures.store(0, Ordering::Relaxed);
        if let Some(logs) = &self.logs {
            value["seq"] = json!(logs.append(value.clone()));
        }
        self.listeners
            .emit_while(&value, || !self.closed.load(Ordering::Acquire));
    }

    fn report_connection_error(&self, message: &str) {
        self.report_error(
            "connection",
            &IpcError::code(code::UPSTREAM_UNREACHABLE, message),
        );
    }

    /// `{ code, message: "<source> stream: <message>", source, kind }` — the
    /// exact `MihomoStreamError` shape.
    fn report_error(&self, kind: &str, error: &IpcError) {
        if self.closed.load(Ordering::Acquire) {
            return;
        }
        let (error_code, message) = error.parts();
        let attempt = if kind == "parse" {
            self.parse_failures
                .fetch_add(1, Ordering::Relaxed)
                .saturating_add(1)
        } else {
            self.attempt.load(Ordering::Relaxed).max(1)
        };
        if (attempt as u64).is_power_of_two() {
            crate::diag!(
                "[controller] stream={} kind={kind} code={error_code} attempt={attempt} error={}",
                self.kind.source(),
                crate::file_log::detail(message)
            );
        }
        self.errors.emit(&json!({
            "code": error_code,
            "message": format!("{} stream: {}", self.kind.source(), message),
            "source": self.kind.source(),
            "kind": kind
        }));
    }
}

fn now_millis() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_millis() as u64)
        .unwrap_or(0)
}

#[cfg(not(test))]
use crate::desktop::spawn as spawn_task;
#[cfg(test)]
use tokio::spawn as spawn_task;

type WsStream =
    tokio_tungstenite::WebSocketStream<tokio_tungstenite::MaybeTlsStream<tokio::net::TcpStream>>;

/// Connect one WebSocket and yield the raw-text message stream. `Err` carries
/// a human-readable transport message (mapped to `connection` errors).
async fn connect_socket(url: &str, secret: &str) -> Result<WsStream, String> {
    let mut request = tungstenite::client::IntoClientRequest::into_client_request(url)
        .map_err(|error| error.to_string())?;
    if !secret.is_empty() {
        request.headers_mut().insert(
            "Authorization",
            format!("Bearer {secret}")
                .parse()
                .map_err(|_| "invalid header".to_string())?,
        );
    }
    let (stream, _) = tokio::time::timeout(
        Duration::from_secs(10),
        tokio_tungstenite::connect_async(request),
    )
    .await
    .map_err(|_| "controller handshake timed out after 10s".to_string())?
    .map_err(|error| error.to_string())?;
    Ok(stream)
}

// Only traffic and connections are periodic. Pings are not samples; a
// responsive socket with no more snapshots must reconnect as well.
async fn next_sample(
    source: &mut WsStream,
    stream: &StreamShared,
    deadline: Duration,
) -> Result<Value, String> {
    let read = async {
        loop {
            match source.next().await {
                // A bad JSON frame must not restart the deadline either.
                Some(Ok(tungstenite::Message::Text(text))) => match stream.parse(&text) {
                    Ok(sample) => return Ok(sample),
                    Err(error) => stream.report_error("parse", &error),
                },
                Some(Ok(tungstenite::Message::Close(_))) | None => {
                    return Err("stream closed unexpectedly".into())
                }
                Some(Err(error)) => return Err(error.to_string()),
                _ => {}
            }
        }
    };
    if stream.kind == StreamKind::Logs {
        return read.await;
    }
    tokio::time::timeout(deadline, read)
        .await
        .map_err(|_| format!("no snapshot for {} ms", deadline.as_millis()))?
}

async fn run_stream(
    shared: Arc<StreamShared>,
    writer: Option<Arc<crate::file_log::FileLogService>>,
) {
    loop {
        if shared.closed.load(Ordering::SeqCst) {
            return;
        }
        let attempt = shared.attempt.load(Ordering::SeqCst);
        if shared.options.max_retries > 0 && attempt >= shared.options.max_retries {
            shared.report_connection_error("reconnect attempts exhausted");
            return;
        }
        shared.attempt.fetch_add(1, Ordering::SeqCst);
        let connected = connect_socket(&shared.url, &shared.secret).await;
        match connected {
            Ok(mut source) => {
                let opened_at = Instant::now();
                loop {
                    if shared.closed.load(Ordering::SeqCst) {
                        return;
                    }
                    match next_sample(&mut source, &shared, Duration::from_secs(15)).await {
                        Ok(sample) => {
                            if let Some(file) = &writer {
                                file.write_stream(&sample).await;
                            }
                            shared.publish(sample);
                        }
                        Err(message) => {
                            shared.report_connection_error(&message);
                            shared.finish_drop(opened_at);
                            break;
                        }
                    }
                }
            }
            Err(message) => {
                shared.report_connection_error(&message);
            }
        }
        if shared.closed.load(Ordering::SeqCst) {
            return;
        }
        let delay = backoff_delay(shared.attempt.load(Ordering::SeqCst) - 1, &shared.options);
        tokio::time::sleep(Duration::from_millis(delay)).await;
    }
}

impl StreamShared {
    /// A socket that stayed open past the "stable" window resets the backoff
    /// counter; a shorter-lived drop keeps growing it.
    fn finish_drop(&self, opened_at: Instant) {
        if opened_at.elapsed() >= Duration::from_millis(self.options.stable_reset_ms) {
            self.attempt.store(0, Ordering::SeqCst);
        }
    }
}

struct RunningStreams {
    endpoint: ControllerEndpoint,
    tasks: [(Arc<StreamShared>, tokio::task::JoinHandle<()>); 3],
}

impl Drop for RunningStreams {
    fn drop(&mut self) {
        for (stream, task) in &self.tasks {
            stream.closed.store(true, Ordering::Release);
            task.abort();
        }
    }
}

/// A single lock owns both endpoint and tasks. Rebinding and shutdown can
/// never acquire them in opposite orders. Subscribers survive a rebind.
pub struct MihomoStreams {
    active: Mutex<Option<RunningStreams>>,
    hubs: [EventHub; 3],
    pub errors: EventHub,
    logs: Arc<MihomoLogBuffer>,
    writer: Option<Arc<crate::file_log::FileLogService>>,
}

impl MihomoStreams {
    pub fn new(
        logs: Arc<MihomoLogBuffer>,
        writer: Option<Arc<crate::file_log::FileLogService>>,
    ) -> Self {
        Self {
            active: Mutex::new(None),
            hubs: Default::default(),
            errors: EventHub::new(),
            logs,
            writer,
        }
    }

    pub fn ensure(&self, endpoint: &ControllerEndpoint) {
        let mut current = self.active.lock().expect("stream lifecycle mutex poisoned");
        if current.as_ref().is_some_and(|active| {
            active.endpoint == *endpoint && active.tasks.iter().all(|(_, task)| !task.is_finished())
        }) {
            return;
        }
        *current = None;
        let tasks = [
            StreamKind::Traffic,
            StreamKind::Connections,
            StreamKind::Logs,
        ]
        .map(|kind| {
            let shared = Arc::new(StreamShared {
                kind,
                url: stream_url(endpoint.port, kind),
                secret: endpoint.secret.clone(),
                options: StreamOptions::default(),
                listeners: self.hubs[kind as usize].clone(),
                errors: self.errors.clone(),
                logs: (kind == StreamKind::Logs).then(|| self.logs.clone()),
                closed: AtomicBool::new(false),
                attempt: AtomicI64::new(0),
                parse_failures: AtomicI64::new(0),
            });
            let writer = if kind == StreamKind::Logs {
                self.writer.clone()
            } else {
                None
            };
            let task = spawn_task(run_stream(shared.clone(), writer));
            (shared, task)
        });
        *current = Some(RunningStreams {
            endpoint: endpoint.clone(),
            tasks,
        });
    }

    pub fn subscribe(&self, kind: StreamKind, listener: EventListener) -> i64 {
        self.hubs[kind as usize].subscribe(listener)
    }

    pub fn close(&self) {
        *self.active.lock().expect("stream lifecycle mutex poisoned") = None;
    }
}

fn stream_url(port: i64, kind: StreamKind) -> String {
    format!("ws://127.0.0.1:{port}/{}", kind.source())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn collector() -> (Arc<Mutex<Vec<Value>>>, EventListener) {
        let events: Arc<Mutex<Vec<Value>>> = Arc::new(Mutex::new(Vec::new()));
        let sink = events.clone();
        (
            events.clone(),
            Arc::new(move |value: &Value| sink.lock().unwrap().push(value.clone())),
        )
    }

    #[test]
    fn stream_urls_match_the_mihomo_routes_without_a_trailing_slash() {
        assert_eq!(
            stream_url(9090, StreamKind::Traffic),
            "ws://127.0.0.1:9090/traffic"
        );
        assert_eq!(
            stream_url(9090, StreamKind::Connections),
            "ws://127.0.0.1:9090/connections"
        );
        assert_eq!(
            stream_url(9090, StreamKind::Logs),
            "ws://127.0.0.1:9090/logs"
        );
    }

    #[test]
    fn event_hub_subscription_semantics() {
        let hub = EventHub::new();
        let (received, listener) = collector();
        let id = hub.subscribe(listener);
        hub.emit(&json!({ "phase": "stopped" }));
        assert_eq!(received.lock().unwrap().len(), 1);
        hub.unsubscribe(id);
        assert_eq!(hub.listener_count(), 0);
        hub.emit(&json!({ "phase": "running" }));
        assert_eq!(
            received.lock().unwrap().len(),
            1,
            "unsubscribed listeners stop receiving"
        );
    }

    #[test]
    fn backoff_doubles_and_clamps() {
        let options = StreamOptions {
            jitter: 0.0,
            ..StreamOptions::default()
        };
        assert_eq!(backoff_delay(0, &options), 250);
        assert_eq!(backoff_delay(1, &options), 500);
        assert_eq!(backoff_delay(2, &options), 1000);
        assert_eq!(backoff_delay(3, &options), 2000);
        assert_eq!(backoff_delay(4, &options), 4000);
        assert_eq!(backoff_delay(5, &options), 5000, "clamped to the maximum");
        assert_eq!(backoff_delay(50, &options), 5000);
    }

    #[test]
    fn indefinite_retries_never_wrap_to_an_immediate_reconnect() {
        let options = StreamOptions {
            jitter: 0.0,
            ..StreamOptions::default()
        };
        assert_eq!(backoff_delay(-1, &options), options.backoff_ms);
        for attempt in [63, 64, 65, i64::from(u32::MAX) + 1, i64::MAX] {
            assert_eq!(backoff_delay(attempt, &options), options.max_backoff_ms);
        }
    }

    fn test_stream(kind: StreamKind) -> StreamShared {
        StreamShared {
            kind,
            url: "ws://127.0.0.1:1/traffic".into(),
            secret: String::new(),
            options: StreamOptions::default(),
            listeners: EventHub::new(),
            errors: EventHub::new(),
            logs: None,
            closed: AtomicBool::new(false),
            attempt: AtomicI64::new(0),
            parse_failures: AtomicI64::new(0),
        }
    }

    #[test]
    fn stream_error_payload_matches_the_ts_shape() {
        let shared = test_stream(StreamKind::Traffic);
        let (received, listener) = collector();
        shared.errors.subscribe(listener);
        shared.report_connection_error("stream closed unexpectedly");
        let error = received.lock().unwrap()[0].clone();
        assert_eq!(error["code"], "UPSTREAM_UNREACHABLE");
        assert_eq!(
            error["message"],
            "traffic stream: stream closed unexpectedly"
        );
        assert_eq!(error["source"], "traffic");
        assert_eq!(error["kind"], "connection");
        shared.report_error(
            "parse",
            &IpcError::code(code::INVALID_UPSTREAM, "Invalid traffic payload: Required"),
        );
        let error = received.lock().unwrap()[1].clone();
        assert_eq!(error["code"], "INVALID_UPSTREAM");
        assert_eq!(error["kind"], "parse");
        assert_eq!(
            error["message"],
            "traffic stream: Invalid traffic payload: Required"
        );
    }

    #[tokio::test]
    async fn streams_parse_fan_out_and_tap_the_log_buffer() {
        // A real WebSocket server that accepts ALL THREE client connections.
        // Frames are routed by the client's requested path, exactly like the
        // controller does (the client dials traffic/connections/logs).
        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let port = listener.local_addr().unwrap().port();
        let server = tokio::spawn(async move {
            use futures_util::SinkExt;
            use tokio_tungstenite::tungstenite::handshake::server::{Request, Response};
            loop {
                let Ok((socket, _)) = listener.accept().await else {
                    break;
                };
                // Route by the client's upgrade path (accept_hdr_async hands
                // us the request before completing the handshake).
                let path: Arc<Mutex<String>> = Arc::new(Mutex::new(String::new()));
                let capture = path.clone();
                let ws = tokio_tungstenite::accept_hdr_async(
                    socket,
                    #[allow(clippy::result_large_err)]
                    // Upstream WebSocket handshake callback signature.
                    move |req: &Request, resp: Response| {
                        if let Ok(mut held) = capture.lock() {
                            *held = req.uri().path().to_string();
                        }
                        Ok(resp)
                    },
                )
                .await;
                let Ok(mut ws) = ws else { break };
                let path = path.lock().unwrap().clone();
                let frames: Vec<&str> = if path.contains("/traffic") {
                    vec![r#"{"up":10,"down":20,"upTotal":1,"downTotal":2}"#]
                } else if path.contains("/connections") {
                    vec![]
                } else if path.contains("/logs") {
                    vec![r#"{"type":"info","payload":"kernel started"}"#, "not json"]
                } else {
                    vec![]
                };
                // Serve the connection on its own task so the accept loop
                // keeps taking the other two streams.
                tokio::spawn(async move {
                    for frame in frames {
                        let _ = ws.send(tungstenite::Message::Text(frame.to_string())).await;
                    }
                    // Hold the socket open so the client does not reconnect.
                    while let Some(Ok(_)) = futures_util::StreamExt::next(&mut ws).await {}
                });
            }
        });

        let logs = Arc::new(MihomoLogBuffer::new());
        let streams = MihomoStreams::new(logs.clone(), None);
        let (traffic_events, traffic_listener) = collector();
        let (log_events, log_listener) = collector();
        let (errors, error_listener) = collector();
        // The startup forwarder subscribes before the first `ensure`; the
        // persistent hub must still deliver to it.
        streams.subscribe(StreamKind::Traffic, traffic_listener);
        streams.subscribe(StreamKind::Logs, log_listener);
        streams.ensure(&ControllerEndpoint {
            port: port as i64,
            secret: String::new(),
        });
        streams.errors.subscribe(error_listener);
        // Wait for the fan-out (both messages) + the parse error.
        for _ in 0..150 {
            if !traffic_events.lock().unwrap().is_empty()
                && !log_events.lock().unwrap().is_empty()
                && !errors.lock().unwrap().is_empty()
            {
                break;
            }
            tokio::time::sleep(Duration::from_millis(20)).await;
        }
        {
            let traffic = traffic_events.lock().unwrap();
            assert!(!traffic.is_empty(), "traffic sample fanned out");
            assert_eq!(traffic[0]["up"], 10);
            assert!(
                traffic[0]["timestamp"].as_u64().unwrap_or(0) > 0,
                "arrival timestamp stamped"
            );
        }
        {
            let log_events = log_events.lock().unwrap();
            assert!(!log_events.is_empty(), "log message fanned out");
            assert_eq!(log_events[0]["payload"], "kernel started");
            assert_eq!(
                log_events[0]["seq"], 1,
                "the retained copy and the event agree on seq"
            );
        }
        {
            let snapshot = logs.snapshot(0);
            assert_eq!(snapshot.len(), 1, "buffer tapped regardless of subscribers");
            assert_eq!(snapshot[0]["payload"], "kernel started");
        }
        {
            let errors = errors.lock().unwrap();
            assert_eq!(errors.len(), 1, "exactly one parse error");
            assert_eq!(errors[0]["code"], "INVALID_UPSTREAM");
            assert_eq!(errors[0]["kind"], "parse");
            assert_eq!(errors[0]["source"], "logs");
            assert!(
                errors[0]["message"]
                    .as_str()
                    .unwrap_or("")
                    .starts_with("logs stream: mihomo returned invalid JSON"),
                "{}",
                errors[0]["message"]
            );
        }
        server.abort();
        streams.close();
    }

    #[tokio::test]
    async fn connection_failure_reports_immediately_and_keeps_retrying() {
        // Windows may take two seconds to report TCP connection refusal.
        // Reject the traffic handshake immediately instead, so this test
        // measures error notification rather than host TCP retry policy.
        let probe = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let port = probe.local_addr().unwrap().port();
        let server = tokio::spawn(async move {
            let mut sessions = tokio::task::JoinSet::new();
            while let Ok((socket, _)) = probe.accept().await {
                sessions.spawn(async move {
                    use tokio_tungstenite::tungstenite::handshake::server::{Request, Response};
                    // Tungstenite fixes the callback's ErrorResponse type.
                    #[allow(clippy::result_large_err)]
                    let accepted = tokio_tungstenite::accept_hdr_async(
                        socket,
                        |request: &Request, response: Response| {
                            if request.uri().path().starts_with("/traffic") {
                                Err(tokio_tungstenite::tungstenite::http::Response::builder()
                                    .status(503)
                                    .body(Some("fixture rejection".to_string()))
                                    .unwrap())
                            } else {
                                Ok(response)
                            }
                        },
                    )
                    .await;
                    if let Ok(mut socket) = accepted {
                        while futures_util::StreamExt::next(&mut socket).await.is_some() {}
                    }
                });
            }
        });

        let logs = Arc::new(MihomoLogBuffer::new());
        let streams = MihomoStreams::new(logs, None);
        let (errors, error_listener) = collector();
        streams.errors.subscribe(error_listener);
        streams.ensure(&ControllerEndpoint {
            port: port as i64,
            secret: String::new(),
        });
        // The first traffic handshake fails immediately.
        for _ in 0..50 {
            if !errors.lock().unwrap().is_empty() {
                break;
            }
            tokio::time::sleep(Duration::from_millis(20)).await;
        }
        let error = errors.lock().unwrap();
        assert!(
            !error.is_empty(),
            "first connection failure surfaces immediately"
        );
        assert_eq!(error[0]["kind"], "connection");
        assert_eq!(error[0]["source"], "traffic");
        streams.close();
        server.abort();
    }

    #[tokio::test]
    async fn heartbeat_is_not_a_snapshot_but_quiet_logs_stay_connected() {
        use futures_util::SinkExt;
        use tungstenite::Message;
        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let url = format!("ws://{}/traffic", listener.local_addr().unwrap());
        let (socket, mut server) = tokio::join!(connect_socket(&url, ""), async {
            let (tcp, _) = listener.accept().await.unwrap();
            tokio_tungstenite::accept_async(tcp).await.unwrap()
        });
        let mut socket = socket.unwrap();
        server.send(Message::Ping(vec![1])).await.unwrap();
        server.send(Message::Text("{}".into())).await.unwrap();
        let traffic = test_stream(StreamKind::Traffic);
        let logs = test_stream(StreamKind::Logs);
        let short = Duration::from_millis(80);
        let error = next_sample(&mut socket, &traffic, short).await.unwrap_err();
        assert!(error.contains("no snapshot"));
        assert_eq!(traffic.parse_failures.load(Ordering::Relaxed), 1);
        let send = async {
            tokio::time::sleep(short * 2).await;
            server
                .send(Message::Text(r#"{"payload":"late log"}"#.into()))
                .await
                .unwrap();
        };
        let (result, ()) = tokio::join!(
            tokio::time::timeout(
                Duration::from_secs(2),
                next_sample(&mut socket, &logs, short)
            ),
            send
        );
        assert_eq!(result.unwrap().unwrap()["payload"], "late log");
    }

    #[tokio::test]
    async fn concurrent_rebind_and_close_leave_exactly_one_live_generation() {
        let streams = MihomoStreams::new(Arc::new(MihomoLogBuffer::new()), None);
        let endpoint = ControllerEndpoint {
            port: 1,
            secret: String::new(),
        };
        let runtime = tokio::runtime::Handle::current();
        std::thread::scope(|scope| {
            for _ in 0..4 {
                scope.spawn(|| {
                    let _entered = runtime.enter();
                    for _ in 0..50 {
                        streams.ensure(&endpoint);
                        streams.close();
                    }
                });
            }
        });
        streams.ensure(&endpoint);
        let current = streams
            .active
            .lock()
            .unwrap()
            .as_ref()
            .unwrap()
            .tasks
            .each_ref()
            .map(|(stream, _)| stream.clone());
        streams.ensure(&endpoint);
        assert!(current.iter().all(|s| !s.closed.load(Ordering::Acquire)));
        streams.close();
        assert!(current.iter().all(|s| s.closed.load(Ordering::Acquire)));
    }

    #[tokio::test]
    async fn close_stops_the_reconnect_loop() {
        let probe = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let port = probe.local_addr().unwrap().port();
        drop(probe);

        let logs = Arc::new(MihomoLogBuffer::new());
        let streams = MihomoStreams::new(logs, None);
        streams.ensure(&ControllerEndpoint {
            port: port as i64,
            secret: String::new(),
        });
        streams.close();
        tokio::time::sleep(Duration::from_millis(50)).await;
        // After close the endpoint is cleared; re-ensure rebuilds cleanly.
        streams.ensure(&ControllerEndpoint {
            port: port as i64,
            secret: String::new(),
        });
        streams.close();
    }
}
