//! Layer hierarchy management, Layer Masks, and Merge Down / Group / Visible with `bakeMergeBackdrop`.
//! Ported from `LayerActions.swift`, `LayerMask.swift`, and `Merge.swift`.

use std::collections::{HashMap, HashSet};
use uuid::Uuid;

use crate::color::InkColor;
use crate::document::{Layer, LayerMask, Painting};
use crate::error::{InkError, InkResult};
use crate::gpu_backend::GpuBackend;
use crate::selection::PixelMask;
use crate::types::{
    clamp_f32, tile_keys_in_rect, Blend, LayerInfo, LayerKind, LayerMaskSource, MaskOp, PointF,
    RegionGpu, TileKey, TILE_BYTES, TILE_SIDE,
};

use super::Engine;

impl<G: GpuBackend> Engine<G> {
    pub fn change<F>(&mut self, label: &str, cost: usize, edit: F) -> InkResult<()>
    where
        F: FnOnce(&mut Painting<G::Texture>),
    {
        self.end_stroke()?;
        if self.floating.is_some() {
            self.apply_transform()?;
        }
        let before = self.snapshot();
        edit(&mut self.doc);
        if self.doc.active != before.doc.active {
            self.doc.mask_target = None;
        }
        self.record(before, label, cost, true)?;
        self.invalidate();
        Ok(())
    }

    pub fn set_active(&mut self, id: Uuid, mask: bool) -> InkResult<()> {
        let Some(layer) = self.doc.layers.get(&id) else {
            return Err(InkError::NotFound("图层不存在".into()));
        };
        let target = if mask && layer.layer_mask.is_some() {
            Some(id)
        } else {
            None
        };
        if self.doc.active == id && self.doc.mask_target == target {
            return Ok(());
        }
        self.cancel_willow();
        self.preview_blend(None, None);
        if self.floating.is_some() {
            self.apply_transform()?;
        }
        self.end_stroke()?;
        self.doc.active = id;
        self.doc.mask_target = target;
        self.solo_mask = false;
        self.mark_canvas_dirty();
        Ok(())
    }

    pub fn add_layer(&mut self, kind: LayerKind) -> InkResult<Uuid> {
        let mut new_id = Uuid::nil();
        let label = if kind == LayerKind::Group {
            "新建组"
        } else {
            "新建图层"
        };
        self.change(label, 0, |d| {
            let current = d.active;
            let count = d.layers.values().filter(|l| l.info.kind == kind).count() + 1;
            let prefix = match kind {
                LayerKind::Group => "组 ",
                LayerKind::Paper => "纸张 ",
                LayerKind::Paint => "图层 ",
            };
            let layer = Layer::new(LayerInfo::new(format!("{}{}", prefix, count), kind));
            new_id = layer.info.id;
            let parent = if d.layers.get(&current).map(|l| l.info.kind) == Some(LayerKind::Group) {
                Some(current)
            } else {
                d.parent(current)
            };
            let mut children = d.children(parent);
            let where_to = children
                .iter()
                .position(|&x| x == current)
                .map(|i| i + 1)
                .unwrap_or(children.len());
            children.insert(where_to, new_id);
            d.set_children(children, parent);
            d.layers.insert(new_id, layer);
            d.active = new_id;
        })?;
        Ok(new_id)
    }

    pub fn group_active(&mut self) -> InkResult<Uuid> {
        let mut group_id = Uuid::nil();
        self.change("从图层建立组", 0, |d| {
            let id = d.active;
            let parent = d.parent(id);
            let mut siblings = d.children(parent);
            let Some(index) = siblings.iter().position(|&x| x == id) else {
                return;
            };
            let mut info = LayerInfo::new("图层组", LayerKind::Group);
            info.children = vec![id];
            let group = Layer::new(info);
            group_id = group.info.id;
            siblings[index] = group_id;
            d.layers.insert(group_id, group);
            d.set_children(siblings, parent);
        })?;
        Ok(group_id)
    }

    pub fn duplicate_layer(&mut self) -> InkResult<Uuid> {
        let mut cloned_id = Uuid::nil();
        self.change("复制图层", 0, |d| {
            fn clone_tree<T: Clone>(id: Uuid, d: &mut Painting<T>) -> Uuid {
                let mut layer = d.layers[&id].clone();
                let new_id = Uuid::new_v4();
                layer.info.id = new_id;
                let old_children = layer.info.children.clone();
                layer.info.children = old_children.into_iter().map(|c| clone_tree(c, d)).collect();
                d.layers.insert(new_id, layer);
                new_id
            }
            let id = d.active;
            let p = d.parent(id);
            let n = clone_tree(id, d);
            cloned_id = n;
            if let Some(layer) = d.layers.get_mut(&n) {
                layer.info.name.push_str(" 副本");
            }
            let mut list = d.children(p);
            let pos = list.iter().position(|&x| x == id).unwrap_or(0) + 1;
            list.insert(pos.min(list.len()), n);
            d.set_children(list, p);
            d.active = n;
        })?;
        Ok(cloned_id)
    }

