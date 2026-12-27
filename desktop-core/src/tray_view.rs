//! Windows notification-area icon. The shell and popup menu live on a single
//! message thread. No lock is held while a popup runs its nested message loop.
use crate::tray::{TrayMenuItem, TrayView};
use std::sync::{Arc, Mutex};

#[derive(Default)]
struct Snapshot {
    items: Arc<Vec<TrayMenuItem>>,
    tooltip: String,
    accent: String,
    dark: bool,
}

#[derive(Default)]
pub(crate) struct NativeTrayView(Mutex<Snapshot>);

impl NativeTrayView {
    fn state(&self) -> std::sync::MutexGuard<'_, Snapshot> {
        self.0.lock().unwrap_or_else(|error| error.into_inner())
    }
}

impl TrayView for NativeTrayView {
    fn set_menu(&self, items: Vec<TrayMenuItem>) {
        self.state().items = Arc::new(items);
    }

    fn set_tooltip(&self, text: &str) {
        let mut state = self.state();
        if state.tooltip != text {
            text.clone_into(&mut state.tooltip);
            update();
        }
    }

    fn set_runtime_appearance(&self, accent: &str, dark: bool) {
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

#[cfg(windows)]
use platform::update;
#[cfg(windows)]
pub(crate) use platform::{dark_theme, shutdown};

#[cfg(windows)]
mod platform {
    use super::*;
    use crate::tray::MenuKind;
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

        unsafe fn popup(&self, hwnd: HWND, position: Option<POINT>) -> windows::core::Result<()> {
            let items = self.view.state().items.clone();
            let mut ids = Vec::new();
            let menu = Menu::build(&items, &mut ids)?;
            let mut point = position.unwrap_or_default();
            if position.is_none() || (point.x == -1 && point.y == -1) {
                GetCursorPos(&mut point)?;
            }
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
            PAINT | WM_TIMER => {
                if tray.paint(hwnd, false) {
                    let _ = KillTimer(hwnd, 1);
                    crate::lifecycle::set_tray_ready(true);
                } else if message != WM_TIMER {
                    crate::diag!("[tray] lost notification-area icon, retrying");
                    crate::lifecycle::set_tray_ready(false);
                    SetTimer(hwnd, 1, 2000, None);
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
                        if let Err(error) = tray.popup(hwnd, point) {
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
