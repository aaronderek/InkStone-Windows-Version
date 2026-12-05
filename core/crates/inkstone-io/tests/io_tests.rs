use std::fs;
use std::sync::Arc;

use inkstone_io::{
    canvas_template_groups, cpu_composite_band, decode_encoded_image_to_premul_rgba,
    encode_png_bytes, export_banded, factory_brush_presets, import_image,
    import_image_with_report, import_psd_bytes, import_psd_bytes_with_report, read_inkstone,
    read_inkstone_bytes, write_inkstone, BlendMode, BrushFamily, BrushPresetGroup,
    CanvasColorSpace, ExportImageFormat, GalleryItem, ImportWarning, IoError, LayerData, LayerInfo,
    LayerKind, LayerMaskData, LibrarySort, PaintingDocument, ProjectLibrary, SnapshotSaver,
    TileKey, TilePayload, WorkspaceState, MAGIC_V1, MAGIC_V2, MAGIC_V3, REFERENCE_BIT, TILE_BYTES,
    TILE_SIDE,
};
use tempfile::TempDir;

fn make_random_tile(seed: u32) -> TilePayload {
    let mut state = seed;
    let mut bytes = vec![0u8; TILE_BYTES];
    for b in &mut bytes {
        state = state.wrapping_mul(1_664_525).wrapping_add(1_013_904_223);
        *b = (state >> 24) as u8;
    }
    TilePayload::from_tile_vec(bytes).unwrap().unwrap()
}

fn read_u32_le(data: &[u8], offset: usize) -> u32 {
    u32::from_le_bytes(data[offset..offset + 4].try_into().unwrap())
}

#[test]
fn native_v3_reads_swift_masks_and_upgrades_the_old_windows_manifest() {
    // Fixture follows the Swift NativeManifest and TileDecoder in NativePaintingFile.swift.
    const GROUP: &str = "AAAAAAAA-AAAA-4AAA-AAAA-AAAAAAAAAAAA";
    const PAINT: &str = "BBBBBBBB-BBBB-4BBB-BBBB-BBBBBBBBBBBB";
    let manifest = format!(
        r#"{{"width":300,"height":256,"roots":["{GROUP}"],"active":"{PAINT}",
        "layers":[
            {{"id":"{GROUP}","name":"组","kind":"group","visible":true,"alphaLock":false,
              "clipped":false,"opacity":1,"blend":0,"children":["{PAINT}"]}},
            {{"id":"{PAINT}","name":"颜料","kind":"paint","visible":true,"alphaLock":true,
              "clipped":true,"opacity":0.5,"blend":1,"children":[]}}
        ],"colorSpace":"displayP3","dpi":144,
        "masks":["{PAINT}",{{"background":255,"enabled":false}},
                 "{GROUP}",{{"background":0,"enabled":true}}]}}"#
    );
    let mut tile_data = Vec::new();
    // The paint layer defines a gray tile; two mask planes reference it.
    for fields in [
        &[1, 0, 0, 0, 0xff40_4040][..],
        &[2, 1, 0, REFERENCE_BIT][..],
        &[3, 0, 0, REFERENCE_BIT][..],
    ] {
        for field in fields {
            tile_data.extend_from_slice(&field.to_le_bytes());
        }
    }
    let archive = |json: &[u8]| {
        let mut bytes = MAGIC_V3.to_vec();
        bytes.extend_from_slice(&(json.len() as u32).to_le_bytes());
        bytes.extend_from_slice(json);
        bytes.extend_from_slice(&3u32.to_le_bytes());
        bytes.extend_from_slice(&tile_data);
        bytes
    };
    let group = uuid::Uuid::parse_str(GROUP).unwrap();
    let paint = uuid::Uuid::parse_str(PAINT).unwrap();
    let check_document = |doc: &PaintingDocument| {
        assert_eq!(doc.color_space, CanvasColorSpace::DisplayP3);
        assert_eq!(doc.roots, [group]);
        assert_eq!(doc.active, paint);
        assert_eq!(doc.layers[&group].info.children, [paint]);
        assert_eq!(doc.layers[&paint].info.name, "颜料");
        assert_eq!(doc.layers[&paint].info.blend, BlendMode::Multiply);
        assert_eq!(doc.layers[&paint].tiles[&TileKey::new(0, 0)], TilePayload::Solid(0xff40_4040));
        let paint_mask = doc.layers[&paint].layer_mask.as_ref().unwrap();
        let group_mask = doc.layers[&group].layer_mask.as_ref().unwrap();
        assert_eq!((paint_mask.background, paint_mask.enabled), (255, false));
        assert_eq!((group_mask.background, group_mask.enabled), (0, true));
        assert_eq!(paint_mask.tiles[&TileKey::new(0, 0)], TilePayload::Solid(0xff40_4040));
        assert_eq!(group_mask.tiles[&TileKey::new(1, 0)], TilePayload::Solid(0xff40_4040));
    };

    let swift_doc = read_inkstone_bytes(&archive(manifest.as_bytes())).unwrap();
    check_document(&swift_doc);
    assert_eq!(swift_doc.dpi, 144);

    let mut old_manifest: serde_json::Value = serde_json::from_str(&manifest).unwrap();
    old_manifest["masks"] = serde_json::json!({
        PAINT.to_ascii_lowercase(): {"background": 255, "enabled": false},
        GROUP: {"background": 0, "enabled": true}
    });
    let old_archive = archive(&serde_json::to_vec(&old_manifest).unwrap());
    let old_doc = read_inkstone_bytes(&old_archive).unwrap();
    check_document(&old_doc);
    assert_eq!(old_doc.dpi, 144);

    let dir = TempDir::new().unwrap();
    let path = dir.path().join("masked.inkstone");
    fs::write(&path, old_archive).unwrap();
    write_inkstone(&old_doc, &path).unwrap();
    let saved = fs::read(&path).unwrap();
    assert_eq!(&saved[..MAGIC_V3.len()], MAGIC_V3);
    let manifest_start = MAGIC_V3.len() + 4;
    let manifest_end = manifest_start + read_u32_le(&saved, MAGIC_V3.len()) as usize;
    let saved_manifest: serde_json::Value =
        serde_json::from_slice(&saved[manifest_start..manifest_end]).unwrap();
    assert_eq!(
        saved_manifest["masks"],
        serde_json::json!([GROUP, {"background": 0, "enabled": true},
                           PAINT, {"background": 255, "enabled": false}])
    );
    check_document(&read_inkstone(&path).unwrap());

    let mut malformed = saved_manifest;
    malformed["dpi"] = serde_json::json!(-1);
    let default_dpi = read_inkstone_bytes(&archive(&serde_json::to_vec(&malformed).unwrap())).unwrap();
    assert_eq!(default_dpi.dpi, 300);
    malformed["masks"].as_array_mut().unwrap().pop();
    assert!(read_inkstone_bytes(&archive(&serde_json::to_vec(&malformed).unwrap())).is_err());
}

#[test]
fn native_v2_roundtrip_dedup_and_corruption_rejection() {
    let dir = TempDir::new().unwrap();
    let archive = dir.path().join("test.inkstone");

    let detail = make_random_tile(12343);
    let detail_copy = make_random_tile(12343); // independent allocation, identical bytes
    let mut hidden_bytes = vec![0u8; TILE_BYTES];
    hidden_bytes[0] = 17;
    let hidden = TilePayload::from_tile_vec(hidden_bytes.clone()).unwrap().unwrap();
    let zero_bytes = vec![0u8; TILE_BYTES];
    assert!(TilePayload::from_tile_vec(zero_bytes).unwrap().is_none());

    let mut doc = PaintingDocument::blank(769, 513, false, CanvasColorSpace::DisplayP3, 321).unwrap();
    let active = doc.active;
    let k0 = TileKey::new(0, 0);
    let k1 = TileKey::new(1, 0);
    let k2 = TileKey::new(2, 0);
    let k_edge = TileKey::new(3, 2);

    {
        let layer = doc.layers.get_mut(&active).unwrap();
        layer.tiles.insert(k0, detail.clone());
        layer.tiles.insert(k1, detail_copy);
        layer.tiles.insert(k2, detail.clone());
        layer.tiles.insert(k_edge, hidden);
    }

    write_inkstone(&doc, &archive).unwrap();
    let saved = fs::read(&archive).unwrap();
    assert_eq!(&saved[..MAGIC_V2.len()], MAGIC_V2);
    assert!(
        saved.len() < TILE_BYTES + 8192,
        "duplicate tiles should be stored once, saved {} bytes",
        saved.len()
    );

    let reopened = read_inkstone(&archive).unwrap();
    assert_eq!(reopened.dpi, 321);
    assert_eq!(reopened.color_space, CanvasColorSpace::DisplayP3);
    let rt_tiles = &reopened.layers[&active].tiles;
    assert_eq!(rt_tiles.len(), 4);
    assert_eq!(rt_tiles[&k_edge].to_vec(), hidden_bytes);
    assert_eq!(rt_tiles[&k0].to_vec(), detail.to_vec());
    // Decoded back-references share the exact same Arc allocation.
    match (&rt_tiles[&k0], &rt_tiles[&k1], &rt_tiles[&k2]) {
        (TilePayload::Pixels(a), TilePayload::Pixels(b), TilePayload::Pixels(c)) => {
            assert!(Arc::ptr_eq(a, b) && Arc::ptr_eq(a, c));
        }
        _ => panic!("expected pixel tiles"),
    }

    // Corrupt a payload byte and verify SHA-256 rejection.
    let header_size = MAGIC_V2.len();
    let manifest_len = read_u32_le(&saved, header_size) as usize;
    let records_offset = header_size + 4 + manifest_len;
    let record_count = read_u32_le(&saved, records_offset) as usize;
    let mut damaged = saved.clone();
    let mut offset = records_offset + 4;
    let mut mutated = false;
    for _ in 0..record_count {
        let code = read_u32_le(&saved, offset + 12);
        offset += 16;
        if code == TILE_BYTES as u32 {
            damaged[offset + 32] ^= 0xFF;
            mutated = true;
            break;
        }
        if code == 0 {
            offset += 4;
        } else if code < REFERENCE_BIT {
            offset += 32 + (code as usize);
        }
    }
    assert!(mutated, "expected at least one raw uncompressed random tile");
    fs::write(&archive, &damaged).unwrap();
    assert!(read_inkstone(&archive).is_err(), "corrupted payload must fail checksum");

    // Overwrite-save must ignore corrupted existing payloads and recover exact pixels.
    write_inkstone(&doc, &archive).unwrap();
    let repaired = read_inkstone(&archive).unwrap();
    assert_eq!(repaired.layers[&active].tiles[&k0].to_vec(), detail.to_vec());

    // Invalid document save must fail cleanly, preserve original file, and leave no temp files.
    let before_invalid = fs::read(&archive).unwrap();
    let mut invalid = doc.clone();
    invalid
        .layers
        .get_mut(&active)
        .unwrap()
        .tiles
        .insert(TileKey::new(8, 0), detail);
    assert!(write_inkstone(&invalid, &archive).is_err());
    assert_eq!(fs::read(&archive).unwrap(), before_invalid);
    let entries: Vec<_> = fs::read_dir(dir.path()).unwrap().collect();
    assert_eq!(entries.len(), 1, "no orphaned temp files should remain");

    // Invalid forward/undefined back-reference must be rejected.
    let mut bad_ref = before_invalid;
    let first_code_off = records_offset + 4 + 12;
    bad_ref[first_code_off..first_code_off + 4].copy_from_slice(&REFERENCE_BIT.to_le_bytes());
    assert!(read_inkstone_bytes(&bad_ref).is_err());
}