    pub fn remove_layer(&mut self, target_id: Option<Uuid>) -> InkResult<()> {
        let id = target_id.unwrap_or(self.doc.active);
        if !self.doc.layers.contains_key(&id) {
            return Err(InkError::NotFound("图层不存在".into()));
        }
        self.change("删除图层", 0, |d| {
            let p = d.parent(id);
            let mut list = d.children(p);
            let i = list.iter().position(|&x| x == id).unwrap_or(0);
            list.retain(|&x| x != id);
            d.set_children(list.clone(), p);
            for deleted in d.descendants(id) {
                d.layers.remove(&deleted);
            }
            if d.roots.is_empty() {
                let l = Layer::new(LayerInfo::new("图层 1", LayerKind::Paint));
                let lid = l.info.id;
                d.layers.insert(lid, l);
                d.roots = vec![lid];
            }
            if !d.layers.contains_key(&d.active) || d.active == id {
                d.active = if list.is_empty() {
                    p.filter(|pid| d.layers.contains_key(pid))
                        .unwrap_or_else(|| *d.roots.last().unwrap())
                } else {
                    list[i.min(list.len() - 1)]
                };
            }
        })
    }

    pub fn move_layer(&mut self, id: Uuid, parent: Option<Uuid>, index: usize) -> InkResult<()> {
        if !self.doc.layers.contains_key(&id) {
            return Err(InkError::NotFound("图层不存在".into()));
        }
        if let Some(pid) = parent {
            let is_group = self
                .doc
                .layers
                .get(&pid)
                .map(|l| l.info.kind == LayerKind::Group)
                .unwrap_or(false);
            if !is_group || self.doc.descendants(id).contains(&pid) {
                return Err(InkError::InvalidArg("不能将图层移动到自身或其子图层中".into()));
            }
        }
        let current = self.doc.parent(id);
        let old = self
            .doc
            .children(current)
            .iter()
            .position(|&x| x == id)
            .unwrap_or(0);
        self.change("调整图层顺序", 0, |d| {
            let mut cur_list = d.children(current);
            cur_list.retain(|&x| x != id);
            d.set_children(cur_list, current);
            let mut list = d.children(parent);
            let adjusted = if current == parent && old < index {
                index.saturating_sub(1)
            } else {
                index
            };
            list.insert(adjusted.min(list.len()), id);
            d.set_children(list, parent);
            d.active = id;
        })
    }

    pub fn shift_layer(&mut self, delta: i32) -> InkResult<()> {
        let id = self.doc.active;
        let p = self.doc.parent(id);
        let list = self.doc.children(p);
        let Some(i) = list.iter().position(|&x| x == id) else {
            return Ok(());
        };
        let target = i as i32 + delta;
        if target < 0 || (target as usize) >= list.len() {
            return Ok(());
        }
        let insert_at = if delta > 0 {
            (target + 1) as usize
        } else {
            target as usize
        };
        self.move_layer(id, p, insert_at)
    }

    pub fn attribute<F>(&mut self, id: Uuid, label: &str, edit: F) -> InkResult<()>
    where
        F: FnOnce(&mut LayerInfo),
    {
        let Some(previous) = self.doc.layers.get(&id).map(|l| l.info.clone()) else {
            return Err(InkError::NotFound("图层不存在".into()));
        };
        self.end_stroke()?;
        if self.floating.is_some() {
            self.apply_transform()?;
        }
        let before = self.snapshot();
        edit(&mut self.doc.layers.get_mut(&id).unwrap().info);
        let current = self.doc.layers[&id].info.clone();
        self.record(before, label, 0, true)?;
        if current.visible != previous.visible
            || current.clipped != previous.clipped
            || current.children != previous.children
            || current.kind != previous.kind
            || current.pass_through != previous.pass_through
        {
            self.invalidate();
        } else if (current.opacity - previous.opacity).abs() > f32::EPSILON
            || current.blend != previous.blend
        {
            self.invalidate_appearance(id);
        }
        Ok(())
    }

    pub fn rename_layer(&mut self, id: Uuid, name: &str) -> InkResult<()> {
        let trimmed = name.trim();
        if trimmed.is_empty() {
            return Err(InkError::InvalidArg("图层名称不能为空".into()));
        }
        self.attribute(id, "重命名图层", |info| {
            info.name = trimmed.to_string();
        })
    }

    pub fn set_layer_visible(&mut self, id: Uuid, visible: bool) -> InkResult<()> {
        self.attribute(id, "切换图层可见性", |info| {
            info.visible = visible;
        })
    }

