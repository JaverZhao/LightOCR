//! Runs on a dedicated caller thread. No global mouse/keyboard hooks. The desktop
//! DIB stays in Rust and only the selected rectangle crosses the managed boundary.
use crate::{
    capture::{self, Rect, Snapshot},
    Error, Output, Result,
};
use std::{
    cell::{Cell, OnceCell},
    panic::{catch_unwind, AssertUnwindSafe},
    ptr::{null, null_mut},
    sync::OnceLock,
};
use windows_sys::{
    core::{w, PCWSTR},
    Win32::{
        Foundation::*,
        Graphics::{Dwm::DwmFlush, Gdi::*},
        System::LibraryLoader::GetModuleHandleW,
        UI::{HiDpi::*, Input::KeyboardAndMouse::*, WindowsAndMessaging::*},
    },
};

const CLASS: PCWSTR = w!("LightOCR.Selection.2");
const KEY: u32 = 0x00ff00ff;
const MIN_EDGE: i32 = 6;

struct State {
    bounds: Rect,
    frozen: Option<Snapshot>,
    background: Cell<HWND>,
    anchor: Cell<Option<(i32, i32)>>,
    selection: Cell<Rect>,
    badge: OnceCell<Badge>,
    outcome: Cell<Option<Result<Rect>>>,
}

impl State {
    fn finish(&self, result: Result<Rect>) {
        if self.outcome.get().is_none() {
            self.outcome.set(Some(result));
        }
    }

    fn drag(&self, hwnd: HWND, x: i32, y: i32, release: bool) {
        let Some((ax, ay)) = self.anchor.get() else {
            return;
        };
        let bounds = Rect {
            x: 0,
            y: 0,
            ..self.bounds
        };
        let r = bounds.selection(ax, ay, x, y);
        let last = self.selection.replace(r);
        if release {
            self.anchor.set(None);
            self.finish(if r.w >= MIN_EDGE && r.h >= MIN_EDGE {
                Ok(r)
            } else {
                Err(Error::Cancelled)
            });
            unsafe {
                ReleaseCapture();
            }
        } else if last != r {
            // The label is anchored on the starting monitor, including when the
            // selection crosses a gap in a multi-monitor virtual desktop.
            if let Some(badge) = self.badge.get() {
                unsafe {
                    InvalidateRect(hwnd, &badge.rect, 0);
                }
            }
            for area in [last, r] {
                let dirty = RECT {
                    left: area.x - 3,
                    top: area.y - 3,
                    right: area.x + area.w + 3,
                    bottom: area.y + area.h + 3,
                };
                unsafe {
                    InvalidateRect(hwnd, &dirty, 0);
                }
            }
        }
    }

    fn paint(&self, hwnd: HWND) {
        unsafe {
            let mut ps = PAINTSTRUCT::default();
            let dc = BeginPaint(hwnd, &mut ps);
            if dc.is_null() {
                self.finish(Err(Error::OverlayUnavailable));
            } else if self.background.get() == hwnd {
                if !self.frozen.as_ref().is_some_and(|shot| shot.paint(dc)) {
                    self.finish(Err(Error::OverlayUnavailable));
                }
            } else {
                FillRect(dc, &ps.rcPaint, GetStockObject(BLACK_BRUSH));
                let r = self.selection.get();
                if r.w > 0 && r.h > 0 {
                    draw_selection(dc, r);
                    if let Some(badge) = self.badge.get() {
                        badge.draw(dc, r);
                    }
                }
            }
            EndPaint(hwnd, &ps);
        }
    }
}

fn draw_selection(dc: HDC, r: Rect) {
    unsafe {
        let mut inner = RECT {
            left: r.x,
            top: r.y,
            right: r.x + r.w,
            bottom: r.y + r.h,
        };
        let brush = GetStockObject(DC_BRUSH);
        SetDCBrushColor(dc, KEY);
        FillRect(dc, &inner, brush);
        SetDCBrushColor(dc, 0x00cbf680);
        for _ in 0..2 {
            InflateRect(&mut inner, 1, 1);
            FrameRect(dc, &inner, brush);
        }
    }
}

struct Badge {
    rect: RECT,
    font: HFONT,
}

impl Drop for Badge {
    fn drop(&mut self) {
        if !self.font.is_null() {
            unsafe {
                DeleteObject(self.font);
            }
        }
    }
}

