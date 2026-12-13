use std::io::{Cursor, Read};

use base64::Engine;
use windows::Win32::System::Com::IStream;
use zip::ZipArchive;

use crate::bitmap::{ThumbBitmap, decode_image_capped, default_image_limits};
use crate::stream::{
    SMALL_MAX_STREAM_BYTES, StreamReader, find_earliest_subslice, find_subslice,
};

const MAX_INDD_SCAN_BYTES: u64 = 64 * 1024 * 1024;
const MAX_XMP_IMAGE_B64_BYTES: usize = 8 * 1024 * 1024;
const MAX_ZIP_ENTRIES: usize = 256;
const MAX_ZIP_ENTRY_BYTES: usize = 16 * 1024 * 1024;
const MAX_IDML_TOTAL_UNCOMPRESSED_BYTES: usize = 32 * 1024 * 1024;
const XMP_IMAGE_TAGS: [(&[u8], &[u8]); 2] = [
    (b"<xmpGImg:image>", b"</xmpGImg:image>"),
    (b"<xapGImg:image>", b"</xapGImg:image>"),
];

pub fn decode_indd_or_idml_stream(stream: &IStream) -> Result<ThumbBitmap, String> {
    let reader = StreamReader::open(stream)?;
    let prefix = reader.read_prefix(4)?;

    if prefix.starts_with(b"PK\x03\x04") {
        let bytes = reader.read_all_capped(crate::stream::DEFAULT_MAX_STREAM_BYTES)?;
        return decode_idml_bytes(&bytes);
    }

    if let Some(payload) = reader.scan_for_any_bounded_tag(
        MAX_INDD_SCAN_BYTES,
        &XMP_IMAGE_TAGS,
        MAX_XMP_IMAGE_B64_BYTES,
    )? {
        return decode_xmp_base64_jpeg(&payload);
    }

    Err("No embedded XMP thumbnail found in INDD file".to_string())
}

pub fn decode_indd_bytes(bytes: &[u8]) -> Result<ThumbBitmap, String> {
    if bytes.starts_with(b"PK\x03\x04") {
        return decode_idml_bytes(bytes);
    }

    extract_xmp_jpeg_from_slice(bytes)
        .ok_or_else(|| "No embedded XMP thumbnail found in INDD bytes".to_string())
}

pub fn decode_idml_bytes(bytes: &[u8]) -> Result<ThumbBitmap, String> {
    let mut archive =
        ZipArchive::new(Cursor::new(bytes)).map_err(|e| format!("Invalid IDML archive: {e}"))?;
    let count = archive.len().min(MAX_ZIP_ENTRIES);
    let mut remaining_budget = MAX_IDML_TOTAL_UNCOMPRESSED_BYTES;

    // Check direct preview entries if present first.
    for candidate in ["META-INF/thumbnail.png", "thumbnail.png", "Preview.jpg", "preview.jpg"] {
        if let Ok(entry) = archive.by_name(candidate) {
            let entry_cap = MAX_ZIP_ENTRY_BYTES.min(remaining_budget);
            let raw = read_zip_entry_capped(entry, entry_cap).map_err(|e| {
                if remaining_budget < MAX_ZIP_ENTRY_BYTES {
                    format!("IDML cumulative decompressed size exceeded 32 MiB budget: {e}")
                } else {
                    e
                }
            })?;
            remaining_budget = remaining_budget.saturating_sub(raw.len());
            if let Ok(img) = decode_image_capped(&raw, None, default_image_limits()) {
                return ThumbBitmap::from_dynamic_image(img);
            }
        }
    }

    for idx in 0..count {
        let entry = archive
            .by_index(idx)
            .map_err(|e| format!("Failed reading IDML entry: {e}"))?;
        let Ok(raw_name) = entry.name() else {
            continue;
        };
        let name = raw_name.to_ascii_lowercase();
        if entry.is_dir() || (!name.ends_with(".xml") && !name.ends_with(".xmp")) {
            continue;
        }
        if entry.size() > MAX_ZIP_ENTRY_BYTES as u64 {
            continue;
        }
        if remaining_budget == 0 {
            return Err("IDML cumulative decompressed size exceeded 32 MiB budget".to_string());
        }
        let entry_cap = MAX_ZIP_ENTRY_BYTES.min(remaining_budget);
        let content = match read_zip_entry_capped(entry, entry_cap) {
            Ok(bytes) => {
                remaining_budget = remaining_budget.saturating_sub(bytes.len());
                bytes
            }
            Err(_) if remaining_budget < MAX_ZIP_ENTRY_BYTES => {
                return Err("IDML cumulative decompressed size exceeded 32 MiB budget".to_string());
            }
            Err(_) => continue,
        };
        if let Some(bmp) = extract_xmp_jpeg_from_slice(&content) {
            return Ok(bmp);
        }
    }

    Err("No embedded preview found in IDML archive".to_string())
}

pub fn decode_xd_stream(stream: &IStream) -> Result<ThumbBitmap, String> {
    let reader = StreamReader::open(stream)?;
    let bytes = reader.read_all_capped(SMALL_MAX_STREAM_BYTES)?;
    decode_xd_bytes(&bytes)
}

