use crate::{pixels, Error, Output, Result};
use std::ptr::null_mut;
use windows_sys::Win32::Graphics::Gdi::*;
use windows_sys::Win32::UI::WindowsAndMessaging::*;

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

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct Rect {
    pub x: i32,
    pub y: i32,
    pub w: i32,
    pub h: i32,
}

impl Rect {
    pub fn virtual_screen() -> Self {
        unsafe {
            Self {
                x: GetSystemMetrics(SM_XVIRTUALSCREEN),
                y: GetSystemMetrics(SM_YVIRTUALSCREEN),
                w: GetSystemMetrics(SM_CXVIRTUALSCREEN),
                h: GetSystemMetrics(SM_CYVIRTUALSCREEN),
            }
        }
    }

    // Always return a rectangle relative to the physical virtual-screen origin.
    pub fn selection(self, ax: i32, ay: i32, bx: i32, by: i32) -> Self {
        let dx = |x: i32| x.saturating_sub(self.x).clamp(0, self.w.max(0));
        let dy = |y: i32| y.saturating_sub(self.y).clamp(0, self.h.max(0));
        let x = dx(ax.min(bx));
        let y = dy(ay.min(by));
        Self {
            x,
            y,
            w: dx(ax.max(bx)) - x,
            h: dy(ay.max(by)) - y,
        }
    }
}

pub fn crop(src: &[u8], w: i32, h: i32, stride: i32, rect: Rect, out: &mut Output) -> Result {
    pixels::size(w, h)?;
    if stride < w * 4 || src.len() < stride as usize * h as usize || rect.w <= 0 || rect.h <= 0 {
        return Err(Error::Invalid);
    }
    let bounds = Rect { x: 0, y: 0, w, h };
    let r = bounds.selection(
        rect.x,
        rect.y,
        rect.x.saturating_add(rect.w),
        rect.y.saturating_add(rect.h),
    );
    let dest = out.buffer(r.w, r.h)?;
    let row_size = r.w as usize * 4;
    for (y, row) in dest.chunks_exact_mut(row_size).enumerate() {
        let start = (r.y as usize + y) * stride as usize + r.x as usize * 4;
        row.copy_from_slice(&src[start..start + row_size]);
    }
    Ok(())
}

// Keep the DIB selected into a private DC only while copying screen pixels.
// Its storage remains valid for the lifetime of the bitmap, including during drag.
pub struct Snapshot {
    _bitmap: Bitmap,
    bits: *const u8,
    w: i32,
    h: i32,
}

impl Snapshot {
    pub fn grab(Rect { x, y, w, h }: Rect) -> Result<Self> {
        pixels::size(w, h)?;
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
            Ok(Self {
                _bitmap: image,
                bits: bits.cast(),
                w,
                h,
            })
        }
    }

    pub fn paint(&self, dc: HDC) -> bool {
        unsafe {
            SetDIBitsToDevice(
                dc,
                0,
                0,
                self.w as u32,
                self.h as u32,
                0,
                0,
                0,
                self.h as u32,
                self.bits.cast(),
                &info(self.w, self.h),
                DIB_RGB_COLORS,
            ) > 0
        }
    }

    pub fn extract(&self, rect: Rect, out: &mut Output) -> Result {
        // GdiFlush completed, and the bitmap is now read-only.
        let source =
            unsafe { std::slice::from_raw_parts(self.bits, self.w as usize * self.h as usize * 4) };
        crop(source, self.w, self.h, self.w * 4, rect, out)
    }
}

pub fn desktop(x: i32, y: i32, w: i32, h: i32, out: &mut Output) -> Result {
    Snapshot::grab(Rect { x, y, w, h })?.extract(Rect { x: 0, y: 0, w, h }, out)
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

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn reversed_drag_across_monitors_with_negative_origin() {
        let r = Rect {
            x: -1920,
            y: -300,
            w: 4480,
            h: 1740,
        };
        assert_eq!(
            r.selection(300, 700, -300, -100),
            Rect {
                x: 1620,
                y: 200,
                w: 600,
                h: 800
            }
        );
        assert_eq!(
            r.selection(i32::MIN, i32::MIN, i32::MAX, i32::MAX),
            Rect {
                x: 0,
                y: 0,
                w: 4480,
                h: 1740
            }
        );
        assert_eq!(r.selection(-3000, 0, -1921, 100).w, 0);
    }

    #[test]
    fn invalid_stride_and_truncated_rows_never_allocate() {
        unsafe extern "C" fn reject(_: i32, _: i32) -> *mut u8 {
            null_mut()
        }
        let mut out = Output(reject);
        let r = Rect {
            x: 0,
            y: 0,
            w: 1,
            h: 1,
        };
        assert_eq!(crop(&[0; 8], 2, 1, 7, r, &mut out), Err(Error::Invalid));
        assert_eq!(crop(&[0; 7], 2, 1, 8, r, &mut out), Err(Error::Invalid));
    }
}
