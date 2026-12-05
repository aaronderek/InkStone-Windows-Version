use windows::Win32::Graphics::Direct3D12::*;
use windows::Win32::Graphics::Dxgi::Common::*;

use crate::dxil;
use crate::GpuError;

pub struct Pipelines {
    pub compute_root_sig: ID3D12RootSignature,
    pub graphics_root_sig: ID3D12RootSignature,

    pub fill_tex: ID3D12PipelineState,
    pub fill_rg32f: ID3D12PipelineState,
    pub fill_r: ID3D12PipelineState,
    pub paint: ID3D12PipelineState,
    pub paint_pingpong: ID3D12PipelineState,
    pub paint_willow: ID3D12PipelineState,

    pub reduce_smudge_color: ID3D12PipelineState,
    pub filter_smudge_color: ID3D12PipelineState,
    pub smudge: ID3D12PipelineState,
    pub smudge_pingpong: ID3D12PipelineState,
    pub load_smudge_tile: ID3D12PipelineState,
    pub resolve_smudge_tile: ID3D12PipelineState,

    pub composite: ID3D12PipelineState,
    pub composite_pingpong: ID3D12PipelineState,
    pub bake_merge_backdrop: ID3D12PipelineState,
    pub bake_merge_backdrop_pingpong: ID3D12PipelineState,
    pub apply_layer_mask: ID3D12PipelineState,
    pub invert_layer_mask: ID3D12PipelineState,
    pub paste_layer_mask: ID3D12PipelineState,
    pub pass_through_mix: ID3D12PipelineState,

    pub thumbnail_ground: ID3D12PipelineState,
    pub thumbnail_tile: ID3D12PipelineState,
    pub thumbnail_tile_pingpong: ID3D12PipelineState,
    pub thumbnail_resolve: ID3D12PipelineState,

    pub bounds_k: ID3D12PipelineState,
    pub lift: ID3D12PipelineState,
    pub warp: ID3D12PipelineState,
    pub liquify: ID3D12PipelineState,
    pub compare_liquify_tile: ID3D12PipelineState,
    pub edit_selection: ID3D12PipelineState,
    pub apply_gradient: ID3D12PipelineState,

    pub display_tile_bgra8: ID3D12PipelineState,
    pub display_tile_rgba8: ID3D12PipelineState,
    pub selection_edge_bgra8: ID3D12PipelineState,
    pub selection_edge_rgba8: ID3D12PipelineState,
}


