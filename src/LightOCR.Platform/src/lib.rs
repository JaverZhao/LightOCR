//! Windows x64 C ABI. All buffers belong to the caller and are borrowed synchronously.
//! The allocator must supply width * height * 4 writable bytes until the export returns.
//! A failed decoder may request a replacement buffer for the next clipboard format.
mod capture;
mod clipboard;
mod overlay;
mod pixels;

use std::panic::{catch_unwind, AssertUnwindSafe};
use windows_sys::Win32::{
    Foundation::{HWND, POINT},
    Graphics::Gdi::{MonitorFromPoint, MONITOR_DEFAULTTONEAREST},
    UI::{
        HiDpi::{GetDpiForMonitor, MDT_EFFECTIVE_DPI},
        Input::KeyboardAndMouse::{RegisterHotKey, UnregisterHotKey, MOD_NOREPEAT},
    },
};

#[repr(i32)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Error {
    Busy = 1,
    NoImage,
    Invalid,
    TooLarge,
    Changed,
    System,
    Cancelled,
    OverlayUnavailable,
}

type Result<T = ()> = std::result::Result<T, Error>;
type Allocate = unsafe extern "C" fn(i32, i32) -> *mut u8;
struct Output(Allocate);

impl Output {
    fn buffer(&mut self, width: i32, height: i32) -> Result<&mut [u8]> {
        let len = pixels::size(width, height)?;
        // The managed caller keeps this GC handle pinned through the entire call.
        let p = unsafe { (self.0)(width, height) };
        if p.is_null() {
            return Err(Error::TooLarge);
        }
        Ok(unsafe { std::slice::from_raw_parts_mut(p, len) })
    }
}

fn status(f: impl FnOnce() -> Result) -> i32 {
    match catch_unwind(AssertUnwindSafe(f)) {
        Ok(Ok(())) => 0,
        Ok(Err(e)) => e as i32,
        Err(_) => Error::System as i32,
    }
}

#[no_mangle]
extern "C" fn platform_capture(x: i32, y: i32, w: i32, h: i32, alloc: Allocate) -> i32 {
    status(|| capture::desktop(x, y, w, h, &mut Output(alloc)))
}

#[no_mangle]
extern "C" fn platform_select(
    freeze: i32,
    cancel: windows_sys::Win32::Foundation::HANDLE,
    alloc: Allocate,
) -> i32 {
    status(|| overlay::select(freeze != 0, cancel, &mut Output(alloc)))
}

#[no_mangle]
extern "C" fn platform_bounds() -> capture::Rect {
    capture::Rect::virtual_screen()
}

#[no_mangle]
extern "C" fn platform_selection(
    bounds: capture::Rect,
    ax: i32,
    ay: i32,
    bx: i32,
    by: i32,
) -> capture::Rect {
    bounds.selection(ax, ay, bx, by)
}

#[no_mangle]
extern "C" fn platform_crop(
    src: *const u8,
    len: usize,
    w: i32,
    h: i32,
    stride: i32,
    rect: capture::Rect,
    alloc: Allocate,
) -> i32 {
    status(|| {
        if src.is_null() || len > i32::MAX as usize {
            return Err(Error::Invalid);
        }
        let source = unsafe { std::slice::from_raw_parts(src, len) };
        capture::crop(source, w, h, stride, rect, &mut Output(alloc))
    })
}

#[no_mangle]
extern "C" fn platform_file(path: *const u16, len: usize, alloc: Allocate) -> i32 {
    status(|| {
        if path.is_null() || len == 0 || len > 32767 {
            return Err(Error::Invalid);
        }
        let path = unsafe { std::slice::from_raw_parts(path, len) };
        pixels::file(path, &mut Output(alloc))
    })
}

// Source is a pinned, tightly packed BGRA/BGRX array. Output must be disjoint.
#[no_mangle]
extern "C" fn platform_preview(src: *const u8, len: usize, w: i32, h: i32, alloc: Allocate) -> i32 {
    status(|| {
        if src.is_null() || pixels::size(w, h)? != len {
            return Err(Error::Invalid);
        }
        let source = unsafe { std::slice::from_raw_parts(src, len) };
        let (width, height) = pixels::preview_size(w, h);
        let mut output = Output(alloc);
        let dest = output.buffer(width, height)?;
        pixels::shrink(source, w as usize, dest, width as usize);
        Ok(())
    })
}

#[no_mangle]
extern "C" fn platform_has_image() -> i32 {
    clipboard::available() as i32
}

#[no_mangle]
extern "C" fn platform_sequence() -> u32 {
    clipboard::sequence()
}

#[no_mangle]
extern "C" fn platform_paste(alloc: Allocate, sequence: &mut u32) -> i32 {
    status(|| clipboard::read(&mut Output(alloc), sequence))
}

#[no_mangle]
extern "C" fn platform_copy(text: *const u16, len: usize, expected: u32) -> i32 {
    status(|| {
        if text.is_null() || len == 0 || len > 16 * 1024 * 1024 {
            return Err(Error::Invalid);
        }
        clipboard::write(unsafe { std::slice::from_raw_parts(text, len) }, expected)
    })
}

#[no_mangle]
extern "C" fn platform_dpi(x: i32, y: i32) -> u32 {
    let (mut dx, mut dy) = (0, 0);
    unsafe {
        let monitor = MonitorFromPoint(POINT { x, y }, MONITOR_DEFAULTTONEAREST);
        if GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, &mut dx, &mut dy) == 0 && dx != 0 {
            dx
        } else {
            96
        }
    }
}

#[no_mangle]
extern "C" fn platform_hotkey(window: HWND, id: i32, modifiers: u32, key: u32) -> u32 {
    use windows_sys::Win32::Foundation::GetLastError;
    unsafe {
        let ok = if key == 0 {
            UnregisterHotKey(window, id)
        } else {
            RegisterHotKey(window, id, modifiers | MOD_NOREPEAT, key)
        };
        if ok != 0 {
            0
        } else {
            GetLastError().max(1)
        }
    }
}
