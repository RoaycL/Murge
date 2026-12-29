//! Per-subscription updates, with launch + 72h as the default and retry after 15m
//! or network recovery. One worker serializes passes; profile writes/reloads
//! reuse the same guarded transaction as manual updates.
use crate::{error::IpcError, profiles::epoch_millis_now};
use futures_util::future::BoxFuture;
use serde_json::Value;
use std::{
    collections::BTreeMap,
    sync::{
        atomic::{AtomicBool, Ordering},
        Arc, Mutex,
    },
    time::Duration,
};
use tokio::sync::Notify;

const INTERVAL: Duration = Duration::from_secs(72 * 60 * 60);
const RETRY: Duration = Duration::from_secs(15 * 60);

#[derive(Clone)]
struct Profile {
    id: String,
    active: bool,
    fetched_at: u64,
    hours: Option<u64>,
}
impl Profile {
    fn from_meta(meta: &Value) -> Option<Self> {
        let source = &meta["source"];
        if source["type"] != "url" {
            return None;
        }
        let hours = meta["refresh"]["hours"]
            .as_u64()
            .filter(|h| *h <= crate::subscription::MAX_UPDATE_HOURS)
            .or_else(|| {
                source["serverUpdateHours"]
                    .as_u64()
                    .filter(|h| (1..=crate::subscription::MAX_UPDATE_HOURS).contains(h))
            });
        Some(Self {
            id: meta["id"].as_str()?.to_owned(),
            active: meta["active"].as_bool().unwrap_or(false),
            fetched_at: source["fetchedAt"]
                .as_u64()
                .or_else(|| meta["updatedAt"].as_u64())
                .unwrap_or_default(),
            hours,
        })
    }
}

#[derive(Clone, Default)]
struct Attempt {
    at: u64,
    error: Option<String>,
}
impl Attempt {
    fn retry(&self) -> bool {
        self.error.as_deref() == Some(crate::error::code::UPSTREAM_UNREACHABLE)
    }
}

type List = Arc<dyn Fn() -> BoxFuture<'static, Result<Vec<Profile>, IpcError>> + Send + Sync>;
type Update = Arc<dyn Fn(String) -> BoxFuture<'static, Result<(), IpcError>> + Send + Sync>;

pub struct ProfileAutoUpdater {
    active: AtomicBool,
    wake: Notify,
    changed: Notify,
    dirty: AtomicBool,
    attempts: Mutex<BTreeMap<String, Attempt>>,
    list: List,
    update: Update,
    interval: Duration,
    retry: Duration,
}
impl ProfileAutoUpdater {
    fn new(list: List, update: Update, interval: Duration, retry: Duration) -> Arc<Self> {
        Arc::new(Self {
            active: AtomicBool::new(false),
            wake: Notify::new(),
            changed: Notify::new(),
            dirty: AtomicBool::new(false),
            attempts: Mutex::default(),
            list,
            update,
            interval,
            retry,
        })
    }
    pub fn start(self: &Arc<Self>) {
        if self.active.swap(true, Ordering::SeqCst) {
            return;
        }
        let worker = self.clone();
        crate::desktop::spawn(async move {
            worker.run().await;
        });
    }
    pub fn stop(&self) {
        self.active.store(false, Ordering::SeqCst);
        self.wake.notify_one();
    }
    pub fn retry_failed(&self) {
        if self.active.load(Ordering::SeqCst) {
            self.wake.notify_one();
        }
    }
    fn record(&self, id: &str, error: Option<&IpcError>) {
        // Error text can include the provider URL. Expose only the typed code.
        let attempt = Attempt {
            at: epoch_millis_now(),
            error: error.map(|e| e.parts().0.to_owned()),
        };
        self.attempts.lock().unwrap().insert(id.to_owned(), attempt);
    }
    fn schedule(&self, profile: &Profile) -> (Option<u64>, Attempt) {
        let attempt = self
            .attempts
            .lock()
            .unwrap()
            .get(&profile.id)
            .cloned()
            .unwrap_or_default();
        if profile.hours == Some(0) {
            return (None, attempt);
        }
        let interval = if attempt.retry() {
            self.retry
        } else {
            profile
                .hours
                .map(|h| Duration::from_secs(h * 3600))
                .unwrap_or(self.interval)
        };
        let base = attempt.at.max(profile.fetched_at).min(epoch_millis_now());
        (
            Some(base.saturating_add(interval.as_millis() as u64)),
            attempt,
        )
    }

