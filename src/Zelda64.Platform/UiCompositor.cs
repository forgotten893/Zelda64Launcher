using Silk.NET.Vulkan;
using SkiaSharp;
using VkBuffer = Silk.NET.Vulkan.Buffer;
using VkImage = Silk.NET.Vulkan.Image;

namespace Zelda64.Platform;

/// <summary>How a UI layer is placed on the swapchain image.</summary>
public enum UiScaleMode
{
    /// <summary>Covers the whole window (aspect may change).</summary>
    Stretch,
    /// <summary>Largest rectangle with the layer's aspect, centred (letterbox / pillarbox).</summary>
    Fit,
    /// <summary>1:1 pixels, centred.</summary>
    Center,
}

/// <summary>
/// Uploads <see cref="UiLayer"/>s (staging buffer -> sampled image, only when changed) and alpha-blends them onto the
/// frame's swapchain image with a small pipeline (fullscreen triangle + texture sample, premultiplied alpha:
/// ONE / ONE_MINUS_SRC_ALPHA) using Vulkan 1.3 dynamic rendering. Over a game frame use <see cref="Composite"/>;
/// for the launcher (UI only) pass a clear colour. Each layer gets one texture per frame in flight.
/// </summary>
public sealed unsafe class UiCompositor : IDisposable
{
    private sealed class Slot
    {
        public VkBuffer Staging;
        public DeviceMemory StagingMemory;
        public void* Mapped;
        public VkImage Image;
        public DeviceMemory ImageMemory;
        public ImageView View;
        public DescriptorSet Set;
        public long SizeVersion = -1, Version = -1;
        public ImageLayout Layout = ImageLayout.Undefined;
    }

    private readonly VulkanContext _ctx;
    private readonly Vk _vk;
    private readonly Device _device;
    private readonly DescriptorSetLayout _setLayout;
    private readonly PipelineLayout _pipelineLayout;
    private readonly DescriptorPool _pool;
    private readonly Sampler _linear;
    private readonly ShaderModule _vert, _frag;
    private readonly Dictionary<Format, Pipeline> _pipelines = [];
    private readonly Dictionary<UiLayer, Slot[]> _slots = [];

    public UiCompositor(VulkanContext ctx)
    {
        _ctx = ctx;
        _vk = ctx.Vk;
        _device = ctx.Device;
        _vert = ctx.CreateShaderModule(ShaderLibrary.Load("fullscreen.vert.spv"));
        _frag = ctx.CreateShaderModule(ShaderLibrary.Load("ui.frag.spv"));

        var binding = new DescriptorSetLayoutBinding
        {
            Binding = 0, DescriptorType = DescriptorType.CombinedImageSampler, DescriptorCount = 1, StageFlags = ShaderStageFlags.FragmentBit,
        };
        var setInfo = new DescriptorSetLayoutCreateInfo { SType = StructureType.DescriptorSetLayoutCreateInfo, BindingCount = 1, PBindings = &binding };
        VulkanContext.Check(_vk.CreateDescriptorSetLayout(_device, in setInfo, null, out _setLayout), "vkCreateDescriptorSetLayout");
        var push = new PushConstantRange { StageFlags = ShaderStageFlags.FragmentBit, Offset = 0, Size = 16 };
        var setLayout = _setLayout;
        var layoutInfo = new PipelineLayoutCreateInfo
        {
            SType = StructureType.PipelineLayoutCreateInfo, SetLayoutCount = 1, PSetLayouts = &setLayout, PushConstantRangeCount = 1, PPushConstantRanges = &push,
        };
        VulkanContext.Check(_vk.CreatePipelineLayout(_device, in layoutInfo, null, out _pipelineLayout), "vkCreatePipelineLayout");

        var poolSize = new DescriptorPoolSize { Type = DescriptorType.CombinedImageSampler, DescriptorCount = 64 };
        var poolInfo = new DescriptorPoolCreateInfo
        {
            SType = StructureType.DescriptorPoolCreateInfo, Flags = DescriptorPoolCreateFlags.FreeDescriptorSetBit,
            MaxSets = 64, PoolSizeCount = 1, PPoolSizes = &poolSize,
        };
        VulkanContext.Check(_vk.CreateDescriptorPool(_device, in poolInfo, null, out _pool), "vkCreateDescriptorPool");

        var samplerInfo = new SamplerCreateInfo
        {
            SType = StructureType.SamplerCreateInfo, MagFilter = Filter.Linear, MinFilter = Filter.Linear, MipmapMode = SamplerMipmapMode.Nearest,
            AddressModeU = SamplerAddressMode.ClampToEdge, AddressModeV = SamplerAddressMode.ClampToEdge, AddressModeW = SamplerAddressMode.ClampToEdge,
            MaxLod = 0,
        };
        VulkanContext.Check(_vk.CreateSampler(_device, in samplerInfo, null, out _linear), "vkCreateSampler");
    }

