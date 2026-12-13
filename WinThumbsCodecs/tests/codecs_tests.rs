use std::io::{Cursor, Write};
use std::path::PathBuf;
use std::sync::atomic::{AtomicU64, AtomicUsize, Ordering};
use std::time::Duration;

use WinThumbsCodecs::{
    CodecKind, DllCanUnloadNow, DllGetClassObject, LOCK_COUNT, bitmap, dec_saturating,
    decoders::{affinity, cdr, eps, indd_xd, pdf_ai, psd_psb, raw, svg},
    set_test_codecs_dir,
    stream::StreamReader,
};
use craft_psd::{ColorMode, ImageResource, LayerSpec, PixelData, PsdBuilder, Version, resources};
use flate2::{Compression as GzCompression, write::GzEncoder};
use windows::Win32::Foundation::{
    CLASS_E_CLASSNOTAVAILABLE, CLASS_E_NOAGGREGATION, E_INVALIDARG, E_NOTIMPL, E_POINTER,
    E_UNEXPECTED, HGLOBAL, S_FALSE, S_OK,
};
use windows::Win32::Graphics::Gdi::{
    BI_RGB, BITMAP, BITMAPINFO, BITMAPINFOHEADER, CreateDIBSection, DIB_RGB_COLORS, DeleteObject,
    GetObjectW, HBITMAP, HGDIOBJ,
};
use windows::Win32::System::Com::StructuredStorage::CreateStreamOnHGlobal;
use windows::Win32::System::Com::{
    IClassFactory, ISequentialStream_Impl, IStream, IStream_Impl, LOCKTYPE, STATFLAG, STATSTG,
    STGC, STREAM_SEEK, STREAM_SEEK_CUR, STREAM_SEEK_END, STREAM_SEEK_SET,
};
use windows::Win32::UI::Shell::PropertiesSystem::IInitializeWithStream;
use windows::Win32::UI::Shell::{IThumbnailProvider, WTS_ALPHATYPE};
use windows::core::{HRESULT, Interface, Ref, Result as WinResult, implement};
use zip::CompressionMethod;
use zip::write::SimpleFileOptions;

fn ensure_test_codecs_dir() {
    let dir = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
        .join("prebuilt")
        .join("win-x64");
    set_test_codecs_dir(dir);
}

fn encode_png_rgba(w: u32, h: u32, rgba: &[u8]) -> Vec<u8> {
    let img = image::RgbaImage::from_raw(w, h, rgba.to_vec()).expect("valid rgba");
    let mut out = Cursor::new(Vec::new());
    image::DynamicImage::ImageRgba8(img)
        .write_to(&mut out, image::ImageFormat::Png)
        .expect("encode png");
    out.into_inner()
}

fn encode_jpeg_rgb(w: u32, h: u32, rgb: &[u8]) -> Vec<u8> {
    let img = image::RgbImage::from_raw(w, h, rgb.to_vec()).expect("valid rgb");
    let mut out = Cursor::new(Vec::new());
    image::DynamicImage::ImageRgb8(img)
        .write_to(&mut out, image::ImageFormat::Jpeg)
        .expect("encode jpeg");
    out.into_inner()
}

fn encode_tiff_rgb(w: u32, h: u32, rgb: &[u8]) -> Vec<u8> {
    let img = image::RgbImage::from_raw(w, h, rgb.to_vec()).expect("valid rgb");
    let mut out = Cursor::new(Vec::new());
    image::DynamicImage::ImageRgb8(img)
        .write_to(&mut out, image::ImageFormat::Tiff)
        .expect("encode tiff");
    out.into_inner()
}

