use crate::{Error, Output, Result};
use windows::{
    core::PCWSTR,
    Win32::{
        Foundation::{GENERIC_READ, RPC_E_CHANGED_MODE},
        Graphics::Imaging::*,
        System::Com::*,
    },
};

pub fn size(w: i32, h: i32) -> Result<usize> {
    if w <= 0 || h <= 0 {
        return Err(Error::Invalid);
    }
    if w > 32768 || h > 32768 || w as u64 * h as u64 > 80_000_000 {
        return Err(Error::TooLarge);
    }
    Ok(w as usize * h as usize * 4)
}

impl From<windows::core::Error> for Error {
    fn from(_: windows::core::Error) -> Self {
        Error::Invalid
    }
}

struct Apartment(bool);
impl Drop for Apartment {
    fn drop(&mut self) {
        if self.0 {
            unsafe { CoUninitialize() }
        }
    }
}

pub fn file(path: &[u16], out: &mut Output) -> Result {
    if path.is_empty() || path.contains(&0) {
        return Err(Error::Invalid);
    }
    let mut wide = path.to_vec();
    wide.push(0);
    decode(Some(&wide), &[], out)
}

pub fn encoded(bytes: &[u8], out: &mut Output) -> Result {
    if bytes.is_empty() || bytes.len() > 320_000_000 {
        return Err(Error::Invalid);
    }
    decode(None, bytes, out)
}

fn decode(path: Option<&[u16]>, bytes: &[u8], out: &mut Output) -> Result {
    unsafe {
        // Use the current apartment if the host already initialized this thread as STA.
        let hr = CoInitializeEx(None, COINIT_MULTITHREADED);
        if hr.is_err() && hr != RPC_E_CHANGED_MODE {
            return Err(Error::System);
        }
        let _apartment = Apartment(hr.is_ok());
        let factory: IWICImagingFactory =
            CoCreateInstance(&CLSID_WICImagingFactory, None, CLSCTX_INPROC_SERVER)?;
        let decoder = if let Some(path) = path {
            factory.CreateDecoderFromFilename(
                PCWSTR(path.as_ptr()),
                None,
                GENERIC_READ,
                WICDecodeMetadataCacheOnDemand,
            )?
        } else {
            let stream = factory.CreateStream()?;
            stream.InitializeFromMemory(bytes)?;
            factory.CreateDecoderFromStream(
                &stream,
                std::ptr::null(),
                WICDecodeMetadataCacheOnDemand,
            )?
        };
        let frame = decoder.GetFrame(0)?;
        let (mut w, mut h) = (0, 0);
        frame.GetSize(&mut w, &mut h)?;
        let dest = out.buffer(w as i32, h as i32)?;
        let bgra = WICConvertBitmapSource(&GUID_WICPixelFormat32bppBGRA, &frame)?;
        bgra.CopyPixels(std::ptr::null(), w * 4, dest)?;
        Ok(())
    }
}

fn word(data: &[u8], i: usize) -> Result<u16> {
    Ok(u16::from_le_bytes(
        data.get(i..i + 2)
            .ok_or(Error::Invalid)?
            .try_into()
            .unwrap(),
    ))
}
fn dword(data: &[u8], i: usize) -> Result<u32> {
    Ok(u32::from_le_bytes(
        data.get(i..i + 4)
            .ok_or(Error::Invalid)?
            .try_into()
            .unwrap(),
    ))
}

struct Dib<'a> {
    w: i32,
    h: i32,
    top_down: bool,
    alpha: bool,
    bytes: usize,
    stride: usize,
    rows: &'a [u8],
}

impl<'a> Dib<'a> {
    fn parse(data: &'a [u8]) -> Result<Self> {
        let header = dword(data, 0)? as usize;
        if !matches!(header, 40 | 52 | 56 | 108 | 124)
            || header > data.len()
            || word(data, 12)? != 1
        {
            return Err(Error::Invalid);
        }
        let w = dword(data, 4)? as i32;
        let signed = dword(data, 8)? as i32;
        let h = signed.checked_abs().ok_or(Error::Invalid)?;
        size(w, h)?;
        let bits = word(data, 14)?;
        let compression = dword(data, 16)?;
        if !matches!((bits, compression), (24, 0) | (32, 0 | 3 | 6)) {
            return Err(Error::Invalid);
        }
        let mask_bytes = if compression == 0 {
            0
        } else if compression == 6 {
            16
        } else {
            12
        };
        if mask_bytes > 0
            && (dword(data, 40)? != 0xff0000
                || dword(data, 44)? != 0xff00
                || dword(data, 48)? != 0xff)
        {
            return Err(Error::Invalid);
        }
        let alpha =
            mask_bytes > 0 && (header >= 56 || mask_bytes == 16) && dword(data, 52)? == 0xff000000;
        let offset = header.max(40 + mask_bytes) + dword(data, 32)? as usize * 4;
        let bytes = bits as usize / 8;
        let stride = (w as usize * bytes + 3) & !3;
        let rows = data
            .get(offset..offset + stride * h as usize)
            .ok_or(Error::Invalid)?;
        Ok(Self {
            w,
            h,
            top_down: signed < 0,
            alpha,
            bytes,
            stride,
            rows,
        })
    }