    pub fn set_layer_opacity(
        &mut self,
        id: Uuid,
        opacity: f32,
        record_undo: bool,
    ) -> InkResult<()> {
        let clamped = clamp_f32(opacity, 0.0, 1.0);
        if record_undo {
            self.attribute(id, "调整不透明度", |info| {
                info.opacity = clamped;
            })
        } else {
            self.end_liquify()?;
            let Some(layer) = self.doc.layers.get_mut(&id) else {
                return Err(InkError::NotFound("图层不存在".into()));
            };
            layer.info.opacity = clamped;
            self.invalidate_appearance(id);
            Ok(())
        }
    }

    pub fn set_layer_blend(&mut self, id: Uuid, blend: Blend) -> InkResult<()> {
        self.preview_blend(None, None);
        self.attribute(id, "混合模式", |info| {
            info.blend = blend;
            if blend != Blend::Normal {
                info.pass_through = false;
            }
        })
    }

    pub fn toggle_clip(&mut self, target_id: Option<Uuid>) -> InkResult<()> {
        let id = target_id.unwrap_or(self.doc.active);
        let Some(layer) = self.doc.layers.get(&id) else {
            return Err(InkError::NotFound("图层不存在".into()));
        };
        if !layer.info.clipped {
            let siblings = self.doc.children(self.doc.parent(id));
            if siblings.first().copied() == Some(id) {
                self.push_message("剪切蒙版需要下方有一个基底图层");
                return Ok(());
            }
        }
        self.attribute(id, "剪切蒙版", |info| {
            info.clipped = !info.clipped;
        })
    }

    pub fn toggle_alpha_lock(&mut self, target_id: Option<Uuid>) -> InkResult<()> {
        let id = target_id.unwrap_or(self.doc.active);
        if self.doc.layers.get(&id).map(|l| l.info.kind) != Some(LayerKind::Paint) {
            return Ok(());
        }
        self.attribute(id, "锁定透明像素", |info| {
            info.alpha_lock = !info.alpha_lock;
        })
    }

    // -------------------------------------------------------------------------
    // Layer Masks (exact port of LayerMask.swift)
    // -------------------------------------------------------------------------

    pub fn create_layer_mask(&mut self, source: LayerMaskSource) -> InkResult<()> {
        self.end_stroke()?;
        if self.floating.is_some() {
            self.apply_transform()?;
        }
        let id = self.doc.active;
        let Some(layer) = self.doc.layers.get(&id) else {
            return Err(InkError::NotFound("图层不存在".into()));
        };
        if layer.info.kind == LayerKind::Paper || layer.layer_mask.is_some() {
            return Ok(());
        }
        let before = self.snapshot();
        let result = match source {
            LayerMaskSource::White => LayerMask::new(255, self.gpu.as_ref())?,
            LayerMaskSource::Black => LayerMask::new(0, self.gpu.as_ref())?,
            LayerMaskSource::RevealSelection | LayerMaskSource::HideSelection => {
                let Some(sel) = &self.mask else {
                    return Ok(());
                };
                let info = sel.archive_info();
                let invert = source == LayerMaskSource::HideSelection;
                let bg = if invert {
                    255 - info.default_coverage
                } else {
                    info.default_coverage
                };
                let mut plane = LayerMask::new(bg, self.gpu.as_ref())?;
                for key in tile_keys_in_rect(info.storage, self.doc.bounds()) {
                    let mut bytes = sel.bytes_in(key.rect());
                    if invert {
                        for b in &mut bytes {
                            *b = 255 - *b;
                        }
                    }
                    plane.store(&bytes, key, self.gpu.as_ref())?;
                }
                self.mask = None;
                self.bump_mask_id();
                plane
            }
        };
        let tile_count = result.tiles.len();
        self.doc.layers.get_mut(&id).unwrap().layer_mask = Some(result);
        self.doc.mask_target = Some(id);
        self.solo_mask = false;
        self.finish_mask_change(before, "创建图层蒙版", tile_count)
    }

    fn finish_mask_change(
        &mut self,
        before: crate::undo::Snapshot<G::Texture>,
        label: &str,
        tiles: usize,
    ) -> InkResult<()> {
        if let Some(layer) = self.doc.layers.get_mut(&self.doc.active) {
            layer.content_id = Uuid::new_v4();
        }
        self.record(before, label, tiles * TILE_BYTES, true)?;
        self.invalidate();
        Ok(())
    }

    pub fn select_layer_mask(&mut self, id: Uuid, op: MaskOp) -> InkResult<()> {
        self.end_stroke()?;
        if self.floating.is_some() {
            self.apply_transform()?;
        }
        let Some(plane) = self
            .doc
            .layers
            .get(&id)
            .and_then(|l| l.layer_mask.as_ref())
        else {
            return Ok(());
        };
        let selection = plane.selection(&self.doc, self.gpu.as_ref())?;
        if op == MaskOp::Replace || self.mask.is_none() {
            self.apply_selection(Some(selection))
        } else {
            let bytes = selection.bytes();
            self.set_selection(Some(&bytes), op, None)
        }
    }