impl Badge {
    fn new(x: i32, y: i32, bounds: Rect) -> Self {
        let point = POINT {
            x: x + bounds.x,
            y: y + bounds.y,
        };
        let dpi = crate::platform_dpi(point.x, point.y).clamp(96, 480) as i32;
        let scale = |n: i32| (n * dpi + 48) / 96;
        unsafe {
            let monitor = MonitorFromPoint(point, MONITOR_DEFAULTTONEAREST);
            let mut info = MONITORINFO {
                cbSize: std::mem::size_of::<MONITORINFO>() as u32,
                ..Default::default()
            };
            let (left, top, right, bottom) = if GetMonitorInfoW(monitor, &mut info) != 0 {
                let m = info.rcMonitor;
                (
                    m.left - bounds.x,
                    m.top - bounds.y,
                    m.right - bounds.x,
                    m.bottom - bounds.y,
                )
            } else {
                (0, 0, bounds.w, bounds.h)
            };
            let w = scale(120).min(right - left);
            let h = scale(26).min(bottom - top);
            let x = x.clamp(left, right - w);
            let gap = scale(6);
            let y = if y >= top + h + gap {
                y - h - gap
            } else {
                (y + gap).min(bottom - h)
            };
            let font = CreateFontW(
                -scale(14),
                0,
                0,
                0,
                FW_SEMIBOLD as i32,
                0,
                0,
                0,
                DEFAULT_CHARSET as u32,
                OUT_DEFAULT_PRECIS as u32,
                CLIP_DEFAULT_PRECIS as u32,
                ANTIALIASED_QUALITY as u32,
                DEFAULT_PITCH as u32,
                w!("Segoe UI"),
            );
            Self {
                rect: RECT {
                    left: x,
                    top: y,
                    right: x + w,
                    bottom: y + h,
                },
                font,
            }
        }
    }

    fn draw(&self, dc: HDC, r: Rect) {
        let label: Vec<_> = format!("{} × {}", r.w, r.h).encode_utf16().collect();
        unsafe {
            let mut rect = self.rect;
            let font = if self.font.is_null() {
                GetStockObject(DEFAULT_GUI_FONT)
            } else {
                self.font
            };
            let prev = SelectObject(dc, font);
            FillRect(dc, &rect, GetStockObject(WHITE_BRUSH));
            SetBkColor(dc, 0xffffff);
            SetTextColor(dc, 0);
            DrawTextW(
                dc,
                label.as_ptr(),
                label.len() as i32,
                &mut rect,
                DT_CENTER | DT_VCENTER | DT_SINGLELINE,
            );
            SelectObject(dc, prev);
        }
    }
}

unsafe extern "system" fn proc(hwnd: HWND, msg: u32, wp: WPARAM, lp: LPARAM) -> LRESULT {
    // The Window guard unlinks the shared state before destroying the HWND.
    // Win32 can reenter this callback, so all mutable fields use Cell.
    let ptr = GetWindowLongPtrW(hwnd, GWLP_USERDATA) as *const State;
    let Some(state) = ptr.as_ref() else {
        return DefWindowProcW(hwnd, msg, wp, lp);
    };
    let result = catch_unwind(AssertUnwindSafe(|| {
        let x = lp as i16 as i32;
        let y = (lp >> 16) as i16 as i32;
        match msg {
            WM_PAINT => state.paint(hwnd),
            WM_ERASEBKGND => return 1,
            WM_CLOSE | WM_CANCELMODE | WM_DISPLAYCHANGE | WM_RBUTTONDOWN | WM_KILLFOCUS
            | WM_DESTROY => state.finish(Err(Error::Cancelled)),
            WM_KEYDOWN if wp == VK_ESCAPE as usize => state.finish(Err(Error::Cancelled)),
            WM_LBUTTONDOWN => {
                SetCapture(hwnd);
                if GetCapture() == hwnd {
                    state.anchor.set(Some((x, y)));
                    state.badge.get_or_init(|| Badge::new(x, y, state.bounds));
                } else {
                    state.finish(Err(Error::Cancelled));
                }
            }
            WM_CAPTURECHANGED if state.anchor.get().is_some() => {
                state.finish(Err(Error::Cancelled))
            }
            WM_MOUSEMOVE => state.drag(hwnd, x, y, false),
            WM_LBUTTONUP => state.drag(hwnd, x, y, true),
            _ => return DefWindowProcW(hwnd, msg, wp, lp),
        }
        0
    }));
    result.unwrap_or_else(|_| {
        state.finish(Err(Error::System));
        0
    })
}

struct Window<'a> {
    hwnd: HWND,
    _state: &'a State,
}
impl Drop for Window<'_> {
    fn drop(&mut self) {
        unsafe {
            SetWindowLongPtrW(self.hwnd, GWLP_USERDATA, 0);
            DestroyWindow(self.hwnd);
        }
    }
}

