//! Process lifetime shared by the WinUI window, native tray and background tasks.
//! Service slots are registered exactly once during the native startup handshake.
use std::future::Future;
use std::sync::{mpsc, Arc, Mutex, OnceLock};
use tokio::runtime::Runtime;
use tokio::task::JoinHandle;

fn runtime() -> &'static Runtime {
    static RUNTIME: OnceLock<Runtime> = OnceLock::new();
    RUNTIME.get_or_init(|| Runtime::new().expect("create desktop Tokio runtime"))
}

pub fn spawn<F: Future + Send + 'static>(future: F) -> JoinHandle<F::Output>
where
    F::Output: Send + 'static,
{
    runtime().spawn(future)
}

pub fn spawn_blocking<F, R>(task: F) -> JoinHandle<R>
where
    F: FnOnce() -> R + Send + 'static,
    R: Send + 'static,
{
    runtime().spawn_blocking(task)
}

pub fn block_on<F: Future>(future: F) -> F::Output {
    runtime().block_on(future)
}

pub enum Exit {
    Quit(i32),
    Restart,
}

#[derive(Clone)]
pub struct AppHandle(mpsc::Sender<Exit>);

impl AppHandle {
    pub fn new() -> (Self, mpsc::Receiver<Exit>) {
        let (tx, rx) = mpsc::channel();
        (Self(tx), rx)
    }
    pub fn exit(&self, code: i32) {
        let _ = self.0.send(Exit::Quit(code));
    }
    pub fn request_restart(&self) {
        let _ = self.0.send(Exit::Restart);
    }
    pub fn manage<T: Service>(&self, value: T) {
        assert!(
            T::slot().set(value).is_ok(),
            "duplicate desktop service {}",
            std::any::type_name::<T>()
        );
    }
    pub fn try_state<T: Service>(&self) -> Option<&'static T> {
        T::slot().get()
    }
    pub fn state<T: Service>(&self) -> &'static T {
        self.try_state().unwrap_or_else(|| {
            panic!(
                "uninitialized desktop service {}",
                std::any::type_name::<T>()
            )
        })
    }
}

// A fixed set of typed slots. No dynamic type map, unsafe access or locks
// across IPC calls. The process hosts exactly one desktop instance.
pub trait Service: Send + Sync + Sized + 'static {
    fn slot() -> &'static OnceLock<Self>;
}

macro_rules! services {
    ($($ty:ty),+ $(,)?) => {$(
        impl Service for $ty {
            fn slot() -> &'static OnceLock<Self> {
                static SLOT: OnceLock<$ty> = OnceLock::new();
                &SLOT
            }
        }
    )+};
}

services! {
    crate::paths::AppPaths,
    crate::events::MihomoStreams,
    Arc<crate::settings::SettingsStore>,
    Arc<crate::profile_service::ProfilesService>,
    Arc<crate::override_service::OverrideService>,
    Arc<crate::enhancements::ModelStores>,
    Arc<crate::usage::UsageHistoryService>,
    Arc<crate::kernel::KernelServices>,
    Arc<crate::mihomo::MihomoServices>,
    Arc<crate::icons::DesktopServices>,
    Arc<crate::network_metadata::NetworkMetadataService>,
    Arc<crate::startup::StartupService>,
    Arc<crate::tray::TrayController>,
    Arc<crate::substore::SubStoreService>,
    Arc<crate::system_proxy::SystemProxyService>,
    Arc<crate::tun::TunCoordinator>,
    Arc<crate::updates::UpdateService>,
    Arc<crate::file_log::FileLogService>,
    Arc<crate::profile_auto_update::ProfileAutoUpdater>,
    Arc<crate::network_detector::NetworkDetector>,
    Arc<crate::runtime_intent::RecoveryCoordinator>,
    Arc<Mutex<crate::winui::ConnectionHistory>>,
    Arc<Mutex<crate::winui::ActivityRates>>,
}