#[test]
fn native_v3_masks_and_large_33_layer_dedup_and_v1_compat() {
    let dir = TempDir::new().unwrap();
    let archive = dir.path().join("masked.inkstone");

    // 1. V3 round-trip with layer mask.
    let mut masked_doc = PaintingDocument::blank(300, 300, true, CanvasColorSpace::AdobeRgb, 240).unwrap();
    let active = masked_doc.active;
    let mut mask = LayerMaskData::new(255);
    mask.enabled = false;
    let mut samples = vec![255u8; (TILE_SIDE as usize) * (TILE_SIDE as usize)];
    samples[0] = 64;
    samples[10] = 0;
    mask.store_gray_tile(TileKey::new(0, 0), &samples).unwrap();
    masked_doc.layers.get_mut(&active).unwrap().layer_mask = Some(mask);

    write_inkstone(&masked_doc, &archive).unwrap();
    let v3_bytes = fs::read(&archive).unwrap();
    assert_eq!(&v3_bytes[..MAGIC_V3.len()], MAGIC_V3);
    let loaded_v3 = read_inkstone(&archive).unwrap();
    let loaded_mask = loaded_v3.layers[&active].layer_mask.as_ref().unwrap();
    assert_eq!(loaded_mask.background, 255);
    assert!(!loaded_mask.enabled);
    let m_tile = loaded_mask.tiles[&TileKey::new(0, 0)].to_vec();
    assert_eq!(m_tile[0], 64);
    assert_eq!(m_tile[3], 255);
    assert_eq!(m_tile[10 * 4], 0);

    // 2. 8192x8192 x 33 solid-white layers (33,792 tiles > 32,768) dedups to 1 unique solid tile.
    let mut large = PaintingDocument::blank(8192, 8192, false, CanvasColorSpace::SRgb, 300).unwrap();
    let white_tile = TilePayload::Solid(0xFFFF_FFFF);
    let mut full_tiles = std::collections::HashMap::with_capacity(1024);
    for y in 0..32 {
        for x in 0..32 {
            full_tiles.insert(TileKey::new(x, y), white_tile.clone());
        }
    }
    let root_id = large.active;
    large.layers.get_mut(&root_id).unwrap().tiles = full_tiles.clone();
    for i in 1..33 {
        let mut info = LayerInfo::new(format!("副本 {i}"), LayerKind::Paint);
        info.blend = BlendMode::Multiply;
        let id = info.id;
        let mut layer = LayerData::new(info);
        layer.tiles = full_tiles.clone();
        large.layers.insert(id, layer);
        large.roots.push(id);
    }

    let large_path = dir.path().join("large.inkstone");
    write_inkstone(&large, &large_path).unwrap();
    let large_bytes = fs::read(&large_path).unwrap();
    assert!(large_bytes.len() < 700_000, "33 solid 8K layers took {} bytes", large_bytes.len());
    let large_reloaded = read_inkstone(&large_path).unwrap();
    let total_tiles: usize = large_reloaded.layers.values().map(|l| l.tiles.len()).sum();
    assert_eq!(large_reloaded.layers.len(), 33);
    assert_eq!(total_tiles, 33_792);
    assert_eq!(
        large_reloaded.layers[large.roots.last().unwrap()].tiles[&TileKey::new(0, 0)],
        TilePayload::Solid(0xFFFF_FFFF)
    );

    // 3. Construct a v1 (`INKSTONE01\n`) archive using real LZFSE and verify reader compatibility.
    let manifest_len = read_u32_le(&large_bytes, MAGIC_V2.len()) as usize;
    let manifest_slice = &large_bytes[MAGIC_V2.len()..MAGIC_V2.len() + 4 + manifest_len];
    let white_raw = vec![255u8; TILE_BYTES];
    let mut packed = Vec::new();
    lzfse_rust::encode_bytes(&white_raw, &mut packed).unwrap();
    assert!(packed.len() < TILE_BYTES);

    let mut v1 = Vec::new();
    v1.extend_from_slice(MAGIC_V1);
    v1.extend_from_slice(manifest_slice);
    v1.extend_from_slice(&(33_792u32).to_le_bytes());
    for layer_idx in 0u32..33 {
        for n in 0u32..1024 {
            v1.extend_from_slice(&layer_idx.to_le_bytes());
            v1.extend_from_slice(&(n % 32).to_le_bytes());
            v1.extend_from_slice(&(n / 32).to_le_bytes());
            v1.extend_from_slice(&(packed.len() as u32).to_le_bytes());
            v1.extend_from_slice(&packed);
        }
    }
    let v1_loaded = read_inkstone_bytes(&v1).unwrap();
    let v1_total: usize = v1_loaded.layers.values().map(|l| l.tiles.len()).sum();
    assert_eq!(v1_total, 33_792);
    assert_eq!(
        v1_loaded.layers[&root_id].tiles[&TileKey::new(0, 0)],
        TilePayload::Solid(0xFFFF_FFFF)
    );
}

#[test]
fn snapshot_saver_survives_a_panicking_completion_callback() {
    let dir = TempDir::new().unwrap();
    let path = dir.path().join("after-panic.inkstone");
    let saver = SnapshotSaver::new();
    let doc = PaintingDocument::blank(64, 64, false, CanvasColorSpace::SRgb, 144).unwrap();
    let (started, received) = std::sync::mpsc::channel();
    saver.enqueue(doc.clone(), path.clone(), Some(Box::new(move |_| {
        started.send(()).unwrap();
        panic!("callback failed");
    })));
    received.recv_timeout(std::time::Duration::from_secs(5)).unwrap();
    let (done, result) = std::sync::mpsc::channel();
    saver.enqueue(doc, path, Some(Box::new(move |r| done.send(r.is_ok()).unwrap())));
    assert!(result.recv_timeout(std::time::Duration::from_secs(5)).unwrap());
    saver.flush().unwrap();
}

#[test]
fn snapshot_saver_coalesces_and_flushes() {
    let dir = TempDir::new().unwrap();
    let path = dir.path().join("async.inkstone");
    let saver = SnapshotSaver::new();

    let d1 = PaintingDocument::blank(128, 128, true, CanvasColorSpace::SRgb, 144).unwrap();
    let mut d2 = PaintingDocument::blank(256, 256, true, CanvasColorSpace::DisplayP3, 300).unwrap();
    let active = d2.active;
    d2.layers
        .get_mut(&active)
        .unwrap()
        .tiles
        .insert(TileKey::new(0, 0), TilePayload::Solid(0xFF00_00FF));

    saver.enqueue(d1, path.clone(), None);
    saver.enqueue(d2.clone(), path.clone(), None);
    saver.flush().unwrap();

    let loaded = read_inkstone(&path).unwrap();
    assert_eq!(loaded.width, 256);
    assert_eq!(loaded.color_space, CanvasColorSpace::DisplayP3);
    assert_eq!(
        loaded.layers[&active].tiles[&TileKey::new(0, 0)],
        TilePayload::Solid(0xFF00_00FF)
    );
}

fn push_pascal_4pad(out: &mut Vec<u8>, ascii: &str) {
    let bytes = ascii.as_bytes();
    out.push(bytes.len() as u8);
    out.extend_from_slice(bytes);
    let pad = (4 - ((1 + bytes.len()) % 4)) % 4;
    out.resize(out.len() + pad, 0);
}

fn encode_packbits_row(row: &[u8]) -> Vec<u8> {
    // Simple literal chunking (max 128 bytes per chunk) for valid PackBits RLE test input.
    let mut out = Vec::new();
    for chunk in row.chunks(128) {
        out.push((chunk.len() - 1) as u8);
        out.extend_from_slice(chunk);
    }
    out
}

