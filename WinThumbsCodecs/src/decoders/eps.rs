use windows::Win32::System::Com::IStream;

use crate::bitmap::{ThumbBitmap, clamp_cx, decode_image_capped, default_image_limits};
use crate::stream::{DEFAULT_MAX_STREAM_BYTES, StreamReader};

const MAX_EPSI_PIXELS: usize = 16 * 1024 * 1024;

pub fn decode_stream(stream: &IStream, cx: u32) -> Result<ThumbBitmap, String> {
    let reader = StreamReader::open(stream)?;
    let bytes = reader.read_all_capped(DEFAULT_MAX_STREAM_BYTES)?;
    decode_bytes(&bytes, cx)
}

pub fn decode_bytes(bytes: &[u8], cx: u32) -> Result<ThumbBitmap, String> {
    let target_cx = clamp_cx(cx);

    if let Ok(sec) = craft_eps::sections(bytes) {
        if let Some(tiff_bytes) = sec.tiff
            && let Ok(img) = decode_image_capped(
                tiff_bytes,
                Some(image::ImageFormat::Tiff),
                default_image_limits(),
            )
        {
            return ThumbBitmap::from_dynamic_image(img);
        }

        if let Some(epsi) = craft_eps::epsi(sec.postscript)
            && let Ok(bmp) = epsi_to_bitmap(epsi)
        {
            return Ok(bmp);
        }
    } else if let Some(epsi) = craft_eps::epsi(bytes) {
        return epsi_to_bitmap(epsi);
    }

    let limits = craft_ps::read::Limits {
        steps: 15_000_000,
        memory: 64 * 1024 * 1024,
        ..Default::default()
    };
    let converted = craft_ps::read::eps_to_pdf(bytes, limits)
        .map_err(|e| format!("EPS PostScript conversion failed: {e}"))?;
    super::pdf_ai::render_pdf_bytes(&converted.pdf, target_cx)
}

pub fn epsi_to_bitmap(epsi: craft_eps::Bitmap) -> Result<ThumbBitmap, String> {
    if epsi.width == 0 || epsi.height == 0 {
        return Err("Empty EPSI bitmap".to_string());
    }
    let expected = (epsi.width as usize)
        .checked_mul(epsi.height as usize)
        .ok_or_else(|| "EPSI dimensions overflow".to_string())?;
    if expected > MAX_EPSI_PIXELS {
        return Err("EPSI pixel count exceeds safety limit".to_string());
    }
    let rgba_len = expected
        .checked_mul(4)
        .ok_or_else(|| "EPSI RGBA byte size overflow".to_string())?;
    if epsi.gray.len() < expected {
        return Err("Truncated EPSI bitmap".to_string());
    }

    let mut rgba = Vec::new();
    rgba.try_reserve_exact(rgba_len)
        .map_err(|_| "Out of memory allocating EPSI buffer".to_string())?;
    for &g in &epsi.gray[..expected] {
        rgba.extend_from_slice(&[g, g, g, 255]);
    }
    ThumbBitmap::from_rgba_straight(epsi.width, epsi.height, rgba, false)
}