impl Pipelines {
    pub fn new(device: &ID3D12Device) -> Result<Self, GpuError> {
        let compute_root_sig = create_compute_root_signature(device)?;
        let graphics_root_sig = create_graphics_root_signature(device)?;

        Ok(Self {
            fill_tex: create_compute_pso(device, &compute_root_sig, dxil::FILL_TEX, "fillTex")?,
            fill_rg32f: create_compute_pso(device, &compute_root_sig, dxil::FILL_RG32F, "fillRg32f")?,
            fill_r: create_compute_pso(device, &compute_root_sig, dxil::FILL_R, "fillR")?,
            paint: create_compute_pso(device, &compute_root_sig, dxil::PAINT, "paint")?,
            paint_pingpong: create_compute_pso(device, &compute_root_sig, dxil::PAINT_PINGPONG, "paint_pingpong")?,
            paint_willow: create_compute_pso(device, &compute_root_sig, dxil::PAINT_WILLOW, "paintWillow")?,

            reduce_smudge_color: create_compute_pso(device, &compute_root_sig, dxil::REDUCE_SMUDGE_COLOR, "reduceSmudgeColor")?,
            filter_smudge_color: create_compute_pso(device, &compute_root_sig, dxil::FILTER_SMUDGE_COLOR, "filterSmudgeColor")?,
            smudge: create_compute_pso(device, &compute_root_sig, dxil::SMUDGE, "smudge")?,
            smudge_pingpong: create_compute_pso(device, &compute_root_sig, dxil::SMUDGE_PINGPONG, "smudge_pingpong")?,
            load_smudge_tile: create_compute_pso(device, &compute_root_sig, dxil::LOAD_SMUDGE_TILE, "loadSmudgeTile")?,
            resolve_smudge_tile: create_compute_pso(device, &compute_root_sig, dxil::RESOLVE_SMUDGE_TILE, "resolveSmudgeTile")?,

            composite: create_compute_pso(device, &compute_root_sig, dxil::COMPOSITE, "composite")?,
            composite_pingpong: create_compute_pso(device, &compute_root_sig, dxil::COMPOSITE_PINGPONG, "composite_pingpong")?,
            bake_merge_backdrop: create_compute_pso(device, &compute_root_sig, dxil::BAKE_MERGE_BACKDROP, "bakeMergeBackdrop")?,
            bake_merge_backdrop_pingpong: create_compute_pso(
                device,
                &compute_root_sig,
                dxil::BAKE_MERGE_BACKDROP_PINGPONG,
                "bakeMergeBackdrop_pingpong",
            )?,
            apply_layer_mask: create_compute_pso(device, &compute_root_sig, dxil::APPLY_LAYER_MASK, "applyLayerMask")?,
            invert_layer_mask: create_compute_pso(device, &compute_root_sig, dxil::INVERT_LAYER_MASK, "invertLayerMask")?,
            paste_layer_mask: create_compute_pso(device, &compute_root_sig, dxil::PASTE_LAYER_MASK, "pasteLayerMask")?,
            pass_through_mix: create_compute_pso(device, &compute_root_sig, dxil::PASS_THROUGH_MIX, "passThroughMix")?,

            thumbnail_ground: create_compute_pso(device, &compute_root_sig, dxil::THUMBNAIL_GROUND, "thumbnailGround")?,
            thumbnail_tile: create_compute_pso(device, &compute_root_sig, dxil::THUMBNAIL_TILE, "thumbnailTile")?,
            thumbnail_tile_pingpong: create_compute_pso(
                device,
                &compute_root_sig,
                dxil::THUMBNAIL_TILE_PINGPONG,
                "thumbnailTile_pingpong",
            )?,
            thumbnail_resolve: create_compute_pso(device, &compute_root_sig, dxil::THUMBNAIL_RESOLVE, "thumbnailResolve")?,

            bounds_k: create_compute_pso(device, &compute_root_sig, dxil::BOUNDS_K, "boundsK")?,
            lift: create_compute_pso(device, &compute_root_sig, dxil::LIFT, "lift")?,
            warp: create_compute_pso(device, &compute_root_sig, dxil::WARP, "warp")?,
            liquify: create_compute_pso(device, &compute_root_sig, dxil::LIQUIFY, "liquify")?,
            compare_liquify_tile: create_compute_pso(device, &compute_root_sig, dxil::COMPARE_LIQUIFY_TILE, "compareLiquifyTile")?,
            edit_selection: create_compute_pso(device, &compute_root_sig, dxil::EDIT_SELECTION, "editSelection")?,
            apply_gradient: create_compute_pso(device, &compute_root_sig, dxil::APPLY_GRADIENT, "applyGradient")?,

            display_tile_bgra8: create_graphics_pso(
                device,
                &graphics_root_sig,
                dxil::CANVAS_QUAD,
                dxil::DISPLAY_TILE,
                DXGI_FORMAT_B8G8R8A8_UNORM,
                "displayTile_bgra8",
            )?,
            display_tile_rgba8: create_graphics_pso(
                device,
                &graphics_root_sig,
                dxil::CANVAS_QUAD,
                dxil::DISPLAY_TILE,
                DXGI_FORMAT_R8G8B8A8_UNORM,
                "displayTile_rgba8",
            )?,
            selection_edge_bgra8: create_graphics_pso(
                device,
                &graphics_root_sig,
                dxil::CANVAS_QUAD,
                dxil::SELECTION_EDGE,
                DXGI_FORMAT_B8G8R8A8_UNORM,
                "selectionEdge_bgra8",
            )?,
            selection_edge_rgba8: create_graphics_pso(
                device,
                &graphics_root_sig,
                dxil::CANVAS_QUAD,
                dxil::SELECTION_EDGE,
                DXGI_FORMAT_R8G8B8A8_UNORM,
                "selectionEdge_rgba8",
            )?,
            compute_root_sig,
            graphics_root_sig,
        })
    }
}

