use std::collections::{HashMap, VecDeque};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Weak};
use parking_lot::Mutex;

use windows::Win32::Graphics::Direct3D12::*;
use windows::Win32::Graphics::Dxgi::Common::*;

use crate::descriptors::{CpuDescriptorArena, CpuSlot};
use crate::GpuError;

pub const TILE_SIDE: u32 = 256;
pub const TILE_BYTES: usize = (TILE_SIDE as usize) * (TILE_SIDE as usize) * 4;

static NEXT_TEXTURE_ID: AtomicU64 = AtomicU64::new(1);

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum TextureFormat {
    Rgba8Unorm,
    Bgra8Unorm,
    R8Unorm,
    R16Float,
    R32Float,
    Rgba16Float,
    Rg32Float,
    Rgba32Float,
}

impl TextureFormat {
    pub const fn dxgi_format(self) -> DXGI_FORMAT {
        match self {
            Self::Rgba8Unorm => DXGI_FORMAT_R8G8B8A8_UNORM,
            Self::Bgra8Unorm => DXGI_FORMAT_B8G8R8A8_UNORM,
            Self::R8Unorm => DXGI_FORMAT_R8_UNORM,
            Self::R16Float => DXGI_FORMAT_R16_FLOAT,
            Self::R32Float => DXGI_FORMAT_R32_FLOAT,
            Self::Rgba16Float => DXGI_FORMAT_R16G16B16A16_FLOAT,
            Self::Rg32Float => DXGI_FORMAT_R32G32_FLOAT,
            Self::Rgba32Float => DXGI_FORMAT_R32G32B32A32_FLOAT,
        }
    }

    pub const fn bytes_per_pixel(self) -> u32 {
        match self {
            Self::R8Unorm => 1,
            Self::R16Float => 2,
            Self::Rgba8Unorm | Self::Bgra8Unorm | Self::R32Float => 4,
            Self::Rgba16Float | Self::Rg32Float => 8,
            Self::Rgba32Float => 16,
        }
    }
}

#[derive(Debug, Clone, Copy)]
pub struct ResourceState {
    pub state: D3D12_RESOURCE_STATES,
    pub uav_dirty: bool,
}

pub(crate) struct PooledTile {
    resource: ID3D12Resource,
    srv: CpuSlot,
    uav: CpuSlot,
    state: ResourceState,
    allocated_bytes: u64,
}

/// Manages tile recycling, descriptor arenas, and deferred resource retirement.
pub struct ResourceLifecycle {
    pub cbv_srv_uav_cpu: CpuDescriptorArena,
    pub rtv_cpu: CpuDescriptorArena,
    pub in_flight_textures: VecDeque<(u64, Vec<Arc<GpuTexture>>)>,
    pub in_flight_buffers: VecDeque<(u64, Vec<ID3D12Resource>)>,
    tile_pools: HashMap<TextureFormat, Vec<PooledTile>>,
    max_pooled_tiles_per_format: usize,
    pub total_allocated_bytes: AtomicU64,
}


impl ResourceLifecycle {
    pub fn new(device: &ID3D12Device) -> Result<Self, GpuError> {
        Ok(Self {
            cbv_srv_uav_cpu: CpuDescriptorArena::new(
                device.clone(),
                D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV,
                16_384,
            )?,
            rtv_cpu: CpuDescriptorArena::new(
                device.clone(),
                D3D12_DESCRIPTOR_HEAP_TYPE_RTV,
                256,
            )?,
            in_flight_textures: VecDeque::new(),
            in_flight_buffers: VecDeque::new(),
            tile_pools: HashMap::new(),
            max_pooled_tiles_per_format: 512,
            total_allocated_bytes: AtomicU64::new(0),
        })
    }

    pub fn drain_completed(&mut self, completed_fence: u64) -> Vec<Vec<Arc<GpuTexture>>> {
        let mut drained = Vec::new();
        while let Some(&(fence, _)) = self.in_flight_textures.front() {
            if fence <= completed_fence {
                if let Some((_, textures)) = self.in_flight_textures.pop_front() {
                    drained.push(textures);
                }
            } else {
                break;
            }
        }
        while let Some(&(fence, _)) = self.in_flight_buffers.front() {
            if fence <= completed_fence {
                self.in_flight_buffers.pop_front();
            } else {
                break;
            }
        }
        drained
    }

