use windows::Win32::System::Com::IStream;

use crate::bitmap::{ThumbBitmap, decode_image_capped, default_image_limits};
use crate::stream::{DEFAULT_MAX_STREAM_BYTES, StreamReader};

pub fn decode_stream(stream: &IStream) -> Result<ThumbBitmap, String> {
    let reader = StreamReader::open(stream)?;
    let bytes = reader.read_all_capped(DEFAULT_MAX_STREAM_BYTES)?;
    decode_bytes(&bytes)
}

pub fn decode_bytes(bytes: &[u8]) -> Result<ThumbBitmap, String> {
    let preview = craft_affinity::preview(bytes)
        .map_err(|e| format!("Affinity preview parse failed: {e}"))?;
    let img = decode_image_capped(
        preview.png,
        Some(image::ImageFormat::Png),
        default_image_limits(),
    )
    .map_err(|e| format!("Failed decoding Affinity PNG preview: {e}"))?;
    ThumbBitmap::from_dynamic_image(img)
}