fn serialize_and_create_root_sig(
    device: &ID3D12Device,
    desc: &D3D12_ROOT_SIGNATURE_DESC,
    name: &str,
) -> Result<ID3D12RootSignature, GpuError> {
    let mut blob = None;
    let mut error_blob = None;
    let hr = unsafe {
        D3D12SerializeRootSignature(
            desc,
            D3D_ROOT_SIGNATURE_VERSION_1,
            &mut blob,
            Some(&mut error_blob),
        )
    };
    if let Err(err) = hr {
        let msg = error_blob
            .map(|b| unsafe {
                std::slice::from_raw_parts(b.GetBufferPointer().cast::<u8>(), b.GetBufferSize())
            })
            .map(|s| String::from_utf8_lossy(s).into_owned())
            .unwrap_or_default();
        return Err(GpuError::D3D12(
            format!("D3D12SerializeRootSignature ({name}) failed: {msg}"),
            err.code().0,
        ));
    }
    let blob = blob.expect("Root signature blob missing");
    let bytes = unsafe {
        std::slice::from_raw_parts(blob.GetBufferPointer().cast::<u8>(), blob.GetBufferSize())
    };
    unsafe { device.CreateRootSignature(0, bytes) }
        .map_err(|e| GpuError::from_hresult(&format!("CreateRootSignature ({name})"), e))
}

fn create_compute_root_signature(device: &ID3D12Device) -> Result<ID3D12RootSignature, GpuError> {
    // 0: b0 CBV, 1: t0..t6 SRV table, 2: u0..u3 UAV table, 3: u4 root UAV, 4: t7 root SRV
    let srv_range = D3D12_DESCRIPTOR_RANGE {
        RangeType: D3D12_DESCRIPTOR_RANGE_TYPE_SRV,
        NumDescriptors: 7,
        BaseShaderRegister: 0,
        RegisterSpace: 0,
        OffsetInDescriptorsFromTableStart: 0,
    };
    let uav_range = D3D12_DESCRIPTOR_RANGE {
        RangeType: D3D12_DESCRIPTOR_RANGE_TYPE_UAV,
        NumDescriptors: 4,
        BaseShaderRegister: 0,
        RegisterSpace: 0,
        OffsetInDescriptorsFromTableStart: 0,
    };

    let params = [
        D3D12_ROOT_PARAMETER {
            ParameterType: D3D12_ROOT_PARAMETER_TYPE_CBV,
            Anonymous: D3D12_ROOT_PARAMETER_0 {
                Descriptor: D3D12_ROOT_DESCRIPTOR {
                    ShaderRegister: 0,
                    RegisterSpace: 0,
                },
            },
            ShaderVisibility: D3D12_SHADER_VISIBILITY_ALL,
        },
        D3D12_ROOT_PARAMETER {
            ParameterType: D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE,
            Anonymous: D3D12_ROOT_PARAMETER_0 {
                DescriptorTable: D3D12_ROOT_DESCRIPTOR_TABLE {
                    NumDescriptorRanges: 1,
                    pDescriptorRanges: &srv_range,
                },
            },
            ShaderVisibility: D3D12_SHADER_VISIBILITY_ALL,
        },
        D3D12_ROOT_PARAMETER {
            ParameterType: D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE,
            Anonymous: D3D12_ROOT_PARAMETER_0 {
                DescriptorTable: D3D12_ROOT_DESCRIPTOR_TABLE {
                    NumDescriptorRanges: 1,
                    pDescriptorRanges: &uav_range,
                },
            },
            ShaderVisibility: D3D12_SHADER_VISIBILITY_ALL,
        },
        D3D12_ROOT_PARAMETER {
            ParameterType: D3D12_ROOT_PARAMETER_TYPE_UAV,
            Anonymous: D3D12_ROOT_PARAMETER_0 {
                Descriptor: D3D12_ROOT_DESCRIPTOR {
                    ShaderRegister: 4,
                    RegisterSpace: 0,
                },
            },
            ShaderVisibility: D3D12_SHADER_VISIBILITY_ALL,
        },
        D3D12_ROOT_PARAMETER {
            ParameterType: D3D12_ROOT_PARAMETER_TYPE_SRV,
            Anonymous: D3D12_ROOT_PARAMETER_0 {
                Descriptor: D3D12_ROOT_DESCRIPTOR {
                    ShaderRegister: 7,
                    RegisterSpace: 0,
                },
            },
            ShaderVisibility: D3D12_SHADER_VISIBILITY_ALL,
        },
    ];

    let samplers = [
        D3D12_STATIC_SAMPLER_DESC {
            Filter: D3D12_FILTER_MIN_MAG_MIP_LINEAR,
            AddressU: D3D12_TEXTURE_ADDRESS_MODE_CLAMP,
            AddressV: D3D12_TEXTURE_ADDRESS_MODE_CLAMP,
            AddressW: D3D12_TEXTURE_ADDRESS_MODE_CLAMP,
            MipLODBias: 0.0,
            MaxAnisotropy: 1,
            ComparisonFunc: D3D12_COMPARISON_FUNC_NEVER,
            BorderColor: D3D12_STATIC_BORDER_COLOR_TRANSPARENT_BLACK,
            MinLOD: 0.0,
            MaxLOD: D3D12_FLOAT32_MAX,
            ShaderRegister: 0,
            RegisterSpace: 0,
            ShaderVisibility: D3D12_SHADER_VISIBILITY_ALL,
        },
        D3D12_STATIC_SAMPLER_DESC {
            Filter: D3D12_FILTER_MIN_MAG_MIP_LINEAR,
            AddressU: D3D12_TEXTURE_ADDRESS_MODE_BORDER,
            AddressV: D3D12_TEXTURE_ADDRESS_MODE_BORDER,
            AddressW: D3D12_TEXTURE_ADDRESS_MODE_BORDER,
            MipLODBias: 0.0,
            MaxAnisotropy: 1,
            ComparisonFunc: D3D12_COMPARISON_FUNC_NEVER,
            BorderColor: D3D12_STATIC_BORDER_COLOR_TRANSPARENT_BLACK,
            MinLOD: 0.0,
            MaxLOD: D3D12_FLOAT32_MAX,
            ShaderRegister: 1,
            RegisterSpace: 0,
            ShaderVisibility: D3D12_SHADER_VISIBILITY_ALL,
        },
    ];

    let desc = D3D12_ROOT_SIGNATURE_DESC {
        NumParameters: params.len() as u32,
        pParameters: params.as_ptr(),
        NumStaticSamplers: samplers.len() as u32,
        pStaticSamplers: samplers.as_ptr(),
        Flags: D3D12_ROOT_SIGNATURE_FLAG_NONE,
    };

    serialize_and_create_root_sig(device, &desc, "compute")
}

