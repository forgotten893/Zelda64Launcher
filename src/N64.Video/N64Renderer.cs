using System.Numerics;
using System.Runtime.InteropServices;
using Silk.NET.Vulkan;
using Zelda64.Platform;
using VkBuffer = Silk.NET.Vulkan.Buffer;
using VkImage = Silk.NET.Vulkan.Image;

namespace N64.Video;

/// <summary>
/// Vulkan renderer for recorded N64 frames. Every N64 color image gets a persistent GPU render target (scaled up),
/// the combiner runs in an uber shader, blending/depth come from the RDP modes. A frame can be rendered several
/// times with different (interpolated) matrices; <see cref="Present"/> blits a target to the window.
/// </summary>
public sealed unsafe class N64Renderer : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct GpuMatrix { public Matrix4x4 Mv, Proj; public Vector4 VpScale, VpTrans; }

    [StructLayout(LayoutKind.Sequential)]
    private struct GpuState
    {
        public uint Comb0, Comb1, ModeH, ModeL;
        public Vector4 Prim, Env, Fog, Blend, Fill;
        public uint Geo, BlendFlags, Cycle, Kind;
        public Vector4 Misc, FogParams;
        public Vector4 T0a, T0b; public int T0Mask, T0MaskT, T0Flags, T0Valid;
        public Vector4 T1a, T1b; public int T1Mask, T1MaskT, T1Flags, T1Valid;
    }

    private const uint BfFogCycle = 1, BfAlphaCompare = 2, BfCvgCutout = 4, BfFill = 8, BfCopy = 16;
    private enum BlendKind { Opaque, Alpha, Additive }

    private sealed class Target
    {
        public uint Address;
        public int Width, Height, Scale;
        /// <summary>Widescreen: extra N64 pixels on each side of the 4:3 image (0 = off).</summary>
        public int Pad;
        public int FullWidth => Width + 2 * Pad;
        public VkImage Color, Depth;
        public DeviceMemory ColorMem, DepthMem;
        public ImageView ColorView, DepthView;
        public ImageLayout ColorLayout = ImageLayout.Undefined, DepthLayout = ImageLayout.Undefined;
        public bool PendingDepthClear = true, Fresh = true;
        // Copy of the colour image for draws that read this framebuffer as a texture.
        public VkImage Snap; public DeviceMemory SnapMem; public ImageView SnapView; public bool SnapValid;
        public uint DepthAddress;
        public long LastUsed;
    }

    private sealed class GpuTexture
    {
        public VkImage Image; public DeviceMemory Memory; public ImageView View; public long LastUsed;
    }

    private sealed class Slot
    {
        public VkBuffer Vertices, Matrices, States, Staging;
        public DeviceMemory VerticesMem, MatricesMem, StatesMem, StagingMem;
        public void* VerticesPtr, MatricesPtr, StatesPtr, StagingPtr;
        public ulong VerticesCap, MatricesCap, StatesCap, StagingCap;
        public DescriptorPool Pool;
        public DescriptorSet Set0;
        public List<GpuTexture> DeferredDelete = [];
    }

    private readonly VulkanContext _ctx;
    private readonly Vk _vk;
    private readonly Device _device;
    private readonly DescriptorSetLayout _set0Layout, _set1Layout;
    private readonly PipelineLayout _layout;
    private readonly ShaderModule _vert, _frag;
    private readonly Pipeline[] _pipelines = new Pipeline[3];
    private readonly Sampler _nearest;
    private readonly Slot[] _slots;
    private readonly Dictionary<(uint, int), Target> _targets = [];
    private readonly Dictionary<ulong, GpuTexture> _textures = [];
    private GpuTexture _white = null!;
    private long _renderNumber;
    private const Format ColorFormat = Format.R8G8B8A8Unorm, DepthFormat = Format.D32Sfloat;

    /// <summary>Resolution multiplier for N64 framebuffers (0 = fit the window height).</summary>
    public int ResolutionScale { get; set; }
    public int ActiveScale { get; private set; } = 1;

    public N64Renderer(VulkanContext ctx)
    {
        _ctx = ctx;
        _vk = ctx.Vk;
        _device = ctx.Device;
        var asm = typeof(N64Renderer).Assembly;
        _vert = ctx.CreateShaderModule(ShaderLibrary.Load(asm, "N64.Video.Shaders.n64.vert.spv"));
        _frag = ctx.CreateShaderModule(ShaderLibrary.Load(asm, "N64.Video.Shaders.n64.frag.spv"));

        var b0 = stackalloc DescriptorSetLayoutBinding[2];
        b0[0] = new DescriptorSetLayoutBinding { Binding = 0, DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.VertexBit };
        b0[1] = new DescriptorSetLayoutBinding { Binding = 1, DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit };
        var i0 = new DescriptorSetLayoutCreateInfo { SType = StructureType.DescriptorSetLayoutCreateInfo, BindingCount = 2, PBindings = b0 };
        VulkanContext.Check(_vk.CreateDescriptorSetLayout(_device, in i0, null, out _set0Layout), "set0 layout");
        var b1 = stackalloc DescriptorSetLayoutBinding[2];
        b1[0] = new DescriptorSetLayoutBinding { Binding = 0, DescriptorType = DescriptorType.CombinedImageSampler, DescriptorCount = 1, StageFlags = ShaderStageFlags.FragmentBit };
        b1[1] = new DescriptorSetLayoutBinding { Binding = 1, DescriptorType = DescriptorType.CombinedImageSampler, DescriptorCount = 1, StageFlags = ShaderStageFlags.FragmentBit };
        var i1 = new DescriptorSetLayoutCreateInfo { SType = StructureType.DescriptorSetLayoutCreateInfo, BindingCount = 2, PBindings = b1 };
        VulkanContext.Check(_vk.CreateDescriptorSetLayout(_device, in i1, null, out _set1Layout), "set1 layout");
        var layouts = stackalloc DescriptorSetLayout[2] { _set0Layout, _set1Layout };
        var push = new PushConstantRange { StageFlags = ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit, Offset = 0, Size = 16 };
        var li = new PipelineLayoutCreateInfo
        {
            SType = StructureType.PipelineLayoutCreateInfo, SetLayoutCount = 2, PSetLayouts = layouts, PushConstantRangeCount = 1, PPushConstantRanges = &push,
        };
        VulkanContext.Check(_vk.CreatePipelineLayout(_device, in li, null, out _layout), "pipeline layout");

        var si = new SamplerCreateInfo
        {
            SType = StructureType.SamplerCreateInfo, MagFilter = Filter.Nearest, MinFilter = Filter.Nearest,
            AddressModeU = SamplerAddressMode.ClampToEdge, AddressModeV = SamplerAddressMode.ClampToEdge, AddressModeW = SamplerAddressMode.ClampToEdge,
        };
        VulkanContext.Check(_vk.CreateSampler(_device, in si, null, out _nearest), "sampler");

        for (int k = 0; k < 3; k++) _pipelines[k] = CreatePipeline((BlendKind)k);

        _slots = new Slot[VulkanContext.FramesInFlight];
        for (int s = 0; s < _slots.Length; s++) _slots[s] = CreateSlot();
        CreateWhite();
    }

    // ================================================================== resources
    private Slot CreateSlot()
    {
        var slot = new Slot();
        var sizes = stackalloc DescriptorPoolSize[2];
        sizes[0] = new DescriptorPoolSize { Type = DescriptorType.StorageBuffer, DescriptorCount = 8 };
        sizes[1] = new DescriptorPoolSize { Type = DescriptorType.CombinedImageSampler, DescriptorCount = 16384 };
        var pi = new DescriptorPoolCreateInfo { SType = StructureType.DescriptorPoolCreateInfo, MaxSets = 8192, PoolSizeCount = 2, PPoolSizes = sizes };
        VulkanContext.Check(_vk.CreateDescriptorPool(_device, in pi, null, out slot.Pool), "descriptor pool");
        return slot;
    }

    private static void Grow(VulkanContext ctx, ref VkBuffer buf, ref DeviceMemory mem, ref void* ptr, ref ulong cap, ulong need, BufferUsageFlags usage)
    {
        if (cap >= need && buf.Handle != 0) return;
        ulong size = Math.Max(need, Math.Max(cap * 2, 1 << 16));
        if (buf.Handle != 0)
        {
            ctx.Vk.UnmapMemory(ctx.Device, mem);
            ctx.Vk.DestroyBuffer(ctx.Device, buf, null);
            ctx.Vk.FreeMemory(ctx.Device, mem, null);
        }
        (buf, mem) = ctx.CreateBuffer(size, usage, MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit);
        ptr = ctx.Map(mem);
        cap = size;
    }

    private void CreateWhite()
    {
        _white = CreateTexture(1, 1);
        uint px = 0xFFFFFFFF;
        var (sb, sm) = _ctx.CreateBuffer(4, BufferUsageFlags.TransferSrcBit, MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit);
        *(uint*)_ctx.Map(sm) = px;
        _ctx.ImmediateSubmit(cmd =>
        {
            _ctx.CmdImageBarrier(cmd, _white.Image, ImageLayout.Undefined, ImageLayout.TransferDstOptimal);
            var copy = new BufferImageCopy { ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1), ImageExtent = new Extent3D(1, 1, 1) };
            _vk.CmdCopyBufferToImage(cmd, sb, _white.Image, ImageLayout.TransferDstOptimal, 1, &copy);
            _ctx.CmdImageBarrier(cmd, _white.Image, ImageLayout.TransferDstOptimal, ImageLayout.ShaderReadOnlyOptimal);
        });
        _vk.UnmapMemory(_device, sm);
        _vk.DestroyBuffer(_device, sb, null);
        _vk.FreeMemory(_device, sm, null);
    }

    private GpuTexture CreateTexture(int w, int h)
    {
        var (img, mem) = _ctx.CreateImage((uint)w, (uint)h, Format.R8G8B8A8Unorm, ImageUsageFlags.SampledBit | ImageUsageFlags.TransferDstBit);
        return new GpuTexture { Image = img, Memory = mem, View = _ctx.CreateImageView(img, Format.R8G8B8A8Unorm, ImageAspectFlags.ColorBit) };
    }

    /// <summary>Widescreen output aspect (e.g. 16/9); 4:3 or less = off. Screen-sized targets get side padding the
    /// 3D scene extends into; 2D stays in the centre 4:3 area.</summary>
    public float WideAspect { get; set; }

    /// <summary>Side padding (N64 pixels per side) for a colour image of this width.</summary>
    public int PadFor(int width)
    {
        float a = Math.Min(WideAspect, 32f / 9f);
        if (a <= 4f / 3f + 0.01f || width < 280) return 0;
        return (int)MathF.Round(width * (a * 0.75f - 1f) / 2f);
    }

    private Target GetTarget(in TargetInfo info)
    {
        int scale = ActiveScale;
        int pad = PadFor(info.Width);
        if (_targets.TryGetValue((info.Address, info.Width), out var t) && t.Height >= info.Height && t.Scale == scale && t.Pad == pad)
        {
            t.DepthAddress = info.DepthAddress;
            return t;
        }
        if (t != null) DestroyTarget(t);
        t = new Target { Address = info.Address, Width = info.Width, Height = Math.Max(info.Height, t?.Height ?? 0), Scale = scale, Pad = pad, DepthAddress = info.DepthAddress };
        uint w = (uint)(t.FullWidth * scale), h = (uint)(t.Height * scale);
        (t.Color, t.ColorMem) = _ctx.CreateImage(w, h, ColorFormat,
            ImageUsageFlags.ColorAttachmentBit | ImageUsageFlags.TransferSrcBit | ImageUsageFlags.TransferDstBit | ImageUsageFlags.SampledBit);
        t.ColorView = _ctx.CreateImageView(t.Color, ColorFormat, ImageAspectFlags.ColorBit);
        (t.Depth, t.DepthMem) = _ctx.CreateImage(w, h, DepthFormat, ImageUsageFlags.DepthStencilAttachmentBit | ImageUsageFlags.TransferDstBit);
        t.DepthView = _ctx.CreateImageView(t.Depth, DepthFormat, ImageAspectFlags.DepthBit);
        _targets[(info.Address, info.Width)] = t;
        return t;
    }

    private void DestroyTarget(Target t)
    {
        _ctx.WaitIdle();
        _vk.DestroyImageView(_device, t.ColorView, null); _vk.DestroyImage(_device, t.Color, null); _vk.FreeMemory(_device, t.ColorMem, null);
        _vk.DestroyImageView(_device, t.DepthView, null); _vk.DestroyImage(_device, t.Depth, null); _vk.FreeMemory(_device, t.DepthMem, null);
        if (t.Snap.Handle != 0) { _vk.DestroyImageView(_device, t.SnapView, null); _vk.DestroyImage(_device, t.Snap, null); _vk.FreeMemory(_device, t.SnapMem, null); }
        _targets.Remove((t.Address, t.Width));
        if (ReferenceEquals(_lastPresented, t)) _lastPresented = null;
    }

    // ================================================================== pipelines
    private Pipeline CreatePipeline(BlendKind kind)
    {
        var entry = (byte*)Marshal.StringToHGlobalAnsi("main");
        try
        {
            var stages = stackalloc PipelineShaderStageCreateInfo[2];
            stages[0] = new PipelineShaderStageCreateInfo { SType = StructureType.PipelineShaderStageCreateInfo, Stage = ShaderStageFlags.VertexBit, Module = _vert, PName = entry };
            stages[1] = new PipelineShaderStageCreateInfo { SType = StructureType.PipelineShaderStageCreateInfo, Stage = ShaderStageFlags.FragmentBit, Module = _frag, PName = entry };
            var binding = new VertexInputBindingDescription { Binding = 0, Stride = (uint)sizeof(GpuVertex), InputRate = VertexInputRate.Vertex };
            var attrs = stackalloc VertexInputAttributeDescription[6];
            attrs[0] = new VertexInputAttributeDescription { Location = 0, Binding = 0, Format = Format.R32G32B32Sfloat, Offset = 0 };
            attrs[1] = new VertexInputAttributeDescription { Location = 1, Binding = 0, Format = Format.R32Uint, Offset = 12 };
            attrs[2] = new VertexInputAttributeDescription { Location = 2, Binding = 0, Format = Format.R32G32B32A32Sfloat, Offset = 16 };
            attrs[3] = new VertexInputAttributeDescription { Location = 3, Binding = 0, Format = Format.R32G32Sfloat, Offset = 32 };
            attrs[4] = new VertexInputAttributeDescription { Location = 4, Binding = 0, Format = Format.R32Sfloat, Offset = 40 };
            attrs[5] = new VertexInputAttributeDescription { Location = 5, Binding = 0, Format = Format.R32Uint, Offset = 44 };
            var vi = new PipelineVertexInputStateCreateInfo
            {
                SType = StructureType.PipelineVertexInputStateCreateInfo, VertexBindingDescriptionCount = 1, PVertexBindingDescriptions = &binding,
                VertexAttributeDescriptionCount = 6, PVertexAttributeDescriptions = attrs,
            };
            var ia = new PipelineInputAssemblyStateCreateInfo { SType = StructureType.PipelineInputAssemblyStateCreateInfo, Topology = PrimitiveTopology.TriangleList };
            var vp = new PipelineViewportStateCreateInfo { SType = StructureType.PipelineViewportStateCreateInfo, ViewportCount = 1, ScissorCount = 1 };
            var rs = new PipelineRasterizationStateCreateInfo
            {
                SType = StructureType.PipelineRasterizationStateCreateInfo, PolygonMode = PolygonMode.Fill, CullMode = CullModeFlags.None,
                FrontFace = FrontFace.CounterClockwise, LineWidth = 1,
            };
            var ms = new PipelineMultisampleStateCreateInfo { SType = StructureType.PipelineMultisampleStateCreateInfo, RasterizationSamples = SampleCountFlags.Count1Bit };
            var ds = new PipelineDepthStencilStateCreateInfo
            {
                SType = StructureType.PipelineDepthStencilStateCreateInfo, DepthTestEnable = true, DepthWriteEnable = true, DepthCompareOp = CompareOp.LessOrEqual,
            };
            var att = new PipelineColorBlendAttachmentState
            {
                ColorWriteMask = ColorComponentFlags.RBit | ColorComponentFlags.GBit | ColorComponentFlags.BBit | ColorComponentFlags.ABit,
            };
            switch (kind)
            {
                case BlendKind.Alpha:
                    att.BlendEnable = true;
                    att.SrcColorBlendFactor = BlendFactor.SrcAlpha; att.DstColorBlendFactor = BlendFactor.OneMinusSrcAlpha; att.ColorBlendOp = BlendOp.Add;
                    att.SrcAlphaBlendFactor = BlendFactor.One; att.DstAlphaBlendFactor = BlendFactor.Zero; att.AlphaBlendOp = BlendOp.Add;
                    break;
                case BlendKind.Additive:
                    att.BlendEnable = true;
                    att.SrcColorBlendFactor = BlendFactor.SrcAlpha; att.DstColorBlendFactor = BlendFactor.One; att.ColorBlendOp = BlendOp.Add;
                    att.SrcAlphaBlendFactor = BlendFactor.Zero; att.DstAlphaBlendFactor = BlendFactor.One; att.AlphaBlendOp = BlendOp.Add;
                    break;
            }
            var cb = new PipelineColorBlendStateCreateInfo { SType = StructureType.PipelineColorBlendStateCreateInfo, AttachmentCount = 1, PAttachments = &att };
            var dyn = stackalloc DynamicState[7] { DynamicState.Viewport, DynamicState.Scissor, DynamicState.DepthTestEnable, DynamicState.DepthWriteEnable,
                DynamicState.DepthCompareOp, DynamicState.DepthBiasEnable, DynamicState.DepthBias };
            var dy = new PipelineDynamicStateCreateInfo { SType = StructureType.PipelineDynamicStateCreateInfo, DynamicStateCount = 7, PDynamicStates = dyn };
            var colorFormat = ColorFormat;
            var ri = new PipelineRenderingCreateInfo
            {
                SType = StructureType.PipelineRenderingCreateInfo, ColorAttachmentCount = 1, PColorAttachmentFormats = &colorFormat, DepthAttachmentFormat = DepthFormat,
            };
            var info = new GraphicsPipelineCreateInfo
            {
                SType = StructureType.GraphicsPipelineCreateInfo, PNext = &ri, StageCount = 2, PStages = stages, PVertexInputState = &vi,
                PInputAssemblyState = &ia, PViewportState = &vp, PRasterizationState = &rs, PMultisampleState = &ms, PDepthStencilState = &ds,
                PColorBlendState = &cb, PDynamicState = &dy, Layout = _layout,
            };
            VulkanContext.Check(_vk.CreateGraphicsPipelines(_device, default, 1, in info, null, out var p), "n64 pipeline");
            return p;
        }
        finally { Marshal.FreeHGlobal((IntPtr)entry); }
    }

    // ================================================================== state translation
    private static (uint Flags, BlendKind Blend) BlendFor(in DrawState s)
    {
        int cycle = (int)((s.OtherModeH >> 20) & 3);
        uint ml = s.OtherModeL;
        if (cycle == 3) return (BfFill, BlendKind.Opaque);
        uint flags = 0;
        if ((ml & 3) == 1 || (ml & 3) == 3) flags |= BfAlphaCompare;
        if (cycle == 2) return (flags | BfCopy, BlendKind.Opaque);
        uint p0 = (ml >> 30) & 3, a0 = (ml >> 26) & 3, m0 = (ml >> 22) & 3, b0 = (ml >> 18) & 3;
        uint p1 = (ml >> 28) & 3, a1 = (ml >> 24) & 3, m1 = (ml >> 20) & 3, b1 = (ml >> 16) & 3;
        uint p = p0, a = a0, m = m0, b = b0;
        if (cycle == 1)
        {
            if (p0 == 3 && m0 == 0) flags |= BfFogCycle;
            p = p1; a = a1; m = m1; b = b1;
        }
        bool forceBlend = (ml & 0x4000) != 0;
        var blend = BlendKind.Opaque;
        if (p == 0 && m == 1)
        {
            if (b == 0 && (forceBlend || a != 0 || (ml & 0x40) != 0)) blend = BlendKind.Alpha; // 1 - A
            else if (b == 2) blend = BlendKind.Additive;
            else if (b == 0 && a == 0) blend = forceBlend ? BlendKind.Alpha : BlendKind.Opaque;
        }
        else if (p == 1 && m == 0 && b == 0) blend = BlendKind.Alpha;
        if (blend == BlendKind.Opaque && (ml & 0x2000) != 0) flags |= BfCvgCutout; // alpha as coverage (cutouts)
        return (flags, blend);
    }

    private static GpuState ToGpu(in DrawState s, uint blendFlags, int kind, int scale)
    {
        var g = new GpuState
        {
            Comb0 = (uint)(s.Combine >> 32), Comb1 = (uint)s.Combine, ModeH = s.OtherModeH, ModeL = s.OtherModeL,
            Prim = s.PrimColor, Env = s.EnvColor, Fog = s.FogColor, Blend = s.BlendColor, Fill = s.FillColor,
            Geo = s.GeometryMode, BlendFlags = blendFlags, Cycle = (s.OtherModeH >> 20) & 3, Kind = (uint)kind,
            Misc = new Vector4(s.PrimLodFrac, s.ConvertK.X, s.ConvertK.Y, 0), FogParams = new Vector4(s.Fog, 0, 0),
        };
        Tex(s.Tex0, out g.T0a, out g.T0b, out g.T0Mask, out g.T0MaskT, out g.T0Flags, out g.T0Valid);
        Tex(s.Tex1, out g.T1a, out g.T1b, out g.T1Mask, out g.T1MaskT, out g.T1Flags, out g.T1Valid);
        if (s.Tex0.FramebufferAddress != 0) g.T0Valid = Math.Max(1, scale);
        if (s.Tex1.FramebufferAddress != 0) g.T1Valid = Math.Max(1, scale);
        return g;
    }

    private static void Tex(in TextureBinding t, out Vector4 a, out Vector4 b, out int ms, out int mt, out int flags, out int valid)
    {
        a = new Vector4(t.Sl, t.Tl, t.ShiftScaleS == 0 ? 1 : t.ShiftScaleS, t.ShiftScaleT == 0 ? 1 : t.ShiftScaleT);
        b = new Vector4(t.ClampMaxS, t.ClampMaxT, Math.Max(1, t.Width), Math.Max(1, t.Height));
        ms = t.MaskS; mt = t.MaskT;
        flags = t.ClampS | (t.ClampT << 1) | (t.MirrorS << 2) | (t.MirrorT << 3);
        valid = t.TextureId >= 0 ? 1 : 0;
    }

    // ================================================================== rendering
    /// <summary>Renders a recorded frame into its GPU targets with the given matrices (same count as
    /// frame.Matrices; interpolated or not). Records into the frame's command buffer.</summary>
    public void Render(VulkanFrame vf, DrawFrame frame, ReadOnlySpan<MatrixPair> matrices, ReadOnlySpan<DrawState> stateOverride = default)
        => RenderInto(vf.CommandBuffer, _slots[vf.FrameIndex], vf.Extent.Height, frame, matrices, stateOverride);

    private Slot? _offscreenSlot;

    /// <summary>Draws a frame that was superseded before it could be shown (several graphics tasks in one field):
    /// its draws can target offscreen buffers that later frames read (MM's pause background). Synchronous, own
    /// resources, nothing presented.</summary>
    public void RenderOffscreen(DrawFrame frame, uint windowHeight)
    {
        _offscreenSlot ??= CreateSlot();
        var mats = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(frame.Matrices).ToArray();
        _ctx.ImmediateSubmit(cmd => RenderInto(cmd, _offscreenSlot, windowHeight, frame, mats, default));
    }

    private void RenderInto(CommandBuffer cmd, Slot slot, uint windowHeight, DrawFrame frame, ReadOnlySpan<MatrixPair> matrices, ReadOnlySpan<DrawState> stateOverride)
    {
        _renderNumber++;
        foreach (var d in slot.DeferredDelete) DestroyTexture(d);
        slot.DeferredDelete.Clear();
        _vk.ResetDescriptorPool(_device, slot.Pool, 0);

        int scale = ResolutionScale > 0 ? ResolutionScale : Math.Clamp((int)windowHeight / 240, 1, 8);
        ActiveScale = scale;

        // Upload geometry, matrices and states.
        var verts = CollectionsMarshal.AsSpan(frame.Vertices);
        ulong vbytes = (ulong)(Math.Max(1, verts.Length) * sizeof(GpuVertex));
        Grow(_ctx, ref slot.Vertices, ref slot.VerticesMem, ref slot.VerticesPtr, ref slot.VerticesCap, vbytes, BufferUsageFlags.VertexBufferBit);
        verts.CopyTo(new Span<GpuVertex>(slot.VerticesPtr, verts.Length));

        ulong mbytes = (ulong)(Math.Max(1, matrices.Length) * sizeof(GpuMatrix));
        Grow(_ctx, ref slot.Matrices, ref slot.MatricesMem, ref slot.MatricesPtr, ref slot.MatricesCap, mbytes, BufferUsageFlags.StorageBufferBit);
        var gm = new Span<GpuMatrix>(slot.MatricesPtr, matrices.Length);
        for (int i = 0; i < matrices.Length; i++)
            gm[i] = new GpuMatrix { Mv = matrices[i].ModelView, Proj = matrices[i].Projection, VpScale = matrices[i].VpScale, VpTrans = matrices[i].VpTrans };

        int stateCount = frame.States.Count;
        ulong sbytes = (ulong)(Math.Max(1, stateCount) * sizeof(GpuState));
        Grow(_ctx, ref slot.States, ref slot.StatesMem, ref slot.StatesPtr, ref slot.StatesCap, sbytes, BufferUsageFlags.StorageBufferBit);
        var gs = new Span<GpuState>(slot.StatesPtr, stateCount);
        var blends = new BlendKind[stateCount];
        for (int i = 0; i < stateCount; i++)
        {
            var st = stateOverride.IsEmpty ? frame.States[i] : stateOverride[i];
            var (flags, blend) = BlendFor(st);
            blends[i] = blend;
            gs[i] = ToGpu(st, flags, 0, scale);
            if (st.Tex0.FramebufferAddress != 0) { int p = PadFor(st.Tex0.FramebufferWidth); gs[i].T0a.X -= p; gs[i].T0b.Z += 2 * p; }
            if (st.Tex1.FramebufferAddress != 0) { int p = PadFor(st.Tex1.FramebufferWidth); gs[i].T1a.X -= p; gs[i].T1b.Z += 2 * p; }
        }
        ExtendFullWidthRects(frame, new Span<GpuVertex>(slot.VerticesPtr, verts.Length), stateOverride);
        ComputeHudShifts(frame, new Span<GpuVertex>(slot.VerticesPtr, verts.Length), matrices);
        foreach (var call in frame.Calls)
            if (call.Kind == DrawKind.FillRect) { gs[call.StateIndex].BlendFlags |= BfFill; gs[call.StateIndex].Fill = frame.Vertices.Count > call.FirstVertex ? frame.Vertices[call.FirstVertex].Color : gs[call.StateIndex].Fill; }

        // Set 0: matrices + states (rebuilt every render; buffers may have grown).
        var l0 = _set0Layout;
        var a0 = new DescriptorSetAllocateInfo { SType = StructureType.DescriptorSetAllocateInfo, DescriptorPool = slot.Pool, DescriptorSetCount = 1, PSetLayouts = &l0 };
        VulkanContext.Check(_vk.AllocateDescriptorSets(_device, in a0, out slot.Set0), "set0");
        var bi = stackalloc DescriptorBufferInfo[2];
        bi[0] = new DescriptorBufferInfo { Buffer = slot.Matrices, Offset = 0, Range = mbytes };
        bi[1] = new DescriptorBufferInfo { Buffer = slot.States, Offset = 0, Range = sbytes };
        var w = stackalloc WriteDescriptorSet[2];
        w[0] = new WriteDescriptorSet { SType = StructureType.WriteDescriptorSet, DstSet = slot.Set0, DstBinding = 0, DescriptorCount = 1, DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = &bi[0] };
        w[1] = new WriteDescriptorSet { SType = StructureType.WriteDescriptorSet, DstSet = slot.Set0, DstBinding = 1, DescriptorCount = 1, DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = &bi[1] };
        _vk.UpdateDescriptorSets(_device, 2, w, 0, null);

        UploadTextures(cmd, slot, frame);

        // Draw.
        Target? current = null;
        var vb = slot.Vertices; ulong vbOffset = 0;
        var set1Cache = new Dictionary<(ulong, ulong), DescriptorSet>();
        foreach (var t in _targets.Values) t.SnapValid = false;
        var pushData = stackalloc float[4];
        for (int callIndex = 0; callIndex < frame.Calls.Count; callIndex++)
        {
            var call = frame.Calls[callIndex];
            var info = frame.Targets[call.Target];
            if (call.Kind == DrawKind.ClearDepth)
            {
                foreach (var t in _targets.Values)
                    if (t.DepthAddress == info.Address && t.Address != info.Address)
                    {
                        if (ReferenceEquals(t, current)) ClearDepthInPass(cmd, t);
                        else t.PendingDepthClear = true;
                    }
                continue;
            }
            if (call.VertexCount == 0) continue;
            if (callIndex >= DebugSkipFrom && callIndex <= DebugSkipTo) continue;
            var target = GetTarget(info);
            target.LastUsed = _renderNumber;
            if (!ReferenceEquals(target, current))
            {
                if (current != null) _vk.CmdEndRendering(cmd);
                BeginTarget(cmd, target);
                current = target;
                _vk.CmdBindVertexBuffers(cmd, 0, 1, in vb, in vbOffset);
                var s0 = slot.Set0;
                _vk.CmdBindDescriptorSets(cmd, PipelineBindPoint.Graphics, _layout, 0, 1, &s0, 0, null);
            }
            var state = stateOverride.IsEmpty ? frame.States[call.StateIndex] : stateOverride[call.StateIndex];
            for (int ti = 0; ti < 2; ti++)
            {
                ref readonly var tb = ref ti == 0 ? ref state.Tex0 : ref state.Tex1;
                if (tb.FramebufferAddress == 0) continue;
                var srcT = FindByAddress(tb.FramebufferAddress, tb.FramebufferWidth);
                if (srcT == null || srcT.SnapValid) continue;
                _vk.CmdEndRendering(cmd);
                Snapshot(cmd, srcT);
                BeginTarget(cmd, target);
            }
            target.SnapValid = false; // this draw changes the target: later reads need a new snapshot
            var blend = call.Kind == DrawKind.FillRect ? BlendKind.Opaque : blends[call.StateIndex];
            _vk.CmdBindPipeline(cmd, PipelineBindPoint.Graphics, _pipelines[(int)blend]);
            bool depthTest = call.DepthTest && call.Kind == DrawKind.Triangles;
            _vk.CmdSetDepthTestEnable(cmd, depthTest);
            _vk.CmdSetDepthWriteEnable(cmd, call.DepthWrite && call.Kind == DrawKind.Triangles);
            _vk.CmdSetDepthCompareOp(cmd, CompareOp.LessOrEqual);
            _vk.CmdSetDepthBiasEnable(cmd, call.Decal);
            _vk.CmdSetDepthBias(cmd, call.Decal ? -2f : 0f, 0, call.Decal ? -2f : 0f);
            int sc = target.Scale;
            var scis = state.Scissor;
            if (scis.Z <= scis.X || scis.W <= scis.Y) scis = new Vector4(0, 0, target.Width, target.Height);
            // Widescreen: a scissor spanning the whole 4:3 width opens up to the padded width.
            if (target.Pad > 0 && scis.X <= 0 && scis.Z >= target.Width) { scis.X = -target.Pad; scis.Z = target.Width + target.Pad; }
            float hudShift = callIndex < _hudShift.Count ? _hudShift[callIndex] : 0;
            if (hudShift != 0 && !(scis.X <= -target.Pad && scis.Z >= target.Width + target.Pad)) { scis.X += hudShift; scis.Z += hudShift; }
            scis.X += target.Pad; scis.Z += target.Pad;
            int fw = target.FullWidth * sc;
            int sx = Math.Clamp((int)(scis.X * sc), 0, fw), sy = Math.Clamp((int)(scis.Y * sc), 0, target.Height * sc);
            int ex = Math.Clamp((int)MathF.Ceiling(scis.Z * sc), sx, fw), ey = Math.Clamp((int)MathF.Ceiling(scis.W * sc), sy, target.Height * sc);
            var rect = new Rect2D(new Offset2D(sx, sy), new Extent2D((uint)(ex - sx), (uint)(ey - sy)));
            _vk.CmdSetScissor(cmd, 0, 1, in rect);
            var v0 = ViewFor(frame, state.Tex0); var v1 = ViewFor(frame, state.Tex1);
            var key = (v0.Handle, v1.Handle);
            if (!set1Cache.TryGetValue(key, out var set1)) set1Cache[key] = set1 = TextureSet(slot, v0, v1);
            _vk.CmdBindDescriptorSets(cmd, PipelineBindPoint.Graphics, _layout, 1, 1, &set1, 0, null);
            ((uint*)pushData)[0] = (uint)call.StateIndex;
            pushData[1] = target.Pad + hudShift;
            pushData[2] = target.FullWidth; pushData[3] = target.Height;
            _vk.CmdPushConstants(cmd, _layout, ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit, 0, 16, pushData);
            _vk.CmdDraw(cmd, (uint)call.VertexCount, 1, (uint)call.FirstVertex, 0);
            if (target.Pad > 0 && _blankSidesAfter.Contains(callIndex))
            {
                var black = new ClearAttachment { AspectMask = ImageAspectFlags.ColorBit, ColorAttachment = 0, ClearValue = new ClearValue(new ClearColorValue(0, 0, 0, 1)) };
                uint ph = (uint)(target.Height * sc), pw = (uint)(target.Pad * sc);
                var sides = stackalloc ClearRect[2];
                sides[0] = new ClearRect(new Rect2D(new Offset2D(0, 0), new Extent2D(pw, ph)), 0, 1);
                sides[1] = new ClearRect(new Rect2D(new Offset2D((target.Pad + target.Width) * sc, 0), new Extent2D(pw, ph)), 0, 1);
                _vk.CmdClearAttachments(cmd, 1, &black, 2, sides);
            }
        }
        if (current != null) _vk.CmdEndRendering(cmd);
    }

    /// <summary>Widescreen: screen-space rectangles covering the whole 4:3 width (clears, fades, framebuffer copies)
    /// are stretched over the side padding, texture coordinates extrapolated. Rectangles showing an ordinary image
    /// (pre-rendered backgrounds, title art) stay 4:3: there is no picture beyond their edges.</summary>
    private void ExtendFullWidthRects(DrawFrame frame, Span<GpuVertex> gv, ReadOnlySpan<DrawState> stateOverride)
    {
        _blankSidesAfter.Clear();
        if (WideAspect <= 4f / 3f + 0.01f) return;
        for (int ci = 0; ci < frame.Calls.Count; ci++)
        {
            var call = frame.Calls[ci];
            if (call.Kind == DrawKind.ClearDepth || call.VertexCount < 3) continue;
            var info = frame.Targets[call.Target];
            int pad = PadFor(info.Width);
            if (pad == 0) continue;
            var span = gv.Slice(call.FirstVertex, call.VertexCount);
            if ((span[0].Flags & 1) == 0) continue;
            var st = stateOverride.IsEmpty ? frame.States[call.StateIndex] : stateOverride[call.StateIndex];
            bool copyMode = ((st.OtherModeH >> 20) & 3) == 2; // copy mode always outputs the texture
            bool textured = (st.Tex0.TextureId >= 0 && st.Tex0.FramebufferAddress == 0 && (copyMode || CombinerUses(st, 1)))
                         || (st.Tex1.TextureId >= 0 && st.Tex1.FramebufferAddress == 0 && CombinerUses(st, 2));
            float minX = float.MaxValue, maxX = float.MinValue, sAtMin = 0, sAtMax = 0;
            foreach (ref readonly var v in span)
            {
                if (v.Position.X < minX) { minX = v.Position.X; sAtMin = v.St.X; }
                if (v.Position.X > maxX) { maxX = v.Position.X; sAtMax = v.St.X; }
            }
            if (minX > 1.5f || maxX < info.Width - 2f || maxX - minX < 1) continue;
            // A full-screen picture (pre-rendered room): it stays 4:3, and the sides are blanked after it so
            // geometry the game drew before it (normally hidden behind the picture) doesn't show there.
            if (textured) { _blankSidesAfter.Add(ci); continue; }
            float dsdx = (sAtMax - sAtMin) / (maxX - minX);
            float grow = info.Width - maxX; // a 0..319 fill also covers the last column
            foreach (ref var v in span)
            {
                if (v.Position.X <= minX + 0.01f) { v.Position.X -= pad + minX; v.St.X -= (pad + minX) * dsdx; }
                else if (v.Position.X >= maxX - 0.01f) { v.Position.X += pad + grow; v.St.X += (pad + grow) * dsdx; }
            }
        }
    }

    private readonly HashSet<int> _blankSidesAfter = [];

    /// <summary>Widescreen HUD at the screen edges (true) or in the centre 4:3 area (false). The player turns it
    /// off outside gameplay (title and file-select screens are laid out across the whole screen).</summary>
    public bool HudAtEdges { get; set; }

    private readonly List<float> _hudShift = [];

    /// <summary>Widescreen with the HUD at the edges: 2D draws (screen-space rectangles and orthographic 3D such as
    /// the beating heart) on the left half of the 4:3 image move left by the padding, those on the right half
    /// move right. Draws spanning the middle stay, and so does everything drawn inside such a centred panel
    /// afterwards (a text box and its letters, the MM clock and its digits). Full-screen draws are not HUD.</summary>
    private void ComputeHudShifts(DrawFrame frame, Span<GpuVertex> gv, ReadOnlySpan<MatrixPair> matrices)
    {
        _hudShift.Clear();
        for (int i = 0; i < frame.Calls.Count; i++) _hudShift.Add(0);
        if (!HudAtEdges || WideAspect <= 4f / 3f + 0.01f) return;
        var panels = new List<Vector4>();
        // The world camera: the perspective projection most draws use. Small perspective draws with another
        // projection in the top button row are HUD too (the A button and its label are a flipping 3D quad).
        var projCounts = new Dictionary<Matrix4x4, int>();
        Matrix4x4 worldProj = default; int worldCount = 0;
        int menuDraws = 0;
        foreach (var call in frame.Calls)
        {
            if (call.VertexCount == 0 || call.FirstVertex >= gv.Length) continue;
            uint mi = gv[call.FirstVertex].Matrix;
            if (mi == 0 || mi >= matrices.Length || MathF.Abs(matrices[(int)mi].Projection.M34) <= 1e-6f) continue;
            var pr = matrices[(int)mi].Projection;
            int n = projCounts.GetValueOrDefault(pr) + 1;
            projCounts[pr] = n;
            if (n > worldCount) { worldCount = n; worldProj = pr; }
        }
        // The pause screen shows a saved picture of the scene (a full-screen draw from a framebuffer) behind its
        // pages; its top-row buttons sit around the middle and would be pulled apart, so the HUD stays centred
        // while it is open. Gameplay frames do not draw framebuffers full-screen.
        foreach (var call in frame.Calls)
        {
            if (call.Kind == DrawKind.ClearDepth || call.VertexCount < 3) continue;
            var st = frame.States[call.StateIndex];
            if (st.Tex0.FramebufferAddress == 0 && st.Tex1.FramebufferAddress == 0) continue;
            var span = gv.Slice(call.FirstVertex, call.VertexCount);
            if ((span[0].Flags & 1) == 0) continue;
            float lo = float.MaxValue, hi = float.MinValue;
            foreach (ref readonly var v in span) { lo = MathF.Min(lo, v.Position.X); hi = MathF.Max(hi, v.Position.X); }
            if (hi - lo >= frame.Targets[call.Target].Width - 24) menuDraws++;
        }
        if (menuDraws > 0) return;
        for (int ci = 0; ci < frame.Calls.Count; ci++)
        {
            var call = frame.Calls[ci];
            if (call.Kind == DrawKind.ClearDepth || call.VertexCount < 3) continue;
            var info = frame.Targets[call.Target];
            int pad = PadFor(info.Width);
            if (pad == 0) continue;
            var span = gv.Slice(call.FirstVertex, call.VertexCount);
            float minX = float.MaxValue, maxX = float.MinValue, minY = float.MaxValue, maxY = float.MinValue;
            bool hud = true, perspectiveHud = false;
            foreach (ref readonly var v in span)
            {
                float sx, sy;
                if ((v.Flags & 1) != 0) { sx = v.Position.X; sy = v.Position.Y; }
                else
                {
                    if (v.Matrix == 0 || v.Matrix >= matrices.Length) { hud = false; break; }
                    var m = matrices[(int)v.Matrix];
                    if (MathF.Abs(m.Projection.M34) > 1e-6f)
                    {
                        if (m.Projection == worldProj) { hud = false; break; } // the 3D world
                        perspectiveHud = true;
                    }
                    var clip = Vector4.Transform(Vector4.Transform(new Vector4(v.Position, 1), m.ModelView), m.Projection);
                    float w = MathF.Abs(clip.W) > 1e-6f ? clip.W : 1;
                    sx = clip.X / w * m.VpScale.X + m.VpTrans.X;
                    sy = m.VpTrans.Y - clip.Y / w * m.VpScale.Y;
                }
                minX = MathF.Min(minX, sx); maxX = MathF.Max(maxX, sx); minY = MathF.Min(minY, sy); maxY = MathF.Max(maxY, sy);
            }
            if (!hud || minX > maxX) continue;
            if (perspectiveHud && (maxY > 70 || maxX - minX > 100)) continue; // 3D menus (pause panels) are not HUD
            float mid = info.Width / 2f;
            if (maxX - minX >= info.Width - 24) continue; // full-screen: fades, backgrounds, letterbox bars
            bool inPanel = false;
            foreach (var p in panels)
                if (minX >= p.X - 2 && maxX <= p.Z + 2 && minY >= p.Y - 16 && maxY <= p.W + 16) { inPanel = true; break; }
            if (inPanel) continue;
            if (minX < mid - 8 && maxX > mid + 8) { panels.Add(new Vector4(minX, minY, maxX, maxY)); continue; }
            if (maxX <= mid + 8) _hudShift[ci] = -pad;
            else if (minX >= mid - 8) _hudShift[ci] = pad;
        }
    }
    // ZELDA64_SKIP_CALLS=first-last: don't draw those calls (bisecting rendering glitches).
    private static readonly (int, int) DebugSkip = Environment.GetEnvironmentVariable("ZELDA64_SKIP_CALLS") is { } sk && sk.Split('-') is [var s0, var s1] ? (int.Parse(s0), int.Parse(s1)) : (-1, -2);
    private static int DebugSkipFrom => DebugSkip.Item1;
    private static int DebugSkipTo => DebugSkip.Item2;

    /// <summary>Whether the colour combiner reads TEXEL0 (1) or TEXEL1 (2) in the cycles in use.</summary>
    private static bool CombinerUses(in DrawState s, int texel)
    {
        uint hi = (uint)(s.Combine >> 32), lo = (uint)s.Combine;
        bool C(uint a, uint b, uint c, uint d) => a == texel || b == texel || c == texel || c == texel + 7 || d == texel;
        bool A(uint a, uint b, uint c, uint d) => a == texel || b == texel || c == texel || d == texel;
        bool used = C((hi >> 20) & 0xF, (lo >> 28) & 0xF, (hi >> 15) & 0x1F, (lo >> 15) & 7)
                 || A((hi >> 12) & 7, (lo >> 12) & 7, (hi >> 9) & 7, (lo >> 9) & 7);
        if (((s.OtherModeH >> 20) & 3) == 1)
            used |= C((hi >> 5) & 0xF, (lo >> 24) & 0xF, hi & 0x1F, (lo >> 6) & 7)
                 || A((lo >> 21) & 7, (lo >> 3) & 7, (lo >> 18) & 7, lo & 7);
        return used;
    }

    private void ClearDepthInPass(CommandBuffer cmd, Target t)
    {
        var att = new ClearAttachment { AspectMask = ImageAspectFlags.DepthBit, ClearValue = new ClearValue(depthStencil: new ClearDepthStencilValue(1, 0)) };
        var rect = new ClearRect(new Rect2D(new Offset2D(0, 0), new Extent2D((uint)(t.FullWidth * t.Scale), (uint)(t.Height * t.Scale))), 0, 1);
        _vk.CmdClearAttachments(cmd, 1, &att, 1, &rect);
    }

    private void BeginTarget(CommandBuffer cmd, Target t)
    {
        if (t.ColorLayout != ImageLayout.ColorAttachmentOptimal)
        {
            _ctx.CmdImageBarrier(cmd, t.Color, t.ColorLayout, ImageLayout.ColorAttachmentOptimal);
            t.ColorLayout = ImageLayout.ColorAttachmentOptimal;
        }
        if (t.DepthLayout != ImageLayout.DepthAttachmentOptimal)
        {
            _ctx.CmdImageBarrier(cmd, t.Depth, t.DepthLayout, ImageLayout.DepthAttachmentOptimal, ImageAspectFlags.DepthBit);
            t.DepthLayout = ImageLayout.DepthAttachmentOptimal;
        }
        var color = new RenderingAttachmentInfo
        {
            SType = StructureType.RenderingAttachmentInfo, ImageView = t.ColorView, ImageLayout = ImageLayout.ColorAttachmentOptimal,
            LoadOp = t.Fresh ? AttachmentLoadOp.Clear : AttachmentLoadOp.Load, StoreOp = AttachmentStoreOp.Store,
            ClearValue = new ClearValue(new ClearColorValue(0, 0, 0, 1)),
        };
        var depth = new RenderingAttachmentInfo
        {
            SType = StructureType.RenderingAttachmentInfo, ImageView = t.DepthView, ImageLayout = ImageLayout.DepthAttachmentOptimal,
            LoadOp = t.PendingDepthClear || t.Fresh ? AttachmentLoadOp.Clear : AttachmentLoadOp.Load, StoreOp = AttachmentStoreOp.Store,
            ClearValue = new ClearValue(depthStencil: new ClearDepthStencilValue(1, 0)),
        };
        t.Fresh = false;
        t.PendingDepthClear = false;
        var extent = new Extent2D((uint)(t.FullWidth * t.Scale), (uint)(t.Height * t.Scale));
        var ri = new RenderingInfo
        {
            SType = StructureType.RenderingInfo, RenderArea = new Rect2D(new Offset2D(0, 0), extent), LayerCount = 1,
            ColorAttachmentCount = 1, PColorAttachments = &color, PDepthAttachment = &depth,
        };
        _vk.CmdBeginRendering(cmd, in ri);
        var viewport = new Viewport(0, 0, extent.Width, extent.Height, 0, 1);
        _vk.CmdSetViewport(cmd, 0, 1, in viewport);
    }

    private DescriptorSet TextureSet(Slot slot, ImageView view0, ImageView view1)
    {
        var l1 = _set1Layout;
        var ai = new DescriptorSetAllocateInfo { SType = StructureType.DescriptorSetAllocateInfo, DescriptorPool = slot.Pool, DescriptorSetCount = 1, PSetLayouts = &l1 };
        VulkanContext.Check(_vk.AllocateDescriptorSets(_device, in ai, out var set), "set1");
        var ii = stackalloc DescriptorImageInfo[2];
        ii[0] = new DescriptorImageInfo { Sampler = _nearest, ImageView = view0, ImageLayout = ImageLayout.ShaderReadOnlyOptimal };
        ii[1] = new DescriptorImageInfo { Sampler = _nearest, ImageView = view1, ImageLayout = ImageLayout.ShaderReadOnlyOptimal };
        var w = stackalloc WriteDescriptorSet[2];
        w[0] = new WriteDescriptorSet { SType = StructureType.WriteDescriptorSet, DstSet = set, DstBinding = 0, DescriptorCount = 1, DescriptorType = DescriptorType.CombinedImageSampler, PImageInfo = &ii[0] };
        w[1] = new WriteDescriptorSet { SType = StructureType.WriteDescriptorSet, DstSet = set, DstBinding = 1, DescriptorCount = 1, DescriptorType = DescriptorType.CombinedImageSampler, PImageInfo = &ii[1] };
        _vk.UpdateDescriptorSets(_device, 2, w, 0, null);
        return set;
    }

    private ImageView ViewFor(DrawFrame frame, in TextureBinding b)
    {
        if (b.FramebufferAddress != 0)
        {
            var t = FindByAddress(b.FramebufferAddress, b.FramebufferWidth);
            return t != null && t.Snap.Handle != 0 ? t.SnapView : _white.View;
        }
        return ViewFor(frame, b.TextureId);
    }

    private Target? FindByAddress(uint address, int width)
    {
        if (width > 0) return _targets.TryGetValue((address, width), out var exact) && !exact.Fresh ? exact : null;
        foreach (var t in _targets.Values) if (t.Address == address && !t.Fresh) return t;
        return null;
    }

    /// <summary>Copies a target's colour image into its snapshot (outside a render pass).</summary>
    private void Snapshot(CommandBuffer cmd, Target t)
    {
        uint w = (uint)(t.FullWidth * t.Scale), h = (uint)(t.Height * t.Scale);
        if (t.Snap.Handle == 0)
        {
            (t.Snap, t.SnapMem) = _ctx.CreateImage(w, h, ColorFormat, ImageUsageFlags.SampledBit | ImageUsageFlags.TransferDstBit);
            t.SnapView = _ctx.CreateImageView(t.Snap, ColorFormat, ImageAspectFlags.ColorBit);
            _ctx.CmdImageBarrier(cmd, t.Snap, ImageLayout.Undefined, ImageLayout.ShaderReadOnlyOptimal);
        }
        _ctx.CmdImageBarrier(cmd, t.Color, t.ColorLayout, ImageLayout.TransferSrcOptimal);
        t.ColorLayout = ImageLayout.TransferSrcOptimal;
        _ctx.CmdImageBarrier(cmd, t.Snap, ImageLayout.ShaderReadOnlyOptimal, ImageLayout.TransferDstOptimal);
        var region = new ImageCopy
        {
            SrcSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            DstSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            Extent = new Extent3D(w, h, 1),
        };
        _vk.CmdCopyImage(cmd, t.Color, ImageLayout.TransferSrcOptimal, t.Snap, ImageLayout.TransferDstOptimal, 1, &region);
        _ctx.CmdImageBarrier(cmd, t.Snap, ImageLayout.TransferDstOptimal, ImageLayout.ShaderReadOnlyOptimal);
        t.SnapValid = true;
    }

    private ImageView ViewFor(DrawFrame frame, int id)
    {
        if (id < 0 || id >= frame.Textures.Count) return _white.View;
        return _textures.TryGetValue(frame.Textures[id].Hash, out var t) ? t.View : _white.View;
    }

    private void UploadTextures(CommandBuffer cmd, Slot slot, DrawFrame frame)
    {
        ulong need = 0;
        foreach (var tex in frame.Textures)
            if (!_textures.ContainsKey(tex.Hash)) need += (ulong)tex.Rgba.Length;
        foreach (var tex in frame.Textures)
            if (_textures.TryGetValue(tex.Hash, out var existing)) existing.LastUsed = _renderNumber;
        if (need > 0)
        {
            Grow(_ctx, ref slot.Staging, ref slot.StagingMem, ref slot.StagingPtr, ref slot.StagingCap, need, BufferUsageFlags.TransferSrcBit);
            ulong offset = 0;
            foreach (var tex in frame.Textures)
            {
                if (_textures.ContainsKey(tex.Hash)) continue;
                var g = CreateTexture(tex.Width, tex.Height);
                g.LastUsed = _renderNumber;
                _textures[tex.Hash] = g;
                tex.Rgba.CopyTo(new Span<byte>((byte*)slot.StagingPtr + offset, tex.Rgba.Length));
                _ctx.CmdImageBarrier(cmd, g.Image, ImageLayout.Undefined, ImageLayout.TransferDstOptimal);
                var copy = new BufferImageCopy
                {
                    BufferOffset = offset, ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                    ImageExtent = new Extent3D((uint)tex.Width, (uint)tex.Height, 1),
                };
                _vk.CmdCopyBufferToImage(cmd, slot.Staging, g.Image, ImageLayout.TransferDstOptimal, 1, &copy);
                _ctx.CmdImageBarrier(cmd, g.Image, ImageLayout.TransferDstOptimal, ImageLayout.ShaderReadOnlyOptimal);
                offset += (ulong)tex.Rgba.Length;
                offset = (offset + 15) & ~15UL;
            }
        }
        // Evict textures unused for a while (their last use was at least a full frame-in-flight cycle ago).
        if (_textures.Count > 3000)
        {
            foreach (var (hash, t) in _textures.Where(kv => _renderNumber - kv.Value.LastUsed > 600).ToList())
            {
                _textures.Remove(hash);
                slot.DeferredDelete.Add(t);
            }
        }
    }

    private void DestroyTexture(GpuTexture t)
    {
        _vk.DestroyImageView(_device, t.View, null);
        _vk.DestroyImage(_device, t.Image, null);
        _vk.FreeMemory(_device, t.Memory, null);
    }

    // ================================================================== framebuffer write-back
    private VkImage _wbImage; private DeviceMemory _wbImageMem; private int _wbW, _wbH;
    private VkBuffer _wbBuffer; private DeviceMemory _wbBufferMem; private void* _wbPtr; private ulong _wbCap;

    /// <summary>Copies every colour image the frame drew into back to RDRAM at native size (RGBA5551 or 8888), so
    /// game code that reads its framebuffers (pause-screen backgrounds, CPU effects, framebuffer textures in the
    /// next frame) sees real pixels. Runs after the frame was submitted; waits for the GPU.</summary>
    public void WriteBack(DrawFrame frame, byte[] rdram, IReadOnlyCollection<uint>? only = null)
    {
        foreach (var info in frame.Targets)
        {
            if (only != null && !only.Contains(info.Address)) continue;
            if (!_targets.TryGetValue((info.Address, info.Width), out var t) || t.Fresh) continue;
            if (info.Address == info.DepthAddress && info.Address != 0) continue;
            int w = t.Width, h = Math.Min(t.Height, 240);
            int bpp = info.Size == 3 ? 4 : 2;
            if (info.Address + (ulong)(w * h * bpp) > (ulong)rdram.Length || w <= 0 || h <= 0) continue;
            var px = ReadPixels(t, w, h);
            uint a = info.Address;
            for (int i = 0; i < w * h; i++)
            {
                uint c = px[i]; // R8G8B8A8 little-endian: R in the low byte
                uint r = c & 0xFF, g = (c >> 8) & 0xFF, b = (c >> 16) & 0xFF;
                if (bpp == 2)
                {
                    ushort v = (ushort)(((r >> 3) << 11) | ((g >> 3) << 6) | ((b >> 3) << 1) | 1);
                    rdram[a] = (byte)(v >> 8); rdram[a + 1] = (byte)v;
                    a += 2;
                }
                else
                {
                    rdram[a] = (byte)r; rdram[a + 1] = (byte)g; rdram[a + 2] = (byte)b; rdram[a + 3] = 0xFF;
                    a += 4;
                }
            }
        }
    }

    /// <summary>Debugging: the current contents of the GPU target for an N64 colour image, at native size
    /// (RGBA8 little-endian per pixel), or null when there is none.</summary>
    public (int Width, int Height, uint[] Pixels)? ReadTarget(uint address)
    {
        var t = FindByAddress(address, 0);
        if (t == null) return null;
        int w = t.Width, h = Math.Min(t.Height, 240);
        return (w, h, ReadPixels(t, w, h).ToArray());
    }

    /// <summary>Scales a target's 4:3 area down to native size and reads it back (waits for the GPU).</summary>
    private ReadOnlySpan<uint> ReadPixels(Target src, int w, int h)
    {
            EnsureWriteBackResources(w, h);
            _ctx.ImmediateSubmit(cmd =>
            {
                _ctx.CmdImageBarrier(cmd, src.Color, src.ColorLayout, ImageLayout.TransferSrcOptimal);
                src.ColorLayout = ImageLayout.TransferSrcOptimal;
                _ctx.CmdImageBarrier(cmd, _wbImage, ImageLayout.Undefined, ImageLayout.TransferDstOptimal);
                var blit = new ImageBlit
                {
                    SrcSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                    DstSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                };
                blit.SrcOffsets[0] = new Offset3D(src.Pad * src.Scale, 0, 0);
                blit.SrcOffsets[1] = new Offset3D((src.Pad + w) * src.Scale, h * src.Scale, 1);
                blit.DstOffsets[0] = new Offset3D(0, 0, 0);
                blit.DstOffsets[1] = new Offset3D(w, h, 1);
                _vk.CmdBlitImage(cmd, src.Color, ImageLayout.TransferSrcOptimal, _wbImage, ImageLayout.TransferDstOptimal, 1, &blit, Filter.Linear);
                _ctx.CmdImageBarrier(cmd, _wbImage, ImageLayout.TransferDstOptimal, ImageLayout.TransferSrcOptimal);
                var copy = new BufferImageCopy
                {
                    ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                    ImageExtent = new Extent3D((uint)w, (uint)h, 1),
                };
                _vk.CmdCopyImageToBuffer(cmd, _wbImage, ImageLayout.TransferSrcOptimal, _wbBuffer, 1, &copy);
            });
            return new ReadOnlySpan<uint>(_wbPtr, w * h);
    }

    /// <summary>Whether the frame samples a framebuffer it also draws into (a copy-and-filter pass). Such a frame
    /// must be drawn exactly once: drawing it again feeds its own output back in (repeated blurring turns the
    /// image into a flat colour while the game is busy and sends no new frames).</summary>
    public static bool ReadsOwnTargets(DrawFrame frame)
    {
        HashSet<(uint, int)>? read = null;
        foreach (var st in frame.States)
        {
            if (st.Tex0.FramebufferAddress != 0) (read ??= []).Add((st.Tex0.FramebufferAddress, st.Tex0.FramebufferWidth));
            if (st.Tex1.FramebufferAddress != 0) (read ??= []).Add((st.Tex1.FramebufferAddress, st.Tex1.FramebufferWidth));
        }
        if (read == null) return false;
        foreach (var call in frame.Calls)
            if (call.Kind != DrawKind.ClearDepth && call.VertexCount > 0 && read.Contains((frame.Targets[call.Target].Address, frame.Targets[call.Target].Width))) return true;
        return false;
    }

    /// <summary>The pause-screen capture of MM and OoT: the frame copies its framebuffer into z-buffer memory and
    /// filters its own framebuffer (coverage). The game doesn't show it; drawing it once is enough.</summary>
    public bool IsPauseCapture(DrawFrame frame) => ReadsOwnTargets(frame) && FramebufferCaptures(frame).Count > 0;

    /// <summary>Targets this frame copied a framebuffer into that live in another image's z-buffer memory: the
    /// pause-screen capture of MM and OoT. The game processes that copy on the CPU afterwards (filtering, then
    /// drawing it in strips), so it has to reach RDRAM.</summary>
    public List<uint> FramebufferCaptures(DrawFrame frame)
    {
        var list = new List<uint>();
        foreach (var call in frame.Calls)
        {
            if (call.Kind == DrawKind.ClearDepth) continue;
            var st = frame.States[call.StateIndex];
            if (st.Tex0.FramebufferAddress == 0 && st.Tex1.FramebufferAddress == 0) continue;
            uint addr = frame.Targets[call.Target].Address;
            if (list.Contains(addr)) continue;
            bool isDepth = false;
            foreach (var t in frame.Targets) if (t.DepthAddress == addr && t.Address != addr) isDepth = true;
            foreach (var t in _targets.Values) if (t.DepthAddress == addr && t.Address != addr) isDepth = true;
            if (isDepth) list.Add(addr);
        }
        return list;
    }

    private void EnsureWriteBackResources(int w, int h)
    {
        if (_wbImage.Handle == 0 || _wbW != w || _wbH != h)
        {
            if (_wbImage.Handle != 0) { _ctx.WaitIdle(); _vk.DestroyImage(_device, _wbImage, null); _vk.FreeMemory(_device, _wbImageMem, null); }
            (_wbImage, _wbImageMem) = _ctx.CreateImage((uint)w, (uint)h, ColorFormat, ImageUsageFlags.TransferDstBit | ImageUsageFlags.TransferSrcBit);
            _wbW = w; _wbH = h;
        }
        ulong need = (ulong)(w * h * 4);
        if (_wbBuffer.Handle == 0 || _wbCap < need)
        {
            if (_wbBuffer.Handle != 0) { _vk.UnmapMemory(_device, _wbBufferMem); _vk.DestroyBuffer(_device, _wbBuffer, null); _vk.FreeMemory(_device, _wbBufferMem, null); }
            (_wbBuffer, _wbBufferMem) = _ctx.CreateBuffer(need, BufferUsageFlags.TransferDstBit, MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit | MemoryPropertyFlags.HostCachedBit);
            _wbPtr = _ctx.Map(_wbBufferMem);
            _wbCap = need;
        }
    }

    /// <summary>The GPU target for an N64 framebuffer address (the one the VI shows), if it was ever drawn.</summary>
    public bool HasTarget(uint address, int width) => FindTarget(address, width) != null;

    private Target? FindTarget(uint viOrigin, int width)
    {
        Target? best = null;
        foreach (var t in _targets.Values)
        {
            if (t.Fresh) continue;
            uint size = (uint)(t.Width * t.Height * 2);
            if (viOrigin >= t.Address && viOrigin < t.Address + size + 0x2000 && (width == 0 || t.Width == width))
                if (best == null || t.Address > best.Address) best = t;
        }
        return best;
    }

    /// <summary>Blits the target holding <paramref name="viOrigin"/> to the swapchain image, letterboxed to 4:3
    /// (or <paramref name="aspect"/>). Returns false when there is nothing to show yet.</summary>
    private Target? _lastPresented;

    public bool Present(VulkanFrame vf, uint viOrigin, int width, float aspect = 4f / 3f, DrawFrame? latest = null)
    {
        // Prefer the framebuffer the newest frame drew into (the game shows it at the next VI swap anyway);
        // fall back to what the VI points at.
        Target? t = null;
        if (latest != null)
        {
            int best = -1, bestVerts = 0;
            var perTarget = new int[latest.Targets.Count];
            foreach (var call in latest.Calls) if (call.Kind != DrawKind.ClearDepth) perTarget[call.Target] += Math.Max(1, call.VertexCount);
            for (int i = 0; i < perTarget.Length; i++)
                if (perTarget[i] > bestVerts && latest.Targets[i].Width == width) { bestVerts = perTarget[i]; best = i; }
            if (best >= 0) _targets.TryGetValue((latest.Targets[best].Address, latest.Targets[best].Width), out t);
        }
        // A frame that filters its own framebuffer (pause-screen capture) is one the game doesn't swap to the
        // screen: keep showing the previous image while the CPU processes the capture.
        if (latest != null && _lastPresented != null && IsPauseCapture(latest)) t = _lastPresented;
        t ??= FindTarget(viOrigin, width);
        _lastPresented = t;
        if (t == null) return false;
        var cmd = vf.CommandBuffer;
        _ctx.CmdImageBarrier(cmd, t.Color, t.ColorLayout, ImageLayout.TransferSrcOptimal);
        t.ColorLayout = ImageLayout.TransferSrcOptimal;
        _ctx.Transition(vf, ImageLayout.TransferDstOptimal);
        float ew = vf.Extent.Width, eh = vf.Extent.Height;
        aspect *= (float)t.FullWidth / t.Width;
        float w = Math.Min(ew, eh * aspect), h = w / aspect;
        int x0 = (int)((ew - w) / 2), y0 = (int)((eh - h) / 2);
        var blit = new ImageBlit
        {
            SrcSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            DstSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
        };
        blit.SrcOffsets[0] = new Offset3D(0, 0, 0);
        blit.SrcOffsets[1] = new Offset3D(t.FullWidth * t.Scale, Math.Min(t.Height, 240) * t.Scale, 1);
        blit.DstOffsets[0] = new Offset3D(x0, y0, 0);
        blit.DstOffsets[1] = new Offset3D(x0 + (int)w, y0 + (int)h, 1);
        _vk.CmdBlitImage(cmd, t.Color, ImageLayout.TransferSrcOptimal, vf.Image, ImageLayout.TransferDstOptimal, 1, &blit, Filter.Linear);
        _ctx.Transition(vf, ImageLayout.ColorAttachmentOptimal);
        return true;
    }

    public void Dispose()
    {
        _ctx.WaitIdle();
        foreach (var t in _targets.Values.ToList()) DestroyTarget(t);
        foreach (var t in _textures.Values) DestroyTexture(t);
        DestroyTexture(_white);
        foreach (var s in _offscreenSlot == null ? _slots : [.. _slots, _offscreenSlot])
        {
            foreach (var d in s.DeferredDelete) DestroyTexture(d);
            void Free(VkBuffer b, DeviceMemory m) { if (b.Handle != 0) { _vk.UnmapMemory(_device, m); _vk.DestroyBuffer(_device, b, null); _vk.FreeMemory(_device, m, null); } }
            Free(s.Vertices, s.VerticesMem); Free(s.Matrices, s.MatricesMem); Free(s.States, s.StatesMem); Free(s.Staging, s.StagingMem);
            _vk.DestroyDescriptorPool(_device, s.Pool, null);
        }
        if (_wbImage.Handle != 0) { _vk.DestroyImage(_device, _wbImage, null); _vk.FreeMemory(_device, _wbImageMem, null); }
        if (_wbBuffer.Handle != 0) { _vk.UnmapMemory(_device, _wbBufferMem); _vk.DestroyBuffer(_device, _wbBuffer, null); _vk.FreeMemory(_device, _wbBufferMem, null); }
        foreach (var p in _pipelines) _vk.DestroyPipeline(_device, p, null);
        _vk.DestroySampler(_device, _nearest, null);
        _vk.DestroyPipelineLayout(_device, _layout, null);
        _vk.DestroyDescriptorSetLayout(_device, _set0Layout, null);
        _vk.DestroyDescriptorSetLayout(_device, _set1Layout, null);
        _vk.DestroyShaderModule(_device, _vert, null);
        _vk.DestroyShaderModule(_device, _frag, null);
    }
}
