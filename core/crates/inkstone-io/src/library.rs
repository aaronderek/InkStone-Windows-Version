//! Gallery `ProjectLibrary`, custom `BrushPresetStore`, canvas `CanvasTemplateGroup` presets,
//! and `WorkspaceState` JSON persistence under `%LOCALAPPDATA%\InkStone\`.

use std::collections::{HashMap, HashSet};
use std::fs::{self, File};
use std::io::Write;
use std::path::{Path, PathBuf};
use parking_lot::Mutex;

use chrono::{DateTime, SecondsFormat, Utc};
use serde::{Deserialize, Serialize};
use uuid::Uuid;

use crate::error::{IoError, IoResult};
use crate::image_io;
use crate::native_format;
use crate::types::{
    uuid_upper, BrushFamily, BrushPreset, BrushPresetGroup, BrushProfile, BrushRecipe,
    CanvasColorSpace, CharcoalGrain, EraserSettings, PaintingDocument, RgbColor, MAX_CANVAS_SIDE,
};

/// Returns the default user data root (`%LOCALAPPDATA%\InkStone` on Windows).
pub fn default_data_root() -> PathBuf {
    if let Ok(local) = std::env::var("LOCALAPPDATA") {
        if !local.is_empty() {
            return PathBuf::from(local).join("InkStone");
        }
    }
    if let Ok(appdata) = std::env::var("APPDATA") {
        if !appdata.is_empty() {
            return PathBuf::from(appdata).join("InkStone");
        }
    }
    std::env::temp_dir().join("InkStone")
}

fn atomic_write_bytes(path: &Path, bytes: &[u8]) -> IoResult<()> {
    let parent = path
        .parent()
        .filter(|p| !p.as_os_str().is_empty())
        .unwrap_or_else(|| Path::new("."));
    fs::create_dir_all(parent)?;
    let tmp = parent.join(format!(".tmp-{}", Uuid::new_v4()));
    let write_res = (|| -> IoResult<()> {
        let mut f = File::create(&tmp)?;
        f.write_all(bytes)?;
        f.flush()?;
        f.sync_all()?;
        Ok(())
    })();
    if let Err(e) = write_res {
        let _ = fs::remove_file(&tmp);
        return Err(e);
    }
    if let Err(e) = fs::rename(&tmp, path) {
        let _ = fs::remove_file(&tmp);
        return Err(e.into());
    }
    Ok(())
}

// ============================================================================
// Gallery Library
// ============================================================================

/// Gallery sort mode matching macOS `LibrarySort` and `InkLibrarySort`.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum LibrarySort {
    #[default]
    ModifiedDesc = 0,
    CreatedDesc = 1,
    NameAsc = 2,
    SizeDesc = 3,
}