fn make_minimal_pdf() -> Vec<u8> {
    // Minimal 1-page PDF 1.4 drawing a solid red square across the 100x100 page.
    let stream_body = b"1 0 0 rg 0 0 100 100 re f\n";
    let mut out = Vec::new();
    out.extend_from_slice(b"%PDF-1.4\n");

    let mut offsets = Vec::new();
    let push_obj = |buf: &mut Vec<u8>, offsets: &mut Vec<usize>, id: usize, body: &[u8]| {
        offsets.push(buf.len());
        buf.extend_from_slice(format!("{id} 0 obj\n").as_bytes());
        buf.extend_from_slice(body);
        buf.extend_from_slice(b"\nendobj\n");
    };

    push_obj(&mut out, &mut offsets, 1, b"<< /Type /Catalog /Pages 2 0 R >>");
    push_obj(&mut out, &mut offsets, 2, b"<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
    push_obj(
        &mut out,
        &mut offsets,
        3,
        b"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Contents 4 0 R >>",
    );

    let mut content_obj = format!("<< /Length {} >>\nstream\n", stream_body.len()).into_bytes();
    content_obj.extend_from_slice(stream_body);
    content_obj.extend_from_slice(b"endstream");
    push_obj(&mut out, &mut offsets, 4, &content_obj);

    let xref_pos = out.len();
    out.extend_from_slice(format!("xref\n0 {}\n0000000000 65535 f \n", offsets.len() + 1).as_bytes());
    for off in &offsets {
        out.extend_from_slice(format!("{off:010} 00000 n \n").as_bytes());
    }
    out.extend_from_slice(
        format!(
            "trailer\n<< /Size {} /Root 1 0 R >>\nstartxref\n{xref_pos}\n%%EOF\n",
            offsets.len() + 1
        )
        .as_bytes(),
    );
    out
}

fn make_pure_vector_eps() -> Vec<u8> {
    b"%!PS-Adobe-3.0 EPSF-3.0\n\
%%BoundingBox: 0 0 100 100\n\
0 1 0 setrgbcolor\n\
0 0 100 100 rectfill\n\
showpage\n\
%%EOF\n"
        .to_vec()
}

fn make_dos_eps_with_tiff(tiff: &[u8]) -> Vec<u8> {
    let ps = b"%!PS-Adobe-3.0 EPSF-3.0\n%%BoundingBox: 0 0 16 16\n%%EOF\n";
    let ps_off = 30u32;
    let ps_len = ps.len() as u32;
    let tiff_off = ps_off + ps_len;
    let tiff_len = tiff.len() as u32;

    let mut out = Vec::with_capacity(tiff_off as usize + tiff.len());
    out.extend_from_slice(&[0xC5, 0xD0, 0xD3, 0xC6]);
    out.extend_from_slice(&ps_off.to_le_bytes());
    out.extend_from_slice(&ps_len.to_le_bytes());
    out.extend_from_slice(&0u32.to_le_bytes()); // WMF offset
    out.extend_from_slice(&0u32.to_le_bytes()); // WMF len
    out.extend_from_slice(&tiff_off.to_le_bytes());
    out.extend_from_slice(&tiff_len.to_le_bytes());
    out.extend_from_slice(&0xFFFFu16.to_le_bytes());
    out.extend_from_slice(ps);
    out.extend_from_slice(tiff);
    out
}

fn make_epsi() -> Vec<u8> {
    b"%!PS-Adobe-3.0 EPSF-3.0\n\
%%BoundingBox: 0 0 8 2\n\
%%BeginPreview: 8 2 1 2\n\
% FF\n\
% 00\n\
%%EndPreview\n\
%%EOF\n"
        .to_vec()
}

fn make_indd_with_xmp_jpeg(jpeg: &[u8]) -> Vec<u8> {
    use base64::Engine;
    let b64 = base64::engine::general_purpose::STANDARD.encode(jpeg);
    let mid = b64.len() / 2;
    let with_xml_newlines = format!("{}&#xA;{}", &b64[..mid], &b64[mid..]);
    let mut out = vec![0u8; 64]; // binary INDD lead bytes
    out.extend_from_slice(b"<?xpacket begin=\"\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?>");
    out.extend_from_slice(b"<xmpGImg:image>");
    out.extend_from_slice(with_xml_newlines.as_bytes());
    out.extend_from_slice(b"</xmpGImg:image><?xpacket end=\"w\"?>");
    out
}

fn make_zip_with_entries(entries: &[(&str, &[u8], CompressionMethod)]) -> Vec<u8> {
    let mut buf = Cursor::new(Vec::new());
    {
        let mut writer = zip::ZipWriter::new(&mut buf);
        for &(name, data, method) in entries {
            let opts = SimpleFileOptions::default().compression_method(method);
            writer.start_file(name, opts).expect("start zip file");
            writer.write_all(data).expect("write zip entry");
        }
        writer.finish().expect("finish zip");
    }
    buf.into_inner()
}

fn make_affinity_with_png(png: &[u8]) -> Vec<u8> {
    let mut out = Vec::new();
    out.extend_from_slice(b"\x00\xffKA");
    out.extend_from_slice(&10u16.to_le_bytes()); // container version 10
    out.extend_from_slice(&0u16.to_le_bytes()); // flags
    out.extend_from_slice(b"nsrP");
    out.extend_from_slice(b"#Inf");
    out.extend_from_slice(&0u64.to_le_bytes()); // fat_offset
    out.extend_from_slice(&72u64.to_le_bytes()); // thumbnail_offset
    out.extend_from_slice(&[0u8; 16]);
    out.extend_from_slice(&0u64.to_le_bytes()); // saved
    out.extend_from_slice(&[0u8; 8]);
    out.extend_from_slice(b"Prot");
    out.resize(72, 0);

    out.extend_from_slice(b"\xff\xff\xff\xffThmb");
    out.extend_from_slice(&1u32.to_le_bytes());
    out.extend_from_slice(&(png.len() as u32 + 13).to_le_bytes());
    out.extend_from_slice(&29u32.to_le_bytes());
    out.extend_from_slice(&0u32.to_le_bytes());
    out.extend_from_slice(&(png.len() as u32).to_le_bytes());
    out.push(1u8);
    out.extend_from_slice(png);
    out
}

fn make_cdr_riff_disp(w: u32, h: u32) -> Vec<u8> {
    let stride = ((w * 3) + 3) & !3;
    let pixel_bytes = (stride * h) as usize;
    let mut disp_body = Vec::with_capacity(4 + 40 + pixel_bytes);
    disp_body.extend_from_slice(&[8, 0, 0, 0]);
    disp_body.extend_from_slice(&40u32.to_le_bytes());
    disp_body.extend_from_slice(&(w as i32).to_le_bytes());
    disp_body.extend_from_slice(&(h as i32).to_le_bytes());
    disp_body.extend_from_slice(&1u16.to_le_bytes()); // planes
    disp_body.extend_from_slice(&24u16.to_le_bytes()); // bpp
    disp_body.extend_from_slice(&0u32.to_le_bytes()); // BI_RGB
    disp_body.extend_from_slice(&(pixel_bytes as u32).to_le_bytes());
    disp_body.extend_from_slice(&[0u8; 16]);
    for _y in 0..h {
        for _x in 0..w {
            disp_body.extend_from_slice(&[200, 100, 40]); // BGR
        }
        disp_body.resize(disp_body.len() + (stride - w * 3) as usize, 0);
    }

    let chunk_pad = disp_body.len() & 1;
    let form_len = 4 + 8 + disp_body.len() + chunk_pad;
    let mut out = Vec::with_capacity(8 + form_len);
    out.extend_from_slice(b"RIFF");
    out.extend_from_slice(&(form_len as u32).to_le_bytes());
    out.extend_from_slice(b"CDR8");
    out.extend_from_slice(b"DISP");
    out.extend_from_slice(&(disp_body.len() as u32).to_le_bytes());
    out.extend_from_slice(&disp_body);
    if chunk_pad == 1 {
        out.push(0);
    }
    out
}

fn make_synthetic_dng_with_jpeg(w: u32, h: u32, orientation: u16, jpeg: &[u8]) -> Vec<u8> {
    // Little-endian TIFF with 6 IFD0 tags in ascending tag order.
    let ifd_offset = 8u32;
    let count = 6u16;
    let jpeg_offset = ifd_offset + 2 + (count as u32 * 12) + 4;

    let mut out = Vec::with_capacity(jpeg_offset as usize + jpeg.len());
    out.extend_from_slice(b"II*\0");
    out.extend_from_slice(&ifd_offset.to_le_bytes());
    out.extend_from_slice(&count.to_le_bytes());

    let push_tag = |buf: &mut Vec<u8>, tag: u16, ty: u16, cnt: u32, val: u32| {
        buf.extend_from_slice(&tag.to_le_bytes());
        buf.extend_from_slice(&ty.to_le_bytes());
        buf.extend_from_slice(&cnt.to_le_bytes());
        buf.extend_from_slice(&val.to_le_bytes());
    };

    push_tag(&mut out, 0x0100, 4, 1, w); // ImageWidth
    push_tag(&mut out, 0x0101, 4, 1, h); // ImageLength
    push_tag(&mut out, 0x0112, 3, 1, u32::from(orientation)); // Orientation
    push_tag(&mut out, 0x0201, 4, 1, jpeg_offset); // JPEGInterchangeFormat
    push_tag(&mut out, 0x0202, 4, 1, jpeg.len() as u32); // JPEGInterchangeFormatLength
    // DNGVersion (BYTE[4] inline in value field: 1, 4, 0, 0)
    push_tag(&mut out, 0xC612, 1, 4, u32::from_le_bytes([1, 4, 0, 0]));
    out.extend_from_slice(&0u32.to_le_bytes()); // next IFD = 0
    out.extend_from_slice(jpeg);
    out
}

fn make_stream_from_bytes(data: &[u8]) -> IStream {
    let stream = unsafe { CreateStreamOnHGlobal(HGLOBAL::default(), true) }.expect("CreateStreamOnHGlobal");
    let mut written = 0u32;
    unsafe {
        stream
            .Write(data.as_ptr().cast(), data.len() as u32, Some(&mut written))
            .ok()
            .expect("IStream::Write");
        assert_eq!(written as usize, data.len());
    }
    stream
}

fn make_cmyk_psd(width: u32, height: u32, c_ink: u8, m_ink: u8, y_ink: u8, k_ink: u8) -> Vec<u8> {
    // PixelData::Cmyka8 expects interleaved ink amounts (0 = no ink, 255 = full ink); PsdBuilder inverts them.
    let mut b = PsdBuilder::new(width, height).color_mode(ColorMode::Cmyk);
    let n = (width * height) as usize;
    let mut merged = Vec::with_capacity(n * 5);
    for _ in 0..n {
        merged.extend_from_slice(&[c_ink, m_ink, y_ink, k_ink, 255]);
    }
    b.composite(PixelData::Cmyka8(merged));
    b.to_bytes().expect("build cmyk psd")
}

#[test]
fn psd_psb_decodes_rgb_cmyk_1036_1033_psb_and_rejects_oversized_header() {
    // 1. RGB PSD v1
    let mut b = PsdBuilder::new(8, 8);
    let mut rgba = Vec::with_capacity(8 * 8 * 4);
    for _ in 0..(8 * 8) {
        rgba.extend_from_slice(&[240, 20, 30, 255]);
    }
    b.push_layer(LayerSpec::new("Layer", 0, 0, 8, 8, PixelData::Rgba8(rgba.clone())));
    b.composite(PixelData::Rgba8(rgba));
    let rgb_psd = b.to_bytes().expect("rgb psd");
    let decoded = psd_psb::decode_bytes(&rgb_psd, 256).expect("decode rgb psd");
    assert_eq!((decoded.width, decoded.height), (8, 8));
    assert!(decoded.pixels[0] > 200 && decoded.pixels[1] < 60);

    // 2. CMYK PSD (verify 255-v inversion + ICC produces white paper, NOT black)
    let white_cmyk_psd = make_cmyk_psd(8, 8, 0, 0, 0, 0);
    let white_bmp = psd_psb::decode_bytes(&white_cmyk_psd, 256).expect("decode cmyk white");
    assert!(
        white_bmp.pixels[0] > 235 && white_bmp.pixels[1] > 235 && white_bmp.pixels[2] > 235,
        "Expected white CMYK paper, got RGB=({},{},{})",
        white_bmp.pixels[0],
        white_bmp.pixels[1],
        white_bmp.pixels[2]
    );

    // 3. Embedded 1036 JFIF & 1033 BGR-swapped thumbnail without merged composite
    let jpeg_rgb = encode_jpeg_rgb(16, 16, &[220u8, 20, 20].repeat(16 * 16));
    let thumb_payload = resources::Thumbnail::jfif_bytes(16, 16, &jpeg_rgb).expect("thumb payload");
    let b1033 = PsdBuilder::new(32, 32)
        .resource(ImageResource::new(resources::ids::THUMBNAIL_PS4, thumb_payload))
        .resource(resources::version_info_resource(false)); // mark no real merged data
    let psd_1033 = b1033.to_bytes().expect("psd 1033");
    let bmp_1033 = psd_psb::decode_bytes(&psd_1033, 16).expect("decode 1033");
    // Input JPEG was red (220,20,20); treated as BGR in 1033 -> swapped to blue-dominant!
    assert!(bmp_1033.pixels[2] > 180 && bmp_1033.pixels[0] < 60);

    // 4. PSB v2 (64-bit)
    let mut psb_b = PsdBuilder::new(12, 10).version(Version::Psb);
    psb_b.composite(PixelData::Rgba8([30u8, 210, 60, 255].repeat(12 * 10)));
    let psb_bytes = psb_b.to_bytes().expect("psb bytes");
    let psb_bmp = psd_psb::decode_bytes(&psb_bytes, 256).expect("decode psb");
    assert_eq!((psb_bmp.width, psb_bmp.height), (12, 10));

    // 5. Adversarial bogus 300,000 x 300,000 header without merged data or thumb -> clean Err, no OOM
    let mut hostile = vec![0u8; 64];
    hostile[..4].copy_from_slice(b"8BPS");
    hostile[4..6].copy_from_slice(&1u16.to_be_bytes());
    hostile[12..14].copy_from_slice(&3u16.to_be_bytes());
    hostile[14..18].copy_from_slice(&300_000u32.to_be_bytes());
    hostile[18..22].copy_from_slice(&300_000u32.to_be_bytes());
    hostile[22..24].copy_from_slice(&8u16.to_be_bytes());
    hostile[24..26].copy_from_slice(&3u16.to_be_bytes());
    assert!(psd_psb::decode_bytes(&hostile, 256).is_err());
}

#[test]
fn pdf_and_ai_render_cleanly() {
    ensure_test_codecs_dir();
    let pdf = make_minimal_pdf();
    let bmp = pdf_ai::render_pdf_bytes(&pdf, 128).expect("render minimal pdf");
    assert_eq!((bmp.width, bmp.height), (128, 128));
    let mid = ((64 * 128 + 64) * 4) as usize;
    // PDFium BGRA output: red square => B < 20, G < 20, R > 230
    assert!(bmp.pixels[mid] < 20 && bmp.pixels[mid + 2] > 230);

    // PDF-based .ai
    let mut ai_pdf = pdf.clone();
    ai_pdf.extend_from_slice(b"% /AIPrivateData\n");
    let ai_bmp = pdf_ai::decode_ai_bytes(&ai_pdf, 96).expect("render pdf-compatible ai");
    assert_eq!((ai_bmp.width, ai_bmp.height), (96, 96));

    // Legacy PostScript .ai -> routed through craft-ps + PDFium
    let legacy_ai = b"%!PS-Adobe-3.0\n%AI5_FileFormat 2.0\n%%BoundingBox: 0 0 100 100\n0 0 1 setrgbcolor\n0 0 100 100 rectfill\nshowpage\n%%EOF\n";
    let legacy_bmp = pdf_ai::decode_ai_bytes(legacy_ai, 96).expect("render legacy ai");
    assert_eq!((legacy_bmp.width, legacy_bmp.height), (96, 96));
    let mid96 = ((48 * 96 + 48) * 4) as usize;
    assert!(legacy_bmp.pixels[mid96] > 220 && legacy_bmp.pixels[mid96 + 2] < 30);
}

#[test]
fn eps_decodes_dos_tiff_epsi_pure_vector_and_aborts_infinite_loop() {
    ensure_test_codecs_dir();

    // 1. DOS EPS with TIFF preview
    let tiff = encode_tiff_rgb(16, 12, &[40u8, 120, 220].repeat(16 * 12));
    let dos_eps = make_dos_eps_with_tiff(&tiff);
    let dos_bmp = eps::decode_bytes(&dos_eps, 128).expect("decode dos eps tiff");
    assert_eq!((dos_bmp.width, dos_bmp.height), (16, 12));

    // 2. ASCII EPSI preview
    let epsi_bmp = eps::decode_bytes(&make_epsi(), 128).expect("decode epsi");
    assert_eq!((epsi_bmp.width, epsi_bmp.height), (8, 2));

    // 3. Pure vector PostScript EPS without embedded preview (green square)
    let ps_bmp = eps::decode_bytes(&make_pure_vector_eps(), 96).expect("decode pure vector eps");
    assert_eq!((ps_bmp.width, ps_bmp.height), (96, 96));
    let mid = ((48 * 96 + 48) * 4) as usize;
    assert!(ps_bmp.pixels[mid + 1] > 220);

    // 4. Adversarial infinite-loop EPS must terminate cleanly with Err
    let loop_eps = b"%!PS-Adobe-3.0 EPSF-3.0\n%%BoundingBox: 0 0 64 64\n{ } loop\n%%EOF\n";
    assert!(eps::decode_bytes(loop_eps, 96).is_err());
}

#[test]
fn indd_idml_xd_and_zip_bomb_protection() {
    let jpeg = encode_jpeg_rgb(16, 12, &[10u8, 180, 220].repeat(16 * 12));
    let indd = make_indd_with_xmp_jpeg(&jpeg);
    let indd_bmp = indd_xd::decode_indd_bytes(&indd).expect("decode indd");
    assert_eq!((indd_bmp.width, indd_bmp.height), (16, 12));

    let xmp_xml = format!(
        "<?xpacket?><x:xmpmeta><xmpGImg:image>{}</xmpGImg:image></x:xmpmeta>",
        base64::Engine::encode(&base64::engine::general_purpose::STANDARD, &jpeg)
    );
    let idml = make_zip_with_entries(&[
        ("META-INF/metadata.xml", xmp_xml.as_bytes(), CompressionMethod::Deflated),
    ]);
    let idml_bmp = indd_xd::decode_idml_bytes(&idml).expect("decode idml");
    assert_eq!((idml_bmp.width, idml_bmp.height), (16, 12));

    let png = encode_png_rgba(16, 16, &[20u8, 200, 90, 255].repeat(16 * 16));
    let xd = make_zip_with_entries(&[("thumbnail.png", &png, CompressionMethod::Stored)]);
    let xd_bmp = indd_xd::decode_xd_bytes(&xd).expect("decode xd");
    assert_eq!((xd_bmp.width, xd_bmp.height), (16, 16));

    // Zip bomb (> 16 MiB decompressed payload)
    let bomb_payload = vec![0u8; 17 * 1024 * 1024];
    let xd_bomb = make_zip_with_entries(&[
        ("thumbnail.png", &bomb_payload, CompressionMethod::Deflated),
    ]);
    assert!(indd_xd::decode_xd_bytes(&xd_bomb).is_err());
}

#[test]
fn svg_svgz_and_external_href_blocked() {
    let raw_svg = br##"<svg xmlns="http://www.w3.org/2000/svg" width="64" height="64"><rect width="64" height="64" fill="#ff0000"/></svg>"##;
    let svg_bmp = svg::decode_bytes(raw_svg, 128).expect("decode svg");
    assert_eq!((svg_bmp.width, svg_bmp.height), (128, 128));
    assert_eq!(svg_bmp.pixels[0], 255);
    assert_eq!(svg_bmp.pixels[1], 0);

    let mut gz = GzEncoder::new(Vec::new(), GzCompression::default());
    gz.write_all(raw_svg).expect("gz write");
    let svgz = gz.finish().expect("gz finish");
    let svgz_bmp = svg::decode_bytes(&svgz, 64).expect("decode svgz");
    assert_eq!((svgz_bmp.width, svgz_bmp.height), (64, 64));

    // Malicious external file href must not fail or read external file
    let hostile_svg = br##"<svg xmlns="http://www.w3.org/2000/svg" width="32" height="32"><image href="file:///C:/Windows/win.ini" width="32" height="32"/><rect width="32" height="32" fill="#00ff00"/></svg>"##;
    let safe_bmp = svg::decode_bytes(hostile_svg, 64).expect("safe svg with blocked external href");
    assert_eq!((safe_bmp.width, safe_bmp.height), (64, 64));
    assert_eq!(safe_bmp.pixels[1], 255);
}

#[test]
fn cdr_affinity_and_raw_decode_with_exif_orientation() {
    // 1. CDR ZIP & RIFF DISP
    let png = encode_png_rgba(16, 12, &[50u8, 90, 210, 255].repeat(16 * 12));
    let cdr_zip = make_zip_with_entries(&[
        ("content/riffData.cdr", b"RIFF\x04\x00\x00\x00CDRG", CompressionMethod::Stored),
        ("previews/thumbnail.png", &png, CompressionMethod::Deflated),
    ]);
    let cdr_zip_bmp = cdr::decode_bytes(&cdr_zip).expect("decode cdr zip");
    assert_eq!((cdr_zip_bmp.width, cdr_zip_bmp.height), (16, 12));

    let cdr_riff = make_cdr_riff_disp(16, 10);
    let cdr_riff_bmp = cdr::decode_bytes(&cdr_riff).expect("decode cdr riff disp");
    assert_eq!((cdr_riff_bmp.width, cdr_riff_bmp.height), (16, 10));

    // 2. Affinity container
    let aff = make_affinity_with_png(&png);
    let aff_bmp = affinity::decode_bytes(&aff).expect("decode affinity");
    assert_eq!((aff_bmp.width, aff_bmp.height), (16, 12));

    // 3. RAW (DNG container with 16x8 JPEG and Orientation=6 -> rotated to 8x16!)
    let raw_jpeg = encode_jpeg_rgb(16, 8, &[20u8, 140, 230].repeat(16 * 8));
    let dng = make_synthetic_dng_with_jpeg(16, 8, 6, &raw_jpeg);
    let raw_bmp = raw::decode_bytes(&dng, 128).expect("decode raw dng");
    assert_eq!((raw_bmp.width, raw_bmp.height), (8, 16));
}

#[test]
fn com_class_factory_and_thumbnail_provider_lifecycle_across_all_10_clsids() {
    ensure_test_codecs_dir();

    let png = encode_png_rgba(24, 16, &[10u8, 160, 220, 255].repeat(24 * 16));
    let jpeg = encode_jpeg_rgb(24, 16, &[200u8, 60, 30].repeat(24 * 16));
    let psd = {
        let mut b = PsdBuilder::new(16, 16);
        b.composite(PixelData::Rgba8([100u8, 150, 200, 255].repeat(16 * 16)));
        b.to_bytes().expect("psd")
    };
    let pdf = make_minimal_pdf();
    let eps = make_pure_vector_eps();
    let indd = make_indd_with_xmp_jpeg(&jpeg);
    let xd = make_zip_with_entries(&[("thumbnail.png", &png, CompressionMethod::Stored)]);
    let svg_doc = br##"<svg xmlns="http://www.w3.org/2000/svg" width="32" height="32"><circle cx="16" cy="16" r="14" fill="blue"/></svg>"##.to_vec();
    let cdr_doc = make_cdr_riff_disp(16, 16);
    let aff_doc = make_affinity_with_png(&png);
    let dng_doc = make_synthetic_dng_with_jpeg(24, 16, 1, &jpeg);

    let cases: &[(CodecKind, &[u8])] = &[
        (CodecKind::PsdPsb, &psd),
        (CodecKind::Pdf, &pdf),
        (CodecKind::Illustrator, &pdf),
        (CodecKind::Eps, &eps),
        (CodecKind::InDesign, &indd),
        (CodecKind::AdobeXd, &xd),
        (CodecKind::Svg, &svg_doc),
        (CodecKind::CorelDraw, &cdr_doc),
        (CodecKind::Affinity, &aff_doc),
        (CodecKind::CameraRaw, &dng_doc),
    ];

    assert_eq!(WinThumbsCodecs::can_unload_now(0, 0, false), S_OK);
    assert_eq!(
        WinThumbsCodecs::can_unload_now(0, 0, true),
        windows::Win32::Foundation::S_FALSE
    );

    // Unknown CLSID must fail cleanly.
    let unknown_clsid = windows::core::GUID::from_u128(0xdeadbeef_0000_0000_0000_000000000000);
    let mut null_ptr: *mut core::ffi::c_void = core::ptr::null_mut();
    assert_eq!(
        unsafe { DllGetClassObject(&unknown_clsid, &IClassFactory::IID, &mut null_ptr) },
        CLASS_E_CLASSNOTAVAILABLE
    );

    for &(kind, bytes) in cases {
        let clsid = kind.clsid();
        let mut factory_ptr: *mut core::ffi::c_void = core::ptr::null_mut();
        let hr = unsafe { DllGetClassObject(&clsid, &IClassFactory::IID, &mut factory_ptr) };
        assert_eq!(hr, S_OK, "DllGetClassObject failed for {kind:?}");
        let factory: IClassFactory = unsafe { IClassFactory::from_raw(factory_ptr) };

        let provider: IThumbnailProvider =
            unsafe { factory.CreateInstance(None) }.expect("CreateInstance IThumbnailProvider");
        let init: IInitializeWithStream = provider.cast().expect("QI IInitializeWithStream");

        let stream = make_stream_from_bytes(bytes);
        unsafe { init.Initialize(&stream, 0) }.expect("IInitializeWithStream::Initialize");

        let mut hbmp = HBITMAP::default();
        let mut alpha = WTS_ALPHATYPE::default();
        unsafe { provider.GetThumbnail(128, &mut hbmp, &mut alpha) }
            .unwrap_or_else(|e| panic!("GetThumbnail failed for {kind:?}: {e}"));
        assert!(!hbmp.is_invalid(), "HBITMAP invalid for {kind:?}");

        let mut bm = BITMAP::default();
        let obj_bytes = unsafe {
            GetObjectW(
                HGDIOBJ(hbmp.0),
                std::mem::size_of::<BITMAP>() as i32,
                Some((&mut bm as *mut BITMAP).cast()),
            )
        };
        assert!(obj_bytes > 0 && bm.bmWidth > 0 && bm.bmHeight > 0);
        assert!(bm.bmWidth <= 128 && bm.bmHeight <= 128);
        assert_eq!(bm.bmBitsPixel, 32);

        unsafe {
            let _ = DeleteObject(HGDIOBJ(hbmp.0));
        }

        // Verify bitmap::to_hbitmap consistency and clean COM teardown
        drop(init);
        drop(provider);
        drop(factory);
    }

    assert_eq!(
        WinThumbsCodecs::OBJECT_COUNT.load(std::sync::atomic::Ordering::Acquire),
        0
    );
    assert_eq!(
        WinThumbsCodecs::LOCK_COUNT.load(std::sync::atomic::Ordering::Acquire),
        0
    );
    assert_eq!(
        unsafe { DllCanUnloadNow() },
        windows::Win32::Foundation::S_FALSE
    );
    let _ = bitmap::clamp_cx(256);
}

#[test]
fn stream_scan_for_bounded_tag_accepts_valid_payload_near_limit_with_trailing_data() {
    const MAX_PAYLOAD: usize = 512 * 1024;
    let payload = vec![b'A'; MAX_PAYLOAD - 16];
    let mut bytes = vec![0u8; 64 * 1024];
    bytes.extend_from_slice(b"<xmpGImg:image>");
    bytes.extend_from_slice(&payload);
    bytes.extend_from_slice(b"</xmpGImg:image>");
    bytes.extend(std::iter::repeat_n(b'Z', 200 * 1024));

    let stream = make_stream_from_bytes(&bytes);
    let reader = StreamReader::open(&stream).expect("open stream");
    let found = reader
        .scan_for_bounded_tag(
            bytes.len() as u64,
            b"<xmpGImg:image>",
            b"</xmpGImg:image>",
            MAX_PAYLOAD,
        )
        .expect("scan valid bounded tag near limit");
    assert_eq!(found, Some(payload));
}

#[test]
fn pdf_progressive_render_aborts_when_timeout_exceeded() {
    ensure_test_codecs_dir();
    let pdf = make_minimal_pdf();
    let err = pdf_ai::render_pdf_bytes_with_timeout(&pdf, 128, Duration::ZERO)
        .expect_err("expected progressive PDF render timeout");
    assert!(
        err.to_ascii_lowercase().contains("timed out"),
        "unexpected error: {err}"
    );
}

fn png_crc32(data: &[u8]) -> u32 {
    let mut crc = 0xFFFF_FFFFu32;
    for &b in data {
        crc ^= u32::from(b);
        for _ in 0..8 {
            let mask = (crc & 1).wrapping_neg();
            crc = (crc >> 1) ^ (0xEDB8_8320u32 & mask);
        }
    }
    !crc
}

fn make_ihdr_bomb_png(width: u32, height: u32) -> Vec<u8> {
    let mut out = vec![0x89, b'P', b'N', b'G', 0x0D, 0x0A, 0x1A, 0x0A];
    let mut ihdr = Vec::with_capacity(17);
    ihdr.extend_from_slice(b"IHDR");
    ihdr.extend_from_slice(&width.to_be_bytes());
    ihdr.extend_from_slice(&height.to_be_bytes());
    ihdr.extend_from_slice(&[8, 6, 0, 0, 0]);
    out.extend_from_slice(&13u32.to_be_bytes());
    out.extend_from_slice(&ihdr);
    out.extend_from_slice(&png_crc32(&ihdr).to_be_bytes());
    out.extend_from_slice(&0u32.to_be_bytes());
    out.extend_from_slice(b"IEND");
    out.extend_from_slice(&png_crc32(b"IEND").to_be_bytes());
    out
}

#[test]
fn bitmap_decode_image_capped_rejects_oversized_png_dimensions() {
    let bomb_png = make_ihdr_bomb_png(20_000, 20_000);
    assert!(
        bitmap::decode_image_capped(
            &bomb_png,
            Some(image::ImageFormat::Png),
            bitmap::default_image_limits(),
        )
        .is_err()
    );

    let xd_bomb = make_zip_with_entries(&[("thumbnail.png", &bomb_png, CompressionMethod::Stored)]);
    assert!(indd_xd::decode_xd_bytes(&xd_bomb).is_err());
}

#[test]
fn idml_multi_entry_zip_bomb_respects_32mib_cumulative_budget() {
    let big_xml = vec![b' '; 12 * 1024 * 1024];
    let idml = make_zip_with_entries(&[
        ("Spreads/Spread_1.xml", &big_xml, CompressionMethod::Deflated),
        ("Spreads/Spread_2.xml", &big_xml, CompressionMethod::Deflated),
        ("Spreads/Spread_3.xml", &big_xml, CompressionMethod::Deflated),
    ]);
    let err = indd_xd::decode_idml_bytes(&idml).expect_err("expected 32 MiB IDML cumulative budget failure");
    assert!(
        err.to_ascii_lowercase().contains("cumulative") || err.contains("32 MiB"),
        "unexpected error: {err}"
    );
}

#[test]
fn psd_32bit_oversized_byte_budget_rejected_without_oom() {
    assert!(psd_psb::exceeds_composite_byte_budget(4096, 4096, 5, 32));
    assert!(!psd_psb::exceeds_composite_byte_budget(256, 256, 4, 8));

    let mut hostile = vec![0u8; 64];
    hostile[..4].copy_from_slice(b"8BPS");
    hostile[4..6].copy_from_slice(&1u16.to_be_bytes());
    hostile[12..14].copy_from_slice(&5u16.to_be_bytes());
    hostile[14..18].copy_from_slice(&4096u32.to_be_bytes());
    hostile[18..22].copy_from_slice(&4096u32.to_be_bytes());
    hostile[22..24].copy_from_slice(&32u16.to_be_bytes());
    hostile[24..26].copy_from_slice(&4u16.to_be_bytes()); // CMYK
    assert!(psd_psb::decode_bytes(&hostile, 256).is_err());
}

#[test]
fn epsi_oversized_dimensions_rejected_cleanly() {
    let over_pixels = craft_eps::Bitmap {
        width: 5_000,
        height: 5_000,
        gray: Vec::new(),
    };
    let err = eps::epsi_to_bitmap(over_pixels).expect_err("expected EPSI pixel cap rejection");
    assert!(
        err.to_ascii_lowercase().contains("limit") || err.to_ascii_lowercase().contains("overflow"),
        "unexpected EPSI error: {err}"
    );

    let overflow_dims = craft_eps::Bitmap {
        width: u32::MAX,
        height: 2,
        gray: Vec::new(),
    };
    assert!(eps::epsi_to_bitmap(overflow_dims).is_err());
}

#[test]
fn svg_blocks_nested_svg_data_uri_and_oversized_data_uri() {
    use base64::Engine;

    let nested_svg = br##"<svg xmlns="http://www.w3.org/2000/svg" width="32" height="32"><rect width="32" height="32" fill="#00ff00"/></svg>"##;
    let nested_b64 = base64::engine::general_purpose::STANDARD.encode(nested_svg);
    let outer_svg = format!(
        r##"<svg xmlns="http://www.w3.org/2000/svg" width="32" height="32"><rect width="32" height="32" fill="#ff0000"/><image href="data:image/svg+xml;base64,{nested_b64}" width="32" height="32"/></svg>"##
    );
    let bmp = svg::decode_bytes(outer_svg.as_bytes(), 32).expect("svg renders without nested sub-svg");
    assert_eq!((bmp.pixels[0], bmp.pixels[1], bmp.pixels[2]), (255, 0, 0));

    let oversized_png = vec![0u8; 4 * 1024 * 1024 + 64];
    let oversized_b64 = base64::engine::general_purpose::STANDARD.encode(&oversized_png);
    let capped_svg = format!(
        r##"<svg xmlns="http://www.w3.org/2000/svg" width="32" height="32"><rect width="32" height="32" fill="#0000ff"/><image href="data:image/png;base64,{oversized_b64}" width="32" height="32"/></svg>"##
    );
    let bmp_capped = svg::decode_bytes(capped_svg.as_bytes(), 32).expect("svg drops >4MiB data uri");
    assert_eq!((bmp_capped.pixels[0], bmp_capped.pixels[1], bmp_capped.pixels[2]), (0, 0, 255));
}

#[test]
fn svg_rejects_svgz_bomb_over_32mib() {
    let huge_svg_body = vec![b' '; 33 * 1024 * 1024];
    let mut gz = GzEncoder::new(Vec::new(), GzCompression::fast());
    gz.write_all(b"<svg xmlns=\"http://www.w3.org/2000/svg\">")
        .expect("gz header");
    gz.write_all(&huge_svg_body).expect("gz body");
    gz.write_all(b"</svg>").expect("gz tail");
    let svgz = gz.finish().expect("gz finish");

    let err = svg::decode_bytes(&svgz, 64).expect_err("expected SVGZ 32 MiB bomb rejection");
    assert!(err.contains("32 MiB"), "unexpected error: {err}");
}

#[test]
fn com_negative_contracts_return_standard_hresults() {
    use std::sync::atomic::Ordering;

    let clsid = CodecKind::Svg.clsid();
    assert_eq!(
        unsafe { DllGetClassObject(&clsid, &IClassFactory::IID, core::ptr::null_mut()) },
        E_POINTER
    );

    let mut out_ptr: *mut core::ffi::c_void = core::ptr::null_mut();
    assert_eq!(
        unsafe { DllGetClassObject(core::ptr::null(), &IClassFactory::IID, &mut out_ptr) },
        E_INVALIDARG
    );
    assert_eq!(
        unsafe { DllGetClassObject(&clsid, core::ptr::null(), &mut out_ptr) },
        E_INVALIDARG
    );

    let mut factory_ptr: *mut core::ffi::c_void = core::ptr::null_mut();
    assert_eq!(
        unsafe { DllGetClassObject(&clsid, &IClassFactory::IID, &mut factory_ptr) },
        S_OK
    );
    let factory: IClassFactory = unsafe { IClassFactory::from_raw(factory_ptr) };

    let raw_factory_vtable = Interface::vtable(&factory);
    let hr_null_ppv = unsafe {
        (raw_factory_vtable.CreateInstance)(
            factory.as_raw(),
            core::ptr::null_mut(),
            &IThumbnailProvider::IID,
            core::ptr::null_mut(),
        )
    };
    assert_eq!(hr_null_ppv, E_POINTER);

    let mut tmp_obj: *mut core::ffi::c_void = core::ptr::null_mut();
    let hr_null_riid = unsafe {
        (raw_factory_vtable.CreateInstance)(
            factory.as_raw(),
            core::ptr::null_mut(),
            core::ptr::null(),
            &mut tmp_obj,
        )
    };
    assert_eq!(hr_null_riid, E_INVALIDARG);

    let outer: windows::core::IUnknown = factory.cast().expect("IUnknown");
    let err_agg = unsafe { factory.CreateInstance::<_, IThumbnailProvider>(&outer) }
        .expect_err("expected CLASS_E_NOAGGREGATION");
    assert_eq!(err_agg.code(), CLASS_E_NOAGGREGATION);

    let before_locks = LOCK_COUNT.load(Ordering::Acquire);
    unsafe { factory.LockServer(true) }.expect("LockServer(true)");
    assert_eq!(LOCK_COUNT.load(Ordering::Acquire), before_locks + 1);
    unsafe { factory.LockServer(false) }.expect("LockServer(false)");
    assert_eq!(LOCK_COUNT.load(Ordering::Acquire), before_locks);

    let zero_counter = std::sync::atomic::AtomicU32::new(0);
    dec_saturating(&zero_counter);
    assert_eq!(zero_counter.load(Ordering::Acquire), 0);

    let provider: IThumbnailProvider =
        unsafe { factory.CreateInstance(None) }.expect("CreateInstance IThumbnailProvider");
    let raw_prov_vtable = Interface::vtable(&provider);
    let mut hbmp = HBITMAP::default();
    let mut alpha = WTS_ALPHATYPE::default();

    let uninit_err = unsafe { provider.GetThumbnail(128, &mut hbmp, &mut alpha) }
        .expect_err("expected E_UNEXPECTED before Initialize");
    assert_eq!(uninit_err.code(), E_UNEXPECTED);

    assert_eq!(
        unsafe {
            (raw_prov_vtable.GetThumbnail)(provider.as_raw(), 128, core::ptr::null_mut(), &mut alpha)
        },
        E_POINTER
    );
    assert_eq!(
        unsafe {
            (raw_prov_vtable.GetThumbnail)(provider.as_raw(), 128, &mut hbmp, core::ptr::null_mut())
        },
        E_POINTER
    );

    let init: IInitializeWithStream = provider.cast().expect("IInitializeWithStream");
    let raw_init_vtable = Interface::vtable(&init);
    assert_eq!(
        unsafe { (raw_init_vtable.Initialize)(init.as_raw(), core::ptr::null_mut(), 0) },
        E_POINTER
    );

    let stream = make_stream_from_bytes(b"<svg xmlns=\"http://www.w3.org/2000/svg\"/>");
    unsafe { init.Initialize(&stream, 0) }.expect("first Initialize");
    let double_init_err = unsafe { init.Initialize(&stream, 0) }
        .expect_err("expected E_UNEXPECTED on double Initialize");
    assert_eq!(double_init_err.code(), E_UNEXPECTED);
}

#[implement(IStream)]
struct SpyStream {
    data: Vec<u8>,
    pos: std::sync::Mutex<usize>,
    bytes_read: AtomicU64,
    seek_zero_calls: AtomicUsize,
}

impl SpyStream {
    fn new(data: Vec<u8>) -> Self {
        Self {
            data,
            pos: std::sync::Mutex::new(0),
            bytes_read: AtomicU64::new(0),
            seek_zero_calls: AtomicUsize::new(0),
        }
    }

    fn total_bytes_read(&self) -> u64 {
        self.bytes_read.load(Ordering::Acquire)
    }

    fn seek_zero_count(&self) -> usize {
        self.seek_zero_calls.load(Ordering::Acquire)
    }
}

impl ISequentialStream_Impl for SpyStream_Impl {
    fn Read(&self, pv: *mut core::ffi::c_void, cb: u32, pcbread: *mut u32) -> HRESULT {
        if pv.is_null() {
            return E_POINTER;
        }
        let mut guard = self.pos.lock().unwrap_or_else(|e| e.into_inner());
        let avail = self.data.len().saturating_sub(*guard);
        let n = (cb as usize).min(avail);
        if n > 0 {
            unsafe {
                core::ptr::copy_nonoverlapping(self.data[*guard..].as_ptr(), pv.cast::<u8>(), n);
            }
            *guard += n;
            self.bytes_read.fetch_add(n as u64, Ordering::Relaxed);
        }
        if !pcbread.is_null() {
            unsafe { *pcbread = n as u32 };
        }
        if n < cb as usize { S_FALSE } else { S_OK }
    }

    fn Write(&self, _pv: *const core::ffi::c_void, _cb: u32, _pcbwritten: *mut u32) -> HRESULT {
        E_NOTIMPL
    }
}

impl IStream_Impl for SpyStream_Impl {
    fn Seek(
        &self,
        dlibmove: i64,
        dworigin: STREAM_SEEK,
        plibnewposition: *mut u64,
    ) -> WinResult<()> {
        let mut guard = self.pos.lock().unwrap_or_else(|e| e.into_inner());
        let base: i128 = match dworigin {
            STREAM_SEEK_SET => 0,
            STREAM_SEEK_CUR => *guard as i128,
            STREAM_SEEK_END => self.data.len() as i128,
            _ => return Err(E_INVALIDARG.into()),
        };
        let target = base + i128::from(dlibmove);
        if target < 0 || target > self.data.len() as i128 {
            return Err(E_INVALIDARG.into());
        }
        if dworigin == STREAM_SEEK_SET && dlibmove == 0 {
            self.seek_zero_calls.fetch_add(1, Ordering::Relaxed);
        }
        *guard = target as usize;
        if !plibnewposition.is_null() {
            unsafe { *plibnewposition = *guard as u64 };
        }
        Ok(())
    }

    fn SetSize(&self, _libnewsize: u64) -> WinResult<()> {
        Err(E_NOTIMPL.into())
    }

    fn CopyTo(
        &self,
        _pstm: Ref<'_, IStream>,
        _cb: u64,
        _pcbread: *mut u64,
        _pcbwritten: *mut u64,
    ) -> WinResult<()> {
        Err(E_NOTIMPL.into())
    }

    fn Commit(&self, _grfcommitflags: &STGC) -> WinResult<()> {
        Err(E_NOTIMPL.into())
    }

    fn Revert(&self) -> WinResult<()> {
        Err(E_NOTIMPL.into())
    }

    fn LockRegion(&self, _liboffset: u64, _cb: u64, _dwlocktype: &LOCKTYPE) -> WinResult<()> {
        Err(E_NOTIMPL.into())
    }

    fn UnlockRegion(&self, _liboffset: u64, _cb: u64, _dwlocktype: u32) -> WinResult<()> {
        Err(E_NOTIMPL.into())
    }

    fn Stat(&self, pstatstg: *mut STATSTG, _grfstatflag: &STATFLAG) -> WinResult<()> {
        if pstatstg.is_null() {
            return Err(E_POINTER.into());
        }
        unsafe {
            *pstatstg = STATSTG {
                cbSize: self.data.len() as u64,
                ..Default::default()
            };
        }
        Ok(())
    }

    fn Clone(&self) -> WinResult<IStream> {
        Err(E_NOTIMPL.into())
    }
}

fn make_indd_with_tag(tag_name: &str, padding_bytes: usize, jpeg: &[u8]) -> Vec<u8> {
    use base64::Engine;
    let b64 = base64::engine::general_purpose::STANDARD.encode(jpeg);
    let mut out = vec![0u8; padding_bytes];
    out.extend_from_slice(b"<?xpacket begin=\"\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?>");
    out.extend_from_slice(format!("<{tag_name}>").as_bytes());
    out.extend_from_slice(b64.as_bytes());
    out.extend_from_slice(format!("</{tag_name}><?xpacket end=\"w\"?>").as_bytes());
    out
}

fn gdi_bitmap_is_alive(hbmp: HBITMAP) -> bool {
    if hbmp.is_invalid() {
        return false;
    }
    let mut bm = BITMAP::default();
    let res = unsafe {
        GetObjectW(
            HGDIOBJ(hbmp.0),
            std::mem::size_of::<BITMAP>() as i32,
            Some((&mut bm as *mut BITMAP).cast()),
        )
    };
    res > 0
}

fn create_test_dib(width: i32, height: i32) -> HBITMAP {
    let bmi = BITMAPINFO {
        bmiHeader: BITMAPINFOHEADER {
            biSize: std::mem::size_of::<BITMAPINFOHEADER>() as u32,
            biWidth: width,
            biHeight: -height,
            biPlanes: 1,
            biBitCount: 32,
            biCompression: BI_RGB.0,
            ..Default::default()
        },
        ..Default::default()
    };
    let mut bits = core::ptr::null_mut();
    unsafe { CreateDIBSection(None, &bmi, DIB_RGB_COLORS, &mut bits, None, 0) }
        .expect("CreateDIBSection")
}

#[test]
fn indd_single_pass_xmp_scan_handles_both_prefixes_without_rewinding() {
    let jpeg = encode_jpeg_rgb(16, 12, &[40u8, 120, 210].repeat(16 * 12));

    // Place payloads well past the 256 KiB chunk boundary and test both prefixes.
    for tag in ["xmpGImg:image", "xapGImg:image"] {
        let indd = make_indd_with_tag(tag, 300 * 1024, &jpeg);
        let spy = SpyStream::new(indd.clone());
        let stream: IStream = spy.into();
        let impl_ref: &SpyStream = unsafe { windows::core::AsImpl::as_impl(&stream) };

        let bmp = indd_xd::decode_indd_or_idml_stream(&stream)
            .unwrap_or_else(|e| panic!("single-pass INDD decode failed for {tag}: {e}"));
        assert_eq!((bmp.width, bmp.height), (16, 12));

        // 4-byte prefix read + single forward scan => at most 2 seeks to 0 and 1 pass of bytes.
        assert_eq!(
            impl_ref.seek_zero_count(),
            2,
            "expected single stream scan for {tag}"
        );
        assert!(
            impl_ref.total_bytes_read() <= indd.len() as u64 + 4,
            "stream scanned more than once for {tag}: read {} vs len {}",
            impl_ref.total_bytes_read(),
            indd.len()
        );

        let slice_bmp = indd_xd::decode_indd_bytes(&indd)
            .unwrap_or_else(|e| panic!("slice INDD decode failed for {tag}: {e}"));
        assert_eq!((slice_bmp.width, slice_bmp.height), (16, 12));
    }

    // Corrupt <xmpGImg:image> followed by valid <xapGImg:image> in slice path.
    let mut fallback_slice = b"<xmpGImg:image>not-valid-base64!!!</xmpGImg:image>".to_vec();
    fallback_slice.extend_from_slice(&make_indd_with_tag("xapGImg:image", 128, &jpeg));
    let recovered = indd_xd::decode_indd_bytes(&fallback_slice).expect("fallback to xapGImg");
    assert_eq!((recovered.width, recovered.height), (16, 12));
}

#[test]
fn scoped_bitmap_handle_frees_hbmp_on_drop_and_unwind_unless_disarmed() {
    // 1. Normal scope drop deletes HBITMAP.
    let raw_drop = create_test_dib(8, 8);
    assert!(gdi_bitmap_is_alive(raw_drop));
    {
        let guard = bitmap::ScopedBitmapHandle::new(raw_drop);
        assert!(guard.is_valid());
        assert_eq!(guard.as_raw(), raw_drop);
    }
    assert!(
        !gdi_bitmap_is_alive(raw_drop),
        "ScopedBitmapHandle failed to delete HBITMAP on drop"
    );

    // 2. Panic/unwind deletes HBITMAP.
    let raw_panic = create_test_dib(8, 8);
    assert!(gdi_bitmap_is_alive(raw_panic));
    let caught = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let _guard = bitmap::ScopedBitmapHandle::new(raw_panic);
        panic!("simulated failure during DIB pixel copy");
    }));
    assert!(caught.is_err());
    assert!(
        !gdi_bitmap_is_alive(raw_panic),
        "ScopedBitmapHandle leaked HBITMAP across panic unwind"
    );

    // 3. into_raw() disarms guard so caller retains ownership.
    let raw_owned = create_test_dib(8, 8);
    let returned = {
        let guard = bitmap::ScopedBitmapHandle::new(raw_owned);
        guard.into_raw().expect("expected disarmed HBITMAP")
    };
    assert_eq!(returned, raw_owned);
    assert!(gdi_bitmap_is_alive(returned));
    unsafe {
        let _ = DeleteObject(HGDIOBJ(returned.0));
    }
    assert!(!gdi_bitmap_is_alive(returned));

    // 4. Invalid/null handle drops safely as a no-op.
    let empty = bitmap::ScopedBitmapHandle::new(HBITMAP::default());
    assert!(!empty.is_valid());
    drop(empty);
}