#[test]
fn psd_layered_streaming_import_hierarchy_masks_and_clipping() {
    // Build a minimal valid PSD v1 (100x80 RGB, 150 DPI, Display P3 ICC) with:
    // - Layer 0: </Layer group> (section divider 3)
    // - Layer 1: Paint layer "组内图层" (out-of-bounds left=-4, top=-2, right=20, bottom=10,
    //            PackBits RLE, blend='mul ', opacity=128, visible=true, alphaLock=true,
    //            mask with defaultColor=0, inverted=true)
    // - Layer 2: Group header "测试组" (section divider 1, blend='scrn', clipped=false)
    let mut psd = Vec::new();
    psd.extend_from_slice(b"8BPS");
    psd.extend_from_slice(&1u16.to_be_bytes()); // version
    psd.extend_from_slice(&[0u8; 6]); // reserved
    psd.extend_from_slice(&4u16.to_be_bytes()); // channels
    psd.extend_from_slice(&80u32.to_be_bytes()); // height
    psd.extend_from_slice(&100u32.to_be_bytes()); // width
    psd.extend_from_slice(&8u16.to_be_bytes()); // depth
    psd.extend_from_slice(&3u16.to_be_bytes()); // colorMode = RGB
    psd.extend_from_slice(&0u32.to_be_bytes()); // color mode data len

    // Image Resources: resID 1005 (150 DPI) + resID 1039 (Display P3)
    let mut resources = Vec::new();
    resources.extend_from_slice(b"8BIM");
    resources.extend_from_slice(&1005u16.to_be_bytes());
    resources.extend_from_slice(&[0, 0]); // empty pascal name + pad
    resources.extend_from_slice(&16u32.to_be_bytes());
    resources.extend_from_slice(&(150u32 << 16).to_be_bytes()); // hRes
    resources.extend_from_slice(&1i16.to_be_bytes()); // hResUnit = px/inch
    resources.extend_from_slice(&1i16.to_be_bytes()); // widthUnit
    resources.extend_from_slice(&(150u32 << 16).to_be_bytes());
    resources.extend_from_slice(&1i16.to_be_bytes());
    resources.extend_from_slice(&1i16.to_be_bytes());

    let icc = b"Apple Display P3 Profile";
    resources.extend_from_slice(b"8BIM");
    resources.extend_from_slice(&1039u16.to_be_bytes());
    resources.extend_from_slice(&[0, 0]);
    resources.extend_from_slice(&(icc.len() as u32).to_be_bytes());
    resources.extend_from_slice(icc);
    if icc.len() % 2 != 0 {
        resources.push(0);
    }
    psd.extend_from_slice(&(resources.len() as u32).to_be_bytes());
    psd.extend_from_slice(&resources);

    // Build Layer Info section
    let mut layer_info = Vec::new();
    layer_info.extend_from_slice(&3i16.to_be_bytes()); // 3 records

    // Helper to build luni + lsct extra blocks
    let make_luni = |name: &str| -> Vec<u8> {
        let utf16: Vec<u16> = name.encode_utf16().collect();
        let mut blk = Vec::new();
        blk.extend_from_slice(b"8BIMluni");
        let len = 4 + utf16.len() * 2;
        blk.extend_from_slice(&(len as u32).to_be_bytes());
        blk.extend_from_slice(&(utf16.len() as u32).to_be_bytes());
        for u in utf16 {
            blk.extend_from_slice(&u.to_be_bytes());
        }
        if len % 2 != 0 {
            blk.push(0);
        }
        blk
    };
    let make_lsct = |div: u32| -> Vec<u8> {
        let mut blk = Vec::new();
        blk.extend_from_slice(b"8BIMlsct");
        blk.extend_from_slice(&4u32.to_be_bytes());
        blk.extend_from_slice(&div.to_be_bytes());
        blk
    };

    // Record 0: group end divider (lsct = 3)
    {
        layer_info.extend_from_slice(&[0u8; 16]); // empty rect
        layer_info.extend_from_slice(&0u16.to_be_bytes()); // 0 channels
        layer_info.extend_from_slice(b"8BIMnorm");
        layer_info.extend_from_slice(&[255, 0, 0, 0]);
        let mut extra = Vec::new();
        extra.extend_from_slice(&0u32.to_be_bytes()); // mask len
        extra.extend_from_slice(&0u32.to_be_bytes()); // ranges len
        push_pascal_4pad(&mut extra, "</Layer group>");
        extra.extend_from_slice(&make_lsct(3));
        layer_info.extend_from_slice(&(extra.len() as u32).to_be_bytes());
        layer_info.extend_from_slice(&extra);
    }

    // Record 1: Paint layer (-2, -4, 10, 20) => 24x12 pixels, PackBits channels -1,0,1,2,-2
    let lw = 24usize;
    let lh = 12usize;
    let mw = 8usize;
    let mh = 8usize;
    let encode_rle_channel = |w: usize, h: usize, val: u8| -> Vec<u8> {
        let mut ch = Vec::new();
        ch.extend_from_slice(&1u16.to_be_bytes()); // compression = 1 (PackBits)
        let row = vec![val; w];
        let rle_row = encode_packbits_row(&row);
        for _ in 0..h {
            ch.extend_from_slice(&(rle_row.len() as u16).to_be_bytes());
        }
        for _ in 0..h {
            ch.extend_from_slice(&rle_row);
        }
        ch
    };
    let ch_a = encode_rle_channel(lw, lh, 200);
    let ch_r = encode_rle_channel(lw, lh, 255);
    let ch_g = encode_rle_channel(lw, lh, 100);
    let ch_b = encode_rle_channel(lw, lh, 50);
    let ch_mask = encode_rle_channel(mw, mh, 200); // inverted => 55

    {
        layer_info.extend_from_slice(&(-2i32).to_be_bytes()); // top
        layer_info.extend_from_slice(&(-4i32).to_be_bytes()); // left
        layer_info.extend_from_slice(&10i32.to_be_bytes()); // bottom
        layer_info.extend_from_slice(&20i32.to_be_bytes()); // right
        layer_info.extend_from_slice(&5u16.to_be_bytes()); // 5 channels
        for (cid, data) in [(-1i16, &ch_a), (0, &ch_r), (1, &ch_g), (2, &ch_b), (-2, &ch_mask)] {
            layer_info.extend_from_slice(&cid.to_be_bytes());
            layer_info.extend_from_slice(&(data.len() as u32).to_be_bytes());
        }
        layer_info.extend_from_slice(b"8BIMmul ");
        layer_info.push(128); // opacity ~0.502
        layer_info.push(1); // clipped
        layer_info.push(1); // flags: bit 0 alphaLock=true, bit 1 visible=true (0 => visible)
        layer_info.push(0);

        let mut extra = Vec::new();
        // Mask rect (0, 0, 8, 8), defaultColor = 0, flags = 4 (inverted) => bg = 255
        extra.extend_from_slice(&20u32.to_be_bytes());
        extra.extend_from_slice(&0i32.to_be_bytes());
        extra.extend_from_slice(&0i32.to_be_bytes());
        extra.extend_from_slice(&(mh as i32).to_be_bytes());
        extra.extend_from_slice(&(mw as i32).to_be_bytes());
        extra.push(0); // defaultColor
        extra.push(4); // inverted
        extra.extend_from_slice(&0u16.to_be_bytes());
        extra.extend_from_slice(&0u32.to_be_bytes()); // ranges
        push_pascal_4pad(&mut extra, "fallback");
        extra.extend_from_slice(&make_luni("组内图层"));
        layer_info.extend_from_slice(&(extra.len() as u32).to_be_bytes());
        layer_info.extend_from_slice(&extra);
    }

    // Record 2: Group start header (lsct = 1)
    {
        layer_info.extend_from_slice(&[0u8; 16]);
        layer_info.extend_from_slice(&0u16.to_be_bytes());
        layer_info.extend_from_slice(b"8BIMscrn");
        layer_info.extend_from_slice(&[255, 0, 0, 0]);
        let mut extra = Vec::new();
        extra.extend_from_slice(&0u32.to_be_bytes());
        extra.extend_from_slice(&0u32.to_be_bytes());
        push_pascal_4pad(&mut extra, "Group");
        extra.extend_from_slice(&make_luni("测试组"));
        extra.extend_from_slice(&make_lsct(1));
        layer_info.extend_from_slice(&(extra.len() as u32).to_be_bytes());
        layer_info.extend_from_slice(&extra);
    }

    // Channel pixel payloads for Record 1
    layer_info.extend_from_slice(&ch_a);
    layer_info.extend_from_slice(&ch_r);
    layer_info.extend_from_slice(&ch_g);
    layer_info.extend_from_slice(&ch_b);
    layer_info.extend_from_slice(&ch_mask);

    let mut layer_mask_section = Vec::new();
    layer_mask_section.extend_from_slice(&(layer_info.len() as u32).to_be_bytes());
    layer_mask_section.extend_from_slice(&layer_info);
    psd.extend_from_slice(&(layer_mask_section.len() as u32).to_be_bytes());
    psd.extend_from_slice(&layer_mask_section);
    psd.extend_from_slice(&0u16.to_be_bytes()); // composite compression (unused here)

    let doc = import_psd_bytes(&psd, "test").unwrap();
    assert_eq!(doc.width, 100);
    assert_eq!(doc.height, 80);
    assert_eq!(doc.dpi, 150);
    assert_eq!(doc.color_space, CanvasColorSpace::DisplayP3);
    assert_eq!(doc.roots.len(), 1);

    let group = &doc.layers[&doc.roots[0]];
    assert_eq!(group.info.kind, LayerKind::Group);
    assert_eq!(group.info.name, "测试组");
    assert_eq!(group.info.blend, BlendMode::Screen);
    assert_eq!(group.info.children.len(), 1);

    let child = &doc.layers[&group.info.children[0]];
    assert_eq!(child.info.name, "组内图层");
    assert_eq!(child.info.blend, BlendMode::Multiply);
    assert!(child.info.clipped);
    assert!(child.info.alpha_lock);
    assert!(child.info.visible);
    assert!((child.info.opacity - (128.0 / 255.0)).abs() < 0.01);

    // Check clipped pixel at (0,0) (layer had left=-4, top=-2, right=20, bottom=10 -> 20x10 inside canvas).
    let tile = child.tiles[&TileKey::new(0, 0)].to_vec();
    // Premultiplied (255, 100, 50) at a=200 => r=200, g=(100*200+127)/255=78, b=(50*200+127)/255=39, a=200
    assert_eq!(tile[0], 200);
    assert_eq!(tile[1], 78);
    assert_eq!(tile[2], 39);
    assert_eq!(tile[3], 200);
    // Pixel outside clipped rect at x=20, y=0 must be transparent.
    assert_eq!(tile[20 * 4 + 3], 0);

    // Check inverted layer mask: background = 255, inside 8x8 mask = 255 - 200 = 55.
    let mask = child.layer_mask.as_ref().unwrap();
    assert_eq!(mask.background, 255);
    assert!(mask.enabled);
    let mtile = mask.tiles[&TileKey::new(0, 0)].to_vec();
    assert_eq!(mtile[0], 55);
    assert_eq!(mtile[8 * 4], 255);
}