    pub fn sample_layer_mask(&mut self, point: PointF) -> InkResult<Option<InkColor>> {
        if !point.x.is_finite()
            || !point.y.is_finite()
            || !self.doc.bounds().contains_point(point)
        {
            return Ok(None);
        }
        let active = self.doc.active;
        let Some((bg, tile)) = self
            .doc
            .layers
            .get(&active)
            .and_then(|l| l.layer_mask.as_ref())
            .map(|p| {
                let x = point.x.floor() as i32;
                let y = point.y.floor() as i32;
                let key = TileKey::new(x / TILE_SIDE, y / TILE_SIDE);
                (p.background, p.tiles.get(&key).cloned())
            })
        else {
            return Ok(None);
        };
        let x = point.x.floor() as i32;
        let y = point.y.floor() as i32;
        if x < 0 || y < 0 || x >= self.doc.width || y >= self.doc.height {
            return Ok(None);
        }
        let key = TileKey::new(x / TILE_SIDE, y / TILE_SIDE);
        let lx = (x % TILE_SIDE) as u32;
        let ly = (y % TILE_SIDE) as u32;

        let has_mask_transform = self.doc.editing_mask()
            && self
                .floating
                .as_ref()
                .is_some_and(|f| f.id == active && !f.transform.is_identity() && f.affected_keys.contains(&key));
        let value = if has_mask_transform {
            let mut batch = self.gpu.begin_batch()?;
            if let Some(moved) = self.transformed_tile(active, key, &mut batch)? {
                let px = self
                    .gpu
                    .submit_and_readback_pixel_rgba8(batch, &moved, lx, ly)?;
                px[0]
            } else if let Some(t) = tile {
                self.gpu.readback_pixel_rgba8(&t, lx, ly)?[0]
            } else {
                bg
            }
        } else if let Some(t) = tile {
            self.gpu.readback_pixel_rgba8(&t, lx, ly)?[0]
        } else {
            bg
        };
        let gray = (value as f32) / 255.0;
        Ok(Some(InkColor::new(gray, gray, gray)))
    }

    pub fn toggle_mask_preview(&mut self) -> InkResult<()> {
        if self
            .doc
            .layers
            .get(&self.doc.active)
            .and_then(|l| l.layer_mask.as_ref())
            .is_none()
        {
            return Ok(());
        }
        if !self.doc.editing_mask() {
            self.set_active(self.doc.active, true)?;
        }
        self.solo_mask = !self.solo_mask;
        self.mark_canvas_dirty();
        Ok(())
    }

    pub fn toggle_layer_mask(&mut self, target_id: Option<Uuid>) -> InkResult<()> {
        let id = target_id.unwrap_or(self.doc.active);
        if self
            .doc
            .layers
            .get(&id)
            .and_then(|l| l.layer_mask.as_ref())
            .is_none()
        {
            return Ok(());
        }
        self.change("启用或停用图层蒙版", 0, |d| {
            if let Some(mask) = d.layers.get_mut(&id).and_then(|l| l.layer_mask.as_mut()) {
                mask.enabled = !mask.enabled;
            }
        })
    }

    pub fn invert_layer_mask(&mut self) -> InkResult<()> {
        if self
            .doc
            .layers
            .get(&self.doc.active)
            .and_then(|l| l.layer_mask.as_ref())
            .is_none()
        {
            return Ok(());
        }
        self.end_stroke()?;
        if self.floating.is_some() {
            self.apply_transform()?;
        }
        let id = self.doc.active;
        let before = self.snapshot();
        let old = self.doc.layers[&id].layer_mask.clone().unwrap();
        let mut plane = LayerMask::new(255 - old.background, self.gpu.as_ref())?;
        plane.enabled = old.enabled;
        let mut batch = self.gpu.begin_batch()?;
        for (&key, tile) in &old.tiles {
            let result = self.gpu.alloc_tile()?;
            self.gpu.dispatch_invert_layer_mask(&mut batch, &result, tile);
            plane.tiles.insert(key, result);
        }
        self.gpu.submit_batch(batch)?;
        let count = plane.tiles.len();
        self.doc.layers.get_mut(&id).unwrap().layer_mask = Some(plane);
        self.finish_mask_change(before, "反相图层蒙版", count)
    }

