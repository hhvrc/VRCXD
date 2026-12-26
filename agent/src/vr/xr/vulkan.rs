//! The little Vulkan the overlays need: a device the OpenXR runtime agrees to, and copying a drawn
//! picture into one of its swapchain images. Nothing is rendered with it.

use std::ffi::c_void;

use ash::vk::{self, Handle};
use openxr as xr;

/// Everything made here, destroyed in reverse order when dropped. The OpenXR session made on the
/// device has to be gone by then.
pub struct Gpu {
    /// Holds libvulkan open.
    _entry: ash::Entry,
    instance: ash::Instance,
    physical: vk::PhysicalDevice,
    device: ash::Device,
    family: u32,
    queue: vk::Queue,
    pool: vk::CommandPool,
    commands: vk::CommandBuffer,
    fence: vk::Fence,
    staging: vk::Buffer,
    memory: vk::DeviceMemory,
    mapped: *mut u8,
    /// Bytes `mapped` holds.
    capacity: usize,
}

fn vk_error(what: &str) -> impl Fn(vk::Result) -> String + '_ {
    move |e| format!("Vulkan: {what}: {e}")
}

/// The memory type a buffer may use that the CPU can write without flushing.
fn staging_memory_type(properties: &vk::PhysicalDeviceMemoryProperties, allowed: u32) -> Option<u32> {
    let wanted = vk::MemoryPropertyFlags::HOST_VISIBLE | vk::MemoryPropertyFlags::HOST_COHERENT;
    (0..properties.memory_type_count)
        .find(|&i| allowed & (1 << i) != 0 && properties.memory_types[i as usize].property_flags.contains(wanted))
}

impl Gpu {
    /// The instance and device are made through the runtime (`XR_KHR_vulkan_enable2`), which adds
    /// the extensions it shares images with. `capacity` is the largest picture, in bytes.
    pub fn new(instance: &xr::Instance, system: xr::SystemId, capacity: usize) -> Result<Self, String> {
        let xr_error = |what: &'static str| move |e: xr::sys::Result| format!("{what}: {e}");
        let requirements = instance
            .graphics_requirements::<xr::Vulkan>(system)
            .map_err(xr_error("the runtime's Vulkan requirements"))?;
        let version = requirements.min_api_version_supported.max(xr::Version::new(1, 1, 0));
        let app = vk::ApplicationInfo::default().application_name(c"VRCXD").api_version(vk::make_api_version(
            0,
            version.major().into(),
            version.minor().into(),
            0,
        ));
        let instance_info = vk::InstanceCreateInfo::default().application_info(&app);
        // SAFETY: the calls below follow the Vulkan and XR_KHR_vulkan_enable2 rules: handles come
        // from the call before, and the create infos outlive the calls that read them. From the
        // device on, `Self` owns what is made, so an early return destroys it.
        unsafe {
            let entry = ash::Entry::load().map_err(|e| format!("Vulkan is not installed: {e}"))?;
            #[allow(clippy::missing_transmute_annotations)]
            let get_proc = std::mem::transmute(entry.static_fn().get_instance_proc_addr);
            let raw = instance
                .create_vulkan_instance(system, get_proc, (&raw const instance_info).cast())
                .map_err(xr_error("the runtime made no Vulkan instance"))?
                .map_err(|e| vk_error("instance")(vk::Result::from_raw(e)))?;
            let vk_instance = ash::Instance::load(entry.static_fn(), vk::Instance::from_raw(raw as _));
            let made = Self::device(instance, system, get_proc, &vk_instance, raw);
            let (physical, family, device) = match made {
                Ok(made) => made,
                Err(e) => {
                    vk_instance.destroy_instance(None);
                    return Err(e);
                }
            };
            let queue = device.get_device_queue(family, 0);
            let mut gpu = Self {
                _entry: entry,
                instance: vk_instance,
                physical,
                device,
                family,
                queue,
                pool: vk::CommandPool::null(),
                commands: vk::CommandBuffer::null(),
                fence: vk::Fence::null(),
                staging: vk::Buffer::null(),
                memory: vk::DeviceMemory::null(),
                mapped: std::ptr::null_mut(),
                capacity,
            };
            gpu.prepare()?;
            Ok(gpu)
        }
    }