    /// <summary>
    /// Blends <paramref name="layer"/> over what the frame holds (or over <paramref name="clear"/> when given: the
    /// launcher's "UI only" path). <paramref name="opacity"/> fades the whole layer.
    /// </summary>
    public void Composite(VulkanFrame frame, UiLayer layer, UiScaleMode mode = UiScaleMode.Stretch, float opacity = 1f, SKColor? clear = null)
    {
        var e = frame.Extent;
        float x = 0, y = 0, w = e.Width, h = e.Height;
        if (mode == UiScaleMode.Fit)
        {
            float s = Math.Min(e.Width / (float)layer.Width, e.Height / (float)layer.Height);
            w = layer.Width * s; h = layer.Height * s;
            x = (e.Width - w) / 2; y = (e.Height - h) / 2;
        }
        else if (mode == UiScaleMode.Center)
        {
            w = layer.Width; h = layer.Height;
            x = MathF.Floor((e.Width - w) / 2); y = MathF.Floor((e.Height - h) / 2);
        }
        Composite(frame, layer, new SKRect(x, y, x + w, y + h), opacity, clear);
    }

    /// <summary>Blends the layer into <paramref name="dest"/> (swapchain pixels).</summary>
    public void Composite(VulkanFrame frame, UiLayer layer, SKRect dest, float opacity = 1f, SKColor? clear = null)
    {
        var cmd = frame.CommandBuffer;
        var slot = Prepare(layer, frame.FrameIndex);

        if (slot.Version != layer.Version)
        {
            System.Buffer.MemoryCopy((void*)layer.Pixels, slot.Mapped, (long)layer.RowBytes * layer.Height, (long)layer.RowBytes * layer.Height);
            _ctx.CmdImageBarrier(cmd, slot.Image, slot.Layout, ImageLayout.TransferDstOptimal);
            var copy = new BufferImageCopy
            {
                ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                ImageExtent = new Extent3D((uint)layer.Width, (uint)layer.Height, 1),
            };
            _vk.CmdCopyBufferToImage(cmd, slot.Staging, slot.Image, ImageLayout.TransferDstOptimal, 1, &copy);
            _ctx.CmdImageBarrier(cmd, slot.Image, ImageLayout.TransferDstOptimal, ImageLayout.ShaderReadOnlyOptimal);
            slot.Layout = ImageLayout.ShaderReadOnlyOptimal;
            slot.Version = layer.Version;
        }

        _ctx.Transition(frame, ImageLayout.ColorAttachmentOptimal);
        var attachment = new RenderingAttachmentInfo
        {
            SType = StructureType.RenderingAttachmentInfo, ImageView = frame.ImageView, ImageLayout = ImageLayout.ColorAttachmentOptimal,
            LoadOp = clear is null ? AttachmentLoadOp.Load : AttachmentLoadOp.Clear, StoreOp = AttachmentStoreOp.Store,
        };
        if (clear is { } c)
            attachment.ClearValue = new ClearValue(new ClearColorValue(c.Red / 255f, c.Green / 255f, c.Blue / 255f, c.Alpha / 255f));
        var rendering = new RenderingInfo
        {
            SType = StructureType.RenderingInfo, RenderArea = new Rect2D(new Offset2D(0, 0), frame.Extent), LayerCount = 1,
            ColorAttachmentCount = 1, PColorAttachments = &attachment,
        };
        _vk.CmdBeginRendering(cmd, in rendering);
        var viewport = new Viewport(dest.Left, dest.Top, Math.Max(1, dest.Width), Math.Max(1, dest.Height), 0, 1);
        _vk.CmdSetViewport(cmd, 0, 1, in viewport);
        int sx = Math.Max(0, (int)MathF.Floor(dest.Left)), sy = Math.Max(0, (int)MathF.Floor(dest.Top));
        var scissor = new Rect2D(new Offset2D(sx, sy), new Extent2D(
            (uint)Math.Clamp((int)MathF.Ceiling(dest.Right) - sx, 0, (int)frame.Extent.Width - sx),
            (uint)Math.Clamp((int)MathF.Ceiling(dest.Bottom) - sy, 0, (int)frame.Extent.Height - sy)));
        _vk.CmdSetScissor(cmd, 0, 1, in scissor);
        _vk.CmdBindPipeline(cmd, PipelineBindPoint.Graphics, PipelineFor(frame.Format));
        var set = slot.Set;
        _vk.CmdBindDescriptorSets(cmd, PipelineBindPoint.Graphics, _pipelineLayout, 0, 1, &set, 0, null);
        float o = Math.Clamp(opacity, 0f, 1f);
        float* tint = stackalloc float[4] { o, o, o, o };
        _vk.CmdPushConstants(cmd, _pipelineLayout, ShaderStageFlags.FragmentBit, 0, 16, tint);
        _vk.CmdDraw(cmd, 3, 1, 0, 0);
        _vk.CmdEndRendering(cmd);
    }