    /// Reclaims completed GPU resources and drops retired `Arc<GpuTexture>` handles
    /// strictly *after* releasing the lifecycle mutex so `GpuTexture::drop` cannot re-enter it.
    pub fn reclaim_completed_unlocked(lifecycle: &Mutex<Self>, completed_fence: u64) {
        let drained = {
            let mut lc = lifecycle.lock();
            lc.drain_completed(completed_fence)
        };
        drop(drained);
    }

    pub fn trim_pools(&mut self) {
        for (_, pool) in self.tile_pools.iter_mut() {
            for tile in pool.drain(..) {
                self.cbv_srv_uav_cpu.free(tile.srv);
                self.cbv_srv_uav_cpu.free(tile.uav);
                self.total_allocated_bytes.fetch_sub(tile.allocated_bytes, Ordering::Relaxed);
            }
        }
    }

    pub(crate) fn pop_pooled_tile(&mut self, format: TextureFormat) -> Option<PooledTile> {
        self.tile_pools.get_mut(&format).and_then(|v| v.pop())
    }

    fn return_resource(
        &mut self,
        format: TextureFormat,
        pool_eligible: bool,
        resource: Option<ID3D12Resource>,
        srv: Option<CpuSlot>,
        uav: Option<CpuSlot>,
        rtv: Option<CpuSlot>,
        state: ResourceState,
        allocated_bytes: u64,
    ) {
        if pool_eligible {
            if let (Some(res), Some(s), Some(u)) = (resource, srv, uav) {
                let pool = self.tile_pools.entry(format).or_default();
                if pool.len() < self.max_pooled_tiles_per_format {
                    pool.push(PooledTile {
                        resource: res,
                        srv: s,
                        uav: u,
                        state,
                        allocated_bytes,
                    });
                    return;
                }
                self.cbv_srv_uav_cpu.free(s);
                self.cbv_srv_uav_cpu.free(u);
                if let Some(r) = rtv {
                    self.rtv_cpu.free(r);
                }
                self.total_allocated_bytes.fetch_sub(allocated_bytes, Ordering::Relaxed);
                return;
            }
        }
        if let Some(s) = srv {
            self.cbv_srv_uav_cpu.free(s);
        }
        if let Some(u) = uav {
            self.cbv_srv_uav_cpu.free(u);
        }
        if let Some(r) = rtv {
            self.rtv_cpu.free(r);
        }
        self.total_allocated_bytes.fetch_sub(allocated_bytes, Ordering::Relaxed);
    }
}

pub struct GpuTexture {
    id: u64,
    resource: Option<ID3D12Resource>,
    pub width: u32,
    pub height: u32,
    pub format: TextureFormat,
    pub is_render_target: bool,
    pool_eligible: bool,
    pub allocated_bytes: u64,
    srv: Option<CpuSlot>,
    uav: Option<CpuSlot>,
    rtv: Option<CpuSlot>,
    state: Mutex<ResourceState>,
    lifecycle: Weak<Mutex<ResourceLifecycle>>,
}

impl std::fmt::Debug for GpuTexture {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("GpuTexture")
            .field("id", &self.id)
            .field("width", &self.width)
            .field("height", &self.height)
            .field("format", &self.format)
            .finish()
    }
}


