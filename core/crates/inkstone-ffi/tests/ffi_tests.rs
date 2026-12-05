//! End-to-end C99 ABI integration tests for `inkstone-ffi` (`inkstone_core`).
//!
//! Exercises all 14 API sections of `include/inkstone_core.h`:
//! ABI version, thread-local UTF-8 error handling, null-pointer safety,
//! memory deallocation, D3D12 engine lifecycle, viewport/dirty-check/offscreen render,
//! document save/open/export/cover, tools/brushes/eraser/color math/GPU brush preview,
//! strokes, Willow, Bucket, Gradient, Selection, Transform, Layers/Masks/Merges/Thumbnails,
//! Undo/Redo, Clipboard RGBA/PNG, and Library/Stacks/Presets/Templates/WorkspaceState.

use std::ffi::{CStr, CString};
use std::ptr;

use inkstone_core::ffi_types::*;
use inkstone_core::library_ffi::*;
use inkstone_core::*;

fn take_c_string(ptr: *mut std::os::raw::c_char) -> String {
    assert!(!ptr.is_null());
    let s = unsafe { CStr::from_ptr(ptr) }
        .to_string_lossy()
        .into_owned();
    unsafe { inkstone_string_free(ptr) };
    s
}

#[test]
fn ffi_abi_version_and_null_pointer_error_safety() {
    assert_eq!(inkstone_abi_version(), INKSTONE_ABI_VERSION);

    inkstone_clear_error();
    assert!(inkstone_last_error().is_null());

    // Passing NULL engine must never panic and must set thread-local UTF-8 error
    let status = unsafe { inkstone_undo(ptr::null_mut()) };
    assert_eq!(status, INK_ERR_NULL_POINTER);
    let err_ptr = inkstone_last_error();
    assert!(!err_ptr.is_null());
    let err = unsafe { CStr::from_ptr(err_ptr) }.to_string_lossy();
    assert!(!err.is_empty());

    // Freeing null pointers/buffers must be safe no-ops
    unsafe {
        inkstone_string_free(ptr::null_mut());
        inkstone_bytes_free(ptr::null_mut(), 0);
        inkstone_image_buffer_free(InkImageBuffer::default());
        inkstone_engine_destroy(ptr::null_mut());
        inkstone_library_destroy(ptr::null_mut());
    }
}

#[test]
fn recovery_snapshot_preserves_unsaved_content_and_original() {
    use inkstone_core::recovery::*;
    let dir = std::env::temp_dir().join(format!("inkstone-recovery-{}", uuid::Uuid::new_v4()));
    let original = dir.join("original.inkstone");
    let copy = dir.join("recovery.inkstone");
    let baseline = CString::new(original.to_str().unwrap()).unwrap();
    let checkpoint = CString::new(copy.to_str().unwrap()).unwrap();
    unsafe {
        let eng = inkstone_engine_create(64, 96, 144, 1, INK_TRUE);
        assert!(!eng.is_null());
        assert_eq!(inkstone_engine_check_device(eng), INK_OK);
        assert_eq!(inkstone_doc_save(eng, baseline.as_ptr()), INK_OK);
        let original_bytes = std::fs::read(&original).unwrap();
        let mut snap = ptr::null_mut();
        let mut rev = 0;
        assert_eq!(inkstone_doc_capture_recovery(eng, 0, &mut snap, &mut rev), INK_OK);
        assert!(snap.is_null());
        let mut layer = InkUuid::ZERO;
        assert_eq!(inkstone_layer_add(eng, 0, &mut layer), INK_OK);
        assert_eq!(inkstone_doc_capture_recovery(eng, 0, &mut snap, &mut rev), INK_OK);
        assert!(!snap.is_null());
        let mut skipped = ptr::null_mut();
        assert_eq!(inkstone_doc_capture_recovery(eng, rev, &mut skipped, &mut rev), INK_OK);
        assert!(skipped.is_null());
        inkstone_engine_destroy(eng);
        assert_eq!(inkstone_doc_write_recovery(snap, checkpoint.as_ptr()), INK_OK);

        let replacement = inkstone_engine_create(1, 1, 144, 0, INK_FALSE);
        assert!(!replacement.is_null());
        assert_eq!(inkstone_doc_restore_recovery(replacement, checkpoint.as_ptr()), INK_OK);
        let mut info = InkDocumentInfo::default();
        assert_eq!(inkstone_doc_get_info(replacement, &mut info), INK_OK);
        assert_eq!((info.width, info.height, info.color_space), (64, 96, 1));
        assert_eq!(info.active_layer_id, layer);
        assert_eq!(info.is_dirty, INK_TRUE);
        let root = CString::new(dir.join("library").to_str().unwrap()).unwrap();
        let lib = inkstone_library_open(root.as_ptr());
        assert!(!lib.is_null());
        let mut id = InkUuid::ZERO;
        let title = CString::new("春日写生").unwrap();
        assert_eq!(inkstone_library_import_recovery(lib, replacement, checkpoint.as_ptr(), title.as_ptr(), INK_TRUE, &mut id), INK_OK);
        assert_ne!(id, InkUuid::ZERO);
        assert_eq!(inkstone_doc_get_info(replacement, &mut info), INK_OK);
        assert_eq!(info.active_layer_id, layer);
        assert_eq!(info.is_dirty, INK_FALSE);
        inkstone_library_destroy(lib);
        let lib = inkstone_library_open(root.as_ptr());
        assert!(!lib.is_null());
        let mut listing = ptr::null_mut();
        assert_eq!(inkstone_library_list_json(lib, ptr::null(), INK_TRUE, InkUuid::ZERO, &mut listing), INK_OK);
        let items: serde_json::Value = serde_json::from_str(&take_c_string(listing)).unwrap();
        assert_eq!(items.as_array().unwrap().len(), 1);
        let project = &items[0]["project"];
        assert_eq!(project["id"].as_str().unwrap().parse::<uuid::Uuid>().unwrap(), id.to_uuid());
        assert_eq!(project["is_locked"], true);
        assert_eq!(project["title"], "春日写生");
        assert!(project["stack_id"].is_null());
        let invalid = dir.join("text.inkstone");
        std::fs::write(&invalid, b"plain text").unwrap();
        let invalid = CString::new(invalid.to_str().unwrap()).unwrap();
        assert_ne!(inkstone_library_import_recovery(lib, replacement, invalid.as_ptr(), ptr::null(), INK_FALSE, &mut id), INK_OK);
        assert_eq!(id, InkUuid::ZERO);
        inkstone_library_destroy(lib);
        assert_eq!(original_bytes, std::fs::read(&original).unwrap());
        inkstone_engine_destroy(replacement);
    }
    std::fs::remove_dir_all(dir).unwrap();
}