impl<'a> Window<'a> {
    fn create(state: &'a State, background: bool) -> Result<Self> {
        static REGISTERED: OnceLock<bool> = OnceLock::new();
        unsafe {
            let module = GetModuleHandleW(null());
            if !*REGISTERED.get_or_init(|| {
                let class = WNDCLASSW {
                    lpfnWndProc: Some(proc),
                    hInstance: module,
                    lpszClassName: CLASS,
                    hCursor: LoadCursorW(null_mut(), IDC_CROSS),
                    ..Default::default()
                };
                RegisterClassW(&class) != 0
            }) {
                return Err(Error::OverlayUnavailable);
            }
            let b = state.bounds;
            let flags = WS_EX_TOOLWINDOW
                | WS_EX_TOPMOST
                | if background {
                    WS_EX_NOACTIVATE
                } else {
                    WS_EX_LAYERED
                };
            let title = if background {
                w!("LightOCR.Frozen")
            } else {
                w!("LightOCR.Select")
            };
            let hwnd = CreateWindowExW(
                flags,
                CLASS,
                title,
                WS_POPUP,
                b.x,
                b.y,
                b.w,
                b.h,
                null_mut(),
                null_mut(),
                module,
                null(),
            );
            if hwnd.is_null() {
                return Err(Error::OverlayUnavailable);
            }
            let window = Self {
                hwnd,
                _state: state,
            };
            SetLastError(0);
            if SetWindowLongPtrW(hwnd, GWLP_USERDATA, state as *const State as isize) == 0
                && GetLastError() != 0
            {
                return Err(Error::OverlayUnavailable);
            }
            if background {
                state.background.set(hwnd);
            } else if SetLayeredWindowAttributes(hwnd, KEY, 128, LWA_ALPHA | LWA_COLORKEY) == 0 {
                return Err(Error::OverlayUnavailable);
            }
            Ok(window)
        }
    }
}

fn interact(state: &State, cancel: HANDLE) -> Result<Rect> {
    let base = state
        .frozen
        .as_ref()
        .map(|_| Window::create(state, true))
        .transpose()?;
    let overlay = Window::create(state, false)?;
    unsafe {
        if let Some(bg) = base.as_ref() {
            ShowWindow(bg.hwnd, SW_SHOWNOACTIVATE);
            UpdateWindow(bg.hwnd);
        }
        run_loop(state, overlay.hwnd, cancel)
    }
}

unsafe fn run_loop(state: &State, hwnd: HWND, cancel: HANDLE) -> Result<Rect> {
    ShowWindow(hwnd, SW_SHOW);
    SetForegroundWindow(hwnd);
    SetFocus(hwnd);
    UpdateWindow(hwnd);
    loop {
        if let Some(done) = state.outcome.get() {
            return done;
        }
        let ready =
            MsgWaitForMultipleObjectsEx(1, &cancel, u32::MAX, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
        if ready == WAIT_OBJECT_0 {
            return Err(Error::Cancelled);
        }
        if ready != WAIT_OBJECT_0 + 1 {
            return Err(Error::System);
        }
        let mut msg = MSG::default();
        while state.outcome.get().is_none()
            && PeekMessageW(&mut msg, null_mut(), 0, 0, PM_REMOVE) != 0
        {
            if msg.message == WM_QUIT {
                return Err(Error::Cancelled);
            }
            DispatchMessageW(&msg);
        }
    }
}

pub fn select(freeze: bool, cancel: HANDLE, out: &mut Output) -> Result {
    if cancel.is_null() {
        return Err(Error::Invalid);
    }
    // This is a dedicated OS thread, never a pooled WPF or OCR thread.
    unsafe {
        SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    }
    let b = Rect::virtual_screen();
    if b.w <= 0 || b.h <= 0 || b.w > i16::MAX as i32 || b.h > i16::MAX as i32 {
        return Err(Error::OverlayUnavailable);
    }
    let state = State {
        bounds: b,
        frozen: if freeze {
            Some(Snapshot::grab(b)?)
        } else {
            None
        },
        background: Cell::default(),
        anchor: Cell::default(),
        selection: Cell::default(),
        badge: OnceCell::new(),
        outcome: Cell::default(),
    };
    let r = interact(&state, cancel)?;
    if let Some(snapshot) = state.frozen {
        snapshot.extract(r, out)
    } else {
        // Both HWNDs are gone before DWM composition and the live read.
        if unsafe { DwmFlush() } != 0 {
            std::thread::sleep(std::time::Duration::from_millis(17));
        }
        if Rect::virtual_screen() != b {
            return Err(Error::Cancelled);
        }
        capture::desktop(b.x + r.x, b.y + r.y, r.w, r.h, out)
    }
}