    /// <summary>Frees the GPU copies of a layer that is no longer used.</summary>
    public void Release(UiLayer layer)
    {
        if (!_slots.Remove(layer, out var slots)) return;
        _ctx.WaitIdle();
        foreach (var s in slots) DestroySlot(s, freeSet: true);
    }

    private Slot Prepare(UiLayer layer, int frameIndex)
    {
        if (!_slots.TryGetValue(layer, out var slots))
        {
            slots = new Slot[VulkanContext.FramesInFlight];
            for (int i = 0; i < slots.Length; i++) slots[i] = new Slot();
            _slots[layer] = slots;
        }
        var slot = slots[frameIndex];
        if (slot.SizeVersion == layer.SizeVersion) return slot;

        // (Re)build this slot's texture: its last use was the frame in this slot, which BeginFrame waited for.
        DestroySlot(slot, freeSet: false);
        ulong bytes = (ulong)layer.RowBytes * (ulong)layer.Height;
        (slot.Staging, slot.StagingMemory) = _ctx.CreateBuffer(bytes, BufferUsageFlags.TransferSrcBit,
            MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit);
        slot.Mapped = _ctx.Map(slot.StagingMemory);
        (slot.Image, slot.ImageMemory) = _ctx.CreateImage((uint)layer.Width, (uint)layer.Height, Format.B8G8R8A8Unorm,
            ImageUsageFlags.SampledBit | ImageUsageFlags.TransferDstBit);
        slot.View = _ctx.CreateImageView(slot.Image, Format.B8G8R8A8Unorm, ImageAspectFlags.ColorBit);
        slot.Layout = ImageLayout.Undefined;
        if (slot.Set.Handle == 0)
        {
            var layout = _setLayout;
            var alloc = new DescriptorSetAllocateInfo { SType = StructureType.DescriptorSetAllocateInfo, DescriptorPool = _pool, DescriptorSetCount = 1, PSetLayouts = &layout };
            VulkanContext.Check(_vk.AllocateDescriptorSets(_device, in alloc, out slot.Set), "vkAllocateDescriptorSets");
        }
        var imageInfo = new DescriptorImageInfo { Sampler = _linear, ImageView = slot.View, ImageLayout = ImageLayout.ShaderReadOnlyOptimal };
        var write = new WriteDescriptorSet
        {
            SType = StructureType.WriteDescriptorSet, DstSet = slot.Set, DstBinding = 0, DescriptorCount = 1,
            DescriptorType = DescriptorType.CombinedImageSampler, PImageInfo = &imageInfo,
        };
        _vk.UpdateDescriptorSets(_device, 1, &write, 0, null);
        slot.SizeVersion = layer.SizeVersion;
        slot.Version = -1;
        return slot;
    }

    private void DestroySlot(Slot s, bool freeSet)
    {
        if (s.Staging.Handle != 0)
        {
            _vk.UnmapMemory(_device, s.StagingMemory);
            _vk.DestroyBuffer(_device, s.Staging, null);
            _vk.FreeMemory(_device, s.StagingMemory, null);
            s.Staging = default;
        }
        if (s.Image.Handle != 0)
        {
            _vk.DestroyImageView(_device, s.View, null);
            _vk.DestroyImage(_device, s.Image, null);
            _vk.FreeMemory(_device, s.ImageMemory, null);
            s.Image = default;
        }
        if (freeSet && s.Set.Handle != 0)
        {
            var set = s.Set;
            _vk.FreeDescriptorSets(_device, _pool, 1, &set);
            s.Set = default;
        }
    }