fn create_graphics_root_signature(device: &ID3D12Device) -> Result<ID3D12RootSignature, GpuError> {
    // 0: b0 Vertex CBV, 1: b1 Pixel CBV, 2: t0 Pixel SRV table
    let srv_range = D3D12_DESCRIPTOR_RANGE {
        RangeType: D3D12_DESCRIPTOR_RANGE_TYPE_SRV,
        NumDescriptors: 1,
        BaseShaderRegister: 0,
        RegisterSpace: 0,
        OffsetInDescriptorsFromTableStart: 0,
    };

    let params = [
        D3D12_ROOT_PARAMETER {
            ParameterType: D3D12_ROOT_PARAMETER_TYPE_CBV,
            Anonymous: D3D12_ROOT_PARAMETER_0 {
                Descriptor: D3D12_ROOT_DESCRIPTOR {
                    ShaderRegister: 0,
                    RegisterSpace: 0,
                },
            },
            ShaderVisibility: D3D12_SHADER_VISIBILITY_VERTEX,
        },
        D3D12_ROOT_PARAMETER {
            ParameterType: D3D12_ROOT_PARAMETER_TYPE_CBV,
            Anonymous: D3D12_ROOT_PARAMETER_0 {
                Descriptor: D3D12_ROOT_DESCRIPTOR {
                    ShaderRegister: 1,
                    RegisterSpace: 0,
                },
            },
            ShaderVisibility: D3D12_SHADER_VISIBILITY_PIXEL,
        },
        D3D12_ROOT_PARAMETER {
            ParameterType: D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE,
            Anonymous: D3D12_ROOT_PARAMETER_0 {
                DescriptorTable: D3D12_ROOT_DESCRIPTOR_TABLE {
                    NumDescriptorRanges: 1,
                    pDescriptorRanges: &srv_range,
                },
            },
            ShaderVisibility: D3D12_SHADER_VISIBILITY_PIXEL,
        },
    ];

    let sampler = D3D12_STATIC_SAMPLER_DESC {
        Filter: D3D12_FILTER_MIN_MAG_MIP_LINEAR,
        AddressU: D3D12_TEXTURE_ADDRESS_MODE_CLAMP,
        AddressV: D3D12_TEXTURE_ADDRESS_MODE_CLAMP,
        AddressW: D3D12_TEXTURE_ADDRESS_MODE_CLAMP,
        MipLODBias: 0.0,
        MaxAnisotropy: 1,
        ComparisonFunc: D3D12_COMPARISON_FUNC_NEVER,
        BorderColor: D3D12_STATIC_BORDER_COLOR_TRANSPARENT_BLACK,
        MinLOD: 0.0,
        MaxLOD: D3D12_FLOAT32_MAX,
        ShaderRegister: 0,
        RegisterSpace: 0,
        ShaderVisibility: D3D12_SHADER_VISIBILITY_PIXEL,
    };

    let desc = D3D12_ROOT_SIGNATURE_DESC {
        NumParameters: params.len() as u32,
        pParameters: params.as_ptr(),
        NumStaticSamplers: 1,
        pStaticSamplers: &sampler,
        Flags: D3D12_ROOT_SIGNATURE_FLAG_NONE,
    };

    serialize_and_create_root_sig(device, &desc, "graphics")
}