#[test]
fn image_banded_export_and_import_all_formats() {
    let dir = TempDir::new().unwrap();
    // 300x260 canvas spans 2x2 tiles (non-aligned dimensions).
    let mut doc = PaintingDocument::blank(300, 260, false, CanvasColorSpace::SRgb, 300).unwrap();
    let active = doc.active;
    // Semi-transparent teal tile at (0,0): straight (40, 180, 200, 128) -> premul (20, 90, 100, 128).
    let mut tile_bytes = vec![0u8; TILE_BYTES];
    for px in tile_bytes.chunks_exact_mut(4) {
        px[0] = 20;
        px[1] = 90;
        px[2] = 100;
        px[3] = 128;
    }
    doc.layers
        .get_mut(&active)
        .unwrap()
        .tiles
        .insert(TileKey::new(0, 0), TilePayload::from_tile_vec(tile_bytes).unwrap().unwrap());

    for (ext, fmt) in [
        ("png", ExportImageFormat::Png),
        ("jpg", ExportImageFormat::Jpeg),
        ("tif", ExportImageFormat::Tiff),
        ("bmp", ExportImageFormat::Bmp),
        ("webp", ExportImageFormat::Webp),
    ] {
        let out_path = dir.path().join(format!("out.{ext}"));
        export_banded(
            &out_path,
            doc.width,
            doc.height,
            doc.dpi,
            doc.color_space,
            fmt,
            0.95,
            |y, bh, dst| cpu_composite_band(&doc, y, bh, dst),
        )
        .unwrap();

        let imported = import_image(&out_path).unwrap();
        assert_eq!(imported.width, 300);
        assert_eq!(imported.height, 260);
        let imp_tile = imported.layers[&imported.active].tiles[&TileKey::new(0, 0)].to_vec();

        if fmt == ExportImageFormat::Jpeg {
            // JPEG flattens onto white: (20 + 127, 90 + 127, 100 + 127, 255) = (147, 217, 227, 255).
            assert_eq!(imp_tile[3], 255);
            assert!((i32::from(imp_tile[0]) - 147).abs() <= 4);
            assert!((i32::from(imp_tile[1]) - 217).abs() <= 4);
            assert!((i32::from(imp_tile[2]) - 227).abs() <= 4);
        } else {
            // Alpha formats preserve premul alpha ~128 and transparent bottom-right pixel (290, 250).
            assert!((i32::from(imp_tile[3]) - 128).abs() <= 1);
            assert!((i32::from(imp_tile[0]) - 20).abs() <= 1);
            assert!((i32::from(imp_tile[1]) - 90).abs() <= 1);
            assert!((i32::from(imp_tile[2]) - 100).abs() <= 1);
            if let Some(br_tile) = imported.layers[&imported.active].tiles.get(&TileKey::new(1, 0)) {
                let br = br_tile.to_vec();
                assert_eq!(br[3], 0);
            }
        }
    }

    // Clipboard PNG encode/decode helper check.
    let mut raw_clip = vec![0u8; 4 * 4 * 4];
    raw_clip[0..4].copy_from_slice(&[50, 100, 150, 255]);
    let png_bytes = encode_png_bytes(&raw_clip, 4, 4, 300).unwrap();
    let (decoded, w, h) = decode_encoded_image_to_premul_rgba(&png_bytes).unwrap();
    assert_eq!((w, h), (4, 4));
    assert_eq!(&decoded[0..4], &[50, 100, 150, 255]);
}

#[test]
fn raster_export_preserves_wide_gamut_profiles_and_converts_bmp() {
    use image::ImageDecoder as _;

    let dir = TempDir::new().unwrap();
    for color_space in [CanvasColorSpace::DisplayP3, CanvasColorSpace::AdobeRgb] {
        for (ext, format) in [
            ("png", ExportImageFormat::Png),
            ("jpg", ExportImageFormat::Jpeg),
            ("tif", ExportImageFormat::Tiff),
            ("webp", ExportImageFormat::Webp),
            ("bmp", ExportImageFormat::Bmp),
        ] {
            let file = dir.path().join(format!("export.{ext}"));
            export_banded(&file, 32, 32, 144, color_space, format, 1.0, |_, _, band| {
                for pixel in band.chunks_exact_mut(4) {
                    pixel.copy_from_slice(&[128, 64, 32, 255]);
                }
                Ok(())
            })
            .unwrap();

            let doc = import_image(&file).unwrap();
            let tile = doc.layers[&doc.active].tiles[&TileKey::new(0, 0)].to_vec();
            assert_eq!(tile[3], 255, "{ext} alpha");
            if format == ExportImageFormat::Bmp {
                assert_eq!(doc.color_space, CanvasColorSpace::SRgb);
                assert_eq!(doc.dpi, 144, "bmp DPI must round-trip");
                let expected = match color_space {
                    CanvasColorSpace::DisplayP3 => [138, 59, 21],
                    CanvasColorSpace::AdobeRgb => [146, 62, 23],
                    CanvasColorSpace::SRgb => unreachable!(),
                };
                for (actual, expected) in tile[..3].iter().copied().zip(expected) {
                    assert!(actual.abs_diff(expected) <= 3, "{color_space:?} to BMP produced {:?}", &tile[..3]);
                }
                continue;
            }

            let icc = if format == ExportImageFormat::Tiff {
                let reader = std::io::BufReader::new(fs::File::open(&file).unwrap());
                let mut decoder = tiff::decoder::Decoder::new(reader).unwrap();
                decoder.get_tag_u8_vec(tiff::tags::Tag::IccProfile).unwrap()
            } else {
                let mut decoder = image::ImageReader::open(&file).unwrap().into_decoder().unwrap();
                decoder.icc_profile().unwrap().unwrap_or_else(|| panic!("{ext} has no ICC profile"))
            };
            moxcms::ColorProfile::new_from_slice(&icc).unwrap();
            assert_eq!(doc.color_space, color_space, "{ext} color space");
            let tolerance = if format == ExportImageFormat::Jpeg { 3 } else { 0 };
            for (actual, expected) in tile[..3].iter().copied().zip([128, 64, 32]) {
                assert!(actual.abs_diff(expected) <= tolerance, "{ext} pixel data");
            }
            assert_eq!(doc.dpi, 144, "{ext} DPI must round-trip");
        }
    }
}

#[test]
fn library_presets_templates_and_workspace_persistence() {
    let dir = TempDir::new().unwrap();
    let lib = ProjectLibrary::open(Some(dir.path())).unwrap();

    // 1. Create, duplicate, rename, stack, lock, sort, search.
    let doc_a = PaintingDocument::blank(800, 600, true, CanvasColorSpace::SRgb, 300).unwrap();
    let doc_b = PaintingDocument::blank(1600, 1200, true, CanvasColorSpace::DisplayP3, 300).unwrap();
    let p1 = lib.create_project("Alpha", &doc_a, None, Some(b"png-stub")).unwrap();
    let p2 = lib.create_project("Beta", &doc_b, None, None).unwrap();
    assert!(lib.project_path(p1.id).exists());
    assert!(lib.thumb_path(p1.id).exists());

    let p1_dup = lib.duplicate_project(p1.id).unwrap();
    assert_eq!(p1_dup.title, "Alpha 副本");
    lib.rename_project(p1_dup.id, "Gamma").unwrap();
    lib.set_locked(p2.id, true).unwrap();

    let stack = lib.create_stack("合集", &[p1.id, p1_dup.id]).unwrap();
    lib.set_sort(LibrarySort::SizeDesc).unwrap();
    let listing = lib.sorted_top_level_items("", false);
    assert_eq!(listing.items.len(), 2);
    assert!(matches!(&listing.items[0], GalleryItem::Project { project } if project.id == p2.id));
    let locked_only = lib.sorted_top_level_items("", true);
    assert_eq!(locked_only.items.len(), 1);

    let search = lib.sorted_top_level_items("Gamma", false);
    assert_eq!(search.items.len(), 1);
    if let GalleryItem::Stack { projects, .. } = &search.items[0] {
        assert_eq!(projects.len(), 1);
        assert_eq!(projects[0].id, p1_dup.id);
    } else {
        panic!("expected stack match");
    }

    lib.ungroup_stack(stack.id).unwrap();
    lib.delete_project(p1_dup.id).unwrap();

    // Reopen library from disk and verify persistence.
    drop(lib);
    let reopened = ProjectLibrary::open(Some(dir.path())).unwrap();
    assert!(reopened.project(p1.id).is_some());
    assert!(reopened.project(p2.id).unwrap().is_locked);
    assert!(reopened.project(p1_dup.id).is_none());

    // 2. Crash-recovery `.pending` receipt test.
    let orphan_id = uuid::Uuid::new_v4();
    let id_str = orphan_id
        .as_hyphenated()
        .encode_upper(&mut uuid::Uuid::encode_buffer())
        .to_string();
    let orphan_file = reopened.projects_dir().join(format!("{id_str}.inkstone"));
    write_inkstone(&doc_a, &orphan_file).unwrap();
    let pending_json = serde_json::json!({
        "id": id_str,
        "title": "崩溃恢复作品",
        "fileName": format!("{id_str}.inkstone"),
        "thumbFileName": format!("{id_str}.png"),
        "width": 800,
        "height": 600,
        "dpi": 300,
        "colorSpace": "sRGB",
        "createdAt": "2026-11-27T10:00:00Z",
        "modifiedAt": "2026-11-27T10:00:00Z",
        "isLocked": false,
        "fileSizeBytes": 0
    });
    fs::write(
        reopened.projects_dir().join(format!("{id_str}.pending")),
        serde_json::to_vec(&pending_json).unwrap(),
    )
    .unwrap();
    drop(reopened);
    let recovered_lib = ProjectLibrary::open(Some(dir.path())).unwrap();
    assert_eq!(
        recovered_lib.project(orphan_id).unwrap().title,
        "崩溃恢复作品"
    );

    // 3. Factory presets (11) & custom preset CRUD.
    let factory = factory_brush_presets();
    assert_eq!(factory.len(), 11);
    let mut recipe = factory[0].recipe.clone();
    recipe.brush = BrushFamily::Nineteen;
    recipe.size = 42.0;
    let custom = recovered_lib.add_custom_preset("我的厚涂", recipe).unwrap();
    assert_eq!(custom.group, BrushPresetGroup::Custom);
    assert!(custom.folder.is_empty());
    recovered_lib.move_custom_preset(&custom.id, " 素描 / 铅笔 ").unwrap();
    assert_eq!(recovered_lib.preset(&custom.id).unwrap().folder, "素描/铅笔");
    let renamed = recovered_lib
        .rename_custom_preset(&custom.id, "改名厚涂")
        .unwrap();
    assert_eq!(renamed.title, "改名厚涂");
    assert_eq!(recovered_lib.all_presets().unwrap().len(), 12);
    recovered_lib.remove_custom_preset(&custom.id).unwrap();
    assert_eq!(recovered_lib.custom_presets().unwrap().len(), 0);

    // 4. Canvas templates.
    let groups = canvas_template_groups(3840, 2160);
    assert_eq!(groups.len(), 3);
    assert_eq!(groups.iter().map(|g| g.presets.len()).sum::<usize>(), 12);

    // 5. WorkspaceState JSON round-trip.
    let mut ws = WorkspaceState::default();
    ws.current_brush = "hard-round".into();
    ws.sidebar_width = 320.0;
    ws.palette_expanded = true;
    recovered_lib.save_workspace_state(&ws).unwrap();
    let loaded_ws = recovered_lib.load_workspace_state();
    assert_eq!(loaded_ws, ws);
}