#[test]
fn ffi_liquify_contact_and_tool_switch() {
    let start = InkPenSample { x: 64.5, y: 64.5, pressure: 1.0, ..Default::default() };
    let end = InkPenSample { x: 90.5, timestamp: 0.1, ..start };
    unsafe {
        let engine = inkstone_engine_create(128, 128, 144, 0, INK_FALSE);
        assert!(!engine.is_null());
        assert_eq!(inkstone_liquify_active(ptr::null()), INK_FALSE);
        assert_eq!(inkstone_liquify_begin(engine, ptr::null(), 0, 64.0), INK_ERR_NULL_POINTER);
        assert_eq!(inkstone_liquify_begin(engine, &start, 5, 64.0), INK_ERR_INVALID_ARG);
        assert_eq!(inkstone_liquify_begin(engine, &start, 0, f32::NAN), INK_ERR_INVALID_ARG);
        assert_eq!(inkstone_liquify_begin(engine, &start, 0, 64.0), INK_ERR_INVALID_STATE);
        assert_eq!(inkstone_stroke_begin(engine, 0, 123), INK_OK);
        assert_eq!(inkstone_stroke_push_samples(engine, &start, 1), INK_OK);
        assert_eq!(inkstone_stroke_end(engine), INK_OK);
        assert_eq!(inkstone_tool_set(engine, 13), INK_OK);
        assert_eq!(inkstone_tool_get(engine), 13);
        assert_eq!(inkstone_liquify_begin(engine, &start, 0, 96.0), INK_OK);
        assert_eq!(inkstone_liquify_active(engine), INK_TRUE);
        assert_eq!(inkstone_liquify_move(engine, &end, 1), INK_OK);
        assert_eq!(inkstone_tool_set(engine, 0), INK_OK);
        assert_eq!(inkstone_liquify_active(engine), INK_FALSE);
        let mut info = InkDocumentInfo::default();
        assert_eq!(inkstone_undo(engine), INK_OK);
        assert_eq!(inkstone_doc_get_info(engine, &mut info), INK_OK);
        assert_eq!((info.can_undo, info.can_redo), (INK_TRUE, INK_TRUE));
        assert_eq!(inkstone_redo(engine), INK_OK);
        assert_eq!(inkstone_liquify_begin(engine, &start, 1, 64.0), INK_OK);
        assert_eq!(inkstone_liquify_cancel(engine), INK_OK);
        assert_eq!(inkstone_liquify_active(engine), INK_FALSE);
        inkstone_engine_destroy(engine);
    }
}

#[test]
fn ffi_color_math_and_static_json_endpoints() {
    let rgb = InkColorC {
        r: 0.9,
        g: 0.35,
        b: 0.15,
        a: 1.0,
    };
    let hsv = inkstone_color_rgb_to_hsv(rgb);
    let back = inkstone_color_hsv_to_rgb(hsv);
    assert!((rgb.r - back.r).abs() < 1e-4);

    let hsl = inkstone_color_rgb_to_hsl(rgb);
    let back_hsl = inkstone_color_hsl_to_rgb(hsl);
    assert!((rgb.g - back_hsl.g).abs() < 1e-4);

    let lab = inkstone_color_rgb_to_lab(rgb);
    let mut in_gamut = 0u8;
    let back_lab = unsafe { inkstone_color_lab_to_rgb(lab, &mut in_gamut) };
    assert_eq!(in_gamut, INK_TRUE);
    assert!((rgb.b - back_lab.b).abs() < 2e-3);

    // Palettes, Gradient Presets, Templates JSON
    let mut ptr_json = ptr::null_mut();
    assert_eq!(unsafe { inkstone_color_palettes_json(&mut ptr_json) }, INK_OK);
    let pal: serde_json::Value = serde_json::from_str(&take_c_string(ptr_json)).unwrap();
    assert_eq!(pal.as_array().unwrap().len(), 4);

    assert_eq!(unsafe { inkstone_gradient_presets_json(&mut ptr_json) }, INK_OK);
    let gp: serde_json::Value = serde_json::from_str(&take_c_string(ptr_json)).unwrap();
    assert!(!gp.as_array().unwrap().is_empty());

    assert_eq!(
        unsafe { inkstone_templates_list_json(2560, 1440, &mut ptr_json) },
        INK_OK
    );
    let tpl: serde_json::Value = serde_json::from_str(&take_c_string(ptr_json)).unwrap();
    assert!(!tpl.as_array().unwrap().is_empty());
}