    unsafe fn device(
        instance: &xr::Instance,
        system: xr::SystemId,
        get_proc: xr::sys::platform::VkGetInstanceProcAddr,
        vk_instance: &ash::Instance,
        raw: xr::sys::platform::VkInstance,
    ) -> Result<(vk::PhysicalDevice, u32, ash::Device), String> {
        unsafe {
            let physical = instance
                .vulkan_graphics_device(system, raw)
                .map_err(|e| format!("the runtime named no graphics card: {e}"))?;
            let device = vk::PhysicalDevice::from_raw(physical as _);
            let family = vk_instance
                .get_physical_device_queue_family_properties(device)
                .iter()
                .position(|f| f.queue_flags.contains(vk::QueueFlags::GRAPHICS))
                .ok_or("Vulkan: the graphics card has no graphics queue")? as u32;
            let queues = [vk::DeviceQueueCreateInfo::default().queue_family_index(family).queue_priorities(&[0.0])];
            let info = vk::DeviceCreateInfo::default().queue_create_infos(&queues);
            let raw = instance
                .create_vulkan_device(system, get_proc, physical, (&raw const info).cast())
                .map_err(|e| format!("the runtime made no Vulkan device: {e}"))?
                .map_err(|e| vk_error("device")(vk::Result::from_raw(e)))?;
            Ok((device, family, ash::Device::load(vk_instance.fp_v1_0(), vk::Device::from_raw(raw as _))))
        }
    }

    /// The command buffer, the fence and the memory pictures are copied from.
    unsafe fn prepare(&mut self) -> Result<(), String> {
        unsafe {
            let d = &self.device;
            let pool = vk::CommandPoolCreateInfo::default()
                .queue_family_index(self.family)
                .flags(vk::CommandPoolCreateFlags::RESET_COMMAND_BUFFER);
            self.pool = d.create_command_pool(&pool, None).map_err(vk_error("command pool"))?;
            let commands = vk::CommandBufferAllocateInfo::default().command_pool(self.pool).command_buffer_count(1);
            self.commands = d.allocate_command_buffers(&commands).map_err(vk_error("command buffer"))?[0];
            self.fence = d.create_fence(&vk::FenceCreateInfo::default(), None).map_err(vk_error("fence"))?;
            let buffer = vk::BufferCreateInfo::default()
                .size(self.capacity as u64)
                .usage(vk::BufferUsageFlags::TRANSFER_SRC)
                .sharing_mode(vk::SharingMode::EXCLUSIVE);
            self.staging = d.create_buffer(&buffer, None).map_err(vk_error("buffer"))?;
            let needs = d.get_buffer_memory_requirements(self.staging);
            let properties = self.instance.get_physical_device_memory_properties(self.physical);
            let index = staging_memory_type(&properties, needs.memory_type_bits)
                .ok_or("Vulkan: no memory the CPU can write to")?;
            let memory = vk::MemoryAllocateInfo::default().allocation_size(needs.size).memory_type_index(index);
            self.memory = d.allocate_memory(&memory, None).map_err(vk_error("memory"))?;
            d.bind_buffer_memory(self.staging, self.memory, 0).map_err(vk_error("bind memory"))?;
            self.mapped = d
                .map_memory(self.memory, 0, vk::WHOLE_SIZE, vk::MemoryMapFlags::empty())
                .map_err(vk_error("map memory"))?
                .cast();
            Ok(())
        }
    }

    /// The handles `xrCreateSession` binds to.
    pub fn binding(&self, next: *const c_void) -> xr::sys::GraphicsBindingVulkanKHR {
        xr::sys::GraphicsBindingVulkanKHR {
            ty: xr::sys::GraphicsBindingVulkanKHR::TYPE,
            next,
            instance: self.instance.handle().as_raw() as _,
            physical_device: self.physical.as_raw() as _,
            device: self.device.handle().as_raw() as _,
            queue_family_index: self.family,
            queue_index: 0,
        }
    }