    pub fn remove_layer_mask(&mut self, applying: bool) -> InkResult<()> {
        self.end_stroke()?;
        if self.floating.is_some() {
            self.apply_transform()?;
        }
        let id = self.doc.active;
        let Some(mut layer) = self.doc.layers.get(&id).cloned() else {
            return Ok(());
        };
        let Some(plane) = layer.layer_mask.clone() else {
            return Ok(());
        };
        let before = self.snapshot();
        let mut cost = plane.tiles.len();
        if applying && layer.info.kind == LayerKind::Group {
            layer = self.rasterize_group(id)?;
        }
        if applying && layer.layer_mask.is_some() {
            let mut batch = self.gpu.begin_batch()?;
            let mut baked: HashMap<(u64, u64), G::Texture> = HashMap::new();
            let old_tiles: Vec<(TileKey, G::Texture)> =
                layer.tiles.iter().map(|(&k, t)| (k, t.clone())).collect();
            for (key, tile) in old_tiles {
                if !plane.tiles.contains_key(&key) {
                    if plane.background == 255 {
                        continue;
                    }
                    if plane.background == 0 {
                        layer.tiles.remove(&key);
                        cost += 1;
                        continue;
                    }
                }
                let coverage = plane.tile(key);
                let pair = (self.gpu.texture_id(&tile), self.gpu.texture_id(coverage));
                if let Some(existing) = baked.get(&pair) {
                    layer.tiles.insert(key, existing.clone());
                } else {
                    let result = self.gpu.alloc_tile()?;
                    self.gpu
                        .dispatch_apply_layer_mask(&mut batch, &result, &tile, coverage);
                    baked.insert(pair, result.clone());
                    layer.tiles.insert(key, result);
                    cost += 1;
                }
            }
            self.gpu.submit_batch(batch)?;
        }
        if applying && self.doc.layers[&id].info.kind == LayerKind::Group {
            for child in self.doc.descendants(id).into_iter().skip(1) {
                self.doc.layers.remove(&child);
            }
        }
        layer.layer_mask = None;
        self.doc.layers.insert(id, layer);
        self.doc.mask_target = None;
        self.solo_mask = false;
        let label = if applying {
            "应用图层蒙版"
        } else {
            "移除图层蒙版"
        };
        self.finish_mask_change(before, label, cost)
    }

    pub fn paste_into_layer_mask(&mut self, tiles: &HashMap<TileKey, G::Texture>) -> InkResult<()> {
        self.end_stroke()?;
        if self.floating.is_some() {
            self.apply_transform()?;
        }
        let id = self.doc.active;
        if !self.doc.editing_mask() || !self.doc.is_visible(id) {
            return Ok(());
        }
        let Some(plane) = self.doc.layers.get(&id).and_then(|l| l.layer_mask.clone()) else {
            return Ok(());
        };
        let before = self.snapshot();
        let mut batch = self.gpu.begin_batch()?;
        let (sel_tex, sel_map) = self.selection_binding();
        let mut changed = 0usize;
        for (&key, paste) in tiles {
            if let Some(sel) = &self.mask {
                if !sel.bounds.intersects(key.rect()) {
                    continue;
                }
            }
            let result = self.gpu.alloc_tile()?;
            let origin = [key.x * TILE_SIDE, key.y * TILE_SIDE];
            self.gpu.dispatch_paste_layer_mask(
                &mut batch,
                &result,
                plane.tile(key),
                paste,
                &sel_tex,
                origin,
                sel_map,
            );
            self.doc
                .layers
                .get_mut(&id)
                .unwrap()
                .layer_mask
                .as_mut()
                .unwrap()
                .tiles
                .insert(key, result);
            changed += 1;
        }
        self.gpu.submit_batch(batch)?;
        if changed > 0 {
            self.finish_mask_change(before, "粘贴到蒙版", changed)?;
        }
        Ok(())
    }

    pub(crate) fn fill_layer_mask(
        &mut self,
        tone: InkColor,
        coverage: Option<&PixelMask<G::Texture>>,
        label: &str,
    ) -> InkResult<()> {
        let id = self.doc.active;
        let before = self.snapshot();
        let Some(plane) = self.doc.layers.get(&id).and_then(|l| l.layer_mask.clone()) else {
            return Ok(());
        };
        let gray = tone.grayscale();
        let full_canvas = coverage.map(|c| c.covers_entire_canvas()).unwrap_or(true);
        if full_canvas {
            let mut filled = LayerMask::new((gray.r * 255.0).round() as u8, self.gpu.as_ref())?;
            filled.enabled = plane.enabled;
            self.doc.layers.get_mut(&id).unwrap().layer_mask = Some(filled);
            return self.finish_mask_change(before, &format!("{}蒙版", label), plane.tiles.len());
        }
        let Some(cov) = coverage else {
            return Ok(());
        };
        if cov.bounds.is_empty() {
            return Ok(());
        }
        let mut batch = self.gpu.begin_batch()?;
        let affected = tile_keys_in_rect(cov.bounds, self.doc.bounds());
        let sel_map = cov.texture_mapping();
        for &key in &affected {
            let old = plane.tile(key);
            let result = self.gpu.alloc_tile()?;
            let rect = key
                .rect()
                .intersection(cov.bounds)
                .offset(-key.rect().min_x(), -key.rect().min_y());
            self.gpu.copy_full_tile(&mut batch, old, &result);
            let area = RegionGpu::new(rect, key, PointF::ZERO);
            self.gpu.dispatch_edit_selection(
                &mut batch,
                &result,
                old,
                &cov.texture,
                sel_map,
                &area,
                gray.to_vec4(),
                1,
            );
            self.doc
                .layers
                .get_mut(&id)
                .unwrap()
                .layer_mask
                .as_mut()
                .unwrap()
                .tiles
                .insert(key, result);
        }
        self.gpu.submit_batch(batch)?;
        self.finish_mask_change(before, &format!("{}蒙版", label), affected.len())
    }

