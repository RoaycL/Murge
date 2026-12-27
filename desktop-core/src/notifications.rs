//! Native Windows notifications. Replaying an update snapshot must never
//! show a second toast for a version and phase the user has already seen.

use crate::desktop::AppHandle;
use std::collections::HashSet;
use std::sync::{Arc, Mutex};

use serde_json::Value;

/// One toast to show: the dedupe key plus the Electron copy, byte for byte.
#[derive(Debug, PartialEq, Eq)]
pub struct UpdateToast {
    pub key: String,
    pub title: String,
    pub body: String,
}

/// The toast an update-state snapshot calls for, if any.
pub fn toast_for_state(state: &Value) -> Option<UpdateToast> {
    let phase = state["phase"].as_str()?;
    let version = state["availableVersion"]
        .as_str()
        .filter(|version| !version.is_empty())?;
    let (title, body) = match phase {
        "available" => (
            crate::i18n::tf("notify.updateAvailableTitle", &[version]),
            crate::i18n::t("notify.updateAvailableBody").to_string(),
        ),
        "downloaded" => (
            crate::i18n::tf("notify.updateReadyTitle", &[version]),
            crate::i18n::t("notify.updateReadyBody").to_string(),
        ),
        _ => return None,
    };
    Some(UpdateToast {
        key: format!("{phase}:{version}"),
        title,
        body,
    })
}

/// Remembers which (phase, version) toasts were already shown.
#[derive(Default)]
pub struct UpdateNotifier {
    shown: Mutex<HashSet<String>>,
}

impl UpdateNotifier {
    /// The toast to show for this snapshot, or None when it is not a
    /// notifying phase or was already shown.
    pub fn take(&self, state: &Value) -> Option<UpdateToast> {
        let toast = toast_for_state(state)?;
        let mut shown = self.shown.lock().expect("notifier mutex poisoned");
        shown.insert(toast.key.clone()).then_some(toast)
    }
}

/// Script notifications may open a web page on an explicit click.
pub fn show_script_toast(_app: &AppHandle, title: String, body: String, url: Option<String>) {
    post(title, body, move || {
        if let Some(url) = url.as_deref() {
            open_web_link(url);
        }
    });
}

#[cfg(windows)]
fn open_web_link(url: &str) {
    use windows::core::{w, HSTRING};
    use windows::Win32::UI::{Shell::ShellExecuteW, WindowsAndMessaging::SW_SHOWNORMAL};
    let Ok(url) = url::Url::parse(url) else {
        return;
    };
    if !matches!(url.scheme(), "http" | "https") || url.host_str().is_none() {
        return;
    }
    let result = unsafe {
        ShellExecuteW(
            None,
            w!("open"),
            &HSTRING::from(url.as_str()),
            None,
            None,
            SW_SHOWNORMAL,
        )
    };
    if result.0 as isize <= 32 {
        crate::diag!(
            "[notifications] open web link failed: {}",
            result.0 as isize
        );
    }
}

#[cfg(not(windows))]
fn open_web_link(_url: &str) {}

pub fn show_navigate_toast(_app: &AppHandle, title: String, body: String, route: &'static str) {
    post(title, body, move || {
        if !crate::lifecycle::is_quitting() {
            // Receive(route) also restores the window. Sending a separate
            // reveal would start refreshing the old page just before navigation.
            crate::winui::notify(route);
        }
    });
}

#[cfg(windows)]
fn post(title: String, body: String, activate: impl Fn() + Send + 'static) {
    use windows::Win32::System::WinRT::{RoInitialize, RoUninitialize, RO_INIT_MULTITHREADED};
    crate::desktop::spawn_blocking(move || {
        let Ok(brand) = crate::brand::load_brand() else {
            crate::diag!("[notifications] missing application ID");
            return;
        };
        if let Err(error) = unsafe { RoInitialize(RO_INIT_MULTITHREADED) } {
            crate::diag!("[notifications] initialize WinRT failed: {error}");
            return;
        }
        if let Err(error) = show(&brand.app_id, &title, &body, activate) {
            crate::diag!("[notifications] show toast failed: {error}");
        }
        unsafe { RoUninitialize() };
    });
}

#[cfg(not(windows))]
fn post(title: String, body: String, _activate: impl Fn() + Send + 'static) {
    crate::diag!("[notifications] {title}: {body}");
}