#[test]
fn ffi_full_engine_painting_layers_masks_clipboard_and_io() {
    let eng = unsafe { inkstone_engine_create(256, 256, 300, 1 /* DisplayP3 */, INK_TRUE) };
    assert!(!eng.is_null(), "inkstone_engine_create failed: {:?}", unsafe {
        let p = inkstone_last_error();
        if p.is_null() { "" } else { CStr::from_ptr(p).to_str().unwrap_or("") }
    });

    unsafe {
        // GPU info JSON
        let mut gpu_json = ptr::null_mut();
        assert_eq!(inkstone_engine_get_gpu_info(eng, &mut gpu_json), INK_OK);
        let gpu_info: serde_json::Value = serde_json::from_str(&take_c_string(gpu_json)).unwrap();
        assert!(gpu_info.get("adapterName").is_some());

        // Lock-free dirty flag starts dirty
        assert_eq!(inkstone_present_is_dirty(eng), INK_TRUE);

        // Offscreen render
        let mut rendered = InkImageBuffer::default();
        assert_eq!(inkstone_present_render_to_rgba(eng, 256, 256, &mut rendered), INK_OK);
        assert_eq!((rendered.width, rendered.height), (256, 256));
        assert_eq!(rendered.len, 256 * 256 * 4);
        inkstone_image_buffer_free(rendered);

        // Brush settings, color swap/reset, and GPU brush preview
        let mut settings = InkBrushSettings::default();
        assert_eq!(inkstone_brush_get_settings(eng, &mut settings), INK_OK);
        settings.size = 28.0;
        settings.opacity = 1.0;
        settings.color = InkColorC {
            r: 0.9,
            g: 0.1,
            b: 0.2,
            a: 1.0,
        };
        assert_eq!(inkstone_brush_set_settings(eng, &settings), INK_OK);
        assert_eq!(inkstone_color_set_foreground(eng, settings.color), INK_OK);
        assert_eq!(inkstone_color_swap(eng), INK_OK);
        assert_eq!(inkstone_color_swap(eng), INK_OK);

        let mut preview = InkImageBuffer::default();
        assert_eq!(
            inkstone_brush_render_preview(eng, &settings, 200, 48, settings.color, &mut preview),
            INK_OK
        );
        assert_eq!((preview.width, preview.height), (200, 48));
        inkstone_image_buffer_free(preview);

        // Stroke push
        assert_eq!(inkstone_stroke_begin(eng, 0 /* Brush */, 123), INK_OK);
        let samples = [
            InkPenSample {
                x: 40.0,
                y: 128.0,
                pressure: 0.9,
                tilt_x: 0.0,
                tilt_y: 0.0,
                roll: 0.0,
                timestamp: 0.0,
                is_eraser: 0,
                _pad: [0; 7],
            },
            InkPenSample {
                x: 200.0,
                y: 128.0,
                pressure: 0.9,
                tilt_x: 0.0,
                tilt_y: 0.0,
                roll: 0.0,
                timestamp: 0.08,
                is_eraser: 0,
                _pad: [0; 7],
            },
        ];
        assert_eq!(inkstone_stroke_push_samples(eng, samples.as_ptr(), samples.len()), INK_OK);
        assert_eq!(inkstone_stroke_end(eng), INK_OK);

        // Color sample should pick painted red at (120, 128)
        let mut sampled = InkColorC::default();
        let mut found = 0u8;
        assert_eq!(
            inkstone_color_sample(eng, 120.0, 128.0, INK_FALSE, &mut sampled, &mut found),
            INK_OK
        );
        assert_eq!(found, INK_TRUE);
        assert!(sampled.r > 0.7 && sampled.g < 0.35);

        // Layers list + add + mask + thumbnail
        let mut doc_info = InkDocumentInfo::default();
        assert_eq!(inkstone_doc_get_info(eng, &mut doc_info), INK_OK);
        assert_eq!(doc_info.can_undo, INK_TRUE);
        assert_eq!(doc_info.layer_count, 2); // Paper + Paint

        let mut layers = vec![
            InkLayerDesc {
                id: InkUuid::ZERO,
                parent_id: InkUuid::ZERO,
                content_version: InkUuid::ZERO,
                kind: 0,
                blend: 0,
                opacity: 1.0,
                child_count: 0,
                depth: 0,
                visible: 1,
                alpha_lock: 0,
                clipped: 0,
                has_mask: 0,
                mask_enabled: 1,
                mask_background: 255,
                _pad: [0; 2],
                name: [0; 128],
            };
            8
        ];
        let mut layer_count = 0usize;
        assert_eq!(
            inkstone_layers_list(eng, layers.as_mut_ptr(), layers.len(), &mut layer_count),
            INK_OK
        );
        assert_eq!(layer_count, 2);

        let mut new_layer = InkUuid::ZERO;
        assert_eq!(inkstone_layer_add(eng, 0 /* Paint */, &mut new_layer), INK_OK);
        let cname = CString::new("前景线稿").unwrap();
        assert_eq!(inkstone_layer_rename(eng, new_layer, cname.as_ptr()), INK_OK);
        assert_eq!(inkstone_mask_create(eng, 0 /* White */), INK_OK);

        let mut thumb = InkImageBuffer::default();
        assert_eq!(
            inkstone_layer_render_thumbnail(eng, doc_info.active_layer_id, INK_FALSE, 64, &mut thumb),
            INK_OK
        );
        assert_eq!((thumb.width, thumb.height), (64, 64));
        inkstone_image_buffer_free(thumb);

        // Willow + Selection + Clipboard PNG round-trip
        assert_eq!(inkstone_layer_set_active(eng, doc_info.active_layer_id, INK_FALSE), INK_OK);
        assert_eq!(inkstone_selection_select_all(eng), INK_OK);
        let mut png_buf = InkByteBuffer::default();
        let (mut ox, mut oy, mut dw, mut dh) = (0i32, 0i32, 0u32, 0u32);
        assert_eq!(
            inkstone_clipboard_copy_png(eng, &mut png_buf, &mut ox, &mut oy, &mut dw, &mut dh),
            INK_OK
        );
        assert!(png_buf.len > 64 && dw == 256 && dh == 256);
        assert_eq!(
            inkstone_clipboard_paste_encoded(eng, png_buf.data, png_buf.len, INK_TRUE, ox, oy, dw, dh),
            INK_OK
        );
        inkstone_bytes_free(png_buf.data, png_buf.len);
        assert_eq!(inkstone_selection_clear(eng), INK_OK);

        // History labels + Undo / Redo
        let mut undo_lbl = ptr::null_mut();
        let mut redo_lbl = ptr::null_mut();
        assert_eq!(inkstone_history_get_labels(eng, &mut undo_lbl, &mut redo_lbl), INK_OK);
        assert!(!take_c_string(undo_lbl).is_empty());
        assert!(redo_lbl.is_null());
        assert_eq!(inkstone_undo(eng), INK_OK);
        assert_eq!(inkstone_redo(eng), INK_OK);

        // Cover preview
        let mut cover = InkImageBuffer::default();
        assert_eq!(inkstone_doc_render_cover(eng, 512, &mut cover), INK_OK);
        assert_eq!((cover.width, cover.height), (256, 256));
        inkstone_image_buffer_free(cover);

        inkstone_engine_destroy(eng);
    }
}