#[test]
fn library_index_failure_preserves_existing_projects() {
    let dir = TempDir::new().unwrap();
    let library = ProjectLibrary::open(Some(dir.path())).unwrap();
    let painting = PaintingDocument::blank(32, 32, false, CanvasColorSpace::SRgb, 300).unwrap();
    let project = library.create_project("作品", &painting, None, Some(b"cover")).unwrap();
    let stack = library.create_stack("叠放", &[project.id]).unwrap();
    let original_stack = library.stack(stack.id).unwrap();
    let index = library.library_dir().join("library.json");
    let mut index_json: serde_json::Value = serde_json::from_slice(&fs::read(&index).unwrap()).unwrap();
    for record in [&index_json["projects"][0], &index_json["stacks"][0]] {
        for field in ["createdAt", "modifiedAt"] {
            let value = record[field].as_str().unwrap();
            assert_eq!(value.len(), "2026-01-01T00:00:00Z".len());
            assert!(value.ends_with('Z'));
        }
    }
    let index_backup = library.library_dir().join("library.backup.json");
    let archive = library.project_path(project.id);
    let thumb = library.thumb_path(project.id);

    fs::rename(&index, &index_backup).unwrap();
    fs::create_dir(&index).unwrap();
    assert!(library.create_project_with_lock("恢复", &painting, None, Some(b"cover"), true).is_err());
    assert_eq!(fs::read_dir(library.projects_dir()).unwrap().count(), 1);
    assert_eq!(fs::read_dir(thumb.parent().unwrap()).unwrap().count(), 1);
    assert!(library.delete_project(project.id).is_err());
    assert!(library.project(project.id).is_some());
    assert_eq!(library.stack(stack.id).unwrap().modified_at, original_stack.modified_at);
    assert!(archive.is_file());
    assert!(thumb.is_file());
    fs::remove_dir(&index).unwrap();

    let corrupt = b"{\"projects\": [";
    fs::write(&index, corrupt).unwrap();
    assert!(ProjectLibrary::open(Some(dir.path())).is_err());
    assert_eq!(fs::read(&index).unwrap(), corrupt);
    fs::remove_file(&index).unwrap();
    fs::rename(&index_backup, &index).unwrap();
    drop(library);

    index_json["projects"][0]["createdAt"] = serde_json::json!("2026-01-01T00:00:00.123Z");
    fs::write(&index, serde_json::to_vec(&index_json).unwrap()).unwrap();
    let reopened = ProjectLibrary::open(Some(dir.path())).unwrap();
    assert_eq!(
        reopened.project(project.id).unwrap().created_at.timestamp_subsec_millis(),
        123
    );
    assert!(reopened.load_project(project.id).is_ok());
    reopened.delete_project(project.id).unwrap();
    assert!(!archive.exists());
    assert!(!thumb.exists());
    let reopened_after_delete = ProjectLibrary::open(Some(dir.path())).unwrap();
    assert!(reopened_after_delete.project(project.id).is_none());
}

#[test]
fn psd_grayscale_and_composite_fallback_and_v2_v3_header_checks() {
    // 1. Grayscale layered PSD (colorMode = 1, raw compression = 0)
    let mut gray_psd = Vec::new();
    gray_psd.extend_from_slice(b"8BPS");
    gray_psd.extend_from_slice(&1u16.to_be_bytes());
    gray_psd.extend_from_slice(&[0u8; 6]);
    gray_psd.extend_from_slice(&2u16.to_be_bytes()); // Gray + Alpha
    gray_psd.extend_from_slice(&16u32.to_be_bytes()); // height
    gray_psd.extend_from_slice(&16u32.to_be_bytes()); // width
    gray_psd.extend_from_slice(&8u16.to_be_bytes());
    gray_psd.extend_from_slice(&1u16.to_be_bytes()); // Grayscale
    gray_psd.extend_from_slice(&0u32.to_be_bytes()); // color mode data
    gray_psd.extend_from_slice(&0u32.to_be_bytes()); // resources

    let mut ch0 = vec![0u8, 0u8]; // raw
    ch0.extend(vec![180u8; 16 * 16]);
    let mut ch_a = vec![0u8, 0u8]; // raw
    ch_a.extend(vec![255u8; 16 * 16]);

    let mut layer_info = Vec::new();
    layer_info.extend_from_slice(&1i16.to_be_bytes());
    layer_info.extend_from_slice(&0i32.to_be_bytes());
    layer_info.extend_from_slice(&0i32.to_be_bytes());
    layer_info.extend_from_slice(&16i32.to_be_bytes());
    layer_info.extend_from_slice(&16i32.to_be_bytes());
    layer_info.extend_from_slice(&2u16.to_be_bytes());
    layer_info.extend_from_slice(&0i16.to_be_bytes());
    layer_info.extend_from_slice(&(ch0.len() as u32).to_be_bytes());
    layer_info.extend_from_slice(&(-1i16).to_be_bytes());
    layer_info.extend_from_slice(&(ch_a.len() as u32).to_be_bytes());
    layer_info.extend_from_slice(b"8BIMnorm");
    layer_info.extend_from_slice(&[255, 0, 0, 0]);
    let mut extra = Vec::new();
    extra.extend_from_slice(&0u32.to_be_bytes());
    extra.extend_from_slice(&0u32.to_be_bytes());
    push_pascal_4pad(&mut extra, "GrayLayer");
    layer_info.extend_from_slice(&(extra.len() as u32).to_be_bytes());
    layer_info.extend_from_slice(&extra);
    layer_info.extend_from_slice(&ch0);
    layer_info.extend_from_slice(&ch_a);

    let mut lm_sec = Vec::new();
    lm_sec.extend_from_slice(&(layer_info.len() as u32).to_be_bytes());
    lm_sec.extend_from_slice(&layer_info);
    gray_psd.extend_from_slice(&(lm_sec.len() as u32).to_be_bytes());
    gray_psd.extend_from_slice(&lm_sec);
    gray_psd.extend_from_slice(&0u16.to_be_bytes());

    let gray_doc = import_psd_bytes(&gray_psd, "gray").unwrap();
    let gt = gray_doc.layers[&gray_doc.active].tiles[&TileKey::new(0, 0)].to_vec();
    assert_eq!(&gt[0..4], &[180, 180, 180, 255]);

    // 2. Flattened PSD (layer_mask_section_len == 0) falling back to PackBits RGB composite
    let mut flat_psd = Vec::new();
    flat_psd.extend_from_slice(b"8BPS");
    flat_psd.extend_from_slice(&1u16.to_be_bytes());
    flat_psd.extend_from_slice(&[0u8; 6]);
    flat_psd.extend_from_slice(&3u16.to_be_bytes()); // RGB
    flat_psd.extend_from_slice(&8u32.to_be_bytes());
    flat_psd.extend_from_slice(&8u32.to_be_bytes());
    flat_psd.extend_from_slice(&8u16.to_be_bytes());
    flat_psd.extend_from_slice(&3u16.to_be_bytes());
    flat_psd.extend_from_slice(&0u32.to_be_bytes()); // color mode data
    flat_psd.extend_from_slice(&0u32.to_be_bytes()); // resources
    flat_psd.extend_from_slice(&0u32.to_be_bytes()); // layer/mask section = 0
    flat_psd.extend_from_slice(&1u16.to_be_bytes()); // composite compression = PackBits
    let r_row = encode_packbits_row(&[200u8; 8]);
    let g_row = encode_packbits_row(&[100u8; 8]);
    let b_row = encode_packbits_row(&[50u8; 8]);
    for row in std::iter::repeat_n(&r_row, 8)
        .chain(std::iter::repeat_n(&g_row, 8))
        .chain(std::iter::repeat_n(&b_row, 8))
    {
        flat_psd.extend_from_slice(&(row.len() as u16).to_be_bytes());
    }
    for row in std::iter::repeat_n(&r_row, 8)
        .chain(std::iter::repeat_n(&g_row, 8))
        .chain(std::iter::repeat_n(&b_row, 8))
    {
        flat_psd.extend_from_slice(row);
    }
    let flat_doc = import_psd_bytes(&flat_psd, "flat_fallback").unwrap();
    let ft = flat_doc.layers[&flat_doc.active].tiles[&TileKey::new(0, 0)].to_vec();
    assert_eq!(&ft[0..4], &[200, 100, 50, 255]);

    // 3. Reject header/manifest mask mismatch & duplicate tile coordinates
    let dir = TempDir::new().unwrap();
    let path = dir.path().join("header_check.inkstone");
    let mut doc = PaintingDocument::blank(256, 256, false, CanvasColorSpace::SRgb, 300).unwrap();
    let active = doc.active;
    doc.layers
        .get_mut(&active)
        .unwrap()
        .tiles
        .insert(TileKey::new(0, 0), TilePayload::Solid(0xFF11_2233));
    write_inkstone(&doc, &path).unwrap();
    let mut v2_as_v3 = fs::read(&path).unwrap();
    v2_as_v3[..MAGIC_V3.len()].copy_from_slice(MAGIC_V3);
    assert!(
        read_inkstone_bytes(&v2_as_v3).is_err(),
        "INKSTONE03 without masks must be rejected"
    );
}

// ============================================================================
// Issue #12: Adam7 Interlaced PNG Import & Issue #13: Bounded LZFSE Tile Decode
// ============================================================================

fn png_crc32(data: &[u8]) -> u32 {
    let mut crc = 0xFFFF_FFFFu32;
    for &b in data {
        crc ^= u32::from(b);
        for _ in 0..8 {
            let mask = (crc & 1).wrapping_neg();
            crc = (crc >> 1) ^ (0xEDB8_8320 & mask);
        }
    }
    !crc
}

fn png_push_chunk(out: &mut Vec<u8>, tag: &[u8; 4], payload: &[u8]) {
    out.extend_from_slice(&(payload.len() as u32).to_be_bytes());
    let start = out.len();
    out.extend_from_slice(tag);
    out.extend_from_slice(payload);
    let crc = png_crc32(&out[start..]);
    out.extend_from_slice(&crc.to_be_bytes());
}

fn zlib_stored(data: &[u8]) -> Vec<u8> {
    let mut out = Vec::with_capacity(data.len() + 32);
    out.push(0x78);
    out.push(0x01);
    let chunks: Vec<&[u8]> = if data.is_empty() {
        vec![&[][..]]
    } else {
        data.chunks(65_535).collect()
    };
    for (idx, chunk) in chunks.iter().enumerate() {
        let bfinal = u8::from(idx + 1 == chunks.len());
        out.push(bfinal);
        let len = chunk.len() as u16;
        out.extend_from_slice(&len.to_le_bytes());
        out.extend_from_slice(&(!len).to_le_bytes());
        out.extend_from_slice(chunk);
    }
    // Adler-32 checksum
    let mut s1 = 1u32;
    let mut s2 = 0u32;
    for &b in data {
        s1 = (s1 + u32::from(b)) % 65_521;
        s2 = (s2 + s1) % 65_521;
    }
    out.extend_from_slice(&((s2 << 16) | s1).to_be_bytes());
    out
}

