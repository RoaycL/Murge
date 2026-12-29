//! Windows notification-area icon. The shell and popup menu live on a single
//! message thread. No lock is held while a popup runs its nested message loop.
use crate::error::IpcError;
use crate::tray::{MenuKind, TrayMenuItem};
use serde_json::{json, Value};
use std::sync::{Arc, Mutex};

#[derive(Default)]
struct Snapshot {
    items: Arc<Vec<TrayMenuItem>>,
    tooltip: String,
    accent: String,
    dark: bool,
    popup: Popup,
}

// The shell thread owns native menus. A WinUI read acknowledges a right click,
// while an explicit rendering failure can still claim its original anchor.
#[derive(Default)]
struct Popup {
    ready: bool,
    anchor: Option<(i32, i32)>,
    waiting: bool,
}

impl Popup {
    #[cfg(any(windows, test))]
    fn begin(&mut self, point: (i32, i32)) -> bool {
        if !self.ready {
            return false;
        }
        self.anchor = Some(point);
        self.waiting = true;
        true
    }

    fn acknowledge(&mut self) -> bool {
        self.waiting = false;
        self.anchor.is_some()
    }

    fn fallback(&mut self, timeout: bool) -> Option<(i32, i32)> {
        if timeout && !self.waiting {
            return None;
        }
        self.waiting = false;
        self.anchor.take()
    }
}

fn item_json(item: &TrayMenuItem) -> Value {
    let kind = match item.kind {
        MenuKind::Separator => "separator",
        MenuKind::Checkbox => "checkbox",
        MenuKind::Radio => "radio",
        MenuKind::Normal if !item.children.is_empty() => "submenu",
        MenuKind::Normal => "normal",
    };
    let mut row = json!({
        "id": item.id, "label": item.label, "enabled": item.enabled,
        "checked": item.checked, "kind": kind,
        "children": item.children.iter().map(item_json).collect::<Vec<_>>(),
    });
    if let Some(icon) = &item.icon {
        row["icon"] = Value::String(icon.clone());
    }
    row
}

fn enabled_leaf(items: &[TrayMenuItem], id: &str) -> bool {
    items.iter().any(|item| {
        item.enabled
            && item.kind != MenuKind::Separator
            && if item.children.is_empty() {
                item.id == id && !id.is_empty()
            } else {
                enabled_leaf(&item.children, id)
            }
    })
}

#[derive(Default)]
pub(crate) struct NativeTrayView(Mutex<Snapshot>);

impl NativeTrayView {
    fn state(&self) -> std::sync::MutexGuard<'_, Snapshot> {
        self.0.lock().unwrap_or_else(|error| error.into_inner())
    }

    pub(crate) fn set_menu(&self, tooltip: String, items: Vec<TrayMenuItem>) {
        let mut state = self.state();
        state.items = Arc::new(items);
        if state.tooltip != tooltip {
            state.tooltip = tooltip;
            update();
        }
    }

    pub(crate) fn ready(&self) {
        self.state().popup.ready = true;
    }

    pub(crate) fn model(&self) -> Value {
        let (items, tooltip, accent, dark, open) = {
            let mut state = self.state();
            (
                state.items.clone(),
                state.tooltip.clone(),
                state.accent.clone(),
                state.dark,
                state.popup.acknowledge(),
            )
        };
        // Serialize outside the lock. A large subscription must not block the shell thread.
        let (title, status) = tooltip.rsplit_once(" · ").unwrap_or((&tooltip, ""));
        json!({
            "title": title, "status": status,
            "accent": if accent.is_empty() { "idle" } else { &accent },
            "theme": if dark { "dark" } else { "light" },
            "items": items.iter().map(item_json).collect::<Vec<_>>(),
            "open": open,
        })
    }

    pub(crate) fn can_activate(&self, id: &str) -> bool {
        let items = self.state().items.clone();
        enabled_leaf(&items, id)
    }

    pub(crate) fn fallback(&self) -> Result<(), IpcError> {
        let point = self.state().popup.fallback(false);
        #[cfg(windows)]
        if let Some((x, y)) = point {
            platform::post_native(x, y)?;
        }
        #[cfg(not(windows))]
        let _ = point;
        Ok(())
    }

    pub(crate) fn set_runtime_appearance(&self, accent: &str, dark: bool) {
        let mut state = self.state();
        if state.accent != accent || state.dark != dark {
            accent.clone_into(&mut state.accent);
            state.dark = dark;
            update();
        }
    }
}