#[cfg(windows)]
fn show(
    id: &str,
    title: &str,
    body: &str,
    activate: impl Fn() + Send + 'static,
) -> windows::core::Result<()> {
    use windows::core::{IInspectable, HSTRING};
    use windows::Data::Xml::Dom::XmlDocument;
    use windows::Foundation::TypedEventHandler;
    use windows::UI::Notifications::{
        ToastFailedEventArgs, ToastNotification, ToastNotificationManager,
    };

    // Dynamic strings are text nodes, never part of the toast markup.
    let xml = XmlDocument::new()?;
    xml.LoadXml(&HSTRING::from(r#"<toast><visual><binding template="ToastGeneric"><text/><text/></binding></visual></toast>"#))?;
    let fields = xml.GetElementsByTagName(&HSTRING::from("text"))?;
    fields.Item(0)?.SetInnerText(&HSTRING::from(title))?;
    fields.Item(1)?.SetInnerText(&HSTRING::from(body))?;
    let toast = ToastNotification::CreateToastNotification(&xml)?;
    toast.Activated(&TypedEventHandler::<ToastNotification, IInspectable>::new(
        move |_, _| {
            activate();
            Ok(())
        },
    ))?;
    toast.Failed(
        &TypedEventHandler::<ToastNotification, ToastFailedEventArgs>::new(|_, args| {
            if let Some(args) = args {
                crate::diag!(
                    "[notifications] toast delivery failed: {:?}",
                    args.ErrorCode()?
                );
            }
            Ok(())
        }),
    )?;
    ToastNotificationManager::CreateToastNotifierWithId(&HSTRING::from(id))?.Show(&toast)
}

/// Subscribe the notifier to the update service (call once at startup).
pub fn start(app: &AppHandle) {
    let Some(service) = app.try_state::<Arc<crate::updates::UpdateService>>() else {
        return;
    };
    let notifier = Arc::new(UpdateNotifier::default());
    let app = app.clone();
    service.subscribe(Arc::new(move |state| {
        if let Some(toast) = notifier.take(state) {
            show_navigate_toast(&app, toast.title, toast.body, "/about");
        }
    }));
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn electron_copy_for_available_and_downloaded() {
        let found =
            toast_for_state(&json!({ "phase": "available", "availableVersion": "1.2.3" })).unwrap();
        assert_eq!(found.title, "发现新版本 v1.2.3");
        assert_eq!(found.body, "正在后台下载，退出应用时自动安装。");
        let ready = toast_for_state(&json!({ "phase": "downloaded", "availableVersion": "1.2.3" }))
            .unwrap();
        assert_eq!(ready.title, "新版本 v1.2.3 已就绪");
        assert_eq!(
            ready.body,
            "退出应用时自动安装，或点击“重启并安装”立即更新。"
        );
    }

    #[test]
    fn other_phases_and_missing_versions_stay_silent() {
        for phase in ["idle", "checking", "downloading", "not-available", "error"] {
            assert!(
                toast_for_state(&json!({ "phase": phase, "availableVersion": "1.2.3" })).is_none()
            );
        }
        assert!(
            toast_for_state(&json!({ "phase": "available", "availableVersion": null })).is_none()
        );
        assert!(
            toast_for_state(&json!({ "phase": "downloaded", "availableVersion": "" })).is_none()
        );
    }

    #[test]
    fn each_phase_and_version_toasts_once() {
        let notifier = UpdateNotifier::default();
        let available = json!({ "phase": "available", "availableVersion": "1.2.3" });
        let downloading = json!({ "phase": "downloading", "availableVersion": "1.2.3" });
        let downloaded = json!({ "phase": "downloaded", "availableVersion": "1.2.3" });
        assert!(notifier.take(&available).is_some());
        assert!(notifier.take(&available).is_none());
        assert!(notifier.take(&downloading).is_none());
        assert!(notifier.take(&downloaded).is_some());
        // A re-check restoring the ready download does not toast again.
        assert!(notifier
            .take(&json!({ "phase": "checking", "availableVersion": "1.2.3" }))
            .is_none());
        assert!(notifier.take(&downloaded).is_none());
        // A newer release toasts afresh.
        assert!(notifier
            .take(&json!({ "phase": "available", "availableVersion": "1.2.4" }))
            .is_some());
    }
}
