use crate::{capture, pixels, Error, Output, Result};
use std::{
    ffi::OsString,
    os::windows::ffi::OsStringExt,
    path::Path,
    ptr::{null, null_mut},
    sync::OnceLock,
};
use windows_sys::{
    core::w,
    Win32::{
        Foundation::{GlobalFree, HGLOBAL, HWND},
        System::{
            DataExchange::*,
            Memory::*,
            Ole::{CF_BITMAP, CF_DIB, CF_DIBV5, CF_HDROP, CF_UNICODETEXT},
        },
        UI::{Shell::DragQueryFileW, WindowsAndMessaging::*},
    },
};

struct Clipboard;
impl Clipboard {
    fn open(hwnd: HWND) -> Result<Self> {
        if unsafe { OpenClipboard(hwnd) } == 0 {
            Err(Error::Busy)
        } else {
            Ok(Self)
        }
    }
}
impl Drop for Clipboard {
    fn drop(&mut self) {
        unsafe {
            CloseClipboard();
        }
    }
}

struct Locked(HGLOBAL);
impl Drop for Locked {
    fn drop(&mut self) {
        unsafe {
            GlobalUnlock(self.0);
        }
    }
}
struct Owner(HWND);
impl Drop for Owner {
    fn drop(&mut self) {
        unsafe {
            DestroyWindow(self.0);
        }
    }
}
struct Allocation(HGLOBAL);
impl Drop for Allocation {
    fn drop(&mut self) {
        unsafe {
            GlobalFree(self.0);
        }
    }
}

pub fn sequence() -> u32 {
    unsafe { GetClipboardSequenceNumber() }
}

#[derive(Clone, Copy)]
enum Format {
    Encoded,
    Dib,
    Bitmap,
    File,
}

fn formats() -> &'static [(u32, Format)] {
    static IDS: OnceLock<[(u32, Format); 9]> = OnceLock::new();
    IDS.get_or_init(|| unsafe {
        [
            (RegisterClipboardFormatW(w!("PNG")), Format::Encoded),
            (RegisterClipboardFormatW(w!("image/png")), Format::Encoded),
            (CF_DIBV5 as u32, Format::Dib),
            (CF_DIB as u32, Format::Dib),
            (CF_BITMAP as u32, Format::Bitmap),
            (RegisterClipboardFormatW(w!("JFIF")), Format::Encoded),
            (RegisterClipboardFormatW(w!("JPEG")), Format::Encoded),
            (RegisterClipboardFormatW(w!("image/jpeg")), Format::Encoded),
            (CF_HDROP as u32, Format::File),
        ]
    })
}

pub fn available() -> bool {
    formats()
        .iter()
        .any(|&(id, _)| id != 0 && unsafe { IsClipboardFormatAvailable(id) } != 0)
}

fn file_drop(handle: HGLOBAL) -> Result<Vec<u16>> {
    unsafe {
        let count = DragQueryFileW(handle, u32::MAX, null_mut(), 0);
        for index in 0..count.min(128) {
            let len = DragQueryFileW(handle, index, null_mut(), 0);
            if len == 0 || len > 32767 {
                continue;
            }
            let mut path = vec![0; len as usize + 1];
            if DragQueryFileW(handle, index, path.as_mut_ptr(), len + 1) != len {
                continue;
            }
            path.pop();
            let name = OsString::from_wide(&path);
            let ext = Path::new(&name)
                .extension()
                .and_then(|s| s.to_str())
                .unwrap_or_default();
            if matches!(
                ext.to_ascii_lowercase().as_str(),
                "png" | "jpeg" | "jpg" | "bmp" | "webp" | "tiff" | "tif"
            ) {
                return Ok(path);
            }
        }
    }
    Err(Error::NoImage)
}

fn read_one(id: u32, kind: Format, out: &mut Output, expected: &mut u32) -> Result {
    let open = Clipboard::open(null_mut())?;
    if *expected != 0 && *expected != sequence() {
        return Err(Error::Changed);
    }
    unsafe {
        let handle = GetClipboardData(id);
        // Delayed rendering can advance the sequence even while we hold the clipboard.
        *expected = sequence();
        if handle.is_null() {
            return Err(Error::Invalid);
        }
        match kind {
            Format::Bitmap => return capture::bitmap(handle, out),
            Format::File => {
                let path = file_drop(handle)?;
                drop(open);
                return pixels::file(&path, out);
            }
            _ => (),
        }
        let len = GlobalSize(handle);
        if len == 0 {
            return Err(Error::Invalid);
        }
        if len > 320_000_256 {
            return Err(Error::TooLarge);
        }
        let ptr = GlobalLock(handle);
        if ptr.is_null() {
            return Err(Error::Invalid);
        }
        let lock = Locked(handle);
        let data = std::slice::from_raw_parts(ptr.cast::<u8>(), len);
        if matches!(kind, Format::Dib) {
            return pixels::dib(data, out);
        }
        // Release the clipboard before running a potentially slow codec.
        let encoded = data.to_vec();
        drop(lock);
        drop(open);
        pixels::encoded(&encoded, out)
    }
}

pub fn read(out: &mut Output, expected: &mut u32) -> Result {
    let mut failure = Error::NoImage;
    for &(id, kind) in formats() {
        if id == 0 || unsafe { IsClipboardFormatAvailable(id) } == 0 {
            continue;
        }
        match read_one(id, kind, out, expected) {
            Err(Error::Invalid) => failure = Error::Invalid,
            Err(Error::NoImage) => continue,
            other => return other,
        }
    }
    Err(failure)
}

pub fn write(text: &[u16], expected: u32) -> Result {
    unsafe {
        // An HWND is required when taking ownership with EmptyClipboard. Immediate
        // CF_UNICODETEXT stays valid after the temporary message window closes.
        let owner = Owner(CreateWindowExW(
            0,
            w!("STATIC"),
            null(),
            0,
            0,
            0,
            0,
            0,
            HWND_MESSAGE,
            null_mut(),
            null_mut(),
            null(),
        ));
        if owner.0.is_null() {
            return Err(Error::System);
        }
        let memory = Allocation(GlobalAlloc(GMEM_MOVEABLE, (text.len() + 1) * 2));
        if memory.0.is_null() {
            return Err(Error::System);
        }
        let dest = GlobalLock(memory.0).cast::<u16>();
        if dest.is_null() {
            return Err(Error::System);
        }
        std::ptr::copy_nonoverlapping(text.as_ptr(), dest, text.len());
        *dest.add(text.len()) = 0;
        GlobalUnlock(memory.0);
        let _open = Clipboard::open(owner.0)?;
        // Check and replace under the same lock. Manual copying passes zero.
        if expected != 0 && expected != sequence() {
            return Err(Error::Changed);
        }
        if EmptyClipboard() == 0 || SetClipboardData(CF_UNICODETEXT as u32, memory.0).is_null() {
            return Err(Error::System);
        }
        std::mem::forget(memory); // ownership transferred to the system
        Ok(())
    }
}