    // -------------------------------------------------------------------------
    // Merge Down / Merge Group / Merge Visible (exact port of Merge.swift)
    // -------------------------------------------------------------------------

    fn group_passes_backdrop(&self, id: Uuid) -> bool {
        let info = &self.doc.layers[&id].info;
        if info.kind != LayerKind::Group || !info.pass_through || info.clipped {
            return false;
        }
        let siblings = self.doc.children(self.doc.parent(id));
        !siblings
            .iter()
            .skip_while(|&&x| x != id)
            .skip(1)
            .map(|x| &self.doc.layers[x].info)
            .take_while(|l| l.clipped)
            .any(|l| l.visible)
    }

    fn backdrop_below(&self, id: Uuid) -> Vec<Uuid> {
        let parent = self.doc.parent(id);
        // A pass-through ancestor supplies the backdrop it received, before its
        // own opacity and mask are mixed. Isolated groups start on transparent.
        let mut backdrop = parent
            .filter(|&p| self.group_passes_backdrop(p))
            .map(|p| self.backdrop_below(p))
            .unwrap_or_default();
        let siblings = self.doc.children(parent);
        let lower_layers = siblings.into_iter().take_while(|&x| x != id);
        backdrop.extend(lower_layers.skip_while(|x| self.doc.layers[x].info.clipped));
        backdrop
    }

    fn rasterize_group(&mut self, id: Uuid) -> InkResult<Layer<G::Texture>> {
        let info = self.doc.layers[&id].info.clone();
        let mut merged = if self.group_passes_backdrop(id) {
            let backdrop = self.backdrop_below(id);
            // Include the group's mask and opacity in its real backdrop mix.
            // Hidden groups retain their appearance when shown again.
            self.doc.layers.get_mut(&id).unwrap().info.visible = true;
            let result = self.rasterized_against(&[id], &info.name, false, &backdrop, true);
            self.doc.layers.get_mut(&id).unwrap().info.visible = info.visible;
            let mut layer = result?;
            layer.info = info;
            layer.info.opacity = 1.0;
            layer.info.blend = Blend::Normal;
            layer
        } else {
            let mut layer = self.rasterized(&info.children, &info.name, false, &[])?;
            layer.info = info;
            layer.layer_mask = self.doc.layers[&id].layer_mask.clone();
            layer
        };
        merged.info.kind = LayerKind::Paint;
        merged.info.pass_through = false;
        merged.info.children.clear();
        Ok(merged)
    }

    pub fn rasterized(
        &mut self,
        ids: &[Uuid],
        name: &str,
        keeping_clip_base: bool,
        blending_against_lower: &[Uuid],
    ) -> InkResult<Layer<G::Texture>> {
        self.rasterized_against(ids, name, keeping_clip_base, blending_against_lower, false)
    }

