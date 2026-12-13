use core::ffi::{c_char, c_int, c_uint, c_void};
use std::ptr;
use std::sync::Mutex;
use std::time::{Duration, Instant};

use windows::Win32::Foundation::{FreeLibrary, HMODULE};
use windows::Win32::System::Com::IStream;
use windows::Win32::System::LibraryLoader::{
    GetProcAddress, LOAD_LIBRARY_SEARCH_DEFAULT_DIRS, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR,
    LoadLibraryExW,
};
use windows::core::{HSTRING, PCSTR};

use crate::bitmap::{ThumbBitmap, clamp_cx, fit_dimensions};
use crate::runtime::{dll_directory, pin_module_for_global_state};
use crate::stream::{DEFAULT_MAX_STREAM_BYTES, StreamReader};

type FpdfDocument = *mut c_void;
type FpdfPage = *mut c_void;
type FpdfBitmap = *mut c_void;

const FPDF_ANNOT: c_int = 0x01;
const FPDF_PRINTING: c_int = 0x800;
const FPDF_BITMAP_BGRA: c_int = 4;
const FPDF_RENDER_TOBECONTINUED: c_int = 1;
const FPDF_RENDER_DONE: c_int = 2;
const DEFAULT_PDF_RENDER_TIMEOUT: Duration = Duration::from_secs(6);

#[repr(C)]
struct FpdfLibraryConfig {
    version: c_int,
    user_font_paths: *const *const c_char,
    isolate: *mut c_void,
    v8_embedder_slot: c_uint,
}

#[repr(C)]
struct IfsdkPause {
    version: c_int,
    need_to_pause_now: Option<unsafe extern "C" fn(*mut IfsdkPause) -> c_int>,
    user: *mut c_void,
}

struct RenderDeadline {
    deadline: Instant,
    timed_out: bool,
}

unsafe extern "C" fn pause_callback(p_this: *mut IfsdkPause) -> c_int {
    if p_this.is_null() {
        return 0;
    }
    let user = unsafe { (*p_this).user };
    if user.is_null() {
        return 0;
    }
    let state = unsafe { &mut *user.cast::<RenderDeadline>() };
    if Instant::now() >= state.deadline {
        state.timed_out = true;
        1
    } else {
        0
    }
}

struct PdfiumApi {
    _module: isize,
    init_with_config: unsafe extern "C" fn(*const FpdfLibraryConfig),
    load_mem_document: unsafe extern "C" fn(*const c_void, c_int, *const c_char) -> FpdfDocument,
    close_document: unsafe extern "C" fn(FpdfDocument),
    get_page_count: unsafe extern "C" fn(FpdfDocument) -> c_int,
    load_page: unsafe extern "C" fn(FpdfDocument, c_int) -> FpdfPage,
    close_page: unsafe extern "C" fn(FpdfPage),
    get_page_width_f: unsafe extern "C" fn(FpdfPage) -> f32,
    get_page_height_f: unsafe extern "C" fn(FpdfPage) -> f32,
    bitmap_create_ex:
        unsafe extern "C" fn(c_int, c_int, c_int, *mut c_void, c_int) -> FpdfBitmap,
    bitmap_fill_rect: unsafe extern "C" fn(FpdfBitmap, c_int, c_int, c_int, c_int, u32) -> c_int,
    render_page_bitmap_start: unsafe extern "C" fn(
        FpdfBitmap,
        FpdfPage,
        c_int,
        c_int,
        c_int,
        c_int,
        c_int,
        c_int,
        *mut IfsdkPause,
    ) -> c_int,
    render_page_continue: unsafe extern "C" fn(FpdfPage, *mut IfsdkPause) -> c_int,
    render_page_close: unsafe extern "C" fn(FpdfPage),
    bitmap_destroy: unsafe extern "C" fn(FpdfBitmap),
}

unsafe impl Send for PdfiumApi {}
unsafe impl Sync for PdfiumApi {}

static PDFIUM_STATE: Mutex<Option<PdfiumApi>> = Mutex::new(None);

struct ModuleGuard(Option<HMODULE>);
impl ModuleGuard {
    fn disarm(&mut self) {
        self.0 = None;
    }
}
impl Drop for ModuleGuard {
    fn drop(&mut self) {
        if let Some(hmod) = self.0.take()
            && !hmod.is_invalid()
        {
            unsafe {
                let _ = FreeLibrary(hmod);
            }
        }
    }
}

