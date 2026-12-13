use windows::Win32::System::Com::IStream;

use crate::bitmap::{
    MAX_DECODE_DIM, ThumbBitmap, clamp_cx, decode_image_capped, fit_dimensions, raw_image_limits,
};
use crate::runtime::pin_module_for_global_state;
use crate::stream::{DEFAULT_MAX_STREAM_BYTES, StreamReader};

const MAX_BOUNDED_RAW_WINDOW: usize = 32 * 1024 * 1024;

pub fn decode_stream(stream: &IStream, cx: u32) -> Result<ThumbBitmap, String> {
    let reader = StreamReader::open(stream)?;
    let target_cx = clamp_cx(cx);

    if reader.total_size() > DEFAULT_MAX_STREAM_BYTES as u64 {
        let prefix = reader.read_prefix(256 * 1024)?;
        let orient = craft_raw::orientation(&prefix).unwrap_or(1);
        let range = craft_raw::bounded_preview(&prefix)
            .ok_or_else(|| "Oversized RAW has no bounded preview".to_string())?;
        let win_len = usize::try_from(range.window_len)
            .ok()
            .filter(|&l| l <= MAX_BOUNDED_RAW_WINDOW)
            .ok_or_else(|| "Oversized RAW preview window exceeds 32 MiB limit".to_string())?;
        let window = reader.read_range(range.offset, win_len)?;
        let preview_bytes = craft_raw::embedded_preview_from_range(&window, range)
            .ok_or_else(|| "Failed to extract bounded RAW preview".to_string())?;
        return decode_preview_payload(&preview_bytes, None, orient, target_cx);
    }

    let bytes = reader.read_all_capped(DEFAULT_MAX_STREAM_BYTES)?;
    decode_bytes(&bytes, target_cx)
}

pub fn decode_bytes(bytes: &[u8], cx: u32) -> Result<ThumbBitmap, String> {
    let target_cx = clamp_cx(cx);
    let orient = craft_raw::orientation(bytes).unwrap_or(1);
    let preview_bytes = craft_raw::embedded_preview_covering(bytes, target_cx)
        .or_else(|| craft_raw::embedded_preview(bytes))
        .ok_or_else(|| "No embedded preview found in RAW file".to_string())?;
    decode_preview_payload(&preview_bytes, Some(bytes), orient, target_cx)
}

fn resize_dynamic_to_fit(img: image::DynamicImage, cx: u32) -> image::DynamicImage {
    let target_cx = clamp_cx(cx);
    let Ok((dst_w, dst_h)) = fit_dimensions(img.width(), img.height(), target_cx) else {
        return img;
    };
    if dst_w == img.width() && dst_h == img.height() {
        img
    } else {
        img.resize_exact(dst_w, dst_h, image::imageops::FilterType::Triangle)
    }
}

pub fn checked_jxl_rgba_len(width: u32, height: u32) -> Result<usize, String> {
    let expected_pixels = (width as usize)
        .checked_mul(height as usize)
        .ok_or_else(|| "JXL preview pixel count overflow".to_string())?;
    expected_pixels
        .checked_mul(4)
        .ok_or_else(|| "JXL preview RGBA buffer overflow".to_string())
}

pub fn jxl_rgb_to_rgba_checked(
    width: u32,
    height: u32,
    bits: u32,
    rgb: &[u16],
) -> Result<Vec<u8>, String> {
    if width == 0 || height == 0 || width > MAX_DECODE_DIM || height > MAX_DECODE_DIM {
        return Err("JXL preview dimensions exceed safety limit".to_string());
    }
    let rgba_len = checked_jxl_rgba_len(width, height)?;
    let expected_rgb = (rgba_len / 4)
        .checked_mul(3)
        .ok_or_else(|| "JXL preview RGB buffer overflow".to_string())?;
    if rgb.len() < expected_rgb {
        return Err("Truncated JXL preview RGB buffer".to_string());
    }
    let mut rgba = Vec::new();
    rgba.try_reserve_exact(rgba_len)
        .map_err(|_| "Out of memory allocating JXL preview buffer".to_string())?;
    let shift = bits.saturating_sub(8).min(16);
    for chunk in rgb[..expected_rgb].as_chunks::<3>().0 {
        let r = ((chunk[0] >> shift) & 0xFF) as u8;
        let g = ((chunk[1] >> shift) & 0xFF) as u8;
        let b = ((chunk[2] >> shift) & 0xFF) as u8;
        rgba.extend_from_slice(&[r, g, b, 255]);
    }
    Ok(rgba)
}

