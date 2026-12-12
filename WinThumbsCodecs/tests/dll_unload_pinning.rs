use WinThumbsCodecs::{DllCanUnloadNow, decoders::svg, is_module_pinned};
use windows::Win32::Foundation::{S_FALSE, S_OK};

#[test]
fn dll_can_unload_now_returns_s_ok_before_global_init_and_s_false_after_pinning() {
    assert_eq!(unsafe { DllCanUnloadNow() }, S_OK);
    assert!(!is_module_pinned());

    let raw_svg = br##"<svg xmlns="http://www.w3.org/2000/svg" width="16" height="16"><rect width="16" height="16" fill="red"/></svg>"##;
    let bmp = svg::decode_bytes(raw_svg, 64).expect("decode svg");
    assert_eq!((bmp.width, bmp.height), (64, 64));

    assert!(is_module_pinned());
    assert_eq!(unsafe { DllCanUnloadNow() }, S_FALSE);
}