    /// Keep the manual and automatic paths on the same deadline. Do not
    /// persist transient failure details or runtime timestamps in backups.
    pub fn on_command(&self, channel: &str, payload: &Value, result: &mut crate::ipc::IpcResult) {
        match channel {
            "profiles:list" => {
                if let Ok(Value::Array(rows)) = result {
                    for row in rows {
                        let Some(profile) = Profile::from_meta(row) else {
                            continue;
                        };
                        let (deadline, attempt) = self.schedule(&profile);
                        row["nextUpdate"] = deadline.into();
                        row["updateError"] = attempt.error.into();
                    }
                }
                return;
            }
            "profiles:update-from-source" => {
                let Some(id) = payload[0].as_str() else {
                    return;
                };
                self.record(id, result.as_ref().err());
            }
            "profiles:set-source-url" | "profiles:delete" if result.is_ok() => {
                if let Some(id) = payload[0].as_str() {
                    self.attempts.lock().unwrap().remove(id);
                }
            }
            "profiles:set-refresh" | "profiles:import-from-url" if result.is_ok() => {}
            _ => return,
        }
        self.dirty.store(true, Ordering::Release);
        self.changed.notify_one();
    }

    /// None means the directory itself was unavailable: retry the whole
    /// listing, retaining launch semantics until the first successful list.
    async fn pass(&self, launch: bool, network: bool) -> Option<Duration> {
        self.dirty.store(false, Ordering::Release);
        let mut profiles = match (self.list)().await {
            Ok(profiles) => profiles,
            Err(error) => {
                crate::diag!(
                    "[profiles] automatic update could not list profiles code={} err={}",
                    error.parts().0,
                    crate::file_log::detail(error.parts().1)
                );
                return None;
            }
        };
        let ids: std::collections::BTreeSet<_> =
            profiles.iter().map(|profile| profile.id.as_str()).collect();
        self.attempts
            .lock()
            .unwrap()
            .retain(|id, _| ids.contains(id.as_str()));
        profiles.sort_by_key(|profile| !profile.active);
        let mut delay = self.interval;
        for profile in profiles {
            if !self.active.load(Ordering::SeqCst) {
                break;
            }
            // A user can disable a later subscription while the preceding
            // one downloads. Do not start it from a stale batch snapshot.
            if self.dirty.load(Ordering::Acquire) {
                return Some(Duration::ZERO);
            }
            let (deadline, attempt) = self.schedule(&profile);
            let Some(deadline) = deadline else { continue };
            let remaining = deadline.saturating_sub(epoch_millis_now());
            if remaining > 0
                && !(launch && profile.hours.is_none() && attempt.at == 0)
                && !(network && attempt.retry())
            {
                delay = delay.min(Duration::from_millis(remaining));
                continue;
            }
            let started = std::time::Instant::now();
            let result =
                crate::file_log::triggered("subscription:auto", (self.update)(profile.id.clone()))
                    .await;
            self.record(&profile.id, result.as_ref().err());
            if let Err(error) = result {
                let retry = crate::subscription::is_transport_failure(&error);
                if !retry || !attempt.retry() {
                    let (code, message) = error.parts();
                    crate::diag!("[profiles] automatic subscription update failed profile_id={} active={} retry={} elapsed_ms={} code={} err={}",
                        crate::file_log::detail(&profile.id), profile.active, retry, started.elapsed().as_millis(), code, crate::file_log::detail(message));
                }
            }
            // A successful download may have supplied a new interval. Reread
            // once after the batch instead of sleeping on obsolete headers.
            delay = Duration::ZERO;
        }
        Some(delay)
    }
    async fn run(self: Arc<Self>) {
        let mut launch = true;
        let mut network = false;
        while self.active.load(Ordering::SeqCst) {
            let delay = self.pass(launch, network).await;
            launch &= delay.is_none() || delay == Some(Duration::ZERO);
            if !self.active.load(Ordering::SeqCst) {
                break;
            }
            network = tokio::select! {
                _ = self.wake.notified() => true,
                _ = self.changed.notified() => false,
                _ = tokio::time::sleep(delay.unwrap_or(self.retry)) => false,
            };
        }
    }
}