    private Pipeline PipelineFor(Format format)
    {
        if (_pipelines.TryGetValue(format, out var existing)) return existing;
        var entry = (byte*)System.Runtime.InteropServices.Marshal.StringToHGlobalAnsi("main");
        try
        {
            var stages = stackalloc PipelineShaderStageCreateInfo[2];
            stages[0] = new PipelineShaderStageCreateInfo { SType = StructureType.PipelineShaderStageCreateInfo, Stage = ShaderStageFlags.VertexBit, Module = _vert, PName = entry };
            stages[1] = new PipelineShaderStageCreateInfo { SType = StructureType.PipelineShaderStageCreateInfo, Stage = ShaderStageFlags.FragmentBit, Module = _frag, PName = entry };
            var vertexInput = new PipelineVertexInputStateCreateInfo { SType = StructureType.PipelineVertexInputStateCreateInfo };
            var assembly = new PipelineInputAssemblyStateCreateInfo { SType = StructureType.PipelineInputAssemblyStateCreateInfo, Topology = PrimitiveTopology.TriangleList };
            var viewportState = new PipelineViewportStateCreateInfo { SType = StructureType.PipelineViewportStateCreateInfo, ViewportCount = 1, ScissorCount = 1 };
            var raster = new PipelineRasterizationStateCreateInfo
            {
                SType = StructureType.PipelineRasterizationStateCreateInfo, PolygonMode = PolygonMode.Fill, CullMode = CullModeFlags.None,
                FrontFace = FrontFace.CounterClockwise, LineWidth = 1,
            };
            var multisample = new PipelineMultisampleStateCreateInfo { SType = StructureType.PipelineMultisampleStateCreateInfo, RasterizationSamples = SampleCountFlags.Count1Bit };
            var blendAttachment = new PipelineColorBlendAttachmentState
            {
                BlendEnable = true,
                SrcColorBlendFactor = BlendFactor.One, DstColorBlendFactor = BlendFactor.OneMinusSrcAlpha, ColorBlendOp = BlendOp.Add,
                SrcAlphaBlendFactor = BlendFactor.One, DstAlphaBlendFactor = BlendFactor.OneMinusSrcAlpha, AlphaBlendOp = BlendOp.Add,
                ColorWriteMask = ColorComponentFlags.RBit | ColorComponentFlags.GBit | ColorComponentFlags.BBit | ColorComponentFlags.ABit,
            };
            var blend = new PipelineColorBlendStateCreateInfo { SType = StructureType.PipelineColorBlendStateCreateInfo, AttachmentCount = 1, PAttachments = &blendAttachment };
            var dynamicStates = stackalloc DynamicState[2] { DynamicState.Viewport, DynamicState.Scissor };
            var dynamic = new PipelineDynamicStateCreateInfo { SType = StructureType.PipelineDynamicStateCreateInfo, DynamicStateCount = 2, PDynamicStates = dynamicStates };
            var colorFormat = format;
            var renderingInfo = new PipelineRenderingCreateInfo { SType = StructureType.PipelineRenderingCreateInfo, ColorAttachmentCount = 1, PColorAttachmentFormats = &colorFormat };
            var info = new GraphicsPipelineCreateInfo
            {
                SType = StructureType.GraphicsPipelineCreateInfo, PNext = &renderingInfo, StageCount = 2, PStages = stages,
                PVertexInputState = &vertexInput, PInputAssemblyState = &assembly, PViewportState = &viewportState,
                PRasterizationState = &raster, PMultisampleState = &multisample, PColorBlendState = &blend, PDynamicState = &dynamic,
                Layout = _pipelineLayout,
            };
            VulkanContext.Check(_vk.CreateGraphicsPipelines(_device, default, 1, in info, null, out var pipeline), "vkCreateGraphicsPipelines");
            _pipelines[format] = pipeline;
            return pipeline;
        }
        finally { System.Runtime.InteropServices.Marshal.FreeHGlobal((IntPtr)entry); }
    }

    public void Dispose()
    {
        _ctx.WaitIdle();
        foreach (var slots in _slots.Values) foreach (var s in slots) DestroySlot(s, freeSet: false);
        _slots.Clear();
        foreach (var p in _pipelines.Values) _vk.DestroyPipeline(_device, p, null);
        _pipelines.Clear();
        _vk.DestroyDescriptorPool(_device, _pool, null);
        _vk.DestroySampler(_device, _linear, null);
        _vk.DestroyPipelineLayout(_device, _pipelineLayout, null);
        _vk.DestroyDescriptorSetLayout(_device, _setLayout, null);
        _vk.DestroyShaderModule(_device, _vert, null);
        _vk.DestroyShaderModule(_device, _frag, null);
    }
}

/// <summary>Loads the SPIR-V shaders embedded in Zelda64.Platform (compiled from Shaders/*.glsl by compile.ps1).</summary>
public static class ShaderLibrary
{
    public static byte[] Load(string name) => Load(typeof(ShaderLibrary).Assembly, "Zelda64.Platform.Shaders." + name);

    /// <summary>Loads an embedded resource by manifest name from any assembly (for other renderers' shaders).</summary>
    public static byte[] Load(System.Reflection.Assembly assembly, string resourceName)
    {
        using var s = assembly.GetManifestResourceStream(resourceName)
            ?? throw new FileNotFoundException($"embedded shader {resourceName} not found in {assembly.GetName().Name}");
        var bytes = new byte[s.Length];
        s.ReadExactly(bytes);
        return bytes;
    }
}