unsafe fn load_sym<T: Copy>(module: HMODULE, name: &core::ffi::CStr) -> Result<T, String> {
    let proc = unsafe { GetProcAddress(module, PCSTR(name.as_ptr().cast())) }
        .ok_or_else(|| format!("Missing PDFium symbol: {}", name.to_string_lossy()))?;
    // Safety: caller matches exact C ABI signature from fpdfview.h / fpdf_progressive.h.
    Ok(unsafe { std::mem::transmute_copy(&proc) })
}

fn ensure_pdfium_loaded(slot: &mut Option<PdfiumApi>) -> Result<&PdfiumApi, String> {
    if slot.is_none() {
        let dir = dll_directory()
            .ok_or_else(|| "Unable to resolve codecs directory for pdfium.dll".to_string())?;
        let dll_path = dir.join("pdfium.dll");
        if !dll_path.is_file() {
            return Err(format!("pdfium.dll not found at {}", dll_path.display()));
        }

        let wide_path = HSTRING::from(dll_path.as_os_str());
        let module = unsafe {
            LoadLibraryExW(
                &wide_path,
                None,
                LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS,
            )
            .map_err(|e| format!("Failed to load pdfium.dll: {e}"))?
        };
        let mut module_guard = ModuleGuard(Some(module));

        let api = unsafe {
            PdfiumApi {
                _module: module.0 as isize,
                init_with_config: load_sym(module, c"FPDF_InitLibraryWithConfig")?,
                load_mem_document: load_sym(module, c"FPDF_LoadMemDocument")?,
                close_document: load_sym(module, c"FPDF_CloseDocument")?,
                get_page_count: load_sym(module, c"FPDF_GetPageCount")?,
                load_page: load_sym(module, c"FPDF_LoadPage")?,
                close_page: load_sym(module, c"FPDF_ClosePage")?,
                get_page_width_f: load_sym(module, c"FPDF_GetPageWidthF")?,
                get_page_height_f: load_sym(module, c"FPDF_GetPageHeightF")?,
                bitmap_create_ex: load_sym(module, c"FPDFBitmap_CreateEx")?,
                bitmap_fill_rect: load_sym(module, c"FPDFBitmap_FillRect")?,
                render_page_bitmap_start: load_sym(module, c"FPDF_RenderPageBitmap_Start")?,
                render_page_continue: load_sym(module, c"FPDF_RenderPage_Continue")?,
                render_page_close: load_sym(module, c"FPDF_RenderPage_Close")?,
                bitmap_destroy: load_sym(module, c"FPDFBitmap_Destroy")?,
            }
        };

        pin_module_for_global_state();

        let config = FpdfLibraryConfig {
            version: 2,
            user_font_paths: ptr::null(),
            isolate: ptr::null_mut(),
            v8_embedder_slot: 0,
        };
        unsafe {
            (api.init_with_config)(&config);
        }
        module_guard.disarm();
        *slot = Some(api);
    }

    slot.as_ref()
        .ok_or_else(|| "PDFium initialization did not populate API table".to_string())
}

struct ScopedProgressiveRender<'a> {
    api: &'a PdfiumApi,
    page: FpdfPage,
}
impl Drop for ScopedProgressiveRender<'_> {
    fn drop(&mut self) {
        if !self.page.is_null() {
            unsafe { (self.api.render_page_close)(self.page) };
        }
    }
}

struct ScopedDoc<'a> {
    api: &'a PdfiumApi,
    doc: FpdfDocument,
}
impl Drop for ScopedDoc<'_> {
    fn drop(&mut self) {
        if !self.doc.is_null() {
            unsafe { (self.api.close_document)(self.doc) };
        }
    }
}

struct ScopedPage<'a> {
    api: &'a PdfiumApi,
    page: FpdfPage,
}
impl Drop for ScopedPage<'_> {
    fn drop(&mut self) {
        if !self.page.is_null() {
            unsafe { (self.api.close_page)(self.page) };
        }
    }
}

struct ScopedBitmap<'a> {
    api: &'a PdfiumApi,
    bmp: FpdfBitmap,
}
impl Drop for ScopedBitmap<'_> {
    fn drop(&mut self) {
        if !self.bmp.is_null() {
            unsafe { (self.api.bitmap_destroy)(self.bmp) };
        }
    }
}