pub fn install(app: &crate::desktop::AppHandle) {
    let profiles = app
        .state::<Arc<crate::profile_service::ProfilesService>>()
        .clone();
    let list: List = Arc::new(move || {
        let profiles = profiles.clone();
        Box::pin(async move {
            let value = profiles.list()?;
            Ok(value
                .as_array()
                .into_iter()
                .flatten()
                .filter_map(Profile::from_meta)
                .collect())
        })
    });
    let handle = app.clone();
    let update: Update = Arc::new(move |id| {
        let app = handle.clone();
        Box::pin(async move {
            let profiles = app.state::<Arc<crate::profile_service::ProfilesService>>();
            let overrides = app.state::<Arc<crate::override_service::OverrideService>>();
            let models = app.state::<Arc<crate::enhancements::ModelStores>>();
            let kernel = app.state::<Arc<crate::kernel::KernelServices>>();
            let proxy = app.state::<Arc<crate::system_proxy::SystemProxyService>>();
            let mihomo = app.state::<Arc<crate::mihomo::MihomoServices>>();
            crate::ipc::refresh_subscription(
                &id, profiles, overrides, models, kernel, proxy, mihomo,
            )
            .await
            .map(|_| ())
        })
    });
    app.manage(ProfileAutoUpdater::new(list, update, INTERVAL, RETRY));
}