    fn rasterized_against(
        &mut self,
        ids: &[Uuid],
        name: &str,
        keeping_clip_base: bool,
        blending_against_lower: &[Uuid],
        verify_backdrop: bool,
    ) -> InkResult<Layer<G::Texture>> {
        self.preview_blend(None, None);
        let mut result = Layer::new(LayerInfo::new(name, LayerKind::Paint));
        let mut batch = self.gpu.begin_batch()?;

        let mut comparisons = Vec::new();
        let draw_into = |engine: &mut Engine<G>,
                         batch: &mut G::Batch,
                         key: TileKey,
                         tile: &G::Texture,
                         comparisons: &mut Vec<(G::Texture, G::Texture)>|
         -> InkResult<()> {
            engine.gpu.fill_tex(batch, tile, [0.0; 4]);
            engine.scratch_index = 0;
            if keeping_clip_base {
                if let Some(&base) = ids.first() {
                    if let Some(source) = engine.content(base, key, batch, None)? {
                        engine.gpu.copy_full_tile(batch, &source, tile);
                        engine.compose_clips(&ids[1..], key, batch, tile, None)?;
                    }
                }
            } else {
                engine.compose(ids, key, batch, tile, None)?;
                if !blending_against_lower.is_empty() {
                    let backdrop = engine.temp_tile()?;
                    let appearance = engine.temp_tile()?;
                    engine.gpu.fill_tex(batch, &backdrop, [0.0; 4]);
                    engine.compose(blending_against_lower, key, batch, &backdrop, None)?;
                    engine.gpu.copy_full_tile(batch, &backdrop, &appearance);
                    engine.compose(ids, key, batch, &appearance, None)?;
                    engine.gpu.dispatch_bake_merge_backdrop(
                        batch,
                        tile,
                        &backdrop,
                        &appearance,
                    );
                    if verify_backdrop {
                        let expected = engine.gpu.alloc_tile()?;
                        let flattened = engine.gpu.alloc_tile()?;
                        engine.gpu.copy_full_tile(batch, &appearance, &expected);
                        engine.gpu.copy_full_tile(batch, &backdrop, &flattened);
                        engine.gpu.dispatch_composite(batch, &flattened, tile, [1.0, 0.0, 0.0, 0.0]);
                        comparisons.push((expected, flattened));
                    }
                }
            }
            Ok(())
        };

        let background = self.gpu.alloc_tile()?;
        draw_into(self, &mut batch, TileKey::new(-1, -1), &background, &mut comparisons)?;

        let footprint: &[Uuid] = if keeping_clip_base {
            &ids[..ids.len().min(1)]
        } else {
            ids
        };
        let mut occupied = HashSet::new();
        let mut has_paper = false;
        for &root_id in footprint {
            for desc_id in self.doc.descendants(root_id) {
                if let Some(layer) = self.doc.layers.get(&desc_id) {
                    occupied.extend(layer.occupied_keys());
                    has_paper |= layer.info.kind == LayerKind::Paper;
                }
            }
        }
        // Paper contributes outside its stored tiles. A varying backdrop can
        // therefore also produce exceptions to the group's uniform ground tile.
        if has_paper {
            for &root_id in blending_against_lower {
                for id in self.doc.descendants(root_id) {
                    occupied.extend(self.doc.layers[&id].occupied_keys());
                }
            }
        }
        for key in occupied {
            let tile = self.gpu.alloc_tile()?;
            draw_into(self, &mut batch, key, &tile, &mut comparisons)?;
            result.tiles.insert(key, tile);
            if comparisons.len() >= 32 {
                self.gpu.submit_and_wait(batch)?;
                self.verify_rasterized_tiles(&comparisons)?;
                comparisons.clear();
                batch = self.gpu.begin_batch()?;
            }
        }
        self.gpu.submit_and_wait(batch)?;
        self.verify_rasterized_tiles(&comparisons)?;

        let px = self.gpu.readback_pixel_rgba8(&background, 0, 0)?;
        if px[3] > 0 {
            for key in tile_keys_in_rect(self.doc.bounds(), self.doc.bounds()) {
                result.tiles.entry(key).or_insert_with(|| background.clone());
            }
        }
        Ok(result)
    }

    fn verify_rasterized_tiles(&self, pairs: &[(G::Texture, G::Texture)]) -> InkResult<()> {
        if !pairs.is_empty() && self.gpu.compare_liquify_tiles(pairs)?.into_iter().any(|v| v) {
            return Err(InkError::Unsupported(
                "单独合并会改变穿透效果的像素。请保留此图层组，或使用“合并可见图层”将背景一起合并。".into(),
            ));
        }
        Ok(())
    }