pub fn decode_pdf_stream(stream: &IStream, cx: u32) -> Result<ThumbBitmap, String> {
    let reader = StreamReader::open(stream)?;
    let bytes = reader.read_all_capped(DEFAULT_MAX_STREAM_BYTES)?;
    render_pdf_bytes(&bytes, cx)
}

pub fn decode_ai_stream(stream: &IStream, cx: u32) -> Result<ThumbBitmap, String> {
    let reader = StreamReader::open(stream)?;
    let bytes = reader.read_all_capped(DEFAULT_MAX_STREAM_BYTES)?;
    decode_ai_bytes(&bytes, cx)
}

pub fn decode_ai_bytes(bytes: &[u8], cx: u32) -> Result<ThumbBitmap, String> {
    match craft_eps::sniff(bytes) {
        Some(s) if s.kind == craft_eps::Kind::Pdf => render_pdf_bytes(bytes, cx),
        Some(s) if matches!(s.kind, craft_eps::Kind::Eps | craft_eps::Kind::PostScript) => {
            super::eps::decode_bytes(bytes, cx)
        }
        _ => {
            if bytes.starts_with(b"%PDF-") {
                render_pdf_bytes(bytes, cx)
            } else {
                Err("Unrecognized Adobe Illustrator file format".to_string())
            }
        }
    }
}

pub fn render_pdf_bytes(bytes: &[u8], cx: u32) -> Result<ThumbBitmap, String> {
    render_pdf_bytes_with_timeout(bytes, cx, DEFAULT_PDF_RENDER_TIMEOUT)
}

pub fn checked_bgra_buffer_len(width: u32, height: u32) -> Result<(usize, usize), String> {
    let stride = (width as usize)
        .checked_mul(4)
        .ok_or_else(|| "Stride overflow".to_string())?;
    let buf_len = stride
        .checked_mul(height as usize)
        .ok_or_else(|| "Buffer length overflow".to_string())?;
    Ok((stride, buf_len))
}

pub fn compute_render_layout(
    raw_w: f32,
    raw_h: f32,
    cx: u32,
) -> Result<(u32, u32, usize, usize), String> {
    if !raw_w.is_finite() || !raw_h.is_finite() || raw_w <= 0.0 || raw_h <= 0.0 {
        return Err("Invalid PDF page dimensions".to_string());
    }
    let target_cx = clamp_cx(cx);
    // Scale page points up cleanly before fitting so small point pages render sharply at `target_cx`.
    let max_pt = f64::from(raw_w).max(f64::from(raw_h));
    let scale = f64::from(target_cx) / max_pt;
    let src_w = ((f64::from(raw_w) * scale).round().max(1.0)) as u32;
    let src_h = ((f64::from(raw_h) * scale).round().max(1.0)) as u32;
    let (dst_w, dst_h) = fit_dimensions(src_w, src_h, target_cx)?;
    let (stride, buf_len) = checked_bgra_buffer_len(dst_w, dst_h)?;
    Ok((dst_w, dst_h, stride, buf_len))
}