pub fn start(app: &crate::desktop::AppHandle) {
    if let Some(worker) = app.try_state::<Arc<ProfileAutoUpdater>>() {
        worker.start();
    }
}
pub fn retry_failed(app: &crate::desktop::AppHandle) {
    if let Some(worker) = app.try_state::<Arc<ProfileAutoUpdater>>() {
        worker.retry_failed();
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::{atomic::AtomicUsize, Mutex};
    fn profiles(ids: &[(&str, bool)]) -> Vec<Profile> {
        ids.iter()
            .map(|(id, active)| Profile {
                id: id.to_string(),
                active: *active,
                hours: None,
                fetched_at: 1,
            })
            .collect()
    }
    #[tokio::test]
    async fn launch_pass_is_active_first_and_only_transport_failures_retry() {
        let calls = Arc::new(Mutex::new(Vec::new()));
        let observed = calls.clone();
        let worker = ProfileAutoUpdater::new(
            Arc::new(|| {
                Box::pin(async { Ok(profiles(&[("b", false), ("a", true), ("c", false)])) })
            }),
            Arc::new(move |id| {
                observed.lock().unwrap().push(id.clone());
                Box::pin(async move {
                    match id.as_str() {
                        "b" => Err(IpcError::code(
                            crate::error::code::UPSTREAM_UNREACHABLE,
                            "network",
                        )),
                        "c" => Err(IpcError::invalid_argument("HTTP 403")),
                        _ => Ok(()),
                    }
                })
            }),
            INTERVAL,
            RETRY,
        );
        worker.active.store(true, Ordering::SeqCst);
        worker.pass(true, false).await;
        assert_eq!(*calls.lock().unwrap(), vec!["a", "b", "c"]);
        assert!(worker.attempts.lock().unwrap()["b"].retry());
        worker.pass(false, true).await;
        assert_eq!(*calls.lock().unwrap(), vec!["a", "b", "c", "b"]);
    }
    #[tokio::test]
    async fn disabled_and_recent_profiles_skip_launch_and_network_recovery() {
        let now = epoch_millis_now();
        let rows = serde_json::json!([
            {"id":"off", "source":{"type":"url","serverUpdateHours":1},"refresh":{"hours":0}},
            {"id":"recent", "source":{"type":"url","serverUpdateHours":2,"fetchedAt":now}},
            {"id":"due", "source":{"type":"url","serverUpdateHours":24,"fetchedAt":now - 3_700_000},"refresh":{"hours":1}}
        ]);
        let list = rows.clone();
        let calls = Arc::new(Mutex::new(Vec::new()));
        let observed = calls.clone();
        let worker = ProfileAutoUpdater::new(
            Arc::new(move || {
                let profiles = list
                    .as_array()
                    .unwrap()
                    .iter()
                    .filter_map(Profile::from_meta)
                    .collect();
                Box::pin(async move { Ok(profiles) })
            }),
            Arc::new(move |id| {
                observed.lock().unwrap().push(id);
                Box::pin(async { Ok(()) })
            }),
            INTERVAL,
            RETRY,
        );
        worker.active.store(true, Ordering::SeqCst);
        worker.record(
            "off",
            Some(&IpcError::code(
                crate::error::code::UPSTREAM_UNREACHABLE,
                "secret",
            )),
        );
        worker.pass(true, false).await;
        worker.pass(false, true).await;
        assert_eq!(*calls.lock().unwrap(), vec!["due"]);
        let mut listed = Ok(rows);
        worker.on_command("profiles:list", &Value::Null, &mut listed);
        let listed = listed.unwrap();
        assert!(!listed.to_string().contains("secret"));
        assert!(listed[0]["nextUpdate"].is_null());
        assert_eq!(listed[1]["nextUpdate"], now + 7_200_000);
        assert!(listed[2]["nextUpdate"].as_u64().unwrap() >= now + 3_600_000);
    }

    #[tokio::test]
    async fn disabling_a_queued_subscription_during_download_cancels_its_launch() {
        let paused = Arc::new(AtomicBool::new(false));
        let is_paused = paused.clone();
        let calls = Arc::new(Mutex::new(Vec::new()));
        let observed = calls.clone();
        let downloading = Arc::new(Notify::new());
        let ready = downloading.clone();
        let finish = Arc::new(Notify::new());
        let proceed = finish.clone();
        let worker = ProfileAutoUpdater::new(
            Arc::new(move || {
                let mut rows = profiles(&[("a", true), ("b", false), ("c", false)]);
                if is_paused.load(Ordering::SeqCst) {
                    rows[1].hours = Some(0);
                }
                Box::pin(async move { Ok(rows) })
            }),
            Arc::new(move |id| {
                let ready = ready.clone();
                let proceed = proceed.clone();
                observed.lock().unwrap().push(id.clone());
                Box::pin(async move {
                    if id == "a" {
                        ready.notify_one();
                        proceed.notified().await;
                    }
                    Ok(())
                })
            }),
            INTERVAL,
            RETRY,
        );
        worker.active.store(true, Ordering::SeqCst);
        let running = worker.clone();
        let pass = tokio::spawn(async move { running.pass(true, false).await });
        tokio::time::timeout(Duration::from_secs(5), downloading.notified())
            .await
            .unwrap();
        paused.store(true, Ordering::SeqCst);
        worker.on_command(
            "profiles:set-refresh",
            &serde_json::json!(["b"]),
            &mut Ok(Value::Null),
        );
        finish.notify_one();
        assert_eq!(pass.await.unwrap(), Some(Duration::ZERO));
        worker.pass(true, false).await;
        assert_eq!(*calls.lock().unwrap(), vec!["a", "c"]);
    }

    #[tokio::test]
    async fn removed_profiles_are_not_retried_and_stop_ends_a_pass() {
        let list: List = Arc::new(|| {
            Box::pin(async {
                Ok(vec![Profile {
                    id: "current".into(),
                    active: true,
                    hours: None,
                    fetched_at: epoch_millis_now(),
                }])
            })
        });
        let count = Arc::new(AtomicUsize::new(0));
        let observed = count.clone();
        let worker = ProfileAutoUpdater::new(
            list,
            Arc::new(move |_| {
                observed.fetch_add(1, Ordering::SeqCst);
                Box::pin(async { Ok(()) })
            }),
            INTERVAL,
            RETRY,
        );
        worker.active.store(true, Ordering::SeqCst);
        worker.record(
            "deleted",
            Some(&IpcError::code(
                crate::error::code::UPSTREAM_UNREACHABLE,
                "network",
            )),
        );
        worker.pass(false, true).await;
        assert!(worker.attempts.lock().unwrap().is_empty());
        assert_eq!(count.load(Ordering::SeqCst), 0);
        worker.stop();
        worker.pass(true, false).await;
        assert_eq!(count.load(Ordering::SeqCst), 0);
    }
    async fn recv(rx: &mut tokio::sync::mpsc::UnboundedReceiver<String>) -> String {
        tokio::time::timeout(Duration::from_secs(5), rx.recv())
            .await
            .unwrap()
            .unwrap()
    }
    fn timed_worker(
        interval: Duration,
        retry: Duration,
        fail: bool,
    ) -> (
        Arc<ProfileAutoUpdater>,
        tokio::sync::mpsc::UnboundedReceiver<String>,
    ) {
        let (tx, rx) = tokio::sync::mpsc::unbounded_channel();
        let worker = ProfileAutoUpdater::new(
            Arc::new(|| Box::pin(async { Ok(profiles(&[("a", true)])) })),
            Arc::new(move |id| {
                tx.send(id).unwrap();
                Box::pin(async move {
                    if fail {
                        Err(IpcError::code(
                            crate::error::code::UPSTREAM_UNREACHABLE,
                            "network",
                        ))
                    } else {
                        Ok(())
                    }
                })
            }),
            interval,
            retry,
        );
        (worker, rx)
    }
    #[tokio::test]
    async fn timers_run_launch_periodic_and_bounded_transport_retry() {
        let (worker, mut rx) = timed_worker(Duration::from_millis(10), RETRY, false);
        worker.active.store(true, Ordering::SeqCst);
        let task = tokio::spawn(worker.clone().run());
        assert_eq!(recv(&mut rx).await, "a");
        assert_eq!(recv(&mut rx).await, "a");
        worker.stop();
        task.await.unwrap();
        let (worker, mut rx) = timed_worker(INTERVAL, Duration::from_millis(10), true);
        worker.active.store(true, Ordering::SeqCst);
        let task = tokio::spawn(worker.clone().run());
        assert_eq!(recv(&mut rx).await, "a");
        assert_eq!(recv(&mut rx).await, "a");
        worker.stop();
        task.await.unwrap();
    }
    #[tokio::test]
    async fn a_failed_launch_listing_retries_the_whole_pass_on_timer_or_wake() {
        for wake in [false, true] {
            let (tx, mut rx) = tokio::sync::mpsc::unbounded_channel();
            let listed = tx.clone();
            let attempts = AtomicUsize::new(0);
            let worker = ProfileAutoUpdater::new(
                Arc::new(move || {
                    let first = attempts.fetch_add(1, Ordering::SeqCst) == 0;
                    if first {
                        listed.send("list".to_string()).unwrap();
                    }
                    Box::pin(async move {
                        if first {
                            Err(IpcError::internal("profile directory busy"))
                        } else {
                            Ok(profiles(&[("other", false), ("active", true)]))
                        }
                    })
                }),
                Arc::new(move |id| {
                    tx.send(id).unwrap();
                    Box::pin(async { Ok(()) })
                }),
                INTERVAL,
                if wake {
                    RETRY
                } else {
                    Duration::from_millis(10)
                },
            );
            worker.active.store(true, Ordering::SeqCst);
            let task = tokio::spawn(worker.clone().run());
            assert_eq!(recv(&mut rx).await, "list");
            if wake {
                worker.retry_failed();
            }
            assert_eq!(recv(&mut rx).await, "active");
            assert_eq!(recv(&mut rx).await, "other");
            worker.stop();
            task.await.unwrap();
        }
    }

    #[tokio::test]
    async fn network_recovery_wakes_only_the_serial_worker() {
        let (worker, mut rx) = timed_worker(INTERVAL, RETRY, true);
        worker.active.store(true, Ordering::SeqCst);
        let task = tokio::spawn(worker.clone().run());
        assert_eq!(recv(&mut rx).await, "a");
        worker.retry_failed();
        worker.retry_failed(); // Notify coalesces events instead of overlapping passes.
        assert_eq!(recv(&mut rx).await, "a");
        worker.stop();
        task.await.unwrap();
    }
}