impl GpuTexture {
    pub fn create(
        device: &ID3D12Device,
        lifecycle_arc: &Arc<Mutex<ResourceLifecycle>>,
        width: u32,
        height: u32,
        format: TextureFormat,
        render_target: bool,
    ) -> Result<Arc<Self>, GpuError> {
        let w = width.max(1);
        let h = height.max(1);
        let pool_eligible = !render_target
            && w == TILE_SIDE
            && h == TILE_SIDE
            && matches!(
                format,
                TextureFormat::Rgba8Unorm
                    | TextureFormat::Rgba16Float
                    | TextureFormat::R16Float
                    | TextureFormat::R32Float
                    | TextureFormat::R8Unorm
            );

        if pool_eligible {
            let mut lc = lifecycle_arc.lock();
            if let Some(pooled) = lc.pop_pooled_tile(format) {
                return Ok(Arc::new(Self {
                    id: NEXT_TEXTURE_ID.fetch_add(1, Ordering::Relaxed),
                    resource: Some(pooled.resource),
                    width: w,
                    height: h,
                    format,
                    is_render_target: false,
                    pool_eligible: true,
                    allocated_bytes: pooled.allocated_bytes,
                    srv: Some(pooled.srv),
                    uav: Some(pooled.uav),
                    rtv: None,
                    state: Mutex::new(pooled.state),
                    lifecycle: Arc::downgrade(lifecycle_arc),
                }));
            }
        }

        let mut flags = D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS;
        if render_target {
            flags |= D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET;
        }

        let desc = D3D12_RESOURCE_DESC {
            Dimension: D3D12_RESOURCE_DIMENSION_TEXTURE2D,
            Alignment: 0,
            Width: w as u64,
            Height: h,
            DepthOrArraySize: 1,
            MipLevels: 1,
            Format: format.dxgi_format(),
            SampleDesc: DXGI_SAMPLE_DESC {
                Count: 1,
                Quality: 0,
            },
            Layout: D3D12_TEXTURE_LAYOUT_UNKNOWN,
            Flags: flags,
        };

        let alloc_info = unsafe { device.GetResourceAllocationInfo(0, &[desc]) };
        let allocated_bytes = alloc_info.SizeInBytes.max((w as u64) * (h as u64) * (format.bytes_per_pixel() as u64));

        let heap_props = D3D12_HEAP_PROPERTIES {
            Type: D3D12_HEAP_TYPE_DEFAULT,
            CPUPageProperty: D3D12_CPU_PAGE_PROPERTY_UNKNOWN,
            MemoryPoolPreference: D3D12_MEMORY_POOL_UNKNOWN,
            CreationNodeMask: 1,
            VisibleNodeMask: 1,
        };

        let clear_val = D3D12_CLEAR_VALUE {
            Format: format.dxgi_format(),
            Anonymous: D3D12_CLEAR_VALUE_0 {
                Color: [0.0, 0.0, 0.0, 0.0],
            },
        };

        let mut resource_opt: Option<ID3D12Resource> = None;
        unsafe {
            device.CreateCommittedResource(
                &heap_props,
                D3D12_HEAP_FLAG_NONE,
                &desc,
                D3D12_RESOURCE_STATE_COMMON,
                if render_target { Some(&clear_val) } else { None },
                &mut resource_opt,
            )
        }
        .map_err(|e| GpuError::from_hresult("CreateCommittedResource (texture)", e))?;
        let resource = resource_opt
            .ok_or_else(|| GpuError::D3D12("CreateCommittedResource (texture) returned None".into(), -1))?;

        let mut lc = lifecycle_arc.lock();
        let srv_slot = lc.cbv_srv_uav_cpu.alloc()?;
        let uav_slot = match lc.cbv_srv_uav_cpu.alloc() {
            Ok(s) => s,
            Err(err) => {
                lc.cbv_srv_uav_cpu.free(srv_slot);
                return Err(err);
            }
        };
        let rtv_slot = if render_target {
            match lc.rtv_cpu.alloc() {
                Ok(s) => Some(s),
                Err(err) => {
                    lc.cbv_srv_uav_cpu.free(srv_slot);
                    lc.cbv_srv_uav_cpu.free(uav_slot);
                    return Err(err);
                }
            }
        } else {
            None
        };

        let srv_desc = D3D12_SHADER_RESOURCE_VIEW_DESC {
            Format: format.dxgi_format(),
            ViewDimension: D3D12_SRV_DIMENSION_TEXTURE2D,
            Shader4ComponentMapping: D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING,
            Anonymous: D3D12_SHADER_RESOURCE_VIEW_DESC_0 {
                Texture2D: D3D12_TEX2D_SRV {
                    MostDetailedMip: 0,
                    MipLevels: 1,
                    PlaneSlice: 0,
                    ResourceMinLODClamp: 0.0,
                },
            },
        };
        let uav_desc = D3D12_UNORDERED_ACCESS_VIEW_DESC {
            Format: format.dxgi_format(),
            ViewDimension: D3D12_UAV_DIMENSION_TEXTURE2D,
            Anonymous: D3D12_UNORDERED_ACCESS_VIEW_DESC_0 {
                Texture2D: D3D12_TEX2D_UAV {
                    MipSlice: 0,
                    PlaneSlice: 0,
                },
            },
        };

        unsafe {
            device.CreateShaderResourceView(&resource, Some(&srv_desc), srv_slot.cpu);
            device.CreateUnorderedAccessView(&resource, None, Some(&uav_desc), uav_slot.cpu);
            if let Some(rtv) = rtv_slot {
                device.CreateRenderTargetView(&resource, None, rtv.cpu);
            }
        }

        lc.total_allocated_bytes.fetch_add(allocated_bytes, Ordering::Relaxed);

        Ok(Arc::new(Self {
            id: NEXT_TEXTURE_ID.fetch_add(1, Ordering::Relaxed),
            resource: Some(resource),
            width: w,
            height: h,
            format,
            is_render_target: render_target,
            pool_eligible,
            allocated_bytes,
            srv: Some(srv_slot),
            uav: Some(uav_slot),
            rtv: rtv_slot,
            state: Mutex::new(ResourceState {
                state: D3D12_RESOURCE_STATE_COMMON,
                uav_dirty: false,
            }),
            lifecycle: Arc::downgrade(lifecycle_arc),
        }))
    }

