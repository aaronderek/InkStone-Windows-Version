//! Gallery library, custom brush presets, canvas templates, and WorkspaceState FFI entrypoints.

use std::fs;
use std::os::raw::c_char;
use std::path::Path;

use inkstone_engine::{CanvasPreset, Engine, InkError};
use inkstone_io::{
    encode_png_bytes, BrushFamily as IoBrushFamily, BrushProfile as IoBrushProfile,
    BrushRecipe as IoBrushRecipe, BrushTipShape as IoTipShape, CharcoalGrain as IoGrain,
    GalleryItem, LibraryProject, LibrarySort, LibraryStack, ProjectLibrary,
};
use serde::Serialize;
use uuid::Uuid;

use crate::ffi_types::*;
use crate::recovery::InkRecoverySnapshot;
use crate::InkEngine;

pub struct InkLibrary {
    pub(crate) lib: ProjectLibrary,
}

fn project_to_json_value(p: &LibraryProject) -> serde_json::Value {
    serde_json::json!({
        "id": p.id.as_hyphenated().encode_upper(&mut Uuid::encode_buffer()).to_string(),
        "title": p.title,
        "file_name": p.file_name,
        "thumb_file_name": p.thumb_file_name,
        "width": p.width,
        "height": p.height,
        "dpi": p.dpi,
        "color_space": p.color_space.as_i32(),
        "created_at": p.created_at.to_rfc3339(),
        "modified_at": p.modified_at.to_rfc3339(),
        "stack_id": p.stack_id.map(|s| s.as_hyphenated().encode_upper(&mut Uuid::encode_buffer()).to_string()),
        "is_locked": p.is_locked,
        "file_size_bytes": p.file_size_bytes,
    })
}

fn stack_to_json_value(s: &LibraryStack) -> serde_json::Value {
    serde_json::json!({
        "id": s.id.as_hyphenated().encode_upper(&mut Uuid::encode_buffer()).to_string(),
        "title": s.title,
        "created_at": s.created_at.to_rfc3339(),
        "modified_at": s.modified_at.to_rfc3339(),
    })
}

fn recipe_from_ffi(settings: &InkBrushSettings) -> Result<IoBrushRecipe, InkError> {
    let eng_settings = settings.to_brush_settings()?;
    let p = eng_settings.profile();
    let brush = IoBrushFamily::from_i32(eng_settings.brush as i32)
        .ok_or_else(|| InkError::InvalidArg("无效笔刷族".into()))?;
    let tip_shape = IoTipShape::from_i32(p.tip_shape as i32)
        .ok_or_else(|| InkError::InvalidArg("无效笔尖形状".into()))?;
    Ok(IoBrushRecipe {
        brush,
        profile: IoBrushProfile {
            tip_shape,
            hardness: p.hardness,
            roundness: p.roundness,
            angle: p.angle,
            follow_direction: p.follow_direction,
            spacing: p.spacing,
            flow: p.flow,
            pressure_size_enabled: p.pressure_size_enabled,
            size_pressure_min: p.size_pressure_min,
            size_pressure_curve: p.size_pressure_curve,
            pressure_flow_enabled: p.pressure_flow_enabled,
            flow_pressure_min: p.flow_pressure_min,
            flow_pressure_curve: p.flow_pressure_curve,
            tilt_enabled: p.tilt_enabled,
            smoothing: p.smoothing,
            prediction_ms: p.prediction_ms,
            charcoal_grain: Some(IoGrain {
                intensity: p.grain.intensity,
                size: p.grain.size,
            }),
            opacity_uses_pressure: if p.pressure_opacity_enabled {
                Some(true)
            } else {
                None
            },
        },
        size: eng_settings.size,
        opacity: eng_settings.opacity,
        pigment: eng_settings.pigment,
    })
}

#[no_mangle]
pub unsafe extern "C" fn inkstone_library_open(
    utf8_root_dir_or_null: *const c_char,
) -> *mut InkLibrary {
    let res = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let root_opt = opt_cstr_to_str(utf8_root_dir_or_null)?;
        let lib = ProjectLibrary::open(root_opt.map(Path::new))?;
        Ok::<_, InkError>(Box::into_raw(Box::new(InkLibrary { lib })))
    }));
    match res {
        Ok(Ok(ptr)) => ptr,
        Ok(Err(err)) => {
            set_last_error(err.to_string());
            std::ptr::null_mut()
        }
        Err(_) => {
            set_last_error("Rust panic in inkstone_library_open");
            std::ptr::null_mut()
        }
    }
}