    /// Copies a square picture into a swapchain image and waits for the copy. The image is left in
    /// the layout a runtime wants a colour image released in.
    ///
    /// # Safety
    /// `image` is an acquired and waited image of a swapchain made on this device, `size` pixels
    /// square with four bytes a pixel, usable as a transfer destination and a colour attachment.
    pub unsafe fn upload(&self, image: vk::Image, size: u32, rgba: &[u8]) -> Result<(), String> {
        if rgba.len() != (size * size * 4) as usize || rgba.len() > self.capacity {
            return Err(format!("a picture of {} bytes is not {size} pixels square", rgba.len()));
        }
        let range = vk::ImageSubresourceRange {
            aspect_mask: vk::ImageAspectFlags::COLOR,
            base_mip_level: 0,
            level_count: 1,
            base_array_layer: 0,
            layer_count: 1,
        };
        let barrier = vk::ImageMemoryBarrier::default()
            .image(image)
            .subresource_range(range)
            .src_queue_family_index(vk::QUEUE_FAMILY_IGNORED)
            .dst_queue_family_index(vk::QUEUE_FAMILY_IGNORED);
        // The old picture is not kept.
        let before = barrier
            .old_layout(vk::ImageLayout::UNDEFINED)
            .new_layout(vk::ImageLayout::TRANSFER_DST_OPTIMAL)
            .dst_access_mask(vk::AccessFlags::TRANSFER_WRITE);
        let after = barrier
            .old_layout(vk::ImageLayout::TRANSFER_DST_OPTIMAL)
            .new_layout(vk::ImageLayout::COLOR_ATTACHMENT_OPTIMAL)
            .src_access_mask(vk::AccessFlags::TRANSFER_WRITE)
            .dst_access_mask(vk::AccessFlags::COLOR_ATTACHMENT_READ | vk::AccessFlags::COLOR_ATTACHMENT_WRITE);
        let copy = vk::BufferImageCopy::default()
            .image_subresource(vk::ImageSubresourceLayers {
                aspect_mask: vk::ImageAspectFlags::COLOR,
                mip_level: 0,
                base_array_layer: 0,
                layer_count: 1,
            })
            .image_extent(vk::Extent3D { width: size, height: size, depth: 1 });
        // SAFETY: the length was checked against the mapping. The command buffer and the staging
        // memory are free: every submit is waited for here before the next one.
        unsafe {
            std::ptr::copy_nonoverlapping(rgba.as_ptr(), self.mapped, rgba.len());
            let (d, c) = (&self.device, self.commands);
            let begin = vk::CommandBufferBeginInfo::default().flags(vk::CommandBufferUsageFlags::ONE_TIME_SUBMIT);
            d.begin_command_buffer(c, &begin).map_err(vk_error("record"))?;
            let (top, transfer, colour) = (
                vk::PipelineStageFlags::TOP_OF_PIPE,
                vk::PipelineStageFlags::TRANSFER,
                vk::PipelineStageFlags::COLOR_ATTACHMENT_OUTPUT,
            );
            d.cmd_pipeline_barrier(c, top, transfer, vk::DependencyFlags::empty(), &[], &[], &[before]);
            d.cmd_copy_buffer_to_image(c, self.staging, image, vk::ImageLayout::TRANSFER_DST_OPTIMAL, &[copy]);
            d.cmd_pipeline_barrier(c, transfer, colour, vk::DependencyFlags::empty(), &[], &[], &[after]);
            d.end_command_buffer(c).map_err(vk_error("record"))?;
            let buffers = [c];
            let submit = vk::SubmitInfo::default().command_buffers(&buffers);
            d.queue_submit(self.queue, &[submit], self.fence).map_err(vk_error("submit"))?;
            d.wait_for_fences(&[self.fence], true, u64::MAX).map_err(vk_error("wait"))?;
            d.reset_fences(&[self.fence]).map_err(vk_error("fence"))
        }
    }
}

impl Drop for Gpu {
    fn drop(&mut self) {
        // SAFETY: made by this struct, destroyed once, and idle first. Destroying a null handle,
        // left where `prepare` stopped early, does nothing. Freeing the memory unmaps it.
        unsafe {
            let _ = self.device.device_wait_idle();
            self.device.destroy_buffer(self.staging, None);
            self.device.free_memory(self.memory, None);
            self.device.destroy_fence(self.fence, None);
            self.device.destroy_command_pool(self.pool, None);
            self.device.destroy_device(None);
            self.instance.destroy_instance(None);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn upstream_1545_pictures_are_copied_from_memory_the_cpu_can_write() {
        let mut properties = vk::PhysicalDeviceMemoryProperties { memory_type_count: 3, ..Default::default() };
        properties.memory_types[0].property_flags = vk::MemoryPropertyFlags::DEVICE_LOCAL;
        for i in 1..3 {
            properties.memory_types[i].property_flags =
                vk::MemoryPropertyFlags::HOST_VISIBLE | vk::MemoryPropertyFlags::HOST_COHERENT;
        }
        assert_eq!(staging_memory_type(&properties, 0b111), Some(1));
        assert_eq!(staging_memory_type(&properties, 0b100), Some(2), "the buffer may not use the first");
        assert_eq!(staging_memory_type(&properties, 0b001), None);
    }
}