    #[inline]
    pub fn id(&self) -> u64 {
        self.id
    }

    #[inline]
    pub fn format(&self) -> TextureFormat {
        self.format
    }

    #[inline]
    pub fn resource(&self) -> &ID3D12Resource {
        self.resource.as_ref().expect("GpuTexture already dropped")
    }

    #[inline]
    pub fn srv_cpu(&self) -> D3D12_CPU_DESCRIPTOR_HANDLE {
        self.srv.expect("Missing SRV").cpu
    }

    #[inline]
    pub fn uav_cpu(&self) -> D3D12_CPU_DESCRIPTOR_HANDLE {
        self.uav.expect("Missing UAV").cpu
    }

    #[inline]
    pub fn rtv_cpu(&self) -> Option<D3D12_CPU_DESCRIPTOR_HANDLE> {
        self.rtv.map(|s| s.cpu)
    }

    pub fn transition(
        &self,
        list: &ID3D12GraphicsCommandList,
        target: D3D12_RESOURCE_STATES,
        mark_uav_written: bool,
    ) {
        let mut st = self.state.lock();
        let res = self.resource();
        if st.state != target {
            let barriers = [D3D12_RESOURCE_BARRIER {
                Type: D3D12_RESOURCE_BARRIER_TYPE_TRANSITION,
                Flags: D3D12_RESOURCE_BARRIER_FLAG_NONE,
                Anonymous: D3D12_RESOURCE_BARRIER_0 {
                    Transition: std::mem::ManuallyDrop::new(D3D12_RESOURCE_TRANSITION_BARRIER {
                        pResource: std::mem::ManuallyDrop::new(Some(res.clone())),
                        Subresource: D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES,
                        StateBefore: st.state,
                        StateAfter: target,
                    }),
                },
            }];
            unsafe {
                list.ResourceBarrier(&barriers);
                let [barrier] = barriers;
                let mut trans = std::mem::ManuallyDrop::into_inner(barrier.Anonymous.Transition);
                std::mem::ManuallyDrop::drop(&mut trans.pResource);
            }
            st.state = target;
            st.uav_dirty = target == D3D12_RESOURCE_STATE_UNORDERED_ACCESS && mark_uav_written;
        } else if target == D3D12_RESOURCE_STATE_UNORDERED_ACCESS {
            if st.uav_dirty {
                let barriers = [D3D12_RESOURCE_BARRIER {
                    Type: D3D12_RESOURCE_BARRIER_TYPE_UAV,
                    Flags: D3D12_RESOURCE_BARRIER_FLAG_NONE,
                    Anonymous: D3D12_RESOURCE_BARRIER_0 {
                        UAV: std::mem::ManuallyDrop::new(D3D12_RESOURCE_UAV_BARRIER {
                            pResource: std::mem::ManuallyDrop::new(Some(res.clone())),
                        }),
                    },
                }];
                unsafe {
                    list.ResourceBarrier(&barriers);
                    let [barrier] = barriers;
                    let mut uav_b = std::mem::ManuallyDrop::into_inner(barrier.Anonymous.UAV);
                    std::mem::ManuallyDrop::drop(&mut uav_b.pResource);
                }
            }
            if mark_uav_written {
                st.uav_dirty = true;
            }
        }
    }
}

impl Drop for GpuTexture {
    fn drop(&mut self) {
        let res = self.resource.take();
        let srv = self.srv.take();
        let uav = self.uav.take();
        let rtv = self.rtv.take();
        let state = *self.state.lock();
        if let Some(lc_arc) = self.lifecycle.upgrade() {
            lc_arc.lock().return_resource(
                self.format,
                self.pool_eligible,
                res,
                srv,
                uav,
                rtv,
                state,
                self.allocated_bytes,
            );
        }
    }
}
