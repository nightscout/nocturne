//! Shader modules, layouts and pipelines as data, created through wgpu here
//! and, in the browser, requested first from the raw `GPUDevice` by
//! [`super::warm`] from the same descriptors.
//!
//! A plan is built in two tiers. The pipelines a first frame runs are created
//! with the engine. The rest are split off ([`Plan::split_off`]) and held as
//! [`LazyCompute`]s or in the engine's per-format caches, which compile on
//! first use; the browser also compiles them in the background once the
//! engine is up ([`super::warm::warm_deferred`]).

use std::sync::{Arc, OnceLock};

#[derive(Clone)]
pub(super) struct ModuleDesc {
    pub label: &'static str,
    pub source: String,
}

#[derive(Clone)]
pub(super) struct GroupDesc {
    pub label: &'static str,
    pub entries: Vec<wgpu::BindGroupLayoutEntry>,
}

/// A pipeline layout and the bind group layouts it is made of, one per group.
#[derive(Clone)]
pub(super) struct LayoutDesc {
    pub label: &'static str,
    pub groups: Vec<GroupDesc>,
}

/// A compute pipeline labelled with its entry point; `module` and `layout`
/// index the plan it belongs to.
#[derive(Clone)]
pub(super) struct ComputeDesc {
    pub entry: &'static str,
    pub module: usize,
    pub layout: usize,
}

/// A vertex-buffer-free render pipeline into one colour target, no blending.
pub(super) struct FullscreenDesc {
    pub label: &'static str,
    pub vertex: &'static str,
    pub fragment: &'static str,
}

// Only the browser warm-up reads more than `format`.
#[cfg_attr(not(target_arch = "wasm32"), allow(dead_code))]
#[derive(Clone)]
pub(super) struct RenderDesc {
    pub pipeline: &'static FullscreenDesc,
    pub module: usize,
    pub layout: usize,
    pub format: wgpu::TextureFormat,
}

/// Modules, layouts and the pipelines built from them, which refer to the
/// modules and layouts by index.
#[derive(Default)]
pub(super) struct Plan {
    pub modules: Vec<ModuleDesc>,
    pub layouts: Vec<LayoutDesc>,
    pub compute: Vec<ComputeDesc>,
    pub render: Vec<RenderDesc>,
}

impl Plan {
    /// Moves the compute pipelines whose entry point is in `entries` into a
    /// plan of their own over the same modules and layouts (so the indices
    /// hold in both), in the order they had.
    pub fn split_off(&mut self, entries: &[&str]) -> Plan {
        let (deferred, kept) = std::mem::take(&mut self.compute)
            .into_iter()
            .partition(|desc| entries.contains(&desc.entry));
        self.compute = kept;
        Plan {
            modules: self.modules.clone(),
            layouts: self.layouts.clone(),
            compute: deferred,
            render: Vec::new(),
        }
    }
}

/// A compute pipeline compiled when it is first asked for. Clones share the
/// compiled pipeline, so an engine's forks compile it once between them.
///
/// `get` never hands out anything but the finished pipeline: asked before a
/// background compile ([`super::warm::warm_deferred`]) has resolved, it
/// creates the pipeline synchronously, which blocks on the compile instead of
/// drawing without it. It runs outside any error scope, so a failed create is
/// an uncaptured error and reaches `GpuContext::check` like any other.
#[derive(Clone)]
pub(super) struct LazyCompute {
    desc: ComputeDesc,
    module: wgpu::ShaderModule,
    layout: wgpu::PipelineLayout,
    cell: Arc<OnceLock<wgpu::ComputePipeline>>,
}

impl LazyCompute {
    pub fn new(
        desc: ComputeDesc,
        module: &wgpu::ShaderModule,
        layout: &wgpu::PipelineLayout,
    ) -> Self {
        Self {
            desc,
            module: module.clone(),
            layout: layout.clone(),
            // wgpu's handles are `!Send` on wasm, where there is one thread.
            #[allow(clippy::arc_with_non_send_sync)]
            cell: Arc::new(OnceLock::new()),
        }
    }

    pub fn get(&self, device: &wgpu::Device) -> &wgpu::ComputePipeline {
        self.cell
            .get_or_init(|| self.desc.create(device, &self.module, &self.layout))
    }

    #[cfg_attr(not(test), allow(dead_code))]
    pub fn is_compiled(&self) -> bool {
        self.cell.get().is_some()
    }
}

impl ModuleDesc {
    pub fn create(&self, device: &wgpu::Device) -> wgpu::ShaderModule {
        device.create_shader_module(wgpu::ShaderModuleDescriptor {
            label: Some(self.label),
            source: wgpu::ShaderSource::Wgsl(self.source.as_str().into()),
        })
    }
}

impl LayoutDesc {
    pub fn create(
        &self,
        device: &wgpu::Device,
    ) -> (Vec<wgpu::BindGroupLayout>, wgpu::PipelineLayout) {
        let groups: Vec<wgpu::BindGroupLayout> = self
            .groups
            .iter()
            .map(|group| {
                device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
                    label: Some(group.label),
                    entries: &group.entries,
                })
            })
            .collect();
        let refs: Vec<Option<&wgpu::BindGroupLayout>> = groups.iter().map(Some).collect();
        let layout = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
            label: Some(self.label),
            bind_group_layouts: &refs,
            immediate_size: 0,
        });
        (groups, layout)
    }
}

impl ComputeDesc {
    pub fn create(
        &self,
        device: &wgpu::Device,
        module: &wgpu::ShaderModule,
        layout: &wgpu::PipelineLayout,
    ) -> wgpu::ComputePipeline {
        device.create_compute_pipeline(&wgpu::ComputePipelineDescriptor {
            label: Some(self.entry),
            layout: Some(layout),
            module,
            entry_point: Some(self.entry),
            compilation_options: Default::default(),
            cache: None,
        })
    }
}

impl FullscreenDesc {
    pub fn create(
        &self,
        device: &wgpu::Device,
        module: &wgpu::ShaderModule,
        layout: &wgpu::PipelineLayout,
        format: wgpu::TextureFormat,
    ) -> wgpu::RenderPipeline {
        device.create_render_pipeline(&wgpu::RenderPipelineDescriptor {
            label: Some(self.label),
            layout: Some(layout),
            vertex: wgpu::VertexState {
                module,
                entry_point: Some(self.vertex),
                compilation_options: Default::default(),
                buffers: &[],
            },
            primitive: wgpu::PrimitiveState::default(),
            depth_stencil: None,
            multisample: wgpu::MultisampleState::default(),
            fragment: Some(wgpu::FragmentState {
                module,
                entry_point: Some(self.fragment),
                compilation_options: Default::default(),
                targets: &[Some(wgpu::ColorTargetState {
                    format,
                    blend: None,
                    write_mask: wgpu::ColorWrites::ALL,
                })],
            }),
            multiview_mask: None,
            cache: None,
        })
    }
}