pub fn decode_xd_bytes(bytes: &[u8]) -> Result<ThumbBitmap, String> {
    let mut archive =
        ZipArchive::new(Cursor::new(bytes)).map_err(|e| format!("Invalid XD archive: {e}"))?;

    for name in ["thumbnail.png", "preview.png"] {
        if let Ok(entry) = archive.by_name(name) {
            let png_bytes = read_zip_entry_capped(entry, MAX_ZIP_ENTRY_BYTES)?;
            let img = decode_image_capped(
                &png_bytes,
                Some(image::ImageFormat::Png),
                default_image_limits(),
            )
            .map_err(|e| format!("Invalid XD thumbnail PNG: {e}"))?;
            return ThumbBitmap::from_dynamic_image(img);
        }
    }

    Err("No thumbnail.png or preview.png found in XD document".to_string())
}

fn read_zip_entry_capped<R: Read>(
    entry: zip::read::ZipFile<'_, R>,
    max_bytes: usize,
) -> Result<Vec<u8>, String> {
    if entry.size() > max_bytes as u64 {
        return Err("ZIP entry exceeds maximum allowed size".to_string());
    }
    let mut buf = Vec::new();
    let initial = (entry.size() as usize).min(max_bytes).min(1024 * 1024);
    buf.try_reserve(initial)
        .map_err(|_| "Out of memory reserving ZIP entry buffer".to_string())?;
    entry
        .take((max_bytes as u64).saturating_add(1))
        .read_to_end(&mut buf)
        .map_err(|e| format!("Failed reading ZIP entry: {e}"))?;
    if buf.len() > max_bytes {
        return Err("Decompressed ZIP entry exceeded safety cap".to_string());
    }
    Ok(buf)
}

fn extract_xmp_jpeg_from_slice(bytes: &[u8]) -> Option<ThumbBitmap> {
    let start_tags = [XMP_IMAGE_TAGS[0].0, XMP_IMAGE_TAGS[1].0];
    let mut offset = 0usize;
    while let Some((rel_start, tag_idx)) = find_earliest_subslice(&bytes[offset..], &start_tags) {
        let (start_tag, end_tag) = XMP_IMAGE_TAGS[tag_idx];
        let after_idx = offset + rel_start + start_tag.len();
        let after = &bytes[after_idx..];
        let search_slice = &after[..after.len().min(MAX_XMP_IMAGE_B64_BYTES)];
        if let Some(end) = find_subslice(search_slice, end_tag) {
            if let Ok(bmp) = decode_xmp_base64_jpeg(&search_slice[..end]) {
                return Some(bmp);
            }
            offset = after_idx + end + end_tag.len();
        } else {
            offset = after_idx;
        }
    }
    None
}

fn decode_xmp_base64_jpeg(raw_b64: &[u8]) -> Result<ThumbBitmap, String> {
    // Strip XML-escaped line breaks (`&#xA;` / `&#xD;`) that Adobe InDesign injects into base64.
    let mut cleaned = Vec::with_capacity(raw_b64.len());
    let mut i = 0usize;
    while i < raw_b64.len() {
        let rem = &raw_b64[i..];
        if rem.len() >= 5
            && (rem[..5].eq_ignore_ascii_case(b"&#xA;") || rem[..5].eq_ignore_ascii_case(b"&#xD;"))
        {
            i += 5;
            continue;
        }
        let b = raw_b64[i];
        if !matches!(b, b' ' | b'\r' | b'\n' | b'\t') {
            cleaned.push(b);
        }
        i += 1;
    }

    let jpeg_bytes = base64::engine::general_purpose::STANDARD
        .decode(&cleaned)
        .map_err(|e| format!("Invalid base64 XMP thumbnail: {e}"))?;
    let img = decode_image_capped(
        &jpeg_bytes,
        Some(image::ImageFormat::Jpeg),
        default_image_limits(),
    )
    .map_err(|e| format!("Invalid JPEG XMP thumbnail: {e}"))?;
    ThumbBitmap::from_dynamic_image(img)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn tiny_jpeg_b64() -> String {
        let img = image::RgbImage::from_raw(2, 2, vec![200u8, 40, 20, 20, 200, 40, 40, 20, 200, 255, 255, 255])
            .expect("rgb");
        let mut out = Cursor::new(Vec::new());
        image::DynamicImage::ImageRgb8(img)
            .write_to(&mut out, image::ImageFormat::Jpeg)
            .expect("jpeg");
        base64::engine::general_purpose::STANDARD.encode(out.into_inner())
    }

    #[test]
    fn extract_xmp_jpeg_from_slice_supports_both_prefixes_in_single_pass() {
        let b64 = tiny_jpeg_b64();
        let xmp = format!("<xmpGImg:image>{b64}</xmpGImg:image>");
        let xap = format!("<xapGImg:image>{b64}</xapGImg:image>");

        let bmp_xmp = extract_xmp_jpeg_from_slice(xmp.as_bytes()).expect("xmpGImg");
        let bmp_xap = extract_xmp_jpeg_from_slice(xap.as_bytes()).expect("xapGImg");
        assert_eq!((bmp_xmp.width, bmp_xmp.height), (2, 2));
        assert_eq!((bmp_xap.width, bmp_xap.height), (2, 2));

        let unclosed_then_valid = format!("<xmpGImg:image><xapGImg:image>{b64}</xapGImg:image>");
        let recovered = extract_xmp_jpeg_from_slice(unclosed_then_valid.as_bytes())
            .expect("skip unclosed tag and decode xapGImg");
        assert_eq!((recovered.width, recovered.height), (2, 2));
    }
}