/// Builds a spec-compliant Adam7 interlaced 8-bit PNG (`interlace_method = 1`) for any color type
/// (`0` Grayscale, `2` RGB, `4` GrayscaleAlpha, `6` RGBA), optionally embedding pHYs & iCCP.
fn encode_adam7_png(
    width: u32,
    height: u32,
    color_type: u8,
    bpp: usize,
    pixels: &[u8],
    dpi: Option<u32>,
    icc_desc: Option<&[u8]>,
) -> Vec<u8> {
    assert_eq!(pixels.len(), (width as usize) * (height as usize) * bpp);
    let mut out = Vec::new();
    out.extend_from_slice(b"\x89PNG\r\n\x1a\n");

    let mut ihdr = Vec::with_capacity(13);
    ihdr.extend_from_slice(&width.to_be_bytes());
    ihdr.extend_from_slice(&height.to_be_bytes());
    ihdr.push(8); // bit depth
    ihdr.push(color_type);
    ihdr.push(0); // compression
    ihdr.push(0); // filter
    ihdr.push(1); // Adam7 interlace!
    png_push_chunk(&mut out, b"IHDR", &ihdr);

    if let Some(dpi_val) = dpi {
        let ppm = ((f64::from(dpi_val) / 0.0254).round()) as u32;
        let mut phys = Vec::with_capacity(9);
        phys.extend_from_slice(&ppm.to_be_bytes());
        phys.extend_from_slice(&ppm.to_be_bytes());
        phys.push(1); // Meter
        png_push_chunk(&mut out, b"pHYs", &phys);
    }

    if let Some(icc) = icc_desc {
        let mut iccp = Vec::new();
        iccp.extend_from_slice(b"Profile\0");
        iccp.push(0); // deflate compression
        iccp.extend_from_slice(&zlib_stored(icc));
        png_push_chunk(&mut out, b"iCCP", &iccp);
    }

    const PASSES: [(u32, u32, u32, u32); 7] = [
        (0, 0, 8, 8),
        (4, 0, 8, 8),
        (0, 4, 4, 8),
        (2, 0, 4, 4),
        (0, 2, 2, 4),
        (1, 0, 2, 2),
        (0, 1, 1, 2),
    ];
    let mut raw_stream = Vec::new();
    for (x0, y0, dx, dy) in PASSES {
        if width <= x0 || height <= y0 {
            continue;
        }
        let mut y = y0;
        while y < height {
            raw_stream.push(0); // Filter type 0 (None)
            let mut x = x0;
            while x < width {
                let off = ((y as usize) * (width as usize) + (x as usize)) * bpp;
                raw_stream.extend_from_slice(&pixels[off..off + bpp]);
                x += dx;
            }
            y += dy;
        }
    }

    let idat = zlib_stored(&raw_stream);
    png_push_chunk(&mut out, b"IDAT", &idat);
    png_push_chunk(&mut out, b"IEND", &[]);
    out
}

fn read_doc_pixel(doc: &PaintingDocument, x: u32, y: u32) -> [u8; 4] {
    let key = TileKey::new(x / TILE_SIDE, y / TILE_SIDE);
    let lx = (x % TILE_SIDE) as usize;
    let ly = (y % TILE_SIDE) as usize;
    let layer = &doc.layers[&doc.active];
    match layer.tiles.get(&key) {
        None => [0, 0, 0, 0],
        Some(payload) => {
            let tile = payload.to_vec();
            let off = (ly * (TILE_SIDE as usize) + lx) * 4;
            [tile[off], tile[off + 1], tile[off + 2], tile[off + 3]]
        }
    }
}

#[test]
fn issue_12_adam7_interlaced_png_import_all_color_types_and_metadata() {
    let dir = TempDir::new().unwrap();

    // 1. Multi-tile (270x265) Adam7 RGBA8 with semi-transparency + DisplayP3 ICC + 300 DPI
    let (w, h) = (270u32, 265u32);
    let mut rgba = vec![0u8; (w as usize) * (h as usize) * 4];
    for y in 0..h {
        for x in 0..w {
            let off = ((y as usize) * (w as usize) + (x as usize)) * 4;
            let r = ((x * 255) / (w - 1)) as u8;
            let g = ((y * 255) / (h - 1)) as u8;
            let b = ((x + y) % 256) as u8;
            let a = if x < 10 && y < 10 { 128 } else { 255 };
            rgba[off..off + 4].copy_from_slice(&[r, g, b, a]);
        }
    }
    let rgba_path = dir.path().join("adam7_rgba_p3.png");
    fs::write(
        &rgba_path,
        encode_adam7_png(w, h, 6, 4, &rgba, Some(300), Some(b"Display P3 profile")),
    )
    .unwrap();
    let doc = import_image(&rgba_path).unwrap();
    assert_eq!((doc.width, doc.height), (w, h));
    assert_eq!(doc.dpi, 300);
    assert_eq!(doc.color_space, CanvasColorSpace::DisplayP3);
    // Check semi-transparent premultiplication at (5, 5)
    let p_semi = read_doc_pixel(&doc, 5, 5);
    let exp_r = ((u32::from(rgba[(5 * w as usize + 5) * 4]) * 128 + 127) / 255) as u8;
    assert_eq!(p_semi[0], exp_r);
    assert_eq!(p_semi[3], 128);
    // Check second tile corner (269, 264)
    let p_far = read_doc_pixel(&doc, 269, 264);
    assert_eq!(p_far, [255, 255, ((269 + 264) % 256) as u8, 255]);

    // 2. Adam7 RGB8 (37x29)
    let (rw, rh) = (37u32, 29u32);
    let mut rgb = vec![0u8; (rw as usize) * (rh as usize) * 3];
    for y in 0..rh {
        for x in 0..rw {
            let off = ((y as usize) * (rw as usize) + (x as usize)) * 3;
            rgb[off..off + 3].copy_from_slice(&[(x * 6) as u8, (y * 8) as u8, 177]);
        }
    }
    let rgb_path = dir.path().join("adam7_rgb.png");
    fs::write(&rgb_path, encode_adam7_png(rw, rh, 2, 3, &rgb, None, None)).unwrap();
    let rgb_doc = import_image(&rgb_path).unwrap();
    assert_eq!((rgb_doc.width, rgb_doc.height), (rw, rh));
    assert_eq!(read_doc_pixel(&rgb_doc, 13, 17), [78, 136, 177, 255]);

    // 3. Adam7 Grayscale8 (31x23)
    let (gw, gh) = (31u32, 23u32);
    let mut gray = vec![0u8; (gw as usize) * (gh as usize)];
    for y in 0..gh {
        for x in 0..gw {
            gray[(y as usize) * (gw as usize) + (x as usize)] = ((x * 5 + y * 3) % 256) as u8;
        }
    }
    let gray_path = dir.path().join("adam7_gray.png");
    fs::write(&gray_path, encode_adam7_png(gw, gh, 0, 1, &gray, None, None)).unwrap();
    let gray_doc = import_image(&gray_path).unwrap();
    assert_eq!((gray_doc.width, gray_doc.height), (gw, gh));
    assert_eq!(read_doc_pixel(&gray_doc, 11, 7), [76, 76, 76, 255]);

    // 4. Adam7 GrayscaleAlpha8 (29x19)
    let (gaw, gah) = (29u32, 19u32);
    let mut ga = vec![0u8; (gaw as usize) * (gah as usize) * 2];
    for y in 0..gah {
        for x in 0..gaw {
            let off = ((y as usize) * (gaw as usize) + (x as usize)) * 2;
            ga[off] = 200;
            ga[off + 1] = if x % 2 == 0 { 128 } else { 255 };
        }
    }
    let ga_path = dir.path().join("adam7_ga.png");
    fs::write(&ga_path, encode_adam7_png(gaw, gah, 4, 2, &ga, None, None)).unwrap();
    let ga_doc = import_image(&ga_path).unwrap();
    assert_eq!((ga_doc.width, ga_doc.height), (gaw, gah));
    // Straight (200, 128) -> premul (100, 100, 100, 128)
    assert_eq!(read_doc_pixel(&ga_doc, 4, 3), [100, 100, 100, 128]);
    assert_eq!(read_doc_pixel(&ga_doc, 5, 3), [200, 200, 200, 255]);
}

#[test]
fn issue_13_bounded_lzfse_rejects_decompression_bomb_and_truncated_tile() {
    use lzfse_rust::LzfseEncoder;

    let build_v2_with_tile_payload = |encoded_tile: &[u8]| -> Vec<u8> {
        let layer_id = "11111111-1111-4111-8111-111111111111";
        let manifest = format!(
            r#"{{"width":256,"height":256,"roots":["{layer_id}"],"active":"{layer_id}","layers":[{{"id":"{layer_id}","name":"Bomb","kind":"paint","visible":true,"alphaLock":false,"clipped":false,"opacity":1.0,"blend":0,"children":[]}}],"colorSpace":"sRGB","dpi":300}}"#
        );
        let mut buf = Vec::new();
        buf.extend_from_slice(MAGIC_V2);
        buf.extend_from_slice(&(manifest.len() as u32).to_le_bytes());
        buf.extend_from_slice(manifest.as_bytes());
        buf.extend_from_slice(&1u32.to_le_bytes()); // 1 tile record
        buf.extend_from_slice(&0u32.to_le_bytes()); // plane 0
        buf.extend_from_slice(&0u32.to_le_bytes()); // x = 0
        buf.extend_from_slice(&0u32.to_le_bytes()); // y = 0
        buf.extend_from_slice(&(encoded_tile.len() as u32).to_le_bytes()); // code = compressed len
        buf.extend_from_slice(&[0u8; 32]); // placeholder digest (bomb must fail BEFORE digest check)
        buf.extend_from_slice(encoded_tile);
        buf
    };

    // 1. Decompression bomb: 4 MiB of zeros compresses into a tiny LZFSE payload (< TILE_BYTES).
    let bomb_raw = vec![0u8; 4 * 1024 * 1024];
    let mut enc = LzfseEncoder::default();
    let mut bomb_compressed = Vec::new();
    enc.encode_bytes(&bomb_raw, &mut bomb_compressed).unwrap();
    assert!(
        bomb_compressed.len() < TILE_BYTES,
        "LZFSE bomb payload must look small in header (got {} B)",
        bomb_compressed.len()
    );
    let bomb_file = build_v2_with_tile_payload(&bomb_compressed);

    let start = std::time::Instant::now();
    let res = read_inkstone_bytes(&bomb_file);
    let elapsed = start.elapsed();
    assert!(res.is_err(), "4 MiB LZFSE tile bomb must be rejected");
    assert!(
        elapsed < std::time::Duration::from_millis(500),
        "Bounded LZFSE reject took too long: {elapsed:?}"
    );

    // 2. Under-sized decoded tile (1024 bytes != TILE_BYTES) must also be rejected cleanly.
    let short_raw = vec![42u8; 1024];
    let mut short_compressed = Vec::new();
    enc.encode_bytes(&short_raw, &mut short_compressed).unwrap();
    let short_file = build_v2_with_tile_payload(&short_compressed);
    assert!(
        read_inkstone_bytes(&short_file).is_err(),
        "Under-length LZFSE tile must be rejected"
    );
}

