#![allow(non_snake_case)]

pub mod bitmap;
pub(crate) mod com_provider;
pub mod decoders;
mod runtime;
pub mod stream;

use std::sync::atomic::Ordering;
use windows::Win32::Foundation::{
    CLASS_E_CLASSNOTAVAILABLE, E_INVALIDARG, E_POINTER, HMODULE, TRUE,
};
use windows::Win32::System::Com::IClassFactory;
use windows::Win32::System::LibraryLoader::DisableThreadLibraryCalls;
use windows::Win32::System::SystemServices::DLL_PROCESS_ATTACH;
use windows::core::{BOOL, GUID, HRESULT, Interface};

use com_provider::CodecClassFactory;
use runtime::GLOBAL_STATE_PINNED;

pub use runtime::{
    CodecKind, LOCK_COUNT, OBJECT_COUNT, can_unload_now, dec_saturating, dll_directory,
    is_module_pinned, pin_module_for_global_state, set_test_codecs_dir,
};

/// COM DLL entry point called by Windows when `WinThumbsCodecs.dll` is loaded or unloaded.
///
/// # Safety
/// `hinst_dll` must be a valid module handle supplied by the OS loader during `DllMain`
/// callbacks.
#[unsafe(no_mangle)]
pub unsafe extern "system" fn DllMain(
    hinst_dll: HMODULE,
    fdw_reason: u32,
    _lpv_reserved: *const core::ffi::c_void,
) -> BOOL {
    if fdw_reason == DLL_PROCESS_ATTACH {
        runtime::set_dll_module(hinst_dll);
        let _ = unsafe { DisableThreadLibraryCalls(hinst_dll) };
    }
    TRUE
}

/// COM class factory entry point for all thumbnail handler CLSIDs in `WinThumbsCodecs.dll`.
///
/// # Safety
/// If non-null, `rclsid` and `riid` must point to valid `GUID` values and `ppv` must point to
/// writable storage for a COM interface pointer.
#[unsafe(no_mangle)]
pub unsafe extern "system" fn DllGetClassObject(
    rclsid: *const GUID,
    riid: *const GUID,
    ppv: *mut *mut core::ffi::c_void,
) -> HRESULT {
    if ppv.is_null() {
        return E_POINTER;
    }
    unsafe { *ppv = core::ptr::null_mut() };

    if rclsid.is_null() || riid.is_null() {
        return E_INVALIDARG;
    }

    let result = std::panic::catch_unwind(|| {
        let clsid = unsafe { *rclsid };
        let Some(kind) = CodecKind::from_guid(&clsid) else {
            return CLASS_E_CLASSNOTAVAILABLE;
        };

        let factory: IClassFactory = CodecClassFactory::new(kind).into();
        unsafe { factory.query(riid, ppv) }
    });

    result.unwrap_or(windows::Win32::Foundation::E_FAIL)
}

/// Reports whether COM may safely unload `WinThumbsCodecs.dll`.
///
/// # Safety
/// Safe to call from any thread using atomic reference, lock, and module-pinning state.
#[unsafe(no_mangle)]
pub unsafe extern "system" fn DllCanUnloadNow() -> HRESULT {
    can_unload_now(
        OBJECT_COUNT.load(Ordering::Acquire),
        LOCK_COUNT.load(Ordering::Acquire),
        GLOBAL_STATE_PINNED.load(Ordering::Acquire),
    )
}