fn create_compute_pso(
    device: &ID3D12Device,
    root_sig: &ID3D12RootSignature,
    bytecode: &[u8],
    name: &str,
) -> Result<ID3D12PipelineState, GpuError> {
    let desc = D3D12_COMPUTE_PIPELINE_STATE_DESC {
        pRootSignature: std::mem::ManuallyDrop::new(Some(root_sig.clone())),
        CS: D3D12_SHADER_BYTECODE {
            pShaderBytecode: bytecode.as_ptr().cast(),
            BytecodeLength: bytecode.len(),
        },
        NodeMask: 0,
        CachedPSO: D3D12_CACHED_PIPELINE_STATE::default(),
        Flags: D3D12_PIPELINE_STATE_FLAG_NONE,
    };
    let pso = unsafe { device.CreateComputePipelineState(&desc) }
        .map_err(|e| GpuError::from_hresult(&format!("CreateComputePipelineState ({name})"), e));
    let mut rs = std::mem::ManuallyDrop::into_inner(desc.pRootSignature);
    let _ = rs.take();
    pso
}

fn create_graphics_pso(
    device: &ID3D12Device,
    root_sig: &ID3D12RootSignature,
    vs: &[u8],
    ps: &[u8],
    rtv_format: DXGI_FORMAT,
    name: &str,
) -> Result<ID3D12PipelineState, GpuError> {
    let mut blend_desc = D3D12_BLEND_DESC::default();
    blend_desc.RenderTarget[0].RenderTargetWriteMask = D3D12_COLOR_WRITE_ENABLE_ALL.0 as u8;

    let rasterizer = D3D12_RASTERIZER_DESC {
        FillMode: D3D12_FILL_MODE_SOLID,
        CullMode: D3D12_CULL_MODE_NONE,
        FrontCounterClockwise: false.into(),
        DepthBias: D3D12_DEFAULT_DEPTH_BIAS,
        DepthBiasClamp: D3D12_DEFAULT_DEPTH_BIAS_CLAMP,
        SlopeScaledDepthBias: D3D12_DEFAULT_SLOPE_SCALED_DEPTH_BIAS,
        DepthClipEnable: false.into(),
        MultisampleEnable: false.into(),
        AntialiasedLineEnable: false.into(),
        ForcedSampleCount: 0,
        ConservativeRaster: D3D12_CONSERVATIVE_RASTERIZATION_MODE_OFF,
    };

    let mut desc = D3D12_GRAPHICS_PIPELINE_STATE_DESC {
        pRootSignature: std::mem::ManuallyDrop::new(Some(root_sig.clone())),
        VS: D3D12_SHADER_BYTECODE {
            pShaderBytecode: vs.as_ptr().cast(),
            BytecodeLength: vs.len(),
        },
        PS: D3D12_SHADER_BYTECODE {
            pShaderBytecode: ps.as_ptr().cast(),
            BytecodeLength: ps.len(),
        },
        BlendState: blend_desc,
        SampleMask: u32::MAX,
        RasterizerState: rasterizer,
        DepthStencilState: D3D12_DEPTH_STENCIL_DESC::default(),
        InputLayout: D3D12_INPUT_LAYOUT_DESC::default(),
        PrimitiveTopologyType: D3D12_PRIMITIVE_TOPOLOGY_TYPE_TRIANGLE,
        NumRenderTargets: 1,
        SampleDesc: DXGI_SAMPLE_DESC {
            Count: 1,
            Quality: 0,
        },
        ..Default::default()
    };
    desc.RTVFormats[0] = rtv_format;

    let pso = unsafe { device.CreateGraphicsPipelineState(&desc) }
        .map_err(|e| GpuError::from_hresult(&format!("CreateGraphicsPipelineState ({name})"), e));
    let mut rs = std::mem::ManuallyDrop::into_inner(desc.pRootSignature);
    let _ = rs.take();
    pso
}