    fn copy(&self, dest: &mut [u8]) {
        let use_alpha = self.alpha && self.rows.chunks_exact(4).any(|p| p[3] != 0);
        for (y, target) in dest.chunks_exact_mut(self.w as usize * 4).enumerate() {
            let row = if self.top_down {
                y
            } else {
                self.h as usize - 1 - y
            };
            let source = &self.rows[row * self.stride..(row + 1) * self.stride];
            if self.bytes == 4 && use_alpha {
                target.copy_from_slice(source);
                continue;
            }
            for (px, from) in target
                .chunks_exact_mut(4)
                .zip(source.chunks_exact(self.bytes))
            {
                px[..3].copy_from_slice(&from[..3]);
                px[3] = 255;
            }
        }
    }
}

pub fn dib(data: &[u8], out: &mut Output) -> Result {
    let image = Dib::parse(data)?;
    image.copy(out.buffer(image.w, image.h)?);
    Ok(())
}

pub fn preview_size(w: i32, h: i32) -> (i32, i32) {
    let longest = w.max(h);
    let limit = longest.min(400);
    let scale = |n: i32| ((n * limit + longest / 2) / longest).max(1);
    (scale(w), scale(h))
}

// Average a bounded grid per output pixel, including the edges of narrow images.
// The input remains untouched so recognition always sees the original pixels.
pub fn shrink(src: &[u8], w: usize, dest: &mut [u8], dw: usize) {
    let h = src.len() / (4 * w);
    let dh = dest.len() / (4 * dw);
    for (y, row) in dest.chunks_exact_mut(4 * dw).enumerate() {
        let top = y * h / dh;
        let bottom = (y + 1) * h / dh;
        let step_y = (bottom - top).div_ceil(4);
        for (x, pixel) in row.chunks_exact_mut(4).enumerate() {
            let left = x * w / dw;
            let right = (x + 1) * w / dw;
            let step_x = (right - left).div_ceil(4);
            let mut sum = [0u32; 4];
            let mut count = 0;
            for sy in (top + step_y / 2..bottom).step_by(step_y) {
                let start = (sy * w + left + step_x / 2) * 4;
                let end = (sy * w + right) * 4;
                for sample in src[start..end].chunks_exact(4).step_by(step_x) {
                    for i in 0..4 {
                        sum[i] += sample[i] as u32;
                    }
                    count += 1;
                }
            }
            for i in 0..4 {
                pixel[i] = ((sum[i] + count / 2) / count) as u8;
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn sample(bits: u16, height: i32) -> Vec<u8> {
        let mut s = vec![0; 40];
        s[0] = 40;
        s[4] = 1;
        s[8..12].copy_from_slice(&height.to_le_bytes());
        s[12] = 1;
        s[14..16].copy_from_slice(&bits.to_le_bytes());
        s.extend([1, 2, 3, 0, 4, 5, 6, 0]);
        s
    }

    #[test]
    fn preview_preserves_aspect_and_bgra() {
        assert_eq!(preview_size(32768, 1), (400, 1));
        assert_eq!(preview_size(1080, 1920), (225, 400));
        let mut dest = [0; 8];
        let src = [0, 2, 4, 6, 2, 4, 6, 8, 20, 22, 24, 26, 22, 24, 26, 28];
        shrink(&src, 4, &mut dest, 2);
        assert_eq!(dest, [1, 3, 5, 7, 21, 23, 25, 27]);
        shrink(&[255; 1024 * 4], 1, &mut dest, 1);
        assert_eq!(dest, [255; 8]);
    }

    #[test]
    fn bottom_up_24_and_padding() {
        let mut dest = [0; 8];
        Dib::parse(&sample(24, 2)).unwrap().copy(&mut dest);
        assert_eq!(dest, [4, 5, 6, 255, 1, 2, 3, 255]);
    }

    #[test]
    fn top_down_32_undefined_alpha() {
        let mut dest = [0; 8];
        Dib::parse(&sample(32, -2)).unwrap().copy(&mut dest);
        assert_eq!(dest, [1, 2, 3, 255, 4, 5, 6, 255]);
    }

    #[test]
    fn v5_alpha_mask() {
        let mut s = sample(32, -2);
        s.resize(132, 0);
        s[0] = 124;
        s[16] = 3;
        s[40..56].copy_from_slice(&[0, 0, 255, 0, 0, 255, 0, 0, 255, 0, 0, 0, 0, 0, 0, 255]);
        s[124..].copy_from_slice(&[10, 20, 30, 128, 40, 50, 60, 0]);
        let mut dest = [0; 8];
        Dib::parse(&s).unwrap().copy(&mut dest);
        assert_eq!(&dest, &s[124..]);
    }

    #[test]
    fn invalid_input_is_rejected() {
        let s = sample(32, -2);
        for n in 0..s.len() {
            assert!(Dib::parse(&s[..n]).is_err());
        }
        assert!(Dib::parse(&sample(24, i32::MIN)).is_err());
        assert!(Dib::parse(&sample(16, 2)).is_err());
        assert_eq!(size(32000, 32000), Err(Error::TooLarge));
    }
}