#[test]
fn overflow_and_clamp_cx_edge_cases_across_bitmap_raw_and_pdf() {
    ensure_test_codecs_dir();

    // clamp_cx bounds
    assert_eq!(bitmap::clamp_cx(0), 1);
    assert_eq!(bitmap::clamp_cx(1), 1);
    assert_eq!(bitmap::clamp_cx(256), 256);
    assert_eq!(bitmap::clamp_cx(u32::MAX), bitmap::MAX_THUMB_DIM);

    // bitmap overflow & dimension cap checks
    assert!(bitmap::validate_dimensions(u32::MAX, u32::MAX, 0).is_err());
    assert!(bitmap::validate_dimensions(0, 16, 0).is_err());
    assert!(bitmap::validate_dimensions(4, 4, 16).is_err());
    assert_eq!(bitmap::validate_dimensions(4, 4, 64).expect("valid dims"), 64);

    let oversized_bmp = bitmap::ThumbBitmap {
        width: bitmap::MAX_THUMB_DIM + 1,
        height: 1,
        pixels: vec![0u8; (bitmap::MAX_THUMB_DIM as usize + 1) * 4],
        layout: bitmap::PixelLayout::RgbaStraight,
        has_alpha: false,
    };
    assert!(bitmap::to_hbitmap(&oversized_bmp).is_err());

    // pdf_ai clamp_cx + checked_mul layout edge cases
    assert!(pdf_ai::checked_bgra_buffer_len(u32::MAX, u32::MAX).is_err());
    let (min_w, min_h, min_stride, min_len) =
        pdf_ai::compute_render_layout(100.0, 50.0, 0).expect("cx=0 clamps to 1");
    assert_eq!((min_w, min_h, min_stride, min_len), (1, 1, 4, 4));

    let (max_w, max_h, max_stride, max_len) =
        pdf_ai::compute_render_layout(100.0, 50.0, u32::MAX).expect("cx=MAX clamps to MAX_THUMB_DIM");
    assert_eq!(max_w, bitmap::MAX_THUMB_DIM);
    assert_eq!(max_h, bitmap::MAX_THUMB_DIM / 2);
    assert_eq!(max_stride, (max_w as usize) * 4);
    assert_eq!(max_len, max_stride * (max_h as usize));

    assert!(pdf_ai::compute_render_layout(f32::NAN, 100.0, 128).is_err());
    assert!(pdf_ai::compute_render_layout(0.0, 100.0, 128).is_err());

    let pdf = make_minimal_pdf();
    let pdf_min = pdf_ai::render_pdf_bytes(&pdf, 0).expect("render pdf cx=0");
    assert_eq!((pdf_min.width, pdf_min.height), (1, 1));
    let pdf_max = pdf_ai::render_pdf_bytes(&pdf, u32::MAX).expect("render pdf cx=u32::MAX");
    assert_eq!((pdf_max.width, pdf_max.height), (bitmap::MAX_THUMB_DIM, bitmap::MAX_THUMB_DIM));

    // raw checked_mul + clamp_cx edge cases
    assert!(raw::checked_jxl_rgba_len(u32::MAX, u32::MAX).is_err());
    assert!(raw::jxl_rgb_to_rgba_checked(bitmap::MAX_DECODE_DIM + 1, 1, 8, &[]).is_err());
    assert!(raw::jxl_rgb_to_rgba_checked(4, 4, 8, &[0u16; 3]).is_err());
    let jxl_rgba = raw::jxl_rgb_to_rgba_checked(2, 1, 10, &[0x3FF, 0x200, 0x000, 0x100, 0x3FF, 0x200])
        .expect("10-bit jxl rgb conversion");
    assert_eq!(jxl_rgba, vec![255, 128, 0, 255, 64, 255, 128, 255]);

    let raw_jpeg = encode_jpeg_rgb(32, 16, &[20u8, 140, 230].repeat(32 * 16));
    let dng = make_synthetic_dng_with_jpeg(32, 16, 1, &raw_jpeg);
    let raw_min = raw::decode_bytes(&dng, 0).expect("decode raw cx=0");
    assert_eq!((raw_min.width, raw_min.height), (1, 1));
    let raw_max = raw::decode_bytes(&dng, u32::MAX).expect("decode raw cx=u32::MAX");
    assert_eq!((raw_max.width, raw_max.height), (32, 16));
}