#[cfg(not(windows))]
impl NativeTrayView {
    pub(crate) fn start(
        self: Arc<Self>,
        _hover: impl Fn(),
        _activate: impl Fn(),
        _dispatch: impl Fn(String),
    ) -> Result<(), String> {
        Err("notification area unavailable on this platform".into())
    }
}

#[cfg(not(windows))]
fn update() {}
#[cfg(not(windows))]
pub(crate) fn shutdown() {}
#[cfg(not(windows))]
pub(crate) fn dark_theme() -> bool {
    false
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn unacknowledged_click_falls_back_once_and_late_model_does_not_reopen() {
        let view = NativeTrayView::default();
        let point = (-1360, -220);
        assert!(!view.state().popup.begin(point));
        assert_eq!(view.model()["open"], false);
        view.ready();
        assert!(view.state().popup.begin(point));
        assert_eq!(view.state().popup.fallback(true), Some(point));
        assert_eq!(view.model()["open"], false);
        assert_eq!(view.state().popup.fallback(false), None);
    }

    #[test]
    fn polling_cancels_watchdog_but_render_failure_keeps_the_latest_screen_position() {
        let view = NativeTrayView::default();
        view.ready();
        assert!(view.state().popup.begin((16, 24)));
        assert_eq!(view.model()["open"], true);
        assert_eq!(view.state().popup.fallback(true), None);
        assert!(view.state().popup.begin((-50, 300)));
        assert_eq!(view.model()["open"], true);
        assert_eq!(view.model()["open"], true);
        assert_eq!(view.state().popup.fallback(false), Some((-50, 300)));
        assert_eq!(view.state().popup.fallback(true), None);
        assert_eq!(view.model()["open"], false);
    }
}

#[cfg(windows)]
use platform::update;
#[cfg(windows)]
pub(crate) use platform::{dark_theme, shutdown};

#[cfg(windows)]
mod platform {
    use super::*;
    use std::sync::atomic::{AtomicIsize, Ordering};
    use std::sync::{mpsc, OnceLock};
    use std::time::Duration;
    use windows::core::{w, HSTRING, PCWSTR};
    use windows::Win32::Foundation::{HWND, LPARAM, LRESULT, POINT, WPARAM};
    use windows::Win32::System::LibraryLoader::GetModuleHandleW;
    use windows::Win32::System::Registry::{RegGetValueW, HKEY_CURRENT_USER, RRF_RT_REG_DWORD};
    use windows::Win32::UI::Shell::{
        Shell_NotifyIconW, NIF_ICON, NIF_MESSAGE, NIF_SHOWTIP, NIF_TIP, NIM_ADD, NIM_DELETE,
        NIM_MODIFY, NIM_SETVERSION, NIN_POPUPOPEN, NIN_SELECT, NOTIFYICONDATAW,
        NOTIFYICON_VERSION_4,
    };
    use windows::Win32::UI::WindowsAndMessaging::*;

    const PAINT: u32 = WM_APP + 1;
    const ICON_EVENT: u32 = WM_APP + 2;
    const STOP: u32 = WM_APP + 3;
    const NATIVE_MENU: u32 = WM_APP + 4;
    const ICON_RETRY: usize = 1;
    const POPUP_TIMEOUT: usize = 2;
    const KEY_SELECT: u32 = NIN_SELECT + 1;
    static WINDOW: AtomicIsize = AtomicIsize::new(0);
    static TRAY: OnceLock<Tray> = OnceLock::new();

    struct Tray {
        view: Arc<NativeTrayView>,
        taskbar_created: u32,
        hover: Box<dyn Fn() + Send + Sync>,
        activate: Box<dyn Fn() + Send + Sync>,
        dispatch: Box<dyn Fn(String) + Send + Sync>,
    }

