use std::path::PathBuf;
use std::sync::OnceLock;
use std::sync::atomic::{AtomicBool, AtomicIsize, AtomicU32, Ordering};
use windows::Win32::Foundation::{HMODULE, S_FALSE, S_OK};
use windows::Win32::System::LibraryLoader::{
    GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, GET_MODULE_HANDLE_EX_FLAG_PIN, GetModuleFileNameW,
    GetModuleHandleExW,
};
use windows::core::{GUID, HRESULT, PCWSTR};

static DLL_MODULE: AtomicIsize = AtomicIsize::new(0);
static TEST_CODECS_DIR: OnceLock<PathBuf> = OnceLock::new();
pub(crate) static GLOBAL_STATE_PINNED: AtomicBool = AtomicBool::new(false);
pub static OBJECT_COUNT: AtomicU32 = AtomicU32::new(0);
pub static LOCK_COUNT: AtomicU32 = AtomicU32::new(0);

pub(crate) fn set_dll_module(hinst_dll: HMODULE) {
    DLL_MODULE.store(hinst_dll.0 as isize, Ordering::Relaxed);
}

/// Pins `WinThumbsCodecs.dll` in the host process once any global state (`PDFIUM`, `FONT_DB`,
/// or `rayon` worker pools) is initialized so `CoFreeUnusedLibraries` cannot unload the DLL
/// while background native threads or C++ singletons are still live.
pub fn pin_module_for_global_state() {
    if GLOBAL_STATE_PINNED.swap(true, Ordering::AcqRel) {
        return;
    }

    if DLL_MODULE.load(Ordering::Relaxed) != 0 {
        let mut pinned = HMODULE::default();
        let addr = pin_module_for_global_state as *const () as *const u16;
        let _ = unsafe {
            GetModuleHandleExW(
                GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN,
                PCWSTR(addr),
                &mut pinned,
            )
        };
    }
}

pub fn is_module_pinned() -> bool {
    GLOBAL_STATE_PINNED.load(Ordering::Acquire)
}

pub fn can_unload_now(objects: u32, locks: u32, pinned: bool) -> HRESULT {
    if !pinned && objects == 0 && locks == 0 {
        S_OK
    } else {
        S_FALSE
    }
}

pub fn dec_saturating(counter: &AtomicU32) {
    let mut cur = counter.load(Ordering::Relaxed);
    while cur > 0 {
        match counter.compare_exchange_weak(cur, cur - 1, Ordering::Relaxed, Ordering::Relaxed) {
            Ok(_) => break,
            Err(next) => cur = next,
        }
    }
}

pub fn set_test_codecs_dir(dir: PathBuf) {
    if DLL_MODULE.load(Ordering::Relaxed) == 0 {
        let _ = TEST_CODECS_DIR.set(dir);
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum CodecKind {
    PsdPsb,
    Pdf,
    Illustrator,
    Eps,
    InDesign,
    AdobeXd,
    Svg,
    CorelDraw,
    Affinity,
    CameraRaw,
}

impl CodecKind {
    pub const CLSID_PSD_PSB: GUID = GUID::from_u128(0xa7f3c101_6b4e_4d28_9e15_8c4a2f01b301);
    pub const CLSID_PDF: GUID = GUID::from_u128(0xa7f3c102_6b4e_4d28_9e15_8c4a2f01b302);
    pub const CLSID_ILLUSTRATOR: GUID = GUID::from_u128(0xa7f3c103_6b4e_4d28_9e15_8c4a2f01b303);
    pub const CLSID_EPS: GUID = GUID::from_u128(0xa7f3c104_6b4e_4d28_9e15_8c4a2f01b304);
    pub const CLSID_INDESIGN: GUID = GUID::from_u128(0xa7f3c105_6b4e_4d28_9e15_8c4a2f01b305);
    pub const CLSID_ADOBE_XD: GUID = GUID::from_u128(0xa7f3c106_6b4e_4d28_9e15_8c4a2f01b306);
    pub const CLSID_SVG: GUID = GUID::from_u128(0xa7f3c107_6b4e_4d28_9e15_8c4a2f01b307);
    pub const CLSID_COREL_DRAW: GUID = GUID::from_u128(0xa7f3c108_6b4e_4d28_9e15_8c4a2f01b308);
    pub const CLSID_AFFINITY: GUID = GUID::from_u128(0xa7f3c109_6b4e_4d28_9e15_8c4a2f01b309);
    pub const CLSID_CAMERA_RAW: GUID = GUID::from_u128(0xa7f3c10a_6b4e_4d28_9e15_8c4a2f01b30a);

    pub const ALL: [CodecKind; 10] = [
        CodecKind::PsdPsb,
        CodecKind::Pdf,
        CodecKind::Illustrator,
        CodecKind::Eps,
        CodecKind::InDesign,
        CodecKind::AdobeXd,
        CodecKind::Svg,
        CodecKind::CorelDraw,
        CodecKind::Affinity,
        CodecKind::CameraRaw,
    ];

    pub const fn clsid(self) -> GUID {
        match self {
            CodecKind::PsdPsb => Self::CLSID_PSD_PSB,
            CodecKind::Pdf => Self::CLSID_PDF,
            CodecKind::Illustrator => Self::CLSID_ILLUSTRATOR,
            CodecKind::Eps => Self::CLSID_EPS,
            CodecKind::InDesign => Self::CLSID_INDESIGN,
            CodecKind::AdobeXd => Self::CLSID_ADOBE_XD,
            CodecKind::Svg => Self::CLSID_SVG,
            CodecKind::CorelDraw => Self::CLSID_COREL_DRAW,
            CodecKind::Affinity => Self::CLSID_AFFINITY,
            CodecKind::CameraRaw => Self::CLSID_CAMERA_RAW,
        }
    }

    pub fn from_guid(guid: &GUID) -> Option<Self> {
        Self::ALL.into_iter().find(|k| &k.clsid() == guid)
    }
}

pub fn dll_directory() -> Option<PathBuf> {
    let raw = DLL_MODULE.load(Ordering::Relaxed);
    if raw != 0 {
        let hmod = HMODULE(raw as *mut core::ffi::c_void);
        let mut buf = vec![0u16; 1024];
        let len = unsafe { GetModuleFileNameW(Some(hmod), &mut buf) } as usize;
        if len > 0 && len < buf.len() {
            let path = PathBuf::from(String::from_utf16_lossy(&buf[..len]));
            if let Some(parent) = path.parent() {
                return Some(parent.to_path_buf());
            }
        }
    }

    if let Some(dir) = TEST_CODECS_DIR.get()
        && dir.is_dir()
    {
        return Some(dir.clone());
    }

    if cfg!(debug_assertions) {
        let candidate = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
            .join("prebuilt")
            .join("win-x64");
        if candidate.is_dir() {
            return Some(candidate);
        }
    }

    None
}