    pub fn merge_down(&mut self) -> InkResult<()> {
        self.end_stroke()?;
        let active = self.doc.active;
        let parent = self.doc.parent(active);
        let siblings = self.doc.children(parent);
        let Some(index) = siblings.iter().position(|&x| x == active) else {
            return Ok(());
        };
        let Some(info) = self.doc.layers.get(&active).map(|l| l.info.clone()) else {
            return Ok(());
        };
        if !self.doc.is_visible(active) || info.kind == LayerKind::Paper {
            self.push_message("请选择可见的绘画图层或图层组");
            return Ok(());
        }

        let below = siblings[..index]
            .iter()
            .rposition(|id| self.doc.layers.get(id).map(|l| !l.info.clipped).unwrap_or(false));
        let mut end = index + 1;
        if !info.clipped {
            while end < siblings.len()
                && self
                    .doc
                    .layers
                    .get(&siblings[end])
                    .map(|l| l.info.clipped)
                    .unwrap_or(false)
            {
                end += 1;
            }
        }
        let lower_layer = below.and_then(|bi| self.doc.layers.get(&siblings[bi]).map(|l| &l.info));
        let has_lower_layer = lower_layer
            .map(|l| l.kind != LayerKind::Paper && l.visible)
            .unwrap_or(false);
        let has_visible_clips = siblings[index + 1..end]
            .iter()
            .any(|id| self.doc.layers[id].info.visible);
        let clipping_only = info.clipped || (!has_lower_layer && has_visible_clips);
        let start = if clipping_only && !info.clipped {
            Some(index)
        } else {
            below
        };
        let Some(start) = start else {
            self.push_message("当前图层下方没有可合并的可见图层");
            return Ok(());
        };
        let Some(base) = self.doc.layers.get(&siblings[start]).map(|l| l.info.clone()) else {
            return Ok(());
        };
        if base.kind == LayerKind::Paper || !base.visible {
            self.push_message("当前图层下方没有可合并的可见图层");
            return Ok(());
        }

        if self.floating.is_some() {
            self.apply_transform()?;
        }
        let ids: Vec<Uuid> = siblings[start..end]
            .iter()
            .copied()
            .filter(|id| self.doc.layers.get(id).map(|l| l.info.visible).unwrap_or(false))
            .collect();
        fn has_non_normal_blend<T: Clone>(doc: &Painting<T>, id: Uuid) -> bool {
            let Some(layer) = doc.layers.get(&id) else {
                return false;
            };
            if !layer.info.visible {
                return false;
            }
            if layer.info.blend != Blend::Normal {
                return true;
            }
            layer.info.kind == LayerKind::Group
                && layer.info.pass_through
                && layer
                    .info
                    .children
                    .iter()
                    .any(|&c| has_non_normal_blend(doc, c))
        }
        let verify_backdrop = parent.is_some_and(|p| self.group_passes_backdrop(p))
            || ids.iter().any(|&id| self.group_passes_backdrop(id));
        let uses_backdrop = verify_backdrop || ids.iter().any(|&id| {
                self.doc
                    .layers
                    .get(&id)
                    .map(|l| !l.info.clipped && has_non_normal_blend(&self.doc, id))
                    .unwrap_or(false)
            });
        let backdrop = if !clipping_only && uses_backdrop {
            self.backdrop_below(base.id)
        } else {
            Vec::new()
        };

        let mut merged = self.rasterized_against(
            &ids, &base.name, clipping_only, &backdrop, verify_backdrop,
        )?;
        merged.info = base.clone();
        merged.info.kind = LayerKind::Paint;
        merged.info.pass_through = false;
        merged.info.children.clear();
        if !clipping_only {
            merged.info.opacity = 1.0;
            merged.info.blend = Blend::Normal;
        }
        let removed: HashSet<Uuid> = ids.iter().skip(1).copied().collect();
        let baked: Vec<Uuid> = ids
            .iter()
            .flat_map(|&id| self.doc.descendants(id))
            .filter(|&id| id != base.id)
            .collect();
        let replaced_bytes = self
            .doc
            .layers
            .get(&base.id)
            .map(|l| l.tiles.len() * TILE_BYTES)
            .unwrap_or(0);

        self.change("向下合并", replaced_bytes, |painting| {
            for id in baked {
                painting.layers.remove(&id);
            }
            painting.layers.insert(base.id, merged);
            let remaining: Vec<Uuid> = siblings
                .iter()
                .copied()
                .filter(|id| !removed.contains(id))
                .collect();
            painting.set_children(remaining, parent);
            painting.active = base.id;
        })
    }

    pub fn merge_group(&mut self) -> InkResult<()> {
        self.end_stroke()?;
        if self.floating.is_some() {
            self.apply_transform()?;
        }
        let id = self.doc.active;
        let Some(info) = self.doc.layers.get(&id).map(|l| l.info.clone()) else {
            return Ok(());
        };
        if info.kind != LayerKind::Group {
            self.push_message("请选择要合并的图层组");
            return Ok(());
        }
        let merged = self.rasterize_group(id)?;
        let keeps_mask = merged.layer_mask.is_some();
        let removed: Vec<Uuid> = info
            .children
            .iter()
            .flat_map(|&c| self.doc.descendants(c))
            .collect();
        self.change("合并组", 0, |painting| {
            for child in removed {
                painting.layers.remove(&child);
            }
            painting.layers.insert(id, merged);
            if !keeps_mask {
                painting.mask_target = None;
            }
        })?;
        if !keeps_mask {
            self.solo_mask = false;
        }
        Ok(())
    }

    pub fn merge_visible(&mut self) -> InkResult<()> {
        self.end_stroke()?;
        if self.floating.is_some() {
            self.apply_transform()?;
        }
        let visible_roots: Vec<Uuid> = self
            .doc
            .roots
            .iter()
            .copied()
            .filter(|id| self.doc.layers.get(id).map(|l| l.info.visible).unwrap_or(false))
            .collect();
        let Some(&highest) = visible_roots.last() else {
            return Ok(());
        };
        let roots = self.doc.roots.clone();
        let merged = self.rasterized(&roots, "合并图层", false, &[])?;
        let merged_id = merged.info.id;
        self.change("合并可见图层", 0, |painting| {
            fn keep_hidden<T: Clone>(id: Uuid, painting: &mut Painting<T>) -> bool {
                let info = painting.layers[&id].info.clone();
                if !info.visible {
                    return true;
                }
                let hidden: Vec<Uuid> = info
                    .children
                    .iter()
                    .copied()
                    .filter(|&c| keep_hidden(c, painting))
                    .collect();
                if hidden.is_empty() {
                    painting.layers.remove(&id);
                    return false;
                }
                painting.layers.get_mut(&id).unwrap().info.children = hidden;
                true
            }
            let old_roots = painting.roots.clone();
            let mut new_roots = Vec::new();
            for root in old_roots {
                if keep_hidden(root, painting) {
                    new_roots.push(root);
                }
                if root == highest {
                    new_roots.push(merged_id);
                }
            }
            painting.layers.insert(merged_id, merged);
            painting.roots = new_roots;
            painting.active = merged_id;
        })
    }
}