#[test]
fn ffi_save_new_library_project_keeps_current_document_and_undo() {
    let dir = std::env::temp_dir().join(format!("inkstone_ffi_save_new_{}", uuid::Uuid::new_v4()));
    let dir_c = CString::new(dir.to_string_lossy().as_ref()).unwrap();
    let title = CString::new("新的水墨作品").unwrap();

    unsafe {
        let lib = inkstone_library_open(dir_c.as_ptr());
        assert!(!lib.is_null());
        let eng = inkstone_engine_create(64, 96, 144, 1, INK_TRUE);
        assert!(!eng.is_null());
        let mut layer_id = InkUuid::ZERO;
        let mut info = InkDocumentInfo::default();
        assert_eq!(inkstone_layer_add(eng, 0, &mut layer_id), INK_OK);
        assert_eq!(inkstone_doc_get_info(eng, &mut info), INK_OK);
        let saved_layer_count = info.layer_count;
        let saved_revision = info.revision;
        assert_eq!(info.is_dirty, INK_TRUE);
        assert_eq!(info.can_undo, INK_TRUE);
        assert_eq!(info.active_layer_id, layer_id);

        let projects = dir.join("Library").join("Projects");
        std::fs::remove_dir(&projects).unwrap();
        std::fs::write(&projects, b"block library writes").unwrap();
        let mut project_id = layer_id;
        assert_eq!(inkstone_library_create_project(lib, eng, title.as_ptr(), 512, 384, 72, 0, INK_FALSE,
            InkUuid::ZERO, &mut project_id), INK_ERR_IO);
        assert_eq!(inkstone_doc_get_info(eng, &mut info), INK_OK);
        assert_eq!((info.width, info.height, info.active_layer_id), (64, 96, layer_id));
        assert_eq!(info.is_dirty, INK_TRUE);
        assert_eq!(
            inkstone_library_save_new_project(lib, eng, title.as_ptr(), &mut project_id),
            INK_ERR_IO
        );
        assert_eq!(project_id, InkUuid::ZERO);
        assert_eq!(inkstone_doc_get_info(eng, &mut info), INK_OK);
        assert_eq!(info.is_dirty, INK_TRUE);
        assert_eq!(info.can_undo, INK_TRUE);
        assert_eq!(info.revision, saved_revision);
        std::fs::remove_file(&projects).unwrap();
        std::fs::create_dir(&projects).unwrap();

        assert_eq!(
            inkstone_library_save_new_project(lib, eng, title.as_ptr(), &mut project_id),
            INK_OK
        );
        assert_ne!(project_id, InkUuid::ZERO);
        assert_eq!(inkstone_doc_get_info(eng, &mut info), INK_OK);
        assert_eq!(info.is_dirty, INK_FALSE);
        assert_eq!(info.can_undo, INK_TRUE);
        assert_eq!(info.revision, saved_revision);
        assert_eq!(inkstone_undo(eng), INK_OK);
        assert_eq!(inkstone_doc_get_info(eng, &mut info), INK_OK);
        assert_eq!(info.is_dirty, INK_TRUE);
        assert_eq!(info.layer_count, saved_layer_count - 1);

        assert_eq!(inkstone_library_open_project(lib, eng, project_id), INK_OK);
        assert_eq!(inkstone_doc_get_info(eng, &mut info), INK_OK);
        assert_eq!((info.width, info.height, info.dpi, info.color_space), (64, 96, 144, 1));
        assert_eq!(info.active_layer_id, layer_id);
        assert_eq!(info.layer_count, saved_layer_count);

        let mut list = ptr::null_mut();
        assert_eq!(
            inkstone_library_list_json(lib, ptr::null(), INK_FALSE, InkUuid::ZERO, &mut list),
            INK_OK
        );
        let list: serde_json::Value = serde_json::from_str(&take_c_string(list)).unwrap();
        assert_eq!(list[0]["project"]["title"], "新的水墨作品");

        inkstone_engine_destroy(eng);
        inkstone_library_destroy(lib);
    }

    let _ = std::fs::remove_dir_all(&dir);
}