// ============================================================================
// v1.2.1 Regressions: Issues #26, #27, #28, #33, #34
// ============================================================================

fn zlib_compress(data: &[u8]) -> Vec<u8> {
    use std::io::Write as _;
    let mut enc = flate2::write::ZlibEncoder::new(Vec::new(), flate2::Compression::default());
    enc.write_all(data).unwrap();
    enc.finish().unwrap()
}

fn horizontal_predict_rows(raw: &[u8], width: usize, height: usize) -> Vec<u8> {
    let mut out = vec![0u8; width * height];
    for y in 0..height {
        let row = &raw[y * width..(y + 1) * width];
        let dst = &mut out[y * width..(y + 1) * width];
        dst[0] = row[0];
        for x in 1..width {
            dst[x] = row[x].wrapping_sub(row[x - 1]);
        }
    }
    out
}

#[test]
fn issue_26_psd_zip_and_zip_prediction_layers_bomb_and_import_report() {
    let build_zip_psd = |compression: u16,
                         extra_blocks: &[(&[u8; 4], &[u8])],
                         blend_key: &[u8; 4],
                         bomb_channel: bool|
     -> Vec<u8> {
        let w = 20u32;
        let h = 12u32;
        let mut r_plane = vec![0u8; (w * h) as usize];
        let mut g_plane = vec![0u8; (w * h) as usize];
        let mut b_plane = vec![0u8; (w * h) as usize];
        let mut a_plane = vec![255u8; (w * h) as usize];
        for y in 0..h as usize {
            for x in 0..w as usize {
                let idx = y * (w as usize) + x;
                r_plane[idx] = ((x * 11 + y * 5) & 0xFF) as u8;
                g_plane[idx] = ((x * 3 + y * 17) & 0xFF) as u8;
                b_plane[idx] = 90;
                a_plane[idx] = if x < 4 { 128 } else { 255 };
            }
        }
        let encode_ch = |plane: &[u8]| -> Vec<u8> {
            let mut ch = Vec::new();
            ch.extend_from_slice(&compression.to_be_bytes());
            let source = if compression == 3 {
                horizontal_predict_rows(plane, w as usize, h as usize)
            } else {
                plane.to_vec()
            };
            ch.extend_from_slice(&zlib_compress(&source));
            ch
        };
        let ch_r = if bomb_channel {
            let mut ch = Vec::new();
            ch.extend_from_slice(&2u16.to_be_bytes());
            ch.extend_from_slice(&zlib_compress(&vec![0u8; 512 * 1024]));
            ch
        } else {
            encode_ch(&r_plane)
        };
        let ch_g = encode_ch(&g_plane);
        let ch_b = encode_ch(&b_plane);
        let ch_a = encode_ch(&a_plane);

        let mut layer_info = Vec::new();
        layer_info.extend_from_slice(&(-1i16).to_be_bytes());
        layer_info.extend_from_slice(&0i32.to_be_bytes()); // top
        layer_info.extend_from_slice(&0i32.to_be_bytes()); // left
        layer_info.extend_from_slice(&(h as i32).to_be_bytes()); // bottom
        layer_info.extend_from_slice(&(w as i32).to_be_bytes()); // right
        layer_info.extend_from_slice(&4u16.to_be_bytes());
        for (cid, data) in [(-1i16, &ch_a), (0, &ch_r), (1, &ch_g), (2, &ch_b)] {
            layer_info.extend_from_slice(&cid.to_be_bytes());
            layer_info.extend_from_slice(&(data.len() as u32).to_be_bytes());
        }
        layer_info.extend_from_slice(b"8BIM");
        layer_info.extend_from_slice(blend_key);
        layer_info.extend_from_slice(&[255, 0, 0, 0]);

        let mut extra = Vec::new();
        extra.extend_from_slice(&0u32.to_be_bytes()); // mask len
        extra.extend_from_slice(&0u32.to_be_bytes()); // ranges len
        push_pascal_4pad(&mut extra, "ZipLayer");
        for (tag, body) in extra_blocks {
            extra.extend_from_slice(b"8BIM");
            extra.extend_from_slice(*tag);
            extra.extend_from_slice(&(body.len() as u32).to_be_bytes());
            extra.extend_from_slice(body);
            if body.len() % 2 != 0 {
                extra.push(0);
            }
        }
        layer_info.extend_from_slice(&(extra.len() as u32).to_be_bytes());
        layer_info.extend_from_slice(&extra);
        layer_info.extend_from_slice(&ch_a);
        layer_info.extend_from_slice(&ch_r);
        layer_info.extend_from_slice(&ch_g);
        layer_info.extend_from_slice(&ch_b);

        let mut psd = Vec::new();
        psd.extend_from_slice(b"8BPS");
        psd.extend_from_slice(&1u16.to_be_bytes());
        psd.extend_from_slice(&[0u8; 6]);
        psd.extend_from_slice(&4u16.to_be_bytes());
        psd.extend_from_slice(&h.to_be_bytes());
        psd.extend_from_slice(&w.to_be_bytes());
        psd.extend_from_slice(&8u16.to_be_bytes());
        psd.extend_from_slice(&3u16.to_be_bytes());
        psd.extend_from_slice(&0u32.to_be_bytes()); // color mode data
        psd.extend_from_slice(&0u32.to_be_bytes()); // resources
        let mut lm = Vec::new();
        lm.extend_from_slice(&(layer_info.len() as u32).to_be_bytes());
        lm.extend_from_slice(&layer_info);
        psd.extend_from_slice(&(lm.len() as u32).to_be_bytes());
        psd.extend_from_slice(&lm);
        psd.extend_from_slice(&0u16.to_be_bytes());
        psd
    };

    // 1. Both compression=2 (ZIP) and compression=3 (ZIP + horizontal prediction) preserve layers & exact pixels.
    for comp in [2u16, 3u16] {
        let psd = build_zip_psd(comp, &[], b"norm", false);
        let outcome = import_psd_bytes_with_report(&psd, "fallback").unwrap();
        assert!(outcome.report.warnings.is_empty(), "clean ZIP PSD should emit no warnings");
        let layer = &outcome.document.layers[&outcome.document.active];
        assert_eq!(layer.info.name, "ZipLayer");
        // Pixel (7, 5): r=(77+25)=102, g=(21+85)=106, b=90, a=255
        assert_eq!(read_doc_pixel(&outcome.document, 7, 5), [102, 106, 90, 255]);
        // Pixel (2, 1): r=27, g=23, b=90, a=128 -> premul
        let exp_r = ((27u32 * 128 + 127) / 255) as u8;
        let exp_g = ((23u32 * 128 + 127) / 255) as u8;
        let exp_b = ((90u32 * 128 + 127) / 255) as u8;
        assert_eq!(read_doc_pixel(&outcome.document, 2, 1), [exp_r, exp_g, exp_b, 128]);
    }

    // 2. Oversized ZIP decompression bomb is rejected cleanly.
    let bomb = build_zip_psd(2, &[], b"norm", true);
    assert!(matches!(import_psd_bytes(&bomb, "bomb"), Err(IoError::Format(_))));

    // 3. Semantic downgrades (TySh, SoLd, lfx2, vmsk) and unknown blend mode ("vLit") surface in ImportReport.
    let downgraded = build_zip_psd(
        2,
        &[(b"TySh", &[0; 4]), (b"SoLd", &[0; 4]), (b"lfx2", &[0; 4]), (b"vmsk", &[0; 4])],
        b"vLit",
        false,
    );
    let outcome = import_psd_bytes_with_report(&downgraded, "fallback").unwrap();
    assert_eq!(outcome.document.layers[&outcome.document.active].info.blend, BlendMode::Normal);
    assert!(outcome.report.warnings.contains(&ImportWarning::PsdSemanticDowngrade {
        text_layers: 1,
        smart_objects: 1,
        fill_layers: 0,
        adjustment_layers: 0,
        layer_styles: 1,
        vector_masks: 1,
    }));
    assert!(outcome.report.warnings.contains(&ImportWarning::PsdUnknownBlendModes {
        count: 1,
        keys: vec!["vLit".into()],
    }));
    let summary = outcome.report.user_summary_zh().unwrap();
    assert!(summary.contains("1 个文字图层已栅格化"));
    assert!(summary.contains("1 个智能对象已栅格化"));
    assert!(summary.contains("1 个不支持的混合模式已转为正常"));

    for tag in [b"SoLE", b"plLd", b"PlLd"] {
        let psd = build_zip_psd(2, &[(tag, &[0; 4])], b"norm", false);
        let outcome = import_psd_bytes_with_report(&psd, "smart").unwrap();
        assert!(outcome.report.warnings.iter().any(|warning| matches!(
            warning, ImportWarning::PsdSemanticDowngrade { smart_objects: 1, .. }
        )));
    }

    // 4. 16-bit PSD fails fast with IoError::Unsupported.
    let mut psd16 = build_zip_psd(2, &[], b"norm", false);
    psd16[22..24].copy_from_slice(&16u16.to_be_bytes());
    assert!(matches!(import_psd_bytes(&psd16, "16bit"), Err(IoError::Unsupported(_))));
}