pub fn render_pdf_bytes_with_timeout(
    bytes: &[u8],
    cx: u32,
    timeout: Duration,
) -> Result<ThumbBitmap, String> {
    if bytes.is_empty() {
        return Err("Empty PDF buffer".to_string());
    }
    if timeout.is_zero() {
        return Err("PDF progressive render timed out".to_string());
    }
    let size_i32 =
        c_int::try_from(bytes.len()).map_err(|_| "PDF exceeds i32 size limit".to_string())?;
    let mut slot = PDFIUM_STATE.lock().unwrap_or_else(|e| e.into_inner());
    let api = ensure_pdfium_loaded(&mut slot)?;

    let doc = unsafe { (api.load_mem_document)(bytes.as_ptr().cast(), size_i32, ptr::null()) };
    if doc.is_null() {
        return Err("FPDF_LoadMemDocument failed".to_string());
    }
    let doc_guard = ScopedDoc { api, doc };

    let page_count = unsafe { (api.get_page_count)(doc_guard.doc) };
    if page_count <= 0 {
        return Err("PDF contains no pages".to_string());
    }

    let page = unsafe { (api.load_page)(doc_guard.doc, 0) };
    if page.is_null() {
        return Err("FPDF_LoadPage(0) failed".to_string());
    }
    let page_guard = ScopedPage { api, page };

    let raw_w = unsafe { (api.get_page_width_f)(page_guard.page) };
    let raw_h = unsafe { (api.get_page_height_f)(page_guard.page) };
    let (dst_w, dst_h, stride, buf_len) = compute_render_layout(raw_w, raw_h, cx)?;
    let dst_w_i32 = c_int::try_from(dst_w).map_err(|_| "PDF width exceeds c_int".to_string())?;
    let dst_h_i32 = c_int::try_from(dst_h).map_err(|_| "PDF height exceeds c_int".to_string())?;
    let stride_i32 = c_int::try_from(stride).map_err(|_| "PDF stride exceeds c_int".to_string())?;
    let mut buf = Vec::new();
    buf.try_reserve_exact(buf_len)
        .map_err(|_| "Out of memory allocating PDF render buffer".to_string())?;
    buf.resize(buf_len, 0);

    let bmp = unsafe {
        (api.bitmap_create_ex)(
            dst_w_i32,
            dst_h_i32,
            FPDF_BITMAP_BGRA,
            buf.as_mut_ptr().cast(),
            stride_i32,
        )
    };
    if bmp.is_null() {
        return Err("FPDFBitmap_CreateEx failed".to_string());
    }
    let bmp_guard = ScopedBitmap { api, bmp };

    unsafe {
        (api.bitmap_fill_rect)(bmp_guard.bmp, 0, 0, dst_w_i32, dst_h_i32, 0xFFFFFFFF);
    }

    let mut deadline_state = RenderDeadline {
        deadline: Instant::now() + timeout,
        timed_out: false,
    };
    let mut pause = IfsdkPause {
        version: 1,
        need_to_pause_now: Some(pause_callback),
        user: (&mut deadline_state as *mut RenderDeadline).cast(),
    };

    let mut status = unsafe {
        (api.render_page_bitmap_start)(
            bmp_guard.bmp,
            page_guard.page,
            0,
            0,
            dst_w_i32,
            dst_h_i32,
            0,
            FPDF_ANNOT | FPDF_PRINTING,
            &mut pause,
        )
    };
    let render_guard = ScopedProgressiveRender {
        api,
        page: page_guard.page,
    };

    while status == FPDF_RENDER_TOBECONTINUED {
        if deadline_state.timed_out || Instant::now() >= deadline_state.deadline {
            drop(render_guard);
            return Err("PDF progressive render timed out".to_string());
        }
        status = unsafe { (api.render_page_continue)(page_guard.page, &mut pause) };
    }

    if deadline_state.timed_out {
        drop(render_guard);
        return Err("PDF progressive render timed out".to_string());
    }

    if status != FPDF_RENDER_DONE {
        drop(render_guard);
        return Err(format!("PDFium progressive render failed with status {status}"));
    }

    drop(render_guard);
    drop(bmp_guard);
    drop(page_guard);
    drop(doc_guard);

    ThumbBitmap::from_bgra_premul(dst_w, dst_h, buf, false)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::bitmap::MAX_THUMB_DIM;

    #[test]
    fn compute_render_layout_clamps_cx_and_checks_overflow() {
        assert!(checked_bgra_buffer_len(u32::MAX, u32::MAX).is_err());
        assert!(compute_render_layout(0.0, 100.0, 128).is_err());
        assert!(compute_render_layout(100.0, f32::INFINITY, 128).is_err());

        let (min_w, min_h, min_stride, min_len) =
            compute_render_layout(10.0, 10.0, 0).expect("clamp cx=0");
        assert_eq!((min_w, min_h, min_stride, min_len), (1, 1, 4, 4));

        let (max_w, max_h, max_stride, max_len) =
            compute_render_layout(10.0, 5.0, u32::MAX).expect("clamp cx=MAX");
        assert_eq!((max_w, max_h), (MAX_THUMB_DIM, MAX_THUMB_DIM / 2));
        assert_eq!(max_stride, (MAX_THUMB_DIM as usize) * 4);
        assert_eq!(max_len, max_stride * ((MAX_THUMB_DIM / 2) as usize));
    }
}