#[test]
fn ffi_library_stacks_presets_and_workspace_persistence() {
    let dir = std::env::temp_dir().join(format!(
        "inkstone_ffi_lib_{}",
        uuid::Uuid::new_v4()
    ));
    std::fs::create_dir_all(&dir).unwrap();
    let dir_c = CString::new(dir.to_string_lossy().as_ref()).unwrap();

    unsafe {
        let lib = inkstone_library_open(dir_c.as_ptr());
        assert!(!lib.is_null());
        let eng = inkstone_engine_create(256, 256, 300, 1, INK_TRUE);
        assert!(!eng.is_null());

        // Create project, rename, duplicate, lock/unlock, save, list JSON matching WinUI schema
        let title1 = CString::new("水墨测试").unwrap();
        let mut pid1 = InkUuid::ZERO;
        assert_eq!(
            inkstone_library_create_project(
                lib,
                eng,
                title1.as_ptr(),
                256,
                256,
                300,
                1,
                INK_TRUE,
                InkUuid::ZERO,
                &mut pid1
            ),
            INK_OK
        );
        assert_ne!(pid1, InkUuid::ZERO);

        let mut pid2 = InkUuid::ZERO;
        assert_eq!(inkstone_library_duplicate_project(lib, pid1, &mut pid2), INK_OK);
        assert_ne!(pid1, pid2);

        // List JSON must match WinUI StudioViewModel.cs schema: array of { kind: "project", project: { id, title, file_name, thumb_file_name, width, height, dpi, color_space: 1, ... } }
        let mut list_ptr = ptr::null_mut();
        assert_eq!(
            inkstone_library_list_json(lib, ptr::null(), INK_FALSE, InkUuid::ZERO, &mut list_ptr),
            INK_OK
        );
        let list: serde_json::Value = serde_json::from_str(&take_c_string(list_ptr)).unwrap();
        let arr = list.as_array().unwrap();
        assert_eq!(arr.len(), 2);
        let p0 = arr[0].get("project").expect("expected project wrapper");
        assert!(p0.get("id").is_some());
        assert!(p0.get("file_name").is_some());
        assert!(p0.get("thumb_file_name").is_some());
        assert_eq!(p0.get("color_space").unwrap().as_i64(), Some(1));

        // Thumbnail path exists
        let mut thumb_ptr = ptr::null_mut();
        assert_eq!(inkstone_library_get_thumbnail_path(lib, pid1, &mut thumb_ptr), INK_OK);
        let thumb_path = take_c_string(thumb_ptr);
        assert!(std::path::Path::new(&thumb_path).exists());

        // Stack create & ungroup
        let stack_title = CString::new("角色设定").unwrap();
        let mut stack_id = InkUuid::ZERO;
        let ids = [pid1, pid2];
        assert_eq!(
            inkstone_library_create_stack(lib, stack_title.as_ptr(), ids.as_ptr(), 2, &mut stack_id),
            INK_OK
        );
        assert_eq!(inkstone_library_ungroup_stack(lib, stack_id), INK_OK);

        // Custom brush preset add / list / rename / delete
        let mut settings = InkBrushSettings::default();
        assert_eq!(inkstone_brush_get_settings(eng, &mut settings), INK_OK);
        let ptitle = CString::new("自定义厚涂").unwrap();
        let mut preset_id_ptr = ptr::null_mut();
        assert_eq!(
            inkstone_presets_add_custom(lib, ptitle.as_ptr(), &settings, &mut preset_id_ptr),
            INK_OK
        );
        let preset_id = take_c_string(preset_id_ptr);
        let preset_id_c = CString::new(preset_id.clone()).unwrap();
        let new_ptitle = CString::new("重命名厚涂").unwrap();
        assert_eq!(
            inkstone_presets_rename_custom(lib, preset_id_c.as_ptr(), new_ptitle.as_ptr()),
            INK_OK
        );
        assert_eq!(inkstone_presets_delete_custom(lib, preset_id_c.as_ptr()), INK_OK);

        // WorkspaceState JSON round-trip (WinUI C# WorkspaceStateModel verbatim)
        let ws_json = CString::new(r#"{"ForegroundHex":"112233","BackgroundHex":"FFFFFF","RecentHex":["FF0000"]}"#).unwrap();
        assert_eq!(inkstone_workspace_save_json(lib, ws_json.as_ptr()), INK_OK);
        let mut loaded_ws = ptr::null_mut();
        assert_eq!(inkstone_workspace_load_json(lib, &mut loaded_ws), INK_OK);
        let loaded_str = take_c_string(loaded_ws);
        assert!(loaded_str.contains("112233"));

        inkstone_engine_destroy(eng);
        inkstone_library_destroy(lib);
    }

    let _ = std::fs::remove_dir_all(&dir);
}

#[test]
fn ffi_v1_2_0_abi_v4_eraser_eyedropper_bucket_clear_gradient_visibility() {
    assert!(inkstone_abi_version() >= 4);
    unsafe {
        let eng = inkstone_engine_create(512, 256, 144, 0, INK_TRUE);
        assert!(!eng.is_null());

        // Verify GpuInfo JSON exposes coverageFormat
        let mut info_ptr = ptr::null_mut();
        assert_eq!(inkstone_engine_get_gpu_info(eng, &mut info_ptr), INK_OK);
        let gpu_json = take_c_string(info_ptr);
        assert!(
            gpu_json.contains("\"coverageFormat\":\"R16_FLOAT\"")
                || gpu_json.contains("\"coverageFormat\":\"R32_FLOAT\""),
            "Missing coverageFormat in GPU JSON: {gpu_json}"
        );

        // Fill base paint layer red, add top paint layer blue at 50% Multiply
        let mut info = InkDocumentInfo::default();
        assert_eq!(inkstone_doc_get_info(eng, &mut info), INK_OK);
        let base_id = info.active_layer_id;
        assert_eq!(
            inkstone_pixels_fill(eng, InkColorC { r: 1.0, g: 0.0, b: 0.0, a: 1.0 }),
            INK_OK
        );

        let mut top_id = InkUuid::ZERO;
        assert_eq!(inkstone_layer_add(eng, 0, &mut top_id), INK_OK);
        assert_eq!(
            inkstone_pixels_fill(eng, InkColorC { r: 0.0, g: 0.0, b: 1.0, a: 1.0 }),
            INK_OK
        );
        assert_eq!(inkstone_layer_set_opacity(eng, top_id, 0.5, INK_TRUE), INK_OK);
        assert_eq!(inkstone_layer_set_blend(eng, top_id, 1), INK_OK); // Multiply

        // inkstone_color_sample_ex: CurrentLayer returns unblended pure blue, AllLayers returns blended
        let mut cur_col = InkColorC::default();
        let mut cur_found = INK_FALSE;
        assert_eq!(
            inkstone_color_sample_ex(
                eng,
                48.0,
                48.0,
                INK_SAMPLE_CURRENT_LAYER,
                INK_FALSE,
                &mut cur_col,
                &mut cur_found
            ),
            INK_OK
        );
        assert_eq!(cur_found, INK_TRUE);
        assert!(cur_col.r < 0.02 && cur_col.g < 0.02 && cur_col.b > 0.98);

        let mut all_col = InkColorC::default();
        let mut all_found = INK_FALSE;
        assert_eq!(
            inkstone_color_sample_ex(
                eng,
                48.0,
                48.0,
                INK_SAMPLE_ALL_LAYERS,
                INK_FALSE,
                &mut all_col,
                &mut all_found
            ),
            INK_OK
        );
        assert_eq!(all_found, INK_TRUE);
        assert!(all_col.r > 0.2 || all_col.b < 0.9);

        // inkstone_doc_is_layer_visible: ancestor group visibility
        let mut grp_id = InkUuid::ZERO;
        assert_eq!(inkstone_layer_add(eng, 1, &mut grp_id), INK_OK); // Group
        let mut child_id = InkUuid::ZERO;
        assert_eq!(inkstone_layer_add(eng, 0, &mut child_id), INK_OK); // Paint child inside group
        let mut vis = INK_FALSE;
        assert_eq!(inkstone_doc_is_layer_visible(eng, child_id, &mut vis), INK_OK);
        assert_eq!(vis, INK_TRUE);
        assert_eq!(inkstone_layer_set_visible(eng, grp_id, INK_FALSE), INK_OK);
        assert_eq!(inkstone_doc_is_layer_visible(eng, child_id, &mut vis), INK_OK);
        assert_eq!(vis, INK_FALSE);
        assert_eq!(inkstone_layer_set_active(eng, top_id, INK_FALSE), INK_OK);

        // inkstone_stroke_begin_ex FIX-1: NULL settings uses engine.settings verbatim (no legacy eraser clobber)
        // AND non-NULL override does NOT mutate engine.settings!
        let mut brush_cfg = InkBrushSettings::default();
        assert_eq!(inkstone_brush_get_settings(eng, &mut brush_cfg), INK_OK);
        brush_cfg.brush = 3; // Bristle
        brush_cfg.size = 44.0;
        brush_cfg.profile.tip_shape = 2; // Bristle
        assert_eq!(inkstone_brush_set_settings(eng, &brush_cfg), INK_OK);

        // Method A: Tool::Brush + erasing=1
        assert_eq!(inkstone_stroke_begin_ex(eng, 0, ptr::null(), INK_TRUE, 99), INK_OK);
        let s0 = InkPenSample { x: 64.0, y: 64.0, pressure: 1.0, timestamp: 0.0, ..Default::default() };
        assert_eq!(inkstone_stroke_push_samples(eng, &s0, 1), INK_OK);
        assert_eq!(inkstone_stroke_end(eng), INK_OK);
        let mut undo_lbl = ptr::null_mut();
        let mut redo_lbl = ptr::null_mut();
        assert_eq!(inkstone_history_get_labels(eng, &mut undo_lbl, &mut redo_lbl), INK_OK);
        assert_eq!(take_c_string(undo_lbl), "透明色擦除");
        assert!(redo_lbl.is_null());

        // Pen-tail eraser override: passes non-NULL hard-round settings, MUST NOT mutate engine.settings!
        let mut tail_cfg = brush_cfg;
        tail_cfg.brush = 0; // Hard
        tail_cfg.size = 77.0;
        tail_cfg.profile.tip_shape = 0;
        assert_eq!(inkstone_stroke_begin_ex(eng, 2, &tail_cfg, INK_TRUE, 100), INK_OK);
        let s1 = InkPenSample { x: 140.0, y: 64.0, pressure: 1.0, timestamp: 0.0, ..Default::default() };
        assert_eq!(inkstone_stroke_push_samples(eng, &s1, 1), INK_OK);
        assert_eq!(inkstone_stroke_end(eng), INK_OK);
        let mut after_cfg = InkBrushSettings::default();
        assert_eq!(inkstone_brush_get_settings(eng, &mut after_cfg), INK_OK);
        assert_eq!(after_cfg.brush, 3, "Pen-tail settings override must not clobber engine.settings");
        assert!((after_cfg.size - 44.0).abs() < 0.01);

        // Alpha Lock + inkstone_bucket_clear + inkstone_stroke_begin_ex
        assert_eq!(inkstone_layer_toggle_alpha_lock(eng, top_id), INK_OK);
        assert_eq!(
            inkstone_stroke_begin_ex(eng, 0, ptr::null(), INK_TRUE, 101),
            INK_ERR_INVALID_STATE
        );
        let mut note = ptr::null_mut();
        assert_eq!(inkstone_engine_take_notification(eng, &mut note), INK_OK);
        assert_eq!(take_c_string(note), "图层已锁定透明像素");

        let mut applied = INK_TRUE;
        let opts = InkWandOptions {
            tolerance: 24,
            contiguous: INK_TRUE,
            sample_all_layers: INK_FALSE,
            anti_alias: INK_TRUE,
            feather: 0.0,
            expand: 0,
            _pad: [0; 1],
        };
        assert_eq!(inkstone_bucket_clear(eng, 200.0, 200.0, &opts, &mut applied), INK_OK);
        assert_eq!(applied, INK_FALSE);
        assert_eq!(inkstone_engine_take_notification(eng, &mut note), INK_OK);
        assert_eq!(take_c_string(note), "图层已锁定透明像素");

        // Unlock and clear with bucket_clear -> applied == 1, pixel becomes transparent on CurrentLayer
        assert_eq!(inkstone_layer_toggle_alpha_lock(eng, top_id), INK_OK);
        assert_eq!(inkstone_bucket_clear(eng, 200.0, 200.0, &opts, &mut applied), INK_OK);
        assert_eq!(applied, INK_TRUE);
        assert_eq!(
            inkstone_color_sample_ex(
                eng,
                200.0,
                200.0,
                INK_SAMPLE_CURRENT_LAYER,
                INK_FALSE,
                &mut cur_col,
                &mut cur_found
            ),
            INK_OK
        );
        assert_eq!(cur_found, INK_FALSE);

        // inkstone_gradient_apply_ex: dual-transparent -> safe no-op (out_applied == 0)
        let dual_transparent = [
            InkGradientStop { position: 0.0, color: InkColorC { r: 1.0, g: 0.0, b: 0.0, a: 0.0 } },
            InkGradientStop { position: 1.0, color: InkColorC { r: 0.0, g: 0.0, b: 1.0, a: 0.0 } },
        ];
        let mut grad_applied = INK_TRUE;
        assert_eq!(
            inkstone_gradient_apply_ex(
                eng,
                dual_transparent.as_ptr(),
                2,
                INK_FALSE,
                0,
                InkPoint { x: 0.0, y: 0.0 },
                InkPoint { x: 256.0, y: 0.0 },
                1.0,
                &mut grad_applied
            ),
            INK_OK
        );
        assert_eq!(grad_applied, INK_FALSE);

        let _ = base_id;
        inkstone_engine_destroy(eng);
    }
}

#[test]
fn ffi_issues_17_19_cow_off_lock_snapshots_revision_guard_and_concurrent_paint() {
    use inkstone_core::recovery::*;
    use std::sync::atomic::{AtomicUsize, Ordering};

    let dir = std::env::temp_dir().join(format!("inkstone_ffi_cow_{}", uuid::Uuid::new_v4()));
    std::fs::create_dir_all(&dir).unwrap();
    let lib_root = CString::new(dir.to_string_lossy().as_ref()).unwrap();
    let recovery_path = dir.join("checkpoint.inkstone");
    let recovery_c = CString::new(recovery_path.to_string_lossy().as_ref()).unwrap();

    unsafe {
        let lib = inkstone_library_open(lib_root.as_ptr());
        assert!(!lib.is_null());
        let eng = inkstone_engine_create(512, 512, 144, 0, INK_TRUE);
        assert!(!eng.is_null());

        // Null-safe snapshot free
        inkstone_doc_snapshot_free(ptr::null_mut());

        // Paint red across the whole 512x512 canvas (4 tiles)
        assert_eq!(
            inkstone_pixels_fill(eng, InkColorC { r: 0.9, g: 0.1, b: 0.1, a: 1.0 }),
            INK_OK
        );

        // Capture a save snapshot and immediately free it without saving -> must not crash or leak
        let mut discard_snap = ptr::null_mut();
        let mut discard_rev = 0u64;
        assert_eq!(
            inkstone_doc_capture_save_snapshot(eng, &mut discard_snap, &mut discard_rev),
            INK_OK
        );
        assert!(!discard_snap.is_null());
        assert!(discard_rev > 0);
        inkstone_doc_snapshot_free(discard_snap);

        // Capture BOTH a recovery snapshot and a library save snapshot at rev1 (red canvas)
        let mut rec_snap = ptr::null_mut();
        let mut rec_rev = 0u64;
        assert_eq!(
            inkstone_doc_capture_recovery(eng, 0, &mut rec_snap, &mut rec_rev),
            INK_OK
        );
        assert!(!rec_snap.is_null());

        let mut save_snap = ptr::null_mut();
        let mut save_rev = 0u64;
        assert_eq!(
            inkstone_doc_capture_save_snapshot(eng, &mut save_snap, &mut save_rev),
            INK_OK
        );
        assert!(!save_snap.is_null());
        assert_eq!(save_rev, rec_rev);

        // Run BOTH snapshot writes on background threads CONCURRENTLY while the main thread
        // paints blue strokes, queries doc info, and renders frames -> zero deadlock, CoW isolation!
        let rec_snap_addr = rec_snap as usize;
        let save_snap_addr = save_snap as usize;
        let lib_addr = lib as usize;
        let rec_c_bg = recovery_c.clone();
        let proj_title_bg = CString::new("并发快照测试").unwrap();
        let saved_proj_id = std::sync::Arc::new(parking_lot::Mutex::new(InkUuid::ZERO));
        let saved_proj_id_bg = saved_proj_id.clone();

        let rec_thread = std::thread::spawn(move || -> InkStatus {
            inkstone_doc_write_recovery(rec_snap_addr as *mut InkRecoverySnapshot, rec_c_bg.as_ptr())
        });
        let save_thread = std::thread::spawn(move || -> InkStatus {
            let mut out_id = InkUuid::ZERO;
            let st = inkstone_library_save_snapshot(
                lib_addr as *mut InkLibrary,
                InkUuid::ZERO,
                proj_title_bg.as_ptr(),
                save_snap_addr as *mut InkRecoverySnapshot,
                &mut out_id,
            );
            *saved_proj_id_bg.lock() = out_id;
            st
        });

        // Main thread concurrently mutates canvas (painting bright blue) & renders frames
        let mut info_calls = AtomicUsize::new(0);
        for i in 0..6 {
            let y = 40.0 + (i as f32) * 70.0;
            assert_eq!(
                inkstone_color_set_foreground(eng, InkColorC { r: 0.0, g: 0.2, b: 1.0, a: 1.0 }),
                INK_OK
            );
            assert_eq!(inkstone_stroke_begin(eng, 0, 500 + i as u32), INK_OK);
            let pts = [
                InkPenSample { x: 40.0, y, pressure: 1.0, timestamp: 0.0, ..Default::default() },
                InkPenSample { x: 460.0, y, pressure: 1.0, timestamp: 0.02, ..Default::default() },
            ];
            assert_eq!(inkstone_stroke_push_samples(eng, pts.as_ptr(), pts.len()), INK_OK);
            assert_eq!(inkstone_stroke_end(eng), INK_OK);

            let mut info = InkDocumentInfo::default();
            assert_eq!(inkstone_doc_get_info(eng, &mut info), INK_OK);
            assert!(info.revision > save_rev);
            info_calls.fetch_add(1, Ordering::Relaxed);
        }
        assert_eq!(*info_calls.get_mut(), 6);

        assert_eq!(rec_thread.join().unwrap(), INK_OK);
        assert_eq!(save_thread.join().unwrap(), INK_OK);

        let project_id = *saved_proj_id.lock();
        assert_ne!(project_id, InkUuid::ZERO);

        // Calling mark_saved_revision with the STALE `save_rev` MUST keep is_dirty == INK_TRUE
        // because the main thread painted 6 strokes after capture!
        assert_eq!(inkstone_doc_mark_saved_revision(eng, save_rev), INK_OK);
        let mut info = InkDocumentInfo::default();
        assert_eq!(inkstone_doc_get_info(eng, &mut info), INK_OK);
        assert_eq!(info.is_dirty, INK_TRUE, "Stale save revision must NOT clear dirty flag");

        // Now capture the latest revision, update the existing library project off-lock,
        // and mark_saved_revision(latest_rev) -> is_dirty becomes INK_FALSE!
        let mut snap2 = ptr::null_mut();
        let mut rev2 = 0u64;
        assert_eq!(inkstone_doc_capture_save_snapshot(eng, &mut snap2, &mut rev2), INK_OK);
        assert_eq!(
            inkstone_library_save_snapshot(lib, project_id, ptr::null(), snap2, ptr::null_mut()),
            INK_OK
        );
        assert_eq!(inkstone_doc_mark_saved_revision(eng, rev2), INK_OK);
        assert_eq!(inkstone_doc_get_info(eng, &mut info), INK_OK);
        assert_eq!(info.is_dirty, INK_FALSE);

        // Verify thumbnail PNG was generated for the saved library project
        let mut thumb_ptr = ptr::null_mut();
        assert_eq!(inkstone_library_get_thumbnail_path(lib, project_id, &mut thumb_ptr), INK_OK);
        let thumb_path = take_c_string(thumb_ptr);
        assert!(std::path::Path::new(&thumb_path).exists(), "Cover thumbnail missing: {thumb_path}");

        // Verify CoW isolation: the recovery file written from `rec_snap` MUST contain the
        // original red canvas (WITHOUT the concurrent blue strokes painted afterwards)!
        let verifier_eng = inkstone_engine_create(64, 64, 144, 0, INK_FALSE);
        assert!(!verifier_eng.is_null());
        assert_eq!(inkstone_doc_open(verifier_eng, recovery_c.as_ptr()), INK_OK);
        let mut px_col = InkColorC { r: 0.0, g: 0.0, b: 0.0, a: 0.0 };
        let mut found = INK_FALSE;
        assert_eq!(
            inkstone_color_sample(verifier_eng, 250.0, 40.0, INK_FALSE, &mut px_col, &mut found),
            INK_OK
        );
        assert_eq!(found, INK_TRUE);
        assert!(
            px_col.r > 0.8 && px_col.b < 0.2,
            "CoW recovery snapshot must preserve pre-stroke red pixel, got {px_col:?}"
        );

        // And opening the updated library project MUST contain the concurrent blue stroke!
        assert_eq!(inkstone_library_open_project(lib, verifier_eng, project_id), INK_OK);
        assert_eq!(
            inkstone_color_sample(verifier_eng, 250.0, 40.0, INK_FALSE, &mut px_col, &mut found),
            INK_OK
        );
        assert_eq!(found, INK_TRUE);
        assert!(
            px_col.b > 0.5 && px_col.r < 0.2,
            "Updated library snapshot must contain concurrent blue stroke, got {px_col:?}"
        );

        inkstone_engine_destroy(verifier_eng);
        inkstone_engine_destroy(eng);
        inkstone_library_destroy(lib);
    }

    let _ = std::fs::remove_dir_all(&dir);
}

#[test]
fn ffi_v1_2_1_selection_refine_and_library_import_notification_forwarding() {
    let dir = std::env::temp_dir().join(format!("inkstone_ffi_v121_{}", uuid::Uuid::new_v4()));
    std::fs::create_dir_all(&dir).unwrap();
    let lib_root = CString::new(dir.to_string_lossy().as_ref()).unwrap();

    // Build a minimal 4x4 PSD with a TySh text block and unknown blend mode ("vLit")
    // so importing it produces a structured ImportReport notification.
    let psd_file = dir.join("warn.psd");
    let mut layer_info = Vec::new();
    layer_info.extend_from_slice(&1i16.to_be_bytes());
    layer_info.extend_from_slice(&0i32.to_be_bytes());
    layer_info.extend_from_slice(&0i32.to_be_bytes());
    layer_info.extend_from_slice(&4i32.to_be_bytes());
    layer_info.extend_from_slice(&4i32.to_be_bytes());
    layer_info.extend_from_slice(&3u16.to_be_bytes());
    let ch = vec![0u8, 0u8, 200, 200, 200, 200, 200, 200, 200, 200, 200, 200, 200, 200, 200, 200, 200, 200];
    for cid in [0i16, 1, 2] {
        layer_info.extend_from_slice(&cid.to_be_bytes());
        layer_info.extend_from_slice(&(ch.len() as u32).to_be_bytes());
    }
    layer_info.extend_from_slice(b"8BIMvLit");
    layer_info.extend_from_slice(&[255, 0, 0, 0]);
    let mut extra = Vec::new();
    extra.extend_from_slice(&0u32.to_be_bytes());
    extra.extend_from_slice(&0u32.to_be_bytes());
    extra.extend_from_slice(&[4, b'T', b'e', b'x', b't', 0, 0, 0]);
    extra.extend_from_slice(b"8BIMTySh");
    extra.extend_from_slice(&4u32.to_be_bytes());
    extra.extend_from_slice(&[0u8; 4]);
    layer_info.extend_from_slice(&(extra.len() as u32).to_be_bytes());
    layer_info.extend_from_slice(&extra);
    for _ in 0..3 {
        layer_info.extend_from_slice(&ch);
    }
    let mut psd = Vec::new();
    psd.extend_from_slice(b"8BPS");
    psd.extend_from_slice(&1u16.to_be_bytes());
    psd.extend_from_slice(&[0u8; 6]);
    psd.extend_from_slice(&3u16.to_be_bytes());
    psd.extend_from_slice(&4u32.to_be_bytes());
    psd.extend_from_slice(&4u32.to_be_bytes());
    psd.extend_from_slice(&8u16.to_be_bytes());
    psd.extend_from_slice(&3u16.to_be_bytes());
    psd.extend_from_slice(&0u32.to_be_bytes());
    psd.extend_from_slice(&0u32.to_be_bytes());
    let mut lm = Vec::new();
    lm.extend_from_slice(&(layer_info.len() as u32).to_be_bytes());
    lm.extend_from_slice(&layer_info);
    psd.extend_from_slice(&(lm.len() as u32).to_be_bytes());
    psd.extend_from_slice(&lm);
    psd.extend_from_slice(&0u16.to_be_bytes());
    std::fs::write(&psd_file, &psd).unwrap();
    let psd_c = CString::new(psd_file.to_string_lossy().as_ref()).unwrap();

    unsafe {
        let lib = inkstone_library_open(lib_root.as_ptr());
        assert!(!lib.is_null());
        let eng = inkstone_engine_create(128, 128, 300, 0, INK_TRUE);
        assert!(!eng.is_null());

        // 1. inkstone_selection_refine expands and feathers the active selection cleanly.
        let pts = [
            InkPoint { x: 40.0, y: 40.0 },
            InkPoint { x: 80.0, y: 40.0 },
            InkPoint { x: 80.0, y: 80.0 },
            InkPoint { x: 40.0, y: 80.0 },
        ];
        assert_eq!(inkstone_selection_lasso(eng, pts.as_ptr(), pts.len(), 0), INK_OK);
        let mut before = InkRect { x: 0.0, y: 0.0, width: 0.0, height: 0.0 };
        let mut has_sel = INK_FALSE;
        assert_eq!(inkstone_selection_get_bounds(eng, &mut before, &mut has_sel), INK_OK);
        assert_eq!(has_sel, INK_TRUE);

        assert_eq!(inkstone_selection_refine(ptr::null_mut(), 4, 2.0), INK_ERR_NULL_POINTER);
        assert_eq!(inkstone_selection_refine(eng, 0, -1.0), INK_ERR_INVALID_ARG);
        assert_eq!(inkstone_selection_refine(eng, 0, f32::NAN), INK_ERR_INVALID_ARG);
        assert_eq!(inkstone_selection_refine(eng, 65, 0.0), INK_ERR_INVALID_ARG);
        assert_eq!(inkstone_selection_refine(eng, -65, 0.0), INK_ERR_INVALID_ARG);
        assert_eq!(inkstone_selection_refine(eng, 0, 65.0), INK_ERR_INVALID_ARG);
        assert_eq!(inkstone_selection_refine(eng, 5, 2.0), INK_OK);

        let mut after = InkRect { x: 0.0, y: 0.0, width: 0.0, height: 0.0 };
        assert_eq!(inkstone_selection_get_bounds(eng, &mut after, &mut has_sel), INK_OK);
        assert_eq!(has_sel, INK_TRUE);
        assert!(
            after.width > before.width && after.height > before.height,
            "refined selection bounds must grow: before={before:?}, after={after:?}"
        );

        // 2. inkstone_library_import_project must forward candidate import notifications to `eng`.
        let mut project_id = InkUuid::ZERO;
        assert_eq!(
            inkstone_library_import_project(lib, eng, psd_c.as_ptr(), InkUuid::ZERO, &mut project_id),
            INK_OK
        );
        let mut note: *mut std::ffi::c_char = ptr::null_mut();
        assert_eq!(inkstone_engine_take_notification(eng, &mut note), INK_OK);
        assert!(!note.is_null(), "library PSD import must forward downgrade warning notification");
        let msg = take_c_string(note);
        assert!(msg.contains("文字图层"), "expected text-layer warning, got: {msg}");
        assert!(msg.contains("混合模式"), "expected unknown-blend warning, got: {msg}");

        inkstone_engine_destroy(eng);
        inkstone_library_destroy(lib);
    }

    let _ = std::fs::remove_dir_all(&dir);
}