#[test]
fn issue_27_psd_composite_fallback_respects_merged_alpha_and_unmattes_white() {
    let build_fallback_psd = |raw_layer_count: i16, rgb: [u8; 3], ch3: u8| -> Vec<u8> {
        let mut psd = Vec::new();
        psd.extend_from_slice(b"8BPS");
        psd.extend_from_slice(&1u16.to_be_bytes());
        psd.extend_from_slice(&[0u8; 6]);
        psd.extend_from_slice(&4u16.to_be_bytes()); // RGB + 1 extra channel
        psd.extend_from_slice(&4u32.to_be_bytes()); // height
        psd.extend_from_slice(&4u32.to_be_bytes()); // width
        psd.extend_from_slice(&8u16.to_be_bytes());
        psd.extend_from_slice(&3u16.to_be_bytes()); // RGB
        psd.extend_from_slice(&0u32.to_be_bytes()); // color mode data
        psd.extend_from_slice(&0u32.to_be_bytes()); // resources
        // Layer info with 1 malformed layer header so it falls back cleanly while preserving raw_layer_count sign.
        let mut layer_info = Vec::new();
        layer_info.extend_from_slice(&raw_layer_count.to_be_bytes());
        layer_info.extend_from_slice(&[0u8; 4]); // truncated header -> triggers fallback
        let mut lm = Vec::new();
        lm.extend_from_slice(&(layer_info.len() as u32).to_be_bytes());
        lm.extend_from_slice(&layer_info);
        psd.extend_from_slice(&(lm.len() as u32).to_be_bytes());
        psd.extend_from_slice(&lm);
        // Raw Image Data section: 4 planes of 4x4
        psd.extend_from_slice(&0u16.to_be_bytes());
        psd.extend_from_slice(&[rgb[0]; 16]);
        psd.extend_from_slice(&[rgb[1]; 16]);
        psd.extend_from_slice(&[rgb[2]; 16]);
        psd.extend_from_slice(&[ch3; 16]);
        psd
    };

    // Case A: raw_layer_count < 0 => channel 3 is merged transparency & RGB is white-matted.
    // Straight red (255,0,0) at alpha=128 matted on white => (255, 127, 127), alpha=128.
    // Un-matted premultiplied result must be (128, 0, 0, 128) with zero white halo!
    let transparent_psd = build_fallback_psd(-1, [255, 127, 127], 128);
    let outcome = import_psd_bytes_with_report(&transparent_psd, "trans").unwrap();
    assert!(outcome
        .report
        .warnings
        .iter()
        .any(|w| matches!(w, ImportWarning::PsdFlattenedFallback { .. })));
    assert_eq!(read_doc_pixel(&outcome.document, 1, 1), [128, 0, 0, 128]);

    // Valid composite-only files with an empty layer-info and global mask section.
    // A tag-like string in an unrelated block must leave the fourth plane opaque.
    for tagged in [false, true] {
        let mut section = vec![0; 8];
        section.extend_from_slice(b"8BIMtest");
        section.extend_from_slice(&9u32.to_be_bytes());
        section.extend_from_slice(b"!8BIMMtrn");
        section.extend_from_slice(&[0; 3]);
        if tagged {
            section.extend_from_slice(b"8BIMMtrn");
            section.extend_from_slice(&0u32.to_be_bytes());
        }
        let mut psd = transparent_psd[..34].to_vec();
        psd.extend_from_slice(&(section.len() as u32).to_be_bytes());
        psd.extend_from_slice(&section);
        psd.extend_from_slice(&transparent_psd[transparent_psd.len() - 66..]);
        let doc = import_psd_bytes(&psd, "global tags").unwrap();
        let expected = if tagged { [128, 0, 0, 128] } else { [255, 127, 127, 255] };
        assert_eq!(read_doc_pixel(&doc, 1, 1), expected);
    }

    // Case B: raw_layer_count > 0 => channel 3 is a spot/saved-selection channel (value 0), NOT transparency.
    // Document must stay opaque (200, 100, 50, 255).
    let spot_psd = build_fallback_psd(1, [200, 100, 50], 0);
    let spot_doc = import_psd_bytes(&spot_psd, "spot").unwrap();
    assert_eq!(read_doc_pixel(&spot_doc, 1, 1), [200, 100, 50, 255]);
}

#[test]
fn issue_28_psd_lsct_pass_through_and_macos_compat_manifest() {
    let make_lsct_with_blend = |div: u32, key: &[u8; 4]| -> Vec<u8> {
        let mut blk = Vec::new();
        blk.extend_from_slice(b"8BIMlsct");
        blk.extend_from_slice(&12u32.to_be_bytes());
        blk.extend_from_slice(&div.to_be_bytes());
        blk.extend_from_slice(b"8BIM");
        blk.extend_from_slice(key);
        blk
    };

    // Build PSD with outer group blend_key="norm" and lsct blend="pass", containing a Multiply child.
    let mut layer_info = Vec::new();
    layer_info.extend_from_slice(&3i16.to_be_bytes());

    // Record 0: </Layer group>
    {
        layer_info.extend_from_slice(&[0u8; 16]);
        layer_info.extend_from_slice(&0u16.to_be_bytes());
        layer_info.extend_from_slice(b"8BIMnorm");
        layer_info.extend_from_slice(&[255, 0, 0, 0]);
        let mut extra = Vec::new();
        extra.extend_from_slice(&0u32.to_be_bytes());
        extra.extend_from_slice(&0u32.to_be_bytes());
        push_pascal_4pad(&mut extra, "</Layer group>");
        extra.extend_from_slice(b"8BIMlsct");
        extra.extend_from_slice(&4u32.to_be_bytes());
        extra.extend_from_slice(&3u32.to_be_bytes());
        layer_info.extend_from_slice(&(extra.len() as u32).to_be_bytes());
        layer_info.extend_from_slice(&extra);
    }
    // Record 1: Paint child with Multiply
    {
        layer_info.extend_from_slice(&[0u8; 16]);
        layer_info.extend_from_slice(&0u16.to_be_bytes());
        layer_info.extend_from_slice(b"8BIMmul ");
        layer_info.extend_from_slice(&[255, 0, 0, 0]);
        let mut extra = Vec::new();
        extra.extend_from_slice(&0u32.to_be_bytes());
        extra.extend_from_slice(&0u32.to_be_bytes());
        push_pascal_4pad(&mut extra, "Child");
        layer_info.extend_from_slice(&(extra.len() as u32).to_be_bytes());
        layer_info.extend_from_slice(&extra);
    }
    // Record 2: Group header with outer "norm" but lsct "pass"
    {
        layer_info.extend_from_slice(&[0u8; 16]);
        layer_info.extend_from_slice(&0u16.to_be_bytes());
        layer_info.extend_from_slice(b"8BIMnorm");
        layer_info.extend_from_slice(&[255, 0, 0, 0]);
        let mut extra = Vec::new();
        extra.extend_from_slice(&0u32.to_be_bytes());
        extra.extend_from_slice(&0u32.to_be_bytes());
        push_pascal_4pad(&mut extra, "PassGroup");
        extra.extend_from_slice(&make_lsct_with_blend(1, b"pass"));
        layer_info.extend_from_slice(&(extra.len() as u32).to_be_bytes());
        layer_info.extend_from_slice(&extra);
    }

    let mut psd = Vec::new();
    psd.extend_from_slice(b"8BPS");
    psd.extend_from_slice(&1u16.to_be_bytes());
    psd.extend_from_slice(&[0u8; 6]);
    psd.extend_from_slice(&3u16.to_be_bytes());
    psd.extend_from_slice(&16u32.to_be_bytes());
    psd.extend_from_slice(&16u32.to_be_bytes());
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

    let outcome = import_psd_bytes_with_report(&psd, "test").unwrap();
    assert!(outcome.report.warnings.is_empty(), "\"pass\" must not be flagged as unknown blend");
    let group_id = outcome.document.roots[0];
    let group = &outcome.document.layers[&group_id];
    assert_eq!(group.info.kind, LayerKind::Group);
    assert!(group.info.pass_through);
    assert_eq!(group.info.blend, BlendMode::Normal);

    // Round-trip through .inkstone preserves pass_through.
    let dir = TempDir::new().unwrap();
    let p_pass = dir.path().join("pass.inkstone");
    write_inkstone(&outcome.document, &p_pass).unwrap();
    let reloaded = read_inkstone(&p_pass).unwrap();
    assert!(reloaded.layers[&group_id].info.pass_through);

    // Non-pass-through document omits "passThrough" from JSON manifest for macOS byte-compat.
    let plain = PaintingDocument::blank(64, 64, true, CanvasColorSpace::SRgb, 300).unwrap();
    let p_plain = dir.path().join("plain.inkstone");
    write_inkstone(&plain, &p_plain).unwrap();
    let raw_bytes = fs::read(&p_plain).unwrap();
    let manifest_len = read_u32_le(&raw_bytes, MAGIC_V2.len()) as usize;
    let manifest_str =
        std::str::from_utf8(&raw_bytes[MAGIC_V2.len() + 4..MAGIC_V2.len() + 4 + manifest_len])
            .unwrap();
    assert!(!manifest_str.contains("passThrough"));
}

#[test]
fn issue_33_and_34_streaming_jpeg_error_safety_and_all_format_dpi_roundtrip() {
    let dir = TempDir::new().unwrap();

    // 1. Multi-band (300x300) JPEG error propagation leaves no orphan temp files.
    let fail_path = dir.path().join("fail.jpg");
    let res = export_banded(
        &fail_path,
        300,
        300,
        300,
        CanvasColorSpace::SRgb,
        ExportImageFormat::Jpeg,
        0.9,
        |y, _, _| {
            if y > 0 {
                return Err(IoError::Format("simulated band error".into()));
            }
            Ok(())
        },
    );
    assert!(res.is_err());
    assert!(!fail_path.exists());
    assert_eq!(fs::read_dir(dir.path()).unwrap().count(), 0);

    // 2. Multi-DPI round-trip across ALL 5 raster formats (PNG, JPEG, TIFF, BMP, WebP).
    for dpi in [72u32, 96, 150, 600, 1200] {
        for (ext, fmt) in [
            ("png", ExportImageFormat::Png),
            ("jpg", ExportImageFormat::Jpeg),
            ("tif", ExportImageFormat::Tiff),
            ("bmp", ExportImageFormat::Bmp),
            ("webp", ExportImageFormat::Webp),
        ] {
            let path = dir.path().join(format!("dpi_{dpi}.{ext}"));
            export_banded(&path, 16, 16, dpi, CanvasColorSpace::SRgb, fmt, 0.92, |_, _, dst| {
                for px in dst.chunks_exact_mut(4) {
                    px.copy_from_slice(&[64, 128, 192, 255]);
                }
                Ok(())
            })
            .unwrap();

            let outcome = import_image_with_report(&path).unwrap();
            assert_eq!(
                outcome.document.dpi, dpi,
                "DPI round-trip mismatch for {ext} at {dpi} dpi"
            );
            assert!(
                outcome.report.dpi_explicit,
                "{ext} at {dpi} dpi must report explicit DPI"
            );
        }
    }
}