fn decode_preview_payload(
    preview_bytes: &[u8],
    full_file: Option<&[u8]>,
    exif_orientation: u16,
    target_cx: u32,
) -> Result<ThumbBitmap, String> {
    if preview_bytes.starts_with(&[0xFF, 0xD8]) {
        let img = decode_image_capped(
            preview_bytes,
            Some(image::ImageFormat::Jpeg),
            raw_image_limits(),
        )
        .map_err(|e| format!("Failed decoding RAW JPEG preview: {e}"))?;
        let fitted = resize_dynamic_to_fit(img, target_cx);
        return ThumbBitmap::from_dynamic_image(apply_exif_orientation(fitted, exif_orientation));
    }

    if preview_bytes.starts_with(b"II*\0") || preview_bytes.starts_with(b"MM\0*") {
        let img = decode_image_capped(
            preview_bytes,
            Some(image::ImageFormat::Tiff),
            raw_image_limits(),
        )
        .map_err(|e| format!("Failed decoding RAW TIFF preview: {e}"))?;
        let fitted = resize_dynamic_to_fit(img, target_cx);
        return ThumbBitmap::from_dynamic_image(apply_exif_orientation(fitted, exif_orientation));
    }

    if is_jxl(preview_bytes)
        && let Some(raw_bytes) = full_file
    {
        pin_module_for_global_state();
        if let Some(decoded) = craft_raw::embedded_jxl_preview(raw_bytes, &craft_raw::Limits::default())
        {
            let rgba = jxl_rgb_to_rgba_checked(
                decoded.width,
                decoded.height,
                decoded.bits,
                &decoded.rgb,
            )?;
            let buf = image::RgbaImage::from_raw(decoded.width, decoded.height, rgba)
                .ok_or_else(|| "Invalid JXL preview dimensions".to_string())?;
            let fitted = resize_dynamic_to_fit(image::DynamicImage::ImageRgba8(buf), target_cx);
            let oriented = apply_exif_orientation(fitted, exif_orientation);
            return ThumbBitmap::from_dynamic_image(oriented);
        }
    }

    // Generic fallback if a container embeds PNG/BMP.
    let img = decode_image_capped(preview_bytes, None, raw_image_limits())
        .map_err(|e| format!("Unsupported RAW preview payload: {e}"))?;
    let fitted = resize_dynamic_to_fit(img, target_cx);
    ThumbBitmap::from_dynamic_image(apply_exif_orientation(fitted, exif_orientation))
}

fn is_jxl(bytes: &[u8]) -> bool {
    bytes.starts_with(&[0xFF, 0x0A]) || bytes.starts_with(b"\x00\x00\x00\x0CJXL ")
}

fn apply_exif_orientation(img: image::DynamicImage, orientation: u16) -> image::DynamicImage {
    match orientation {
        2 => img.fliph(),
        3 => img.rotate180(),
        4 => img.flipv(),
        5 => img.rotate90().fliph(),
        6 => img.rotate90(),
        7 => img.rotate270().fliph(),
        8 => img.rotate270(),
        _ => img,
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::bitmap::MAX_THUMB_DIM;

    #[test]
    fn checked_jxl_and_clamp_cx_reject_overflow_and_clamp_extremes() {
        assert!(checked_jxl_rgba_len(u32::MAX, u32::MAX).is_err());
        assert!(jxl_rgb_to_rgba_checked(0, 10, 8, &[]).is_err());
        assert!(jxl_rgb_to_rgba_checked(MAX_DECODE_DIM + 1, 1, 8, &[]).is_err());
        assert!(jxl_rgb_to_rgba_checked(2, 2, 8, &[0u16; 9]).is_err());

        let img = image::DynamicImage::ImageRgba8(
            image::RgbaImage::from_raw(4000, 2000, vec![0u8; 4000 * 2000 * 4]).expect("img"),
        );
        let max_clamped = resize_dynamic_to_fit(img.clone(), u32::MAX);
        assert_eq!((max_clamped.width(), max_clamped.height()), (MAX_THUMB_DIM, MAX_THUMB_DIM / 2));
        let min_clamped = resize_dynamic_to_fit(img, 0);
        assert_eq!((min_clamped.width(), min_clamped.height()), (1, 1));
    }
}
