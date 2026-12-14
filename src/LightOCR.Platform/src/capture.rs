use crate::{Error, Output, Result};
use std::ptr::null_mut;
use windows_sys::Win32::Graphics::Gdi::*;

struct Screen(HDC);
impl Screen {
    fn open() -> Result<Self> {
        let dc = unsafe { GetDC(null_mut()) };
        if dc.is_null() {
            Err(Error::System)
        } else {
            Ok(Self(dc))
        }
    }
}
impl Drop for Screen {
    fn drop(&mut self) {
        unsafe {
            ReleaseDC(null_mut(), self.0);
        }
    }
}

struct MemoryDc(HDC);
impl Drop for MemoryDc {
    fn drop(&mut self) {
        unsafe {
            DeleteDC(self.0);
        }
    }
}
struct Bitmap(HBITMAP);
impl Drop for Bitmap {
    fn drop(&mut self) {
        unsafe {
            DeleteObject(self.0);
        }
    }
}

fn info(width: i32, height: i32) -> BITMAPINFO {
    BITMAPINFO {
        bmiHeader: BITMAPINFOHEADER {
            biSize: std::mem::size_of::<BITMAPINFOHEADER>() as u32,
            biWidth: width,
            biHeight: -height,
            biPlanes: 1,
            biBitCount: 32,
            biCompression: BI_RGB,
            ..Default::default()
        },
        ..Default::default()
    }
}

pub fn desktop(x: i32, y: i32, w: i32, h: i32, out: &mut Output) -> Result {
    let dest = out.buffer(w, h)?;
    let screen = Screen::open()?;
    unsafe {
        let mut bits = null_mut();
        let image = Bitmap(CreateDIBSection(
            screen.0,
            &info(w, h),
            DIB_RGB_COLORS,
            &mut bits,
            null_mut(),
            0,
        ));
        if image.0.is_null() || bits.is_null() {
            return Err(Error::System);
        }
        let dc = MemoryDc(CreateCompatibleDC(screen.0));
        if dc.0.is_null() {
            return Err(Error::System);
        }
        let previous = SelectObject(dc.0, image.0);
        if previous.is_null() {
            return Err(Error::System);
        }
        let ok = BitBlt(dc.0, 0, 0, w, h, screen.0, x, y, SRCCOPY) != 0 && GdiFlush() != 0;
        SelectObject(dc.0, previous);
        if !ok {
            return Err(Error::System);
        }
        std::ptr::copy_nonoverlapping(bits.cast::<u8>(), dest.as_mut_ptr(), dest.len());
    }
    // Desktop pixels are BGRX. The WPF overlay uses Bgr32 and OCR ignores X.
    Ok(())
}

// Clipboard owns the handle. Never delete it or use it after CloseClipboard.
pub fn bitmap(handle: HBITMAP, out: &mut Output) -> Result {
    let mut bmp = BITMAP::default();
    let screen = Screen::open()?;
    unsafe {
        if GetObjectW(
            handle,
            std::mem::size_of::<BITMAP>() as i32,
            (&mut bmp as *mut BITMAP).cast(),
        ) == 0
        {
            return Err(Error::Invalid);
        }
        let (w, h) = (bmp.bmWidth, bmp.bmHeight);
        let dest = out.buffer(w, h)?;
        if GetDIBits(
            screen.0,
            handle,
            0,
            h as u32,
            dest.as_mut_ptr().cast(),
            &mut info(w, h),
            DIB_RGB_COLORS,
        ) != h
        {
            return Err(Error::Invalid);
        }
        for px in dest.chunks_exact_mut(4) {
            px[3] = 255;
        }
    }
    Ok(())
}