#[no_mangle]
pub unsafe extern "C" fn inkstone_library_destroy(lib: *mut InkLibrary) {
    let _ = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        if !lib.is_null() {
            drop(Box::from_raw(lib));
        }
    }));
}

#[no_mangle]
pub unsafe extern "C" fn inkstone_library_list_json(
    lib: *const InkLibrary,
    utf8_search_or_null: *const c_char,
    locked_only: InkBool,
    stack_id_or_zero: InkUuid,
    out_json: *mut *mut c_char,
) -> InkStatus {
    ffi_guard(|| {
        if lib.is_null() || out_json.is_null() {
            return Err(InkError::NullPointer("lib or out_json".into()));
        }
        let search = opt_cstr_to_str(utf8_search_or_null)?.unwrap_or("");
        let listing = match stack_id_or_zero.to_option_uuid() {
            Some(sid) => (*lib).lib.sorted_projects_in_stack(sid, search),
            None => (*lib)
                .lib
                .sorted_top_level_items(search, locked_only != 0),
        };
        let items: Vec<serde_json::Value> = listing
            .items
            .iter()
            .map(|item| match item {
                GalleryItem::Project { project } => serde_json::json!({
                    "kind": "project",
                    "project": project_to_json_value(project),
                }),
                GalleryItem::Stack { stack, projects } => serde_json::json!({
                    "kind": "stack",
                    "stack": stack_to_json_value(stack),
                    "projects": projects.iter().map(project_to_json_value).collect::<Vec<_>>(),
                }),
            })
            .collect();
        let json = serde_json::to_string(&items)?;
        *out_json = alloc_c_string(json);
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn inkstone_library_set_sort(
    lib: *mut InkLibrary,
    sort: InkLibrarySort,
) -> InkStatus {
    ffi_guard(|| {
        if lib.is_null() {
            return Err(InkError::NullPointer("lib".into()));
        }
        let s = LibrarySort::from_i32(sort)
            .ok_or_else(|| InkError::InvalidArg(format!("无效排序模式: {sort}")))?;
        (*lib).lib.set_sort(s)?;
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn inkstone_library_create_project(
    lib: *mut InkLibrary,
    engine: *mut InkEngine,
    utf8_title: *const c_char,
    width: u32,
    height: u32,
    dpi: u32,
    color_space: InkColorSpace,
    with_paper: InkBool,
    stack_id_or_zero: InkUuid,
    out_project_id: *mut InkUuid,
) -> InkStatus {
    ffi_guard(|| {
        if lib.is_null() || engine.is_null() {
            return Err(InkError::NullPointer("lib or engine".into()));
        }
        let title = opt_cstr_to_str(utf8_title)?.unwrap_or("未命名作品");
        let cs = parse_color_space(color_space)?;
        let mut eng = (*engine).inner.lock();
        let mut candidate = Engine::new_with_spec(eng.gpu.clone(), width, height, dpi, cs, with_paper != 0)?;
        let io_doc = candidate.to_io_document()?;
        let (cover_rgba, cw, ch) = candidate.document_preview(512)?;
        let cover_png = encode_png_bytes(&cover_rgba, cw, ch, 144).ok();
        let project = (*lib).lib.create_project(
            title,
            &io_doc,
            stack_id_or_zero.to_option_uuid(),
            cover_png.as_deref(),
        )?;
        let mut notifications = Vec::new();
        while let Some(msg) = candidate.take_notification() {
            notifications.push(msg);
        }
        eng.replace(candidate.doc, true);
        for msg in notifications {
            eng.push_message(msg);
        }
        if !out_project_id.is_null() {
            *out_project_id = InkUuid::from_uuid(project.id);
        }
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn inkstone_library_import_project(
    lib: *mut InkLibrary,
    engine: *mut InkEngine,
    utf8_file_path: *const c_char,
    stack_id_or_zero: InkUuid,
    out_project_id: *mut InkUuid,
) -> InkStatus {
    ffi_guard(|| {
        if lib.is_null() || engine.is_null() {
            return Err(InkError::NullPointer("lib or engine".into()));
        }
        let path_str = cstr_to_str(utf8_file_path, "utf8_file_path")?;
        let path = Path::new(path_str);
        let mut eng = (*engine).inner.lock();
        let mut candidate = Engine::new(eng.gpu.clone(), 1, 1)?;
        candidate.import_file(path)?;
        let io_doc = candidate.to_io_document()?;
        let (cover_rgba, cw, ch) = candidate.document_preview(512)?;
        let cover_png = encode_png_bytes(&cover_rgba, cw, ch, 144).ok();
        let title = path
            .file_stem()
            .and_then(|s| s.to_str())
            .unwrap_or("导入画稿");
        let project = (*lib).lib.create_project(
            title,
            &io_doc,
            stack_id_or_zero.to_option_uuid(),
            cover_png.as_deref(),
        )?;
        let mut notifications = Vec::new();
        while let Some(msg) = candidate.take_notification() {
            notifications.push(msg);
        }
        eng.replace(candidate.doc, true);
        for msg in notifications {
            eng.push_message(msg);
        }
        if !out_project_id.is_null() {
            *out_project_id = InkUuid::from_uuid(project.id);
        }
        Ok(())
    })
}

/// Creates a new gallery entry from a native checkpoint and switches the engine to that entry.
///
/// # Safety
/// Both handles must be live. The path and optional title must be NUL-terminated UTF-8 strings.
/// The output pointer must be writable for one `InkUuid`.
#[no_mangle]
pub unsafe extern "C" fn inkstone_library_import_recovery(
    lib: *mut InkLibrary,
    engine: *mut InkEngine,
    utf8_file_path: *const c_char,
    utf8_title: *const c_char,
    locked: InkBool,
    out_project_id: *mut InkUuid,
) -> InkStatus {
    ffi_guard(|| {
        if out_project_id.is_null() {
            return Err(InkError::NullPointer("out_project_id".into()));
        }
        *out_project_id = InkUuid::ZERO;
        if lib.is_null() || engine.is_null() {
            return Err(InkError::NullPointer("lib or engine".into()));
        }
        let path = Path::new(cstr_to_str(utf8_file_path, "utf8_file_path")?);
        let title = opt_cstr_to_str(utf8_title)?
            .filter(|title| !title.trim().is_empty())
            .unwrap_or("未命名恢复画稿");
        let doc = inkstone_io::read_inkstone(path)?;
        let mut eng = (*engine).inner.lock();
        let painting = Engine::painting_from_io_document(eng.gpu.as_ref(), &doc)?;
        let (rgba, width, height) =
            Engine::render_painting_preview(eng.gpu.clone(), painting.clone(), 512)?;
        let cover = encode_png_bytes(&rgba, width, height, 144).ok();
        let project = (*lib).lib.create_project_with_lock(
            title, &doc, None, cover.as_deref(), locked != 0,
        )?;
        eng.replace(painting, true);
        *out_project_id = InkUuid::from_uuid(project.id);
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn inkstone_library_open_project(
    lib: *const InkLibrary,
    engine: *mut InkEngine,
    project_id: InkUuid,
) -> InkStatus {
    ffi_guard(|| {
        if lib.is_null() || engine.is_null() {
            return Err(InkError::NullPointer("lib or engine".into()));
        }
        let io_doc = (*lib).lib.load_project(project_id.to_uuid())?;
        let mut eng = (*engine).inner.lock();
        let painting = Engine::painting_from_io_document(eng.gpu.as_ref(), &io_doc)?;
        eng.replace(painting, true);
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn inkstone_library_save_project(
    lib: *mut InkLibrary,
    engine: *mut InkEngine,
    project_id: InkUuid,
) -> InkStatus {
    ffi_guard(|| {
        if lib.is_null() || engine.is_null() {
            return Err(InkError::NullPointer("lib or engine".into()));
        }
        let snapshot = {
            let mut eng = (*engine).inner.lock();
            InkRecoverySnapshot::from_engine_committed(&mut eng)?
        };
        let revision = snapshot.revision;
        let (io_doc, cover_png) = snapshot.into_io_document_and_cover(512)?;
        (*lib)
            .lib
            .save_project(project_id.to_uuid(), &io_doc, cover_png.as_deref())?;
        (*engine).inner.lock().mark_saved_revision(revision);
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn inkstone_library_save_new_project(
    lib: *mut InkLibrary,
    engine: *mut InkEngine,
    utf8_title: *const c_char,
    out_project_id: *mut InkUuid,
) -> InkStatus {
    ffi_guard(|| {
        if out_project_id.is_null() {
            return Err(InkError::NullPointer("out_project_id".into()));
        }
        *out_project_id = InkUuid::ZERO;
        if lib.is_null() || engine.is_null() {
            return Err(InkError::NullPointer("lib or engine".into()));
        }
        let title = opt_cstr_to_str(utf8_title)?.unwrap_or("未命名作品");
        let snapshot = {
            let mut eng = (*engine).inner.lock();
            InkRecoverySnapshot::from_engine_committed(&mut eng)?
        };
        let revision = snapshot.revision;
        let (document, cover) = snapshot.into_io_document_and_cover(512)?;
        let project = (*lib)
            .lib
            .create_project(title, &document, None, cover.as_deref())?;
        (*engine).inner.lock().mark_saved_revision(revision);
        *out_project_id = InkUuid::from_uuid(project.id);
        Ok(())
    })
}

/// # Safety
/// Consumes `snapshot` on every return (including error). Executes batched GPU tile readback,
/// 512px cover rendering, and atomic disk persistence completely off the interactive engine lock.
#[no_mangle]
pub unsafe extern "C" fn inkstone_library_save_snapshot(
    lib: *mut InkLibrary,
    project_id_or_zero: InkUuid,
    utf8_title_or_null: *const c_char,
    snapshot: *mut InkRecoverySnapshot,
    out_project_id_or_null: *mut InkUuid,
) -> InkStatus {
    ffi_guard(|| {
        let snapshot = if snapshot.is_null() {
            return Err(InkError::NullPointer("snapshot".into()));
        } else {
            Box::from_raw(snapshot)
        };
        if !out_project_id_or_null.is_null() {
            *out_project_id_or_null = InkUuid::ZERO;
        }
        if lib.is_null() {
            return Err(InkError::NullPointer("lib".into()));
        }
        let title = opt_cstr_to_str(utf8_title_or_null)?.unwrap_or("未命名作品");
        let (io_doc, cover_png) = snapshot.into_io_document_and_cover(512)?;
        match project_id_or_zero.to_option_uuid() {
            Some(project_id) => {
                (*lib)
                    .lib
                    .save_project(project_id, &io_doc, cover_png.as_deref())?;
                if !out_project_id_or_null.is_null() {
                    *out_project_id_or_null = InkUuid::from_uuid(project_id);
                }
            }
            None => {
                let project = (*lib)
                    .lib
                    .create_project(title, &io_doc, None, cover_png.as_deref())?;
                if !out_project_id_or_null.is_null() {
                    *out_project_id_or_null = InkUuid::from_uuid(project.id);
                }
            }
        }
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn inkstone_library_duplicate_project(
    lib: *mut InkLibrary,
    project_id: InkUuid,
    out_new_id: *mut InkUuid,
) -> InkStatus {
    ffi_guard(|| {
        if lib.is_null() {
            return Err(InkError::NullPointer("lib".into()));
        }
        let copy = (*lib).lib.duplicate_project(project_id.to_uuid())?;
        if !out_new_id.is_null() {
            *out_new_id = InkUuid::from_uuid(copy.id);
        }
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn inkstone_library_rename_project(
    lib: *mut InkLibrary,
    project_id: InkUuid,
    utf8_title: *const c_char,
) -> InkStatus {
    ffi_guard(|| {
        if lib.is_null() {
            return Err(InkError::NullPointer("lib".into()));
        }
        let title = cstr_to_str(utf8_title, "utf8_title")?;
        (*lib).lib.rename_project(project_id.to_uuid(), title)?;
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn inkstone_library_delete_project(
    lib: *mut InkLibrary,
    project_id: InkUuid,
) -> InkStatus {
    ffi_guard(|| {
        if lib.is_null() {
            return Err(InkError::NullPointer("lib".into()));
        }
        (*lib).lib.delete_project(project_id.to_uuid())?;
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn inkstone_library_set_locked(
    lib: *mut InkLibrary,
    project_id: InkUuid,
    locked: InkBool,
) -> InkStatus {
    ffi_guard(|| {
        if lib.is_null() {
            return Err(InkError::NullPointer("lib".into()));
        }
        (*lib).lib.set_locked(project_id.to_uuid(), locked != 0)?;
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn inkstone_library_get_thumbnail_path(
    lib: *const InkLibrary,
    project_id: InkUuid,
    out_utf8_path: *mut *mut c_char,
) -> InkStatus {
    ffi_guard(|| {
        if lib.is_null() || out_utf8_path.is_null() {
            return Err(InkError::NullPointer("lib or out_utf8_path".into()));
        }
        let p = (*lib).lib.thumb_path(project_id.to_uuid());
        *out_utf8_path = alloc_c_string(p.to_string_lossy().into_owned());
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn inkstone_library_create_stack(
    lib: *mut InkLibrary,
    utf8_title: *const c_char,
    project_ids: *const InkUuid,
    count: usize,
    out_stack_id: *mut InkUuid,
) -> InkStatus {
    ffi_guard(|| {
        if lib.is_null() {
            return Err(InkError::NullPointer("lib".into()));
        }
        let title = opt_cstr_to_str(utf8_title)?.unwrap_or("新建叠放组");
        let ids: Vec<Uuid> = if count > 0 && !project_ids.is_null() {
            std::slice::from_raw_parts(project_ids, count)
                .iter()
                .map(|u| u.to_uuid())
                .collect()
        } else {
            Vec::new()
        };
        let stack = (*lib).lib.create_stack(title, &ids)?;
        if !out_stack_id.is_null() {
            *out_stack_id = InkUuid::from_uuid(stack.id);
        }
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn inkstone_library_add_to_stack(
    lib: *mut InkLibrary,
    project_id: InkUuid,
    stack_id: InkUuid,
) -> InkStatus {
    ffi_guard(|| {
        if lib.is_null() {
            return Err(InkError::NullPointer("lib".into()));
        }
        (*lib)
            .lib
            .add_to_stack(project_id.to_uuid(), stack_id.to_uuid())?;
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn inkstone_library_remove_from_stack(
    lib: *mut InkLibrary,
    project_id: InkUuid,
) -> InkStatus {
    ffi_guard(|| {
        if lib.is_null() {
            return Err(InkError::NullPointer("lib".into()));
        }
        (*lib).lib.remove_from_stack(project_id.to_uuid())?;
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn inkstone_library_rename_stack(
    lib: *mut InkLibrary,
    stack_id: InkUuid,
    utf8_title: *const c_char,
) -> InkStatus {
    ffi_guard(|| {
        if lib.is_null() {
            return Err(InkError::NullPointer("lib".into()));
        }
        let title = cstr_to_str(utf8_title, "utf8_title")?;
        (*lib).lib.rename_stack(stack_id.to_uuid(), title)?;
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn inkstone_library_ungroup_stack(
    lib: *mut InkLibrary,
    stack_id: InkUuid,
) -> InkStatus {
    ffi_guard(|| {
        if lib.is_null() {
            return Err(InkError::NullPointer("lib".into()));
        }
        (*lib).lib.ungroup_stack(stack_id.to_uuid())?;
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn inkstone_library_delete_stack(
    lib: *mut InkLibrary,
    stack_id: InkUuid,
    delete_projects: InkBool,
) -> InkStatus {
    ffi_guard(|| {
        if lib.is_null() {
            return Err(InkError::NullPointer("lib".into()));
        }
        (*lib)
            .lib
            .delete_stack(stack_id.to_uuid(), delete_projects != 0)?;
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn inkstone_templates_list_json(
    screen_width_px: u32,
    screen_height_px: u32,
    out_json: *mut *mut c_char,
) -> InkStatus {
    ffi_guard(|| {
        if out_json.is_null() {
            return Err(InkError::NullPointer("out_json".into()));
        }
        *out_json = alloc_c_string(CanvasPreset::templates_json(
            screen_width_px,
            screen_height_px,
        ));
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn inkstone_presets_list_json(
    lib: *const InkLibrary,
    out_json: *mut *mut c_char,
) -> InkStatus {
    ffi_guard(|| {
        if out_json.is_null() {
            return Err(InkError::NullPointer("out_json".into()));
        }
        let list = if lib.is_null() {
            inkstone_io::factory_brush_presets()
        } else {
            (*lib).lib.all_presets()?
        };
        #[derive(Serialize)]
        struct PresetOut<'a> {
            id: &'a str,
            title: &'a str,
            group: i32,
            folder: &'a str,
            brush: i32,
            size: f32,
            opacity: f32,
            pigment: bool,
            profile: &'a IoBrushProfile,
        }
        let items: Vec<PresetOut<'_>> = list
            .iter()
            .map(|p| PresetOut {
                id: &p.id,
                title: &p.title,
                group: p.group as i32,
                folder: &p.folder,
                brush: p.recipe.brush as i32,
                size: p.recipe.size,
                opacity: p.recipe.opacity,
                pigment: p.recipe.pigment,
                profile: &p.recipe.profile,
            })
            .collect();
        *out_json = alloc_c_string(serde_json::to_string(&items)?);
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn inkstone_presets_add_custom(
    lib: *mut InkLibrary,
    utf8_title: *const c_char,
    settings: *const InkBrushSettings,
    out_preset_id: *mut *mut c_char,
) -> InkStatus {
    ffi_guard(|| {
        if lib.is_null() || settings.is_null() {
            return Err(InkError::NullPointer("lib or settings".into()));
        }
        let title = cstr_to_str(utf8_title, "utf8_title")?;
        let recipe = recipe_from_ffi(&*settings)?;
        let preset = (*lib).lib.add_custom_preset(title, recipe)?;
        if !out_preset_id.is_null() {
            *out_preset_id = alloc_c_string(preset.id);
        }
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn inkstone_presets_rename_custom(
    lib: *mut InkLibrary,
    utf8_preset_id: *const c_char,
    utf8_title: *const c_char,
) -> InkStatus {
    ffi_guard(|| {
        if lib.is_null() {
            return Err(InkError::NullPointer("lib".into()));
        }
        let id = cstr_to_str(utf8_preset_id, "utf8_preset_id")?;
        let title = cstr_to_str(utf8_title, "utf8_title")?;
        (*lib).lib.rename_custom_preset(id, title)?;
        Ok(())
    })
}

/// # Safety
/// The library handle must remain live. Both input strings must be NUL-terminated UTF-8.
#[no_mangle]
pub unsafe extern "C" fn inkstone_presets_move_custom(
    lib: *mut InkLibrary,
    utf8_preset_id: *const c_char,
    utf8_folder: *const c_char,
) -> InkStatus {
    ffi_guard(|| {
        if lib.is_null() {
            return Err(InkError::NullPointer("lib".into()));
        }
        let id = cstr_to_str(utf8_preset_id, "utf8_preset_id")?;
        let folder = cstr_to_str(utf8_folder, "utf8_folder")?;
        (*lib).lib.move_custom_preset(id, folder)?;
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn inkstone_presets_delete_custom(
    lib: *mut InkLibrary,
    utf8_preset_id: *const c_char,
) -> InkStatus {
    ffi_guard(|| {
        if lib.is_null() {
            return Err(InkError::NullPointer("lib".into()));
        }
        let id = cstr_to_str(utf8_preset_id, "utf8_preset_id")?;
        (*lib).lib.remove_custom_preset(id)?;
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn inkstone_workspace_load_json(
    lib: *const InkLibrary,
    out_json: *mut *mut c_char,
) -> InkStatus {
    ffi_guard(|| {
        if lib.is_null() || out_json.is_null() {
            return Err(InkError::NullPointer("lib or out_json".into()));
        }
        let path = (*lib).lib.root_dir().join("workspace_state.json");
        let text = if path.exists() {
            fs::read_to_string(&path)?
        } else {
            "{}".to_string()
        };
        *out_json = alloc_c_string(text);
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn inkstone_workspace_save_json(
    lib: *mut InkLibrary,
    utf8_json: *const c_char,
) -> InkStatus {
    ffi_guard(|| {
        if lib.is_null() {
            return Err(InkError::NullPointer("lib".into()));
        }
        let raw = cstr_to_str(utf8_json, "utf8_json")?;
        // Validate JSON syntax while preserving UI-specific fields verbatim.
        let _: serde_json::Value = serde_json::from_str(raw)?;
        let root = (*lib).lib.root_dir();
        fs::create_dir_all(root)?;
        let tmp = root.join(format!(".workspace-{}.tmp", Uuid::new_v4()));
        fs::write(&tmp, raw.as_bytes())?;
        let dst = root.join("workspace_state.json");
        if let Err(err) = fs::rename(&tmp, &dst) {
            let _ = fs::remove_file(&tmp);
            return Err(err.into());
        }
        Ok(())
    })
}