    pub(crate) fn dark_theme() -> bool {
        let mut light = 1u32;
        let mut size = size_of::<u32>() as u32;
        let result = unsafe {
            RegGetValueW(
                HKEY_CURRENT_USER,
                w!(r"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"),
                w!("SystemUsesLightTheme"),
                RRF_RT_REG_DWORD,
                None,
                Some((&raw mut light).cast()),
                Some(&mut size),
            )
        };
        result.is_ok() && light == 0
    }

    fn icon(dark: bool, accent: &str) -> &'static [u8] {
        match (dark, accent) {
            (true, "proxy") => include_bytes!("../../resources/tray/tray-dark-proxy.png"),
            (true, "tun") => include_bytes!("../../resources/tray/tray-dark-tun.png"),
            (true, _) => include_bytes!("../../resources/tray/tray-dark-idle.png"),
            (false, "proxy") => include_bytes!("../../resources/tray/tray-light-proxy.png"),
            (false, "tun") => include_bytes!("../../resources/tray/tray-light-tun.png"),
            (false, _) => include_bytes!("../../resources/tray/tray-light-idle.png"),
        }
    }

    pub(super) fn update() {
        let hwnd = WINDOW.load(Ordering::Acquire);
        if hwnd != 0 {
            unsafe {
                let _ = PostMessageW(HWND(hwnd as _), PAINT, WPARAM(0), LPARAM(0));
            }
        }
    }

    pub(super) fn post_native(x: i32, y: i32) -> Result<(), IpcError> {
        let hwnd = WINDOW.load(Ordering::Acquire);
        if hwnd == 0 {
            return Err(IpcError::internal("托盘窗口不可用"));
        }
        unsafe {
            PostMessageW(
                HWND(hwnd as _),
                NATIVE_MENU,
                WPARAM(x as usize),
                LPARAM(y as isize),
            )
            .map_err(|error| IpcError::internal(error.to_string()))
        }
    }

    pub(crate) fn shutdown() {
        let hwnd = WINDOW.swap(0, Ordering::AcqRel);
        if hwnd != 0 {
            unsafe {
                let _ = SendMessageTimeoutW(
                    HWND(hwnd as _),
                    STOP,
                    WPARAM(0),
                    LPARAM(0),
                    SMTO_ABORTIFHUNG,
                    750,
                    None,
                );
            }
        }
    }

    impl NativeTrayView {
        pub(crate) fn start(
            self: Arc<Self>,
            hover: impl Fn() + Send + Sync + 'static,
            activate: impl Fn() + Send + Sync + 'static,
            dispatch: impl Fn(String) + Send + Sync + 'static,
        ) -> Result<(), String> {
            self.state().dark = dark_theme();
            let tray = Tray {
                view: self,
                taskbar_created: unsafe { RegisterWindowMessageW(w!("TaskbarCreated")) },
                hover: Box::new(hover),
                activate: Box::new(activate),
                dispatch: Box::new(dispatch),
            };
            TRAY.set(tray).map_err(|_| "tray already running")?;
            let (tx, rx) = mpsc::sync_channel(0);
            std::thread::Builder::new()
                .name("desktop-tray".into())
                .spawn(move || unsafe {
                    let hwnd = match create_window() {
                        Ok(hwnd) => hwnd,
                        Err(error) => {
                            let _ = tx.send(Err(error.to_string()));
                            return;
                        }
                    };
                    if !TRAY.get().is_some_and(|tray| tray.paint(hwnd, true)) {
                        let _ = DestroyWindow(hwnd);
                        let _ = tx.send(Err("Shell_NotifyIconW(NIM_ADD) failed".into()));
                        return;
                    }
                    WINDOW.store(hwnd.0 as isize, Ordering::Release);
                    if tx.send(Ok(())).is_err() {
                        let _ = DestroyWindow(hwnd);
                        return;
                    }
                    let mut message = MSG::default();
                    while GetMessageW(&mut message, None, 0, 0).0 > 0 {
                        let _ = TranslateMessage(&message);
                        DispatchMessageW(&message);
                    }
                })
                .map_err(|error| error.to_string())?;
            rx.recv_timeout(Duration::from_secs(4))
                .map_err(|error| format!("tray startup: {error}"))?
        }
    }

    unsafe fn create_window() -> windows::core::Result<HWND> {
        let module = GetModuleHandleW(None)?;
        let class = WNDCLASSW {
            lpfnWndProc: Some(window_proc),
            hInstance: module.into(),
            lpszClassName: w!("DesktopTrayWindow"),
            ..Default::default()
        };
        if RegisterClassW(&class) == 0 {
            return Err(windows::core::Error::from_win32());
        }
        // A top-level window receives TaskbarCreated after Explorer restarts.
        CreateWindowExW(
            WINDOW_EX_STYLE(0),
            class.lpszClassName,
            w!(""),
            WS_OVERLAPPED,
            0,
            0,
            0,
            0,
            None,
            None,
            module,
            None,
        )
    }

    fn identity(hwnd: HWND) -> NOTIFYICONDATAW {
        NOTIFYICONDATAW {
            cbSize: size_of::<NOTIFYICONDATAW>() as u32,
            hWnd: hwnd,
            uID: 1,
            ..Default::default()
        }
    }

    impl Tray {
        unsafe fn paint(&self, hwnd: HWND, add: bool) -> bool {
            let mut data = identity(hwnd);
            data.uCallbackMessage = ICON_EVENT;
            data.uFlags = NIF_MESSAGE | NIF_TIP | NIF_SHOWTIP | NIF_ICON;
            let png = {
                let state = self.view.state();
                for (dst, src) in data.szTip[..127]
                    .iter_mut()
                    .zip(state.tooltip.encode_utf16())
                {
                    *dst = src;
                }
                icon(state.dark, &state.accent)
            };
            let loaded = CreateIconFromResourceEx(png, true, 0x00030000, 0, 0, LR_DEFAULTCOLOR);
            data.hIcon = match &loaded {
                Ok(icon) => *icon,
                Err(error) => {
                    crate::diag!("[tray] icon decode failed: {error}");
                    let Ok(icon) = LoadIconW(None, IDI_APPLICATION) else {
                        return false;
                    };
                    icon
                }
            };
            let mut success = !add && Shell_NotifyIconW(NIM_MODIFY, &data).as_bool();
            if !success && Shell_NotifyIconW(NIM_ADD, &data).as_bool() {
                data.Anonymous.uVersion = NOTIFYICON_VERSION_4;
                let _ = Shell_NotifyIconW(NIM_SETVERSION, &data);
                success = true;
            }
            if let Ok(icon) = loaded {
                let _ = DestroyIcon(icon);
            }
            success
        }

        unsafe fn open(&self, hwnd: HWND, position: Option<POINT>) -> windows::core::Result<()> {
            let mut point = position.unwrap_or_default();
            if position.is_none() || (point.x == -1 && point.y == -1) {
                GetCursorPos(&mut point)?;
            }
            if self.view.state().popup.begin((point.x, point.y)) {
                if SetTimer(hwnd, POPUP_TIMEOUT, 2000, None) != 0 {
                    crate::winui::notify(&format!("tray-open:{},{}", point.x, point.y));
                    return Ok(());
                }
                self.view.state().popup.fallback(false);
            }
            self.popup(hwnd, point)
        }

        unsafe fn popup(&self, hwnd: HWND, point: POINT) -> windows::core::Result<()> {
            let items = self.view.state().items.clone();
            let mut ids = Vec::new();
            let menu = Menu::build(&items, &mut ids)?;
            let _ = SetForegroundWindow(hwnd);
            let command = TrackPopupMenu(
                menu.0,
                TPM_RETURNCMD | TPM_NONOTIFY | TPM_RIGHTBUTTON,
                point.x,
                point.y,
                0,
                hwnd,
                None,
            )
            .0 as usize;
            let _ = PostMessageW(hwnd, WM_NULL, WPARAM(0), LPARAM(0));
            if let Some(id) = command.checked_sub(1).and_then(|i| ids.get(i)) {
                (self.dispatch)((*id).to_owned());
            }
            Ok(())
        }
    }

    unsafe extern "system" fn window_proc(
        hwnd: HWND,
        message: u32,
        wp: WPARAM,
        lp: LPARAM,
    ) -> LRESULT {
        let Some(tray) = TRAY.get() else {
            return DefWindowProcW(hwnd, message, wp, lp);
        };
        match message {
            WM_TIMER if wp.0 == POPUP_TIMEOUT => {
                let _ = KillTimer(hwnd, POPUP_TIMEOUT);
                let point = tray.view.state().popup.fallback(true);
                if let Some((x, y)) = point {
                    if let Err(error) = tray.popup(hwnd, POINT { x, y }) {
                        crate::diag!("[tray] timed-out fallback failed: {error}");
                    }
                }
            }
            NATIVE_MENU => {
                let point = POINT {
                    x: wp.0 as i32,
                    y: lp.0 as i32,
                };
                if let Err(error) = tray.popup(hwnd, point) {
                    crate::diag!("[tray] native fallback failed: {error}");
                }
            }
            PAINT | WM_TIMER => {
                if tray.paint(hwnd, false) {
                    let _ = KillTimer(hwnd, ICON_RETRY);
                    crate::lifecycle::set_tray_ready(true);
                } else if message != WM_TIMER {
                    crate::diag!("[tray] lost notification-area icon, retrying");
                    crate::lifecycle::set_tray_ready(false);
                    SetTimer(hwnd, ICON_RETRY, 2000, None);
                }
            }
            msg if msg != 0 && msg == tray.taskbar_created => {
                let _ = PostMessageW(hwnd, PAINT, WPARAM(0), LPARAM(0));
            }
            ICON_EVENT => {
                // Version 4 puts the icon id in the high word and reports
                // keyboard activation and the context menu location.
                let legacy = lp.0 >> 16 == 0;
                match (legacy, lp.0 as u16 as u32) {
                    (_, NIN_SELECT | KEY_SELECT) | (true, WM_LBUTTONUP) => (tray.activate)(),
                    (_, WM_MOUSEMOVE | NIN_POPUPOPEN) => (tray.hover)(),
                    (false, WM_CONTEXTMENU) | (true, WM_RBUTTONUP) => {
                        (tray.hover)();
                        let point = (!legacy).then_some(POINT {
                            x: wp.0 as i16 as i32,
                            y: (wp.0 >> 16) as i16 as i32,
                        });
                        if let Err(error) = tray.open(hwnd, point) {
                            crate::diag!("[tray] open menu failed: {error}");
                        }
                    }
                    _ => {}
                }
            }
            STOP => {
                let _ = DestroyWindow(hwnd);
            }
            WM_DESTROY => {
                WINDOW.store(0, Ordering::Release);
                crate::lifecycle::set_tray_ready(false);
                let _ = Shell_NotifyIconW(NIM_DELETE, &identity(hwnd));
                PostQuitMessage(0);
            }
            _ => return DefWindowProcW(hwnd, message, wp, lp),
        }
        LRESULT(0)
    }

    struct Menu(HMENU);

    impl Drop for Menu {
        fn drop(&mut self) {
            unsafe {
                let _ = DestroyMenu(self.0);
            }
        }
    }

    impl Menu {
        // Member IDs contain a NUL between group and member. Only display
        // labels go through UTF-16; command numbers index this exact snapshot.
        unsafe fn build<'a>(
            items: &'a [TrayMenuItem],
            ids: &mut Vec<&'a str>,
        ) -> windows::core::Result<Self> {
            let menu = Self(CreatePopupMenu()?);
            for item in items {
                if item.kind == MenuKind::Separator {
                    AppendMenuW(menu.0, MF_SEPARATOR, 0, PCWSTR::null())?;
                    continue;
                }
                let label = HSTRING::from(
                    item.label
                        .replace('&', "&&")
                        .replace(['\0', '\t', '\n', '\r'], " "),
                );
                let mut flags = MF_STRING;
                if !item.enabled {
                    flags |= MF_GRAYED;
                }
                if item.checked {
                    flags |= MF_CHECKED;
                }
                if item.children.is_empty() {
                    ids.push(&item.id);
                    AppendMenuW(menu.0, flags, ids.len(), &label)?;
                } else {
                    let submenu = Self::build(&item.children, ids)?;
                    AppendMenuW(menu.0, flags | MF_POPUP, submenu.0 .0 as usize, &label)?;
                    std::mem::forget(submenu); // parent HMENU now owns it
                }
            }
            Ok(menu)
        }
    }
}