impl LibrarySort {
    pub fn from_i32(v: i32) -> Option<Self> {
        match v {
            0 => Some(Self::ModifiedDesc),
            1 => Some(Self::CreatedDesc),
            2 => Some(Self::NameAsc),
            3 => Some(Self::SizeDesc),
            _ => None,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LibraryProject {
    #[serde(with = "uuid_upper")]
    pub id: Uuid,
    pub title: String,
    pub file_name: String,
    pub thumb_file_name: String,
    pub width: u32,
    pub height: u32,
    pub dpi: u32,
    pub color_space: CanvasColorSpace,
    #[serde(serialize_with = "serialize_iso8601")]
    pub created_at: DateTime<Utc>,
    #[serde(serialize_with = "serialize_iso8601")]
    pub modified_at: DateTime<Utc>,
    #[serde(rename = "stackID", default, skip_serializing_if = "Option::is_none")]
    pub stack_id: Option<Uuid>,
    pub is_locked: bool,
    pub file_size_bytes: u64,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LibraryStack {
    #[serde(with = "uuid_upper")]
    pub id: Uuid,
    pub title: String,
    #[serde(serialize_with = "serialize_iso8601")]
    pub created_at: DateTime<Utc>,
    #[serde(serialize_with = "serialize_iso8601")]
    pub modified_at: DateTime<Utc>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(tag = "kind", rename_all = "camelCase")]
pub enum GalleryItem {
    Project {
        project: LibraryProject,
    },
    Stack {
        stack: LibraryStack,
        projects: Vec<LibraryProject>,
    },
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct GalleryListing {
    pub sort: LibrarySort,
    pub items: Vec<GalleryItem>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct LibraryIndex {
    version: u32,
    sort: LibrarySort,
    projects: Vec<LibraryProject>,
    stacks: Vec<LibraryStack>,
}

impl Default for LibraryIndex {
    fn default() -> Self {
        Self {
            version: 1,
            sort: LibrarySort::ModifiedDesc,
            projects: Vec::new(),
            stacks: Vec::new(),
        }
    }
}

/// Manages `%LOCALAPPDATA%\InkStone\Library\` (index, `.inkstone` files, thumbnails,
/// stacks, and crash-recovery receipts), plus `custom_brushes.json` and `workspace_state.json`.
pub struct ProjectLibrary {
    root_dir: PathBuf,
    library_dir: PathBuf,
    projects_dir: PathBuf,
    thumbs_dir: PathBuf,
    index_path: PathBuf,
    custom_brushes_path: PathBuf,
    workspace_state_path: PathBuf,
    state: Mutex<LibraryIndex>,
    brush_lock: Mutex<()>,
    workspace_lock: Mutex<()>,
}

impl ProjectLibrary {
    /// Opens or initializes the library at `root_dir` (or `%LOCALAPPDATA%\InkStone` if `None`).
    pub fn open(root_dir: Option<&Path>) -> IoResult<Self> {
        let root = root_dir
            .map(PathBuf::from)
            .unwrap_or_else(default_data_root);
        let library_dir = root.join("Library");
        let projects_dir = library_dir.join("Projects");
        let thumbs_dir = library_dir.join("Thumbnails");
        let index_path = library_dir.join("library.json");
        let custom_brushes_path = root.join("custom_brushes.json");
        let workspace_state_path = root.join("workspace_state.json");

        fs::create_dir_all(&root)?;
        fs::create_dir_all(&library_dir)?;
        fs::create_dir_all(&projects_dir)?;
        fs::create_dir_all(&thumbs_dir)?;

        let mut index = match fs::read(&index_path) {
            Ok(bytes) => serde_json::from_slice::<LibraryIndex>(&bytes)
                .map_err(|err| IoError::Format(format!("作品库索引无法读取：{err}")))?,
            Err(err) if err.kind() == std::io::ErrorKind::NotFound => LibraryIndex::default(),
            Err(err) => return Err(err.into()),
        };
        let stack_ids: HashSet<Uuid> = index.stacks.iter().map(|stack| stack.id).collect();
        for project in &mut index.projects {
            if project.stack_id.is_some_and(|id| !stack_ids.contains(&id)) {
                project.stack_id = None;
            }
        }

        let lib = Self {
            root_dir: root,
            library_dir,
            projects_dir,
            thumbs_dir,
            index_path,
            custom_brushes_path,
            workspace_state_path,
            state: Mutex::new(index),
            brush_lock: Mutex::new(()),
            workspace_lock: Mutex::new(()),
        };

        lib.recover_pending_projects();

        Ok(lib)
    }

    pub fn root_dir(&self) -> &Path {
        &self.root_dir
    }

    pub fn library_dir(&self) -> &Path {
        &self.library_dir
    }

    pub fn projects_dir(&self) -> &Path {
        &self.projects_dir
    }

    pub fn thumbs_dir(&self) -> &Path {
        &self.thumbs_dir
    }

    pub fn project_path(&self, id: Uuid) -> PathBuf {
        let state = self.state.lock();
        if let Some(p) = state.projects.iter().find(|p| p.id == id) {
            self.projects_dir.join(&p.file_name)
        } else {
            self.projects_dir
                .join(format!("{}.inkstone", id.as_hyphenated().encode_upper(&mut Uuid::encode_buffer())))
        }
    }

    pub fn thumb_path(&self, id: Uuid) -> PathBuf {
        let state = self.state.lock();
        if let Some(p) = state.projects.iter().find(|p| p.id == id) {
            self.thumbs_dir.join(&p.thumb_file_name)
        } else {
            self.thumbs_dir
                .join(format!("{}.png", id.as_hyphenated().encode_upper(&mut Uuid::encode_buffer())))
        }
    }

    pub fn sort(&self) -> LibrarySort {
        self.state.lock().sort
    }

    pub fn set_sort(&self, sort: LibrarySort) -> IoResult<()> {
        let mut state = self.state.lock();
        if state.sort == sort {
            return Ok(());
        }
        let prev = state.sort;
        state.sort = sort;
        if let Err(e) = self.write_index(&state) {
            state.sort = prev;
            return Err(e);
        }
        Ok(())
    }

    pub fn project(&self, id: Uuid) -> Option<LibraryProject> {
        self.state
            .lock()
            .projects
            .iter()
            .find(|p| p.id == id)
            .cloned()
    }

    pub fn stack(&self, id: Uuid) -> Option<LibraryStack> {
        self.state
            .lock()
            .stacks
            .iter()
            .find(|s| s.id == id)
            .cloned()
    }

    /// Creates a project entry and writes its `.inkstone` document + optional PNG thumbnail
    /// with a crash-recovery `.pending` receipt.
    pub fn create_project(
        &self,
        title: &str,
        doc: &PaintingDocument,
        stack_id: Option<Uuid>,
        thumbnail_png: Option<&[u8]>,
    ) -> IoResult<LibraryProject> {
        self.create_project_with_lock(title, doc, stack_id, thumbnail_png, false)
    }

    /// Includes the initial lock flag in both the crash receipt and the index commit.
    pub fn create_project_with_lock(
        &self,
        title: &str,
        doc: &PaintingDocument,
        stack_id: Option<Uuid>,
        thumbnail_png: Option<&[u8]>,
        is_locked: bool,
    ) -> IoResult<LibraryProject> {
        let id = Uuid::new_v4();
        let id_str = id
            .as_hyphenated()
            .encode_upper(&mut Uuid::encode_buffer())
            .to_string();
        let file_name = format!("{id_str}.inkstone");
        let thumb_file_name = format!("{id_str}.png");
        let file_path = self.projects_dir.join(&file_name);
        let thumb_path = self.thumbs_dir.join(&thumb_file_name);

        let now = Utc::now();
        let resolved_stack = stack_id.filter(|&sid| self.stack(sid).is_some());
        let entry = LibraryProject {
            id,
            title: sanitize_title(title, "未命名画稿"),
            file_name,
            thumb_file_name,
            width: doc.width,
            height: doc.height,
            dpi: doc.dpi,
            color_space: doc.color_space,
            created_at: now,
            modified_at: now,
            stack_id: resolved_stack,
            is_locked,
            file_size_bytes: 0,
        };

        self.add_project_with_files(entry, || {
            native_format::write_inkstone(doc, &file_path)?;
            if let Some(png_bytes) = thumbnail_png {
                let _ = atomic_write_bytes(&thumb_path, png_bytes);
            }
            Ok(())
        })
    }

    /// Imports an external `.inkstone`, `.psd`, or raster image file into the library.
    pub fn import_file(
        &self,
        src_path: &Path,
        stack_id: Option<Uuid>,
        thumbnail_png: Option<&[u8]>,
    ) -> IoResult<(LibraryProject, PaintingDocument)> {
        let is_native = src_path
            .extension()
            .and_then(|e| e.to_str())
            .is_some_and(|e| e.eq_ignore_ascii_case("inkstone"));
        let doc = if is_native {
            native_format::read_inkstone(src_path)?
        } else {
            image_io::import_image(src_path)?
        };
        let title = src_path
            .file_stem()
            .and_then(|s| s.to_str())
            .unwrap_or("导入画稿");
        let project = self.create_project(title, &doc, stack_id, thumbnail_png)?;
        Ok((project, doc))
    }

    /// Loads the `.inkstone` document for `id`.
    pub fn load_project(&self, id: Uuid) -> IoResult<PaintingDocument> {
        if self.project(id).is_none() {
            return Err(IoError::NotFound("在作品库中找不到该画稿。".into()));
        }
        let path = self.project_path(id);
        native_format::read_inkstone(&path)
    }

    /// Saves `doc` (and optional updated PNG thumbnail) for an existing project `id`.
    pub fn save_project(
        &self,
        id: Uuid,
        doc: &PaintingDocument,
        thumbnail_png: Option<&[u8]>,
    ) -> IoResult<()> {
        if self.project(id).is_none() {
            return Err(IoError::NotFound("在作品库中找不到该画稿。".into()));
        }
        let file_path = self.project_path(id);
        let thumb_path = self.thumb_path(id);
        native_format::write_inkstone(doc, &file_path)?;
        if let Some(png_bytes) = thumbnail_png {
            let _ = atomic_write_bytes(&thumb_path, png_bytes);
        }
        self.finish_save(id, doc)
    }

    /// Updates library metadata after a document file has been written to `project_path(id)`.
    pub fn finish_save(&self, id: Uuid, doc: &PaintingDocument) -> IoResult<()> {
        let mut state = self.state.lock();
        let Some(idx) = state.projects.iter().position(|p| p.id == id) else {
            return Err(IoError::NotFound("在作品库中找不到该画稿。".into()));
        };
        let file_path = self.projects_dir.join(&state.projects[idx].file_name);
        let old_project = state.projects[idx].clone();
        let old_stacks = state.stacks.clone();
        let now = Utc::now();

        state.projects[idx].width = doc.width;
        state.projects[idx].height = doc.height;
        state.projects[idx].dpi = doc.dpi;
        state.projects[idx].color_space = doc.color_space;
        state.projects[idx].modified_at = now;
        state.projects[idx].file_size_bytes = file_size(&file_path);
        if let Some(sid) = state.projects[idx].stack_id {
            touch_stack(&mut state.stacks, sid, now);
        }

        if let Err(e) = self.write_index(&state) {
            state.projects[idx] = old_project;
            state.stacks = old_stacks;
            return Err(e);
        }
        Ok(())
    }

    pub fn duplicate_project(&self, id: Uuid) -> IoResult<LibraryProject> {
        let src = self
            .project(id)
            .ok_or_else(|| IoError::NotFound("找不到要复制的画稿。".into()))?;
        let new_id = Uuid::new_v4();
        let id_str = new_id
            .as_hyphenated()
            .encode_upper(&mut Uuid::encode_buffer())
            .to_string();
        let new_file_name = format!("{id_str}.inkstone");
        let new_thumb_name = format!("{id_str}.png");
        let src_file = self.projects_dir.join(&src.file_name);
        let dst_file = self.projects_dir.join(&new_file_name);
        let src_thumb = self.thumbs_dir.join(&src.thumb_file_name);
        let dst_thumb = self.thumbs_dir.join(&new_thumb_name);
        let now = Utc::now();

        let copy = LibraryProject {
            id: new_id,
            title: format!("{} 副本", src.title),
            file_name: new_file_name,
            thumb_file_name: new_thumb_name,
            width: src.width,
            height: src.height,
            dpi: src.dpi,
            color_space: src.color_space,
            created_at: now,
            modified_at: now,
            stack_id: src.stack_id,
            is_locked: src.is_locked,
            file_size_bytes: 0,
        };

        self.add_project_with_files(copy, || {
            let staging = dst_file.with_extension("inkstone.copying");
            let copy_res = fs::copy(&src_file, &staging).and_then(|_| fs::rename(&staging, &dst_file));
            if let Err(e) = copy_res {
                let _ = fs::remove_file(&staging);
                return Err(e.into());
            }
            if src_thumb.exists() {
                let _ = fs::copy(&src_thumb, &dst_thumb);
            }
            Ok(())
        })
    }

    pub fn rename_project(&self, id: Uuid, title: &str) -> IoResult<()> {
        let trimmed = title.trim();
        if trimmed.is_empty() {
            return Err(IoError::InvalidArg("请输入作品名称。".into()));
        }
        let mut state = self.state.lock();
        let Some(idx) = state.projects.iter().position(|p| p.id == id) else {
            return Err(IoError::NotFound("找不到此作品。".into()));
        };
        let prev_projects = state.projects.clone();
        let prev_stacks = state.stacks.clone();
        let now = Utc::now();

        state.projects[idx].title = trimmed.to_string();
        state.projects[idx].modified_at = now;
        if let Some(sid) = state.projects[idx].stack_id {
            touch_stack(&mut state.stacks, sid, now);
        }

        if let Err(e) = self.write_index(&state) {
            state.projects = prev_projects;
            state.stacks = prev_stacks;
            return Err(e);
        }
        Ok(())
    }

    pub fn delete_project(&self, id: Uuid) -> IoResult<()> {
        let mut state = self.state.lock();
        let Some(idx) = state.projects.iter().position(|project| project.id == id) else {
            return Ok(());
        };
        let previous_stacks = state.stacks.clone();
        let project = state.projects.remove(idx);
        if let Some(stack_id) = project.stack_id {
            touch_stack(&mut state.stacks, stack_id, Utc::now());
        }
        if let Err(err) = self.write_index(&state) {
            state.projects.insert(idx, project);
            state.stacks = previous_stacks;
            return Err(err);
        }
        let _ = fs::remove_file(self.projects_dir.join(&project.file_name));
        let _ = fs::remove_file(self.thumbs_dir.join(&project.thumb_file_name));
        Ok(())
    }

    pub fn set_locked(&self, id: Uuid, locked: bool) -> IoResult<()> {
        let mut state = self.state.lock();
        let Some(idx) = state.projects.iter().position(|p| p.id == id) else {
            return Err(IoError::NotFound("找不到此作品。".into()));
        };
        let prev = state.projects[idx].is_locked;
        state.projects[idx].is_locked = locked;
        if let Err(e) = self.write_index(&state) {
            state.projects[idx].is_locked = prev;
            return Err(e);
        }
        Ok(())
    }

    pub fn create_stack(&self, title: &str, project_ids: &[Uuid]) -> IoResult<LibraryStack> {
        let now = Utc::now();
        let stack = LibraryStack {
            id: Uuid::new_v4(),
            title: sanitize_title(title, "新建叠放组"),
            created_at: now,
            modified_at: now,
        };
        let mut state = self.state.lock();
        let prev_projects = state.projects.clone();
        let prev_stacks = state.stacks.clone();

        state.stacks.push(stack.clone());
        let id_set: HashSet<Uuid> = project_ids.iter().copied().collect();
        for p in &mut state.projects {
            if id_set.contains(&p.id) {
                p.stack_id = Some(stack.id);
            }
        }
        if let Err(e) = self.write_index(&state) {
            state.projects = prev_projects;
            state.stacks = prev_stacks;
            return Err(e);
        }
        Ok(stack)
    }

    pub fn add_to_stack(&self, project_id: Uuid, stack_id: Uuid) -> IoResult<()> {
        let mut state = self.state.lock();
        if !state.stacks.iter().any(|s| s.id == stack_id) {
            return Err(IoError::NotFound("找不到目标叠放组。".into()));
        }
        let Some(idx) = state.projects.iter().position(|p| p.id == project_id) else {
            return Err(IoError::NotFound("找不到此作品。".into()));
        };
        let prev = state.projects[idx].stack_id;
        let prev_stacks = state.stacks.clone();
        state.projects[idx].stack_id = Some(stack_id);
        touch_stack(&mut state.stacks, stack_id, Utc::now());
        if let Err(e) = self.write_index(&state) {
            state.projects[idx].stack_id = prev;
            state.stacks = prev_stacks;
            return Err(e);
        }
        Ok(())
    }

    pub fn remove_from_stack(&self, project_id: Uuid) -> IoResult<()> {
        let mut state = self.state.lock();
        let Some(idx) = state.projects.iter().position(|p| p.id == project_id) else {
            return Err(IoError::NotFound("找不到此作品。".into()));
        };
        let Some(sid) = state.projects[idx].stack_id else {
            return Ok(());
        };
        let prev_stacks = state.stacks.clone();
        state.projects[idx].stack_id = None;
        touch_stack(&mut state.stacks, sid, Utc::now());
        if let Err(e) = self.write_index(&state) {
            state.projects[idx].stack_id = Some(sid);
            state.stacks = prev_stacks;
            return Err(e);
        }
        Ok(())
    }

    pub fn rename_stack(&self, stack_id: Uuid, title: &str) -> IoResult<()> {
        let trimmed = title.trim();
        if trimmed.is_empty() {
            return Err(IoError::InvalidArg("请输入叠放组名称。".into()));
        }
        let mut state = self.state.lock();
        let Some(idx) = state.stacks.iter().position(|s| s.id == stack_id) else {
            return Err(IoError::NotFound("找不到叠放组。".into()));
        };
        let prev = state.stacks[idx].clone();
        state.stacks[idx].title = trimmed.to_string();
        state.stacks[idx].modified_at = Utc::now();
        if let Err(e) = self.write_index(&state) {
            state.stacks[idx] = prev;
            return Err(e);
        }
        Ok(())
    }

    pub fn ungroup_stack(&self, stack_id: Uuid) -> IoResult<()> {
        let mut state = self.state.lock();
        let Some(s_idx) = state.stacks.iter().position(|s| s.id == stack_id) else {
            return Err(IoError::NotFound("找不到叠放组。".into()));
        };
        let prev_projects = state.projects.clone();
        let prev_stacks = state.stacks.clone();
        for p in &mut state.projects {
            if p.stack_id == Some(stack_id) {
                p.stack_id = None;
            }
        }
        state.stacks.remove(s_idx);
        if let Err(e) = self.write_index(&state) {
            state.projects = prev_projects;
            state.stacks = prev_stacks;
            return Err(e);
        }
        Ok(())
    }

    pub fn delete_stack(&self, stack_id: Uuid, delete_projects: bool) -> IoResult<()> {
        let mut state = self.state.lock();
        let Some(s_idx) = state.stacks.iter().position(|s| s.id == stack_id) else {
            return Err(IoError::NotFound("找不到叠放组。".into()));
        };
        let prev_projects = state.projects.clone();
        let prev_stacks = state.stacks.clone();
        let mut removed_files = Vec::new();

        if delete_projects {
            for p in &state.projects {
                if p.stack_id == Some(stack_id) {
                    removed_files.push((
                        self.projects_dir.join(&p.file_name),
                        self.thumbs_dir.join(&p.thumb_file_name),
                    ));
                }
            }
            state.projects.retain(|p| p.stack_id != Some(stack_id));
        } else {
            for p in &mut state.projects {
                if p.stack_id == Some(stack_id) {
                    p.stack_id = None;
                }
            }
        }
        state.stacks.remove(s_idx);
        if let Err(e) = self.write_index(&state) {
            state.projects = prev_projects;
            state.stacks = prev_stacks;
            return Err(e);
        }
        for (pf, tf) in removed_files {
            let _ = fs::remove_file(pf);
            let _ = fs::remove_file(tf);
        }
        Ok(())
    }

    pub fn sorted_top_level_items(&self, search: &str, locked_only: bool) -> GalleryListing {
        let state = self.state.lock();
        let query = search.trim().to_lowercase();
        let mut items = Vec::new();

        for p in &state.projects {
            if p.stack_id.is_some() {
                continue;
            }
            if locked_only && !p.is_locked {
                continue;
            }
            if !query.is_empty() && !p.title.to_lowercase().contains(&query) {
                continue;
            }
            items.push(GalleryItem::Project { project: p.clone() });
        }

        for stack in &state.stacks {
            let mut children: Vec<LibraryProject> = state
                .projects
                .iter()
                .filter(|p| p.stack_id == Some(stack.id))
                .cloned()
                .collect();
            if locked_only {
                children.retain(|p| p.is_locked);
            }
            if !query.is_empty() && !stack.title.to_lowercase().contains(&query) {
                children.retain(|p| p.title.to_lowercase().contains(&query));
            }
            if (locked_only || !query.is_empty()) && children.is_empty() {
                continue;
            }
            sort_projects(&mut children, state.sort);
            items.push(GalleryItem::Stack {
                stack: stack.clone(),
                projects: children,
            });
        }

        items.sort_by(|a, b| compare_gallery_items(a, b, state.sort));
        GalleryListing {
            sort: state.sort,
            items,
        }
    }

    pub fn sorted_projects_in_stack(&self, stack_id: Uuid, search: &str) -> GalleryListing {
        let state = self.state.lock();
        let query = search.trim().to_lowercase();
        let mut filtered: Vec<LibraryProject> = state
            .projects
            .iter()
            .filter(|p| {
                p.stack_id == Some(stack_id)
                    && (query.is_empty() || p.title.to_lowercase().contains(&query))
            })
            .cloned()
            .collect();
        sort_projects(&mut filtered, state.sort);
        GalleryListing {
            sort: state.sort,
            items: filtered
                .into_iter()
                .map(|project| GalleryItem::Project { project })
                .collect(),
        }
    }

    fn add_project_with_files(
        &self,
        mut entry: LibraryProject,
        write_files: impl FnOnce() -> IoResult<()>,
    ) -> IoResult<LibraryProject> {
        let id_str = entry
            .id
            .as_hyphenated()
            .encode_upper(&mut Uuid::encode_buffer())
            .to_string();
        let receipt = self.projects_dir.join(format!("{id_str}.pending"));
        let receipt_bytes = serde_json::to_vec(&entry)?;
        atomic_write_bytes(&receipt, &receipt_bytes)?;

        if let Err(e) = write_files() {
            let _ = fs::remove_file(self.projects_dir.join(&entry.file_name));
            let _ = fs::remove_file(self.thumbs_dir.join(&entry.thumb_file_name));
            let _ = fs::remove_file(&receipt);
            return Err(e);
        }

        entry.file_size_bytes = file_size(&self.projects_dir.join(&entry.file_name));
        let mut state = self.state.lock();
        let prev_stacks = state.stacks.clone();
        state.projects.push(entry.clone());
        if let Some(sid) = entry.stack_id {
            touch_stack(&mut state.stacks, sid, entry.modified_at);
        }
        if let Err(e) = self.write_index(&state) {
            state.projects.pop();
            state.stacks = prev_stacks;
            // The caller received a failure. Do not replay this transaction on restart.
            let _ = fs::remove_file(&receipt);
            let _ = fs::remove_file(self.projects_dir.join(&entry.file_name));
            let _ = fs::remove_file(self.thumbs_dir.join(&entry.thumb_file_name));
            return Err(e);
        }
        drop(state);

        let _ = fs::remove_file(&receipt);
        Ok(entry)
    }

    fn recover_pending_projects(&self) {
        let Ok(entries) = fs::read_dir(&self.projects_dir) else {
            return;
        };
        let mut receipts = Vec::new();
        let mut recovered = Vec::new();

        {
            let state = self.state.lock();
            let existing_ids: HashSet<Uuid> = state.projects.iter().map(|p| p.id).collect();
            let stack_ids: HashSet<Uuid> = state.stacks.iter().map(|s| s.id).collect();

            for item in entries.flatten() {
                let path = item.path();
                if path.extension().and_then(|e| e.to_str()) != Some("pending") {
                    continue;
                }
                let Ok(data) = fs::read(&path) else {
                    continue;
                };
                let Ok(mut entry) = serde_json::from_slice::<LibraryProject>(&data) else {
                    continue;
                };
                let id_str = entry
                    .id
                    .as_hyphenated()
                    .encode_upper(&mut Uuid::encode_buffer())
                    .to_string();
                let stem_ok = path
                    .file_stem()
                    .and_then(|s| s.to_str())
                    .is_some_and(|s| s.eq_ignore_ascii_case(&id_str));
                if !stem_ok
                    || !entry.file_name.eq_ignore_ascii_case(&format!("{id_str}.inkstone"))
                    || !entry.thumb_file_name.eq_ignore_ascii_case(&format!("{id_str}.png"))
                {
                    continue;
                }
                receipts.push(path.clone());
                let proj_path = self.projects_dir.join(&entry.file_name);
                let _ = fs::remove_file(proj_path.with_extension("inkstone.copying"));
                if existing_ids.contains(&entry.id) || !proj_path.exists() {
                    continue;
                }
                if let Some(sid) = entry.stack_id {
                    if !stack_ids.contains(&sid) {
                        entry.stack_id = None;
                    }
                }
                entry.file_size_bytes = file_size(&proj_path);
                recovered.push(entry);
            }
        }

        if !recovered.is_empty() {
            let mut state = self.state.lock();
            state.projects.extend(recovered);
            if self.write_index(&state).is_err() {
                return;
            }
        }
        for r in receipts {
            let _ = fs::remove_file(r);
        }
    }

    fn write_index(&self, index: &LibraryIndex) -> IoResult<()> {
        let json = serde_json::to_vec_pretty(index)?;
        atomic_write_bytes(&self.index_path, &json)
    }

    // ------------------------------------------------------------------------
    // Custom Brush Presets (`custom_brushes.json`)
    // ------------------------------------------------------------------------

    pub fn custom_presets(&self) -> IoResult<Vec<BrushPreset>> {
        let _guard = self.brush_lock.lock();
        self.read_custom_presets_unlocked()
    }

    pub fn all_presets(&self) -> IoResult<Vec<BrushPreset>> {
        let mut all = factory_brush_presets();
        all.extend(self.custom_presets()?);
        Ok(all)
    }

    pub fn preset(&self, id: &str) -> Option<BrushPreset> {
        if let Some(f) = factory_brush_presets().into_iter().find(|p| p.id == id) {
            return Some(f);
        }
        self.custom_presets()
            .ok()
            .and_then(|list| list.into_iter().find(|p| p.id == id))
    }

    pub fn add_custom_preset(&self, title: &str, recipe: BrushRecipe) -> IoResult<BrushPreset> {
        let name = validate_preset_title(title)?;
        let preset = BrushPreset {
            id: format!(
                "custom.{}",
                Uuid::new_v4()
                    .as_hyphenated()
                    .encode_upper(&mut Uuid::encode_buffer())
            ),
            title: name,
            group: BrushPresetGroup::Custom,
            folder: String::new(),
            recipe,
        };
        self.append_custom_presets(std::slice::from_ref(&preset))?;
        Ok(preset)
    }

    /// Commit a complete import batch under the same lock as other catalog edits.
    pub fn append_custom_presets(&self, presets: &[BrushPreset]) -> IoResult<()> {
        if presets.is_empty() { return Ok(()); }
        let _guard = self.brush_lock.lock();
        let mut list = self.read_custom_presets_unlocked()?;
        list.extend_from_slice(presets);
        atomic_write_bytes(&self.custom_brushes_path, &serde_json::to_vec_pretty(&list)?)
    }

    pub fn rename_custom_preset(&self, id: &str, title: &str) -> IoResult<BrushPreset> {
        let name = validate_preset_title(title)?;
        self.update_custom_preset(id, |preset| preset.title = name)
    }

    pub fn move_custom_preset(&self, id: &str, folder: &str) -> IoResult<BrushPreset> {
        let folder = normalize_preset_folder(folder)?;
        self.update_custom_preset(id, |preset| preset.folder = folder)
    }

    fn update_custom_preset(&self, id: &str, update: impl FnOnce(&mut BrushPreset)) -> IoResult<BrushPreset> {
        let _guard = self.brush_lock.lock();
        let mut list = self.read_custom_presets_unlocked()?;
        let Some(idx) = list.iter().position(|p| p.id == id) else {
            return Err(IoError::NotFound("找不到这支自定义笔刷。".into()));
        };
        update(&mut list[idx]);
        let updated = list[idx].clone();
        let json = serde_json::to_vec_pretty(&list)?;
        atomic_write_bytes(&self.custom_brushes_path, &json)?;
        Ok(updated)
    }

    pub fn remove_custom_preset(&self, id: &str) -> IoResult<()> {
        let _guard = self.brush_lock.lock();
        let mut list = self.read_custom_presets_unlocked()?;
        let Some(idx) = list.iter().position(|p| p.id == id) else {
            return Err(IoError::NotFound("找不到这支自定义笔刷。".into()));
        };
        list.remove(idx);
        let json = serde_json::to_vec_pretty(&list)?;
        atomic_write_bytes(&self.custom_brushes_path, &json)
    }

    fn read_custom_presets_unlocked(&self) -> IoResult<Vec<BrushPreset>> {
        if !self.custom_brushes_path.exists() {
            return Ok(Vec::new());
        }
        let bytes = fs::read(&self.custom_brushes_path)?;
        Ok(serde_json::from_slice(&bytes)?)
    }

    // ------------------------------------------------------------------------
    // WorkspaceState (`workspace_state.json`)
    // ------------------------------------------------------------------------

    pub fn load_workspace_state(&self) -> WorkspaceState {
        let _guard = self.workspace_lock.lock();
        let Ok(bytes) = fs::read(&self.workspace_state_path) else {
            return WorkspaceState::default();
        };
        serde_json::from_slice(&bytes).unwrap_or_default()
    }

    pub fn save_workspace_state(&self, state: &WorkspaceState) -> IoResult<()> {
        let _guard = self.workspace_lock.lock();
        let json = serde_json::to_vec_pretty(state)?;
        atomic_write_bytes(&self.workspace_state_path, &json)
    }

    pub fn load_workspace_json(&self) -> IoResult<String> {
        let _guard = self.workspace_lock.lock();
        if !self.workspace_state_path.exists() {
            return Ok(serde_json::to_string_pretty(&WorkspaceState::default())?);
        }
        Ok(fs::read_to_string(&self.workspace_state_path)?)
    }

    pub fn save_workspace_json(&self, json: &str) -> IoResult<()> {
        let parsed: WorkspaceState = serde_json::from_str(json)?;
        self.save_workspace_state(&parsed)
    }
}

/// Folder paths are virtual brush-library locations, independent of the filesystem.
pub fn normalize_preset_folder(folder: &str) -> IoResult<String> {
    let mut names = Vec::new();
    for name in folder.split('/').map(str::trim).filter(|name| !name.is_empty()) {
        if names.len() >= 32 || name.len() > 512 || name.chars().any(char::is_control) {
            return Err(IoError::InvalidArg("笔刷文件夹名称或层级超出范围。".into()));
        }
        names.push(name);
    }
    Ok(names.join("/"))
}

fn validate_preset_title(title: &str) -> IoResult<String> {
    let trimmed = title.trim();
    if trimmed.is_empty() {
        return Err(IoError::InvalidArg("请输入笔刷名称。".into()));
    }
    Ok(trimmed.to_string())
}

fn sanitize_title(title: &str, fallback: &str) -> String {
    let trimmed = title.trim();
    if trimmed.is_empty() {
        fallback.to_string()
    } else {
        trimmed.to_string()
    }
}

fn file_size(path: &Path) -> u64 {
    fs::metadata(path).map(|m| m.len()).unwrap_or(0)
}

fn touch_stack(stacks: &mut [LibraryStack], id: Uuid, at: DateTime<Utc>) {
    if let Some(s) = stacks.iter_mut().find(|s| s.id == id) {
        s.modified_at = at;
    }
}

fn sort_projects(list: &mut [LibraryProject], sort: LibrarySort) {
    list.sort_by(|a, b| compare_projects(a, b, sort));
}

fn compare_projects(lhs: &LibraryProject, rhs: &LibraryProject, sort: LibrarySort) -> std::cmp::Ordering {
    let ord = match sort {
        LibrarySort::ModifiedDesc => rhs.modified_at.cmp(&lhs.modified_at),
        LibrarySort::CreatedDesc => rhs.created_at.cmp(&lhs.created_at),
        LibrarySort::NameAsc => lhs.title.to_lowercase().cmp(&rhs.title.to_lowercase()),
        LibrarySort::SizeDesc => {
            let la = u64::from(lhs.width) * u64::from(lhs.height);
            let ra = u64::from(rhs.width) * u64::from(rhs.height);
            ra.cmp(&la)
                .then_with(|| rhs.modified_at.cmp(&lhs.modified_at))
        }
    };
    ord.then_with(|| lhs.id.cmp(&rhs.id))
}

fn compare_gallery_items(lhs: &GalleryItem, rhs: &GalleryItem, sort: LibrarySort) -> std::cmp::Ordering {
    fn mod_date(item: &GalleryItem) -> DateTime<Utc> {
        match item {
            GalleryItem::Project { project } => project.modified_at,
            GalleryItem::Stack { stack, projects } => projects
                .iter()
                .map(|p| p.modified_at)
                .max()
                .map_or(stack.modified_at, |m| m.max(stack.modified_at)),
        }
    }
    fn created_date(item: &GalleryItem) -> DateTime<Utc> {
        match item {
            GalleryItem::Project { project } => project.created_at,
            GalleryItem::Stack { stack, .. } => stack.created_at,
        }
    }
    fn title(item: &GalleryItem) -> &str {
        match item {
            GalleryItem::Project { project } => &project.title,
            GalleryItem::Stack { stack, .. } => &stack.title,
        }
    }
    fn area(item: &GalleryItem) -> u64 {
        match item {
            GalleryItem::Project { project } => u64::from(project.width) * u64::from(project.height),
            GalleryItem::Stack { projects, .. } => projects
                .iter()
                .map(|p| u64::from(p.width) * u64::from(p.height))
                .max()
                .unwrap_or(0),
        }
    }
    fn id(item: &GalleryItem) -> Uuid {
        match item {
            GalleryItem::Project { project } => project.id,
            GalleryItem::Stack { stack, .. } => stack.id,
        }
    }

    let ord = match sort {
        LibrarySort::ModifiedDesc => mod_date(rhs).cmp(&mod_date(lhs)),
        LibrarySort::CreatedDesc => created_date(rhs).cmp(&created_date(lhs)),
        LibrarySort::NameAsc => title(lhs).to_lowercase().cmp(&title(rhs).to_lowercase()),
        LibrarySort::SizeDesc => area(rhs)
            .cmp(&area(lhs))
            .then_with(|| mod_date(rhs).cmp(&mod_date(lhs))),
    };
    ord.then_with(|| id(lhs).cmp(&id(rhs)))
}

// ============================================================================
// Factory Brush Presets (11 built-in presets matching BrushCatalog.swift)
// ============================================================================

fn make_factory_preset(
    id: &str,
    group: BrushPresetGroup,
    brush: BrushFamily,
    title: Option<&str>,
    size: Option<f32>,
    opacity: f32,
    pigment: bool,
    configure: impl FnOnce(&mut BrushProfile),
) -> BrushPreset {
    let mut profile = BrushProfile::default_for(brush);
    configure(&mut profile);
    BrushPreset {
        id: id.to_string(),
        title: title.unwrap_or_else(|| brush.title()).to_string(),
        group,
        folder: String::new(),
        recipe: BrushRecipe {
            brush,
            profile,
            size: size.unwrap_or_else(|| brush.default_size()),
            opacity,
            pigment,
        },
    }
}

/// Returns all 11 built-in factory brush presets matching macOS `BrushCatalog.factory`.
pub fn factory_brush_presets() -> Vec<BrushPreset> {
    vec![
        make_factory_preset("nineteen", BrushPresetGroup::Painting, BrushFamily::Nineteen, None, None, 1.0, true, |_| {}),
        make_factory_preset("hard-round", BrushPresetGroup::Painting, BrushFamily::Hard, None, None, 1.0, true, |_| {}),
        make_factory_preset("flat", BrushPresetGroup::Painting, BrushFamily::Hard, Some("扁平刷"), Some(56.0), 1.0, true, |p| {
            p.tip_shape = crate::types::BrushTipShape::Flat;
            p.hardness = 0.96;
            p.roundness = 0.37;
            p.angle = 343.0;
            p.spacing = 0.052;
            p.flow = 0.66;
            p.size_pressure_min = 0.50;
            p.pressure_flow_enabled = true;
            p.flow_pressure_min = 0.34;
        }),
        make_factory_preset("bristle", BrushPresetGroup::Painting, BrushFamily::Bristle, None, None, 1.0, true, |_| {}),
        make_factory_preset("airbrush", BrushPresetGroup::Painting, BrushFamily::Air, None, None, 1.0, true, |_| {}),
        make_factory_preset("graphite-2h", BrushPresetGroup::Sketching, BrushFamily::Pencil, Some("2H 结构铅笔"), Some(5.0), 0.73, false, |p| {
            p.hardness = 0.94;
            p.roundness = 0.97;
            p.spacing = 0.09;
            p.flow = 0.26;
            p.size_pressure_min = 0.58;
            p.size_pressure_curve = 0.82;
            p.flow_pressure_min = 0.17;
            p.flow_pressure_curve = 1.30;
            p.follow_direction = false;
            p.tilt_enabled = false;
            p.charcoal_grain = Some(CharcoalGrain { intensity: 0.34, size: 1.0 });
        }),
        make_factory_preset("graphite", BrushPresetGroup::Sketching, BrushFamily::Pencil, None, None, 1.0, false, |p| {
            p.charcoal_grain = Some(CharcoalGrain { intensity: 0.55, size: 1.0 });
            p.flow = 0.38;
            p.flow_pressure_curve = 1.14;
        }),
        make_factory_preset("graphite-6b", BrushPresetGroup::Sketching, BrushFamily::Pencil, Some("6B 石墨侧锋"), Some(18.0), 1.0, false, |p| {
            p.hardness = 0.57;
            p.roundness = 0.74;
            p.spacing = 0.10;
            p.flow = 0.56;
            p.size_pressure_min = 0.48;
            p.size_pressure_curve = 0.84;
            p.flow_pressure_min = 0.28;
            p.flow_pressure_curve = 0.90;
            p.charcoal_grain = Some(CharcoalGrain { intensity: 0.67, size: 1.2 });
        }),
        make_factory_preset("soft-charcoal", BrushPresetGroup::Texture, BrushFamily::Pencil, Some("软炭条"), Some(32.0), 1.0, false, |p| {
            p.hardness = 0.74;
            p.roundness = 0.78;
            p.spacing = 0.12;
            p.flow = 0.49;
            p.size_pressure_min = 0.36;
            p.size_pressure_curve = 0.82;
            p.flow_pressure_min = 0.25;
            p.flow_pressure_curve = 1.15;
            p.charcoal_grain = Some(CharcoalGrain { intensity: 0.96, size: 2.0 });
        }),
        make_factory_preset("dry-pastel", BrushPresetGroup::Texture, BrushFamily::Pencil, Some("干粉彩"), Some(42.0), 0.90, false, |p| {
            p.hardness = 0.67;
            p.roundness = 0.55;
            p.spacing = 0.11;
            p.flow = 0.64;
            p.size_pressure_min = 0.62;
            p.size_pressure_curve = 0.78;
            p.flow_pressure_min = 0.45;
            p.flow_pressure_curve = 0.82;
            p.charcoal_grain = Some(CharcoalGrain { intensity: 0.74, size: 3.3 });
        }),
        make_factory_preset("dry-bristle", BrushPresetGroup::Texture, BrushFamily::Bristle, Some("干扫鬃毛"), Some(54.0), 1.0, true, |p| {
            p.hardness = 0.78;
            p.roundness = 0.73;
            p.spacing = 0.145;
            p.flow = 0.31;
            p.size_pressure_min = 0.63;
            p.flow_pressure_min = 0.13;
            p.flow_pressure_curve = 1.21;
        }),
    ]
}

// ============================================================================
// Canvas Templates (matching CanvasSpec.swift)
// ============================================================================

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CanvasPreset {
    pub id: String,
    pub title: String,
    pub category: String,
    pub width: u32,
    pub height: u32,
    pub dpi: u32,
    pub color_space: CanvasColorSpace,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CanvasTemplateGroup {
    pub id: String,
    pub title: String,
    pub presets: Vec<CanvasPreset>,
    pub shows_dimensions: bool,
}

/// Returns grouped canvas templates matching macOS `CanvasPreset.templateGroups`.
pub fn canvas_template_groups(screen_width_px: u32, screen_height_px: u32) -> Vec<CanvasTemplateGroup> {
    let sw = if screen_width_px == 0 { 2560 } else { screen_width_px.clamp(1, MAX_CANVAS_SIDE) };
    let sh = if screen_height_px == 0 { 1440 } else { screen_height_px.clamp(1, MAX_CANVAS_SIDE) };

    let screen = CanvasPreset {
        id: "screen".into(),
        title: "屏幕尺寸".into(),
        category: "屏幕".into(),
        width: sw,
        height: sh,
        dpi: 144,
        color_space: CanvasColorSpace::DisplayP3,
    };
    let portrait = CanvasPreset {
        id: "illustration-portrait".into(),
        title: "插画竖版".into(),
        category: "插画".into(),
        width: 3000,
        height: 4000,
        dpi: 300,
        color_space: CanvasColorSpace::DisplayP3,
    };
    let landscape = CanvasPreset {
        id: "illustration-landscape".into(),
        title: "插画横版".into(),
        category: "插画".into(),
        width: 4000,
        height: 3000,
        dpi: 300,
        color_space: CanvasColorSpace::DisplayP3,
    };
    let square = CanvasPreset {
        id: "square".into(),
        title: "方形画稿".into(),
        category: "插画".into(),
        width: 2400,
        height: 2400,
        dpi: 300,
        color_space: CanvasColorSpace::DisplayP3,
    };
    let widescreen_4k = CanvasPreset {
        id: "4k-widescreen".into(),
        title: "4K 宽屏".into(),
        category: "屏幕".into(),
        width: 3840,
        height: 2160,
        dpi: 144,
        color_space: CanvasColorSpace::DisplayP3,
    };
    let a4 = CanvasPreset {
        id: "a4-print".into(),
        title: "A4 印刷".into(),
        category: "印刷".into(),
        width: 2480,
        height: 3508,
        dpi: 300,
        color_space: CanvasColorSpace::AdobeRgb,
    };
    let social_portrait = CanvasPreset {
        id: "social-portrait".into(),
        title: "社媒竖版".into(),
        category: "社媒".into(),
        width: 1242,
        height: 1660,
        dpi: 144,
        color_space: CanvasColorSpace::SRgb,
    };
    let story_vertical = CanvasPreset {
        id: "story-vertical".into(),
        title: "竖屏故事".into(),
        category: "社媒".into(),
        width: 1080,
        height: 1920,
        dpi: 144,
        color_space: CanvasColorSpace::SRgb,
    };
    let sketchbook = CanvasPreset {
        id: "sketchbook".into(),
        title: "速写本".into(),
        category: "插画".into(),
        width: 2732,
        height: 2048,
        dpi: 264,
        color_space: CanvasColorSpace::DisplayP3,
    };
    let a3 = CanvasPreset {
        id: "a3-print".into(),
        title: "A3 印刷".into(),
        category: "印刷".into(),
        width: 3508,
        height: 4961,
        dpi: 300,
        color_space: CanvasColorSpace::AdobeRgb,
    };
    let postcard = CanvasPreset {
        id: "postcard".into(),
        title: "明信片".into(),
        category: "印刷".into(),
        width: 1748,
        height: 1240,
        dpi: 300,
        color_space: CanvasColorSpace::AdobeRgb,
    };
    let fhd = CanvasPreset {
        id: "fhd-screen".into(),
        title: "1080p 屏幕".into(),
        category: "屏幕".into(),
        width: 1920,
        height: 1080,
        dpi: 72,
        color_space: CanvasColorSpace::SRgb,
    };

    vec![
        CanvasTemplateGroup {
            id: "default".into(),
            title: "默认画布".into(),
            presets: vec![portrait, screen],
            shows_dimensions: true,
        },
        CanvasTemplateGroup {
            id: "creative".into(),
            title: "常用创作".into(),
            presets: vec![landscape, square, sketchbook, social_portrait, story_vertical],
            shows_dimensions: false,
        },
        CanvasTemplateGroup {
            id: "print-screen".into(),
            title: "印刷与屏幕".into(),
            presets: vec![a4, a3, postcard, widescreen_4k, fhd],
            shows_dimensions: false,
        },
    ]
}

// ============================================================================
// WorkspaceState Persistence (matching WorkspaceModel.swift)
// ============================================================================

#[derive(Debug, Clone, Copy, PartialEq, Serialize, Deserialize)]
pub struct RectData {
    pub x: f64,
    pub y: f64,
    pub width: f64,
    pub height: f64,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct WorkspaceState {
    #[serde(default = "default_brush_id")]
    pub current_brush: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub current_eraser_brush: Option<String>,
    #[serde(default)]
    pub edits: HashMap<String, BrushRecipe>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub eraser_edits: Option<HashMap<String, BrushRecipe>>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub eraser: Option<EraserSettings>,
    #[serde(default = "default_fg")]
    pub foreground: RgbColor,
    #[serde(default = "default_bg")]
    pub background: RgbColor,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub transparent_slot: Option<String>,
    #[serde(rename = "swappedFromTransparentBG", default, skip_serializing_if = "Option::is_none")]
    pub swapped_from_transparent_bg: Option<bool>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub eyedropper_sample_source: Option<String>,
    #[serde(default)]
    pub history: Vec<RgbColor>,
    #[serde(default = "default_true")]
    pub sidebar_visible: bool,
    #[serde(default = "default_sidebar_width")]
    pub sidebar_width: f64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub split_ratio: Option<f64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub folded_layers: Option<Vec<Uuid>>,
    #[serde(default)]
    pub tool_tabs: HashMap<String, i32>,
    #[serde(default)]
    pub shows_library: bool,
    #[serde(default)]
    pub brush_group: BrushPresetGroup,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub expanded_brush_groups: Option<Vec<BrushPresetGroup>>,
    #[serde(default)]
    pub palette_expanded: bool,
    #[serde(default)]
    pub palette: i32,
    #[serde(default)]
    pub color_mode: i32,
    #[serde(default)]
    pub floating: HashMap<String, RectData>,
}

fn default_brush_id() -> String {
    "nineteen".into()
}
fn default_fg() -> RgbColor {
    RgbColor::from_hex(0x364d56)
}
fn default_bg() -> RgbColor {
    RgbColor::from_hex(0xffffff)
}
const fn default_true() -> bool {
    true
}
const fn default_sidebar_width() -> f64 {
    290.0
}

impl Default for WorkspaceState {
    fn default() -> Self {
        Self {
            current_brush: default_brush_id(),
            current_eraser_brush: None,
            edits: HashMap::new(),
            eraser_edits: None,
            eraser: None,
            foreground: default_fg(),
            background: default_bg(),
            transparent_slot: None,
            swapped_from_transparent_bg: None,
            eyedropper_sample_source: None,
            history: Vec::new(),
            sidebar_visible: true,
            sidebar_width: default_sidebar_width(),
            split_ratio: None,
            folded_layers: None,
            tool_tabs: HashMap::new(),
            shows_library: false,
            brush_group: BrushPresetGroup::Painting,
            expanded_brush_groups: None,
            palette_expanded: false,
            palette: 0,
            color_mode: 0,
            floating: HashMap::new(),
        }
    }
}

/// Formats UTC timestamp to ISO 8601 string matching Swift `.iso8601`.
pub fn format_iso8601(dt: DateTime<Utc>) -> String {
    dt.to_rfc3339_opts(SecondsFormat::Secs, true)
}

fn serialize_iso8601<S: serde::Serializer>(
    date: &DateTime<Utc>,
    serializer: S,
) -> Result<S::Ok, S::Error> {
    // macOS versions with the older Foundation date decoder require whole seconds.
    serializer.serialize_str(&format_iso8601(*date))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn workspace_state_v1_2_0_json_roundtrip_and_exact_field_names() {
        let mut ws = WorkspaceState::default();
        ws.current_eraser_brush = Some("bristle".into());
        ws.transparent_slot = Some("foreground".into());
        ws.swapped_from_transparent_bg = Some(true);
        ws.eyedropper_sample_source = Some("currentLayer".into());
        let json = serde_json::to_string(&ws).unwrap();
        assert!(json.contains("\"currentEraserBrush\":\"bristle\""));
        assert!(json.contains("\"transparentSlot\":\"foreground\""));
        assert!(json.contains("\"swappedFromTransparentBG\":true"));
        assert!(json.contains("\"eyedropperSampleSource\":\"currentLayer\""));
        let decoded: WorkspaceState = serde_json::from_str(&json).unwrap();
        assert_eq!(decoded, ws);

        // Legacy v1.1.x JSON without new fields deserializes cleanly with None defaults
        let legacy = r#"{"currentBrush":"nineteen","foreground":{"r":0.2,"g":0.3,"b":0.4},"background":{"r":1.0,"g":1.0,"b":1.0}}"#;
        let legacy_ws: WorkspaceState = serde_json::from_str(legacy).unwrap();
        assert_eq!(legacy_ws.current_eraser_brush, None);
        assert_eq!(legacy_ws.eraser_edits, None);
        assert_eq!(legacy_ws.transparent_slot, None);
        assert_eq!(legacy_ws.swapped_from_transparent_bg, None);
        assert_eq!(legacy_ws.eyedropper_sample_source, None);
    }
}
