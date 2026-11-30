// Adapted from Echoes of Weyard (forgotten893), GPL-3.0
using System.Runtime.InteropServices;
using Silk.NET.Core.Native;
using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.KHR;
using SkiaSharp;
using VkBuffer = Silk.NET.Vulkan.Buffer;
using VkImage = Silk.NET.Vulkan.Image;
using VkSemaphore = Silk.NET.Vulkan.Semaphore;

namespace Zelda64.Platform;

/// <summary>
/// One frame being recorded: <see cref="CommandBuffer"/> is already begun, the swapchain image is cleared to
/// <see cref="VulkanContext.ClearColor"/> and in <see cref="Layout"/> (ColorAttachmentOptimal at first). A renderer
/// that changes the image's layout must record it with <see cref="VulkanContext.Transition(VulkanFrame, ImageLayout)"/>
/// (or set <see cref="Layout"/>) so <see cref="VulkanContext.EndFrame"/> knows where it is.
/// </summary>
public sealed class VulkanFrame
{
    public CommandBuffer CommandBuffer { get; internal set; }
    public VkImage Image { get; internal set; }
    public ImageView ImageView { get; internal set; }
    public Extent2D Extent { get; internal set; }
    public Format Format { get; internal set; }
    /// <summary>Frame-in-flight slot, 0 .. <see cref="VulkanContext.FramesInFlight"/>-1. Per-frame resources
    /// (uniform buffers, staging) indexed by this are free to reuse once BeginFrame returned.</summary>
    public int FrameIndex { get; internal set; }
    /// <summary>Swapchain image index.</summary>
    public uint ImageIndex { get; internal set; }
    public ImageLayout Layout { get; set; }
    /// <summary>Frames begun since start.</summary>
    public long Number { get; internal set; }
}

/// <summary>
/// Vulkan on an SDL window (Silk.NET): instance with SDL's surface extensions (+ VK_LAYER_KHRONOS_validation when
/// ZELDA64_VKDEBUG=1), discrete GPU preferred, one graphics+present queue, Vulkan 1.3 dynamic rendering and
/// synchronization2 enabled, a B8G8R8A8_UNORM swapchain (colours pass through unchanged, as in Echoes of Weyard),
/// VSync on = FIFO, off = MAILBOX if offered else IMMEDIATE (switchable at runtime), 2 frames in flight, swapchain
/// rebuilt on resize / out-of-date. Exposes the device and helpers so the N64 renderer can build its own pipelines
/// and render targets, and <see cref="RequestCapture"/> to save the next presented image as PNG.
/// </summary>
public sealed unsafe class VulkanContext : IDisposable
{
    public const int FramesInFlight = 2;

    private readonly GameWindow _window;
    public Vk Vk { get; }
    public Instance Instance { get; }
    public PhysicalDevice PhysicalDevice { get; }
    public Device Device { get; }
    public Queue Queue { get; }
    public uint QueueFamily { get; }
    public KhrSurface KhrSurface { get; }
    public KhrSwapchain KhrSwapchain { get; }
    public SurfaceKHR Surface { get; }
    public CommandPool CommandPool { get; }
    public PhysicalDeviceProperties Properties { get; }
    public PhysicalDeviceMemoryProperties MemoryProperties { get; }
    public string GpuName { get; }
    public string DriverDescription { get; }
    public bool ValidationEnabled { get; }

    private SwapchainKHR _swapchain;
    private VkImage[] _images = [];
    private ImageView[] _views = [];
    private VkSemaphore[] _renderFinished = [];   // one per swapchain image (safe reuse after present)
    public Format SwapchainFormat { get; private set; }
    public ColorSpaceKHR SwapchainColorSpace { get; private set; }
    public Extent2D SwapchainExtent { get; private set; }
    public PresentModeKHR PresentMode { get; private set; }
    public int SwapchainImageCount => _images.Length;
    public PresentModeKHR[] SupportedPresentModes { get; private set; } = [];

    private readonly CommandBuffer[] _cmds = new CommandBuffer[FramesInFlight];
    private readonly VkSemaphore[] _imageAvailable = new VkSemaphore[FramesInFlight];
    private readonly Fence[] _fences = new Fence[FramesInFlight];
    private readonly VulkanFrame[] _frames = [new(), new()];
    private int _frameIndex;
    private long _frameNumber;
    private bool _dirty = true, _vsync;
    private (int W, int H) _createdForWindow;   // window pixel size the swapchain was made for
    private VulkanFrame? _current;
    private PresentModeKHR? _loggedMode;

    private string? _capturePath;
    private VkBuffer _captureBuffer;
    private DeviceMemory _captureMemory;
    private ulong _captureSize;

    /// <summary>The swapchain image is cleared to this at the start of each frame.</summary>
    public ClearColorValue ClearColor { get; set; } = new(0f, 0f, 0f, 1f);

    /// <summary>Raised after the swapchain was (re)created (new extent / format / image count).</summary>
    public event Action? SwapchainRecreated;

    /// <summary>Raised after a capture was written (path).</summary>
    public event Action<string>? CaptureSaved;

    /// <summary>VSync on = FIFO; off = MAILBOX (or IMMEDIATE). The swapchain is rebuilt at the next frame.</summary>
    public bool VSync
    {
        get => _vsync;
        set { if (value == _vsync) return; _vsync = value; _dirty = true; }
    }

    public VulkanContext(GameWindow window, string appName = "Zelda64", bool vsync = true)
    {
        _window = window;
        _vsync = vsync;
        Vk = Vk.GetApi();

        // ---- instance: SDL's surface extensions (+ portability enumeration on MoltenVK), validation on request ----
        uint count = 0;
        byte** names = Sdl3.SDL_Vulkan_GetInstanceExtensions(&count);
        if (names == null) throw new InvalidOperationException("SDL_Vulkan_GetInstanceExtensions: " + Sdl3.Error);
        var extensions = new List<string>();
        for (int i = 0; i < count; i++) extensions.Add(Marshal.PtrToStringAnsi((nint)names[i])!);
        var available = InstanceExtensions();
        bool portability = available.Contains("VK_KHR_portability_enumeration");
        if (portability) extensions.Add("VK_KHR_portability_enumeration");
        var layers = new List<string>();
        if (Environment.GetEnvironmentVariable("ZELDA64_VKDEBUG") == "1")
        {
            if (InstanceLayers().Contains("VK_LAYER_KHRONOS_validation")) { layers.Add("VK_LAYER_KHRONOS_validation"); ValidationEnabled = true; }
            else Log.Warn("Vulkan: ZELDA64_VKDEBUG=1 but VK_LAYER_KHRONOS_validation is not installed");
        }
        uint loaderVersion = 0;
        Vk.EnumerateInstanceVersion(ref loaderVersion);
        var appNamePtr = (byte*)SilkMarshal.StringToPtr(appName);
        var app = new ApplicationInfo
        {
            SType = StructureType.ApplicationInfo, PApplicationName = appNamePtr, PEngineName = appNamePtr,
            ApiVersion = Vk.Version13,
        };
        var extPtr = (byte**)SilkMarshal.StringArrayToPtr(extensions);
        var layerPtr = layers.Count > 0 ? (byte**)SilkMarshal.StringArrayToPtr(layers) : null;
        var instanceInfo = new InstanceCreateInfo
        {
            SType = StructureType.InstanceCreateInfo, PApplicationInfo = &app,
            EnabledExtensionCount = (uint)extensions.Count, PpEnabledExtensionNames = extPtr,
            EnabledLayerCount = (uint)layers.Count, PpEnabledLayerNames = layerPtr,
            Flags = portability ? InstanceCreateFlags.EnumeratePortabilityBitKhr : 0,
        };
        Check(Vk.CreateInstance(in instanceInfo, null, out var instance), "vkCreateInstance");
        Instance = instance;
        SilkMarshal.Free((nint)extPtr);
        if (layerPtr != null) SilkMarshal.Free((nint)layerPtr);
        SilkMarshal.Free((nint)appNamePtr);
        if (!Vk.TryGetInstanceExtension(Instance, out KhrSurface khrSurface)) throw new InvalidOperationException("VK_KHR_surface missing");
        KhrSurface = khrSurface;

        ulong surfaceHandle;
        if (!Sdl3.SDL_Vulkan_CreateSurface(window.Handle, Instance.Handle, null, &surfaceHandle))
            throw new InvalidOperationException("SDL_Vulkan_CreateSurface: " + Sdl3.Error);
        Surface = new SurfaceKHR(surfaceHandle);

        // ---- GPU: discrete first, then integrated, ...; needs a graphics queue that presents and Vulkan 1.3 ----
        uint gpuCount = 0;
        Vk.EnumeratePhysicalDevices(Instance, &gpuCount, null);
        if (gpuCount == 0) throw new InvalidOperationException("no Vulkan GPU");
        var gpus = new PhysicalDevice[gpuCount];
        fixed (PhysicalDevice* p = gpus) Vk.EnumeratePhysicalDevices(Instance, &gpuCount, p);
        var described = new List<string>();
        PhysicalDevice chosen = default;
        uint family = 0;
        int bestRank = int.MaxValue;
        foreach (var gpu in gpus)
        {
            Vk.GetPhysicalDeviceProperties(gpu, out var pr);
            string name = Marshal.PtrToStringAnsi((nint)pr.DeviceName) ?? "?";
            described.Add($"{name} ({pr.DeviceType}, Vulkan {VersionString(pr.ApiVersion)})");
            if (pr.ApiVersion < Vk.Version13 || !DeviceExtensions(gpu).Contains(KhrSwapchain.ExtensionName)) continue;
            int rank = pr.DeviceType switch
            {
                PhysicalDeviceType.DiscreteGpu => 0, PhysicalDeviceType.IntegratedGpu => 1, PhysicalDeviceType.VirtualGpu => 2, _ => 3,
            };
            if (rank >= bestRank) continue;
            uint familyCount = 0;
            Vk.GetPhysicalDeviceQueueFamilyProperties(gpu, &familyCount, null);
            var families = new QueueFamilyProperties[familyCount];
            fixed (QueueFamilyProperties* p = families) Vk.GetPhysicalDeviceQueueFamilyProperties(gpu, &familyCount, p);
            for (uint f = 0; f < familyCount; f++)
            {
                KhrSurface.GetPhysicalDeviceSurfaceSupport(gpu, f, Surface, out var present);
                if ((families[f].QueueFlags & QueueFlags.GraphicsBit) == 0 || !present) continue;
                chosen = gpu; family = f; bestRank = rank;
                break;
            }
        }
        if (bestRank == int.MaxValue)
            throw new InvalidOperationException("no Vulkan 1.3 GPU can present to the window: " + string.Join("; ", described));
        PhysicalDevice = chosen;
        QueueFamily = family;
        Vk.GetPhysicalDeviceProperties(PhysicalDevice, out var props);
        Properties = props;
        GpuName = Marshal.PtrToStringAnsi((nint)props.DeviceName) ?? "?";
        Vk.GetPhysicalDeviceMemoryProperties(PhysicalDevice, out var memProps);
        MemoryProperties = memProps;

        // driver name / info (VkPhysicalDeviceDriverProperties, core 1.2)
        var driverProps = new PhysicalDeviceDriverProperties { SType = StructureType.PhysicalDeviceDriverProperties };
        var props2 = new PhysicalDeviceProperties2 { SType = StructureType.PhysicalDeviceProperties2, PNext = &driverProps };
        Vk.GetPhysicalDeviceProperties2(PhysicalDevice, &props2);
        string driverName = Marshal.PtrToStringAnsi((nint)driverProps.DriverName) ?? "";
        string driverInfo = Marshal.PtrToStringAnsi((nint)driverProps.DriverInfo) ?? "";
        DriverDescription = $"{driverName} {driverInfo}".Trim() + $" (driverVersion {DriverVersionString(props.VendorID, props.DriverVersion)}, id {driverProps.DriverID})";

        // ---- device: swapchain + dynamic rendering + synchronization2 + useful core features where offered ----
        var supported13 = new PhysicalDeviceVulkan13Features { SType = StructureType.PhysicalDeviceVulkan13Features };
        var supported2 = new PhysicalDeviceFeatures2 { SType = StructureType.PhysicalDeviceFeatures2, PNext = &supported13 };
        Vk.GetPhysicalDeviceFeatures2(PhysicalDevice, &supported2);
        if (!supported13.DynamicRendering) throw new InvalidOperationException($"{GpuName}: Vulkan 1.3 dynamic rendering not supported");
        var have = supported2.Features;
        var enable13 = new PhysicalDeviceVulkan13Features
        {
            SType = StructureType.PhysicalDeviceVulkan13Features, DynamicRendering = true,
            Synchronization2 = supported13.Synchronization2, Maintenance4 = supported13.Maintenance4,
        };
        var enable = new PhysicalDeviceFeatures2
        {
            SType = StructureType.PhysicalDeviceFeatures2, PNext = &enable13,
            Features = new PhysicalDeviceFeatures
            {
                SamplerAnisotropy = have.SamplerAnisotropy, FillModeNonSolid = have.FillModeNonSolid,
                IndependentBlend = have.IndependentBlend, DualSrcBlend = have.DualSrcBlend, LogicOp = have.LogicOp,
                DepthClamp = have.DepthClamp, DepthBiasClamp = have.DepthBiasClamp, ShaderInt16 = have.ShaderInt16,
                FragmentStoresAndAtomics = have.FragmentStoresAndAtomics, WideLines = have.WideLines,
            },
        };
        EnabledFeatures = enable.Features;
        var deviceExtensions = new List<string> { KhrSwapchain.ExtensionName };
        if (DeviceExtensions(PhysicalDevice).Contains("VK_KHR_portability_subset")) deviceExtensions.Add("VK_KHR_portability_subset");
        float priority = 1;
        var queueInfo = new DeviceQueueCreateInfo { SType = StructureType.DeviceQueueCreateInfo, QueueFamilyIndex = QueueFamily, QueueCount = 1, PQueuePriorities = &priority };
        var devExt = (byte**)SilkMarshal.StringArrayToPtr(deviceExtensions);
        var deviceInfo = new DeviceCreateInfo
        {
            SType = StructureType.DeviceCreateInfo, PNext = &enable, QueueCreateInfoCount = 1, PQueueCreateInfos = &queueInfo,
            EnabledExtensionCount = (uint)deviceExtensions.Count, PpEnabledExtensionNames = devExt,
        };
        Check(Vk.CreateDevice(PhysicalDevice, in deviceInfo, null, out var device), "vkCreateDevice");
        Device = device;
        SilkMarshal.Free((nint)devExt);
        Vk.GetDeviceQueue(Device, QueueFamily, 0, out var queue);
        Queue = queue;
        if (!Vk.TryGetDeviceExtension(Instance, Device, out KhrSwapchain khrSwapchain)) throw new InvalidOperationException("VK_KHR_swapchain missing");
        KhrSwapchain = khrSwapchain;

        // ---- per-frame command buffers and sync ----
        var poolInfo = new CommandPoolCreateInfo { SType = StructureType.CommandPoolCreateInfo, QueueFamilyIndex = QueueFamily, Flags = CommandPoolCreateFlags.ResetCommandBufferBit };
        Check(Vk.CreateCommandPool(Device, in poolInfo, null, out var pool), "vkCreateCommandPool");
        CommandPool = pool;
        var allocInfo = new CommandBufferAllocateInfo { SType = StructureType.CommandBufferAllocateInfo, CommandPool = CommandPool, Level = CommandBufferLevel.Primary, CommandBufferCount = FramesInFlight };
        fixed (CommandBuffer* p = _cmds) Check(Vk.AllocateCommandBuffers(Device, in allocInfo, p), "vkAllocateCommandBuffers");
        var semInfo = new SemaphoreCreateInfo { SType = StructureType.SemaphoreCreateInfo };
        var fenceInfo = new FenceCreateInfo { SType = StructureType.FenceCreateInfo, Flags = FenceCreateFlags.SignaledBit };
        for (int i = 0; i < FramesInFlight; i++)
        {
            Check(Vk.CreateSemaphore(Device, in semInfo, null, out _imageAvailable[i]), "vkCreateSemaphore");
            Check(Vk.CreateFence(Device, in fenceInfo, null, out _fences[i]), "vkCreateFence");
        }

        Log.Info($"Vulkan: GPU \"{GpuName}\" ({props.DeviceType}, vendor {props.VendorID:X4} device {props.DeviceID:X4}), " +
                 $"driver {DriverDescription}, device API {VersionString(props.ApiVersion)}, loader {VersionString(loaderVersion)}, " +
                 $"queue family {QueueFamily}{(ValidationEnabled ? ", validation ON" : "")}");
        if (described.Count > 1) Log.Info("Vulkan: GPUs found: " + string.Join("; ", described));
        CreateSwapchain();
    }

    /// <summary>Core features enabled on the device (only those the GPU supports).</summary>
    public PhysicalDeviceFeatures EnabledFeatures { get; }

    // =====================================================================================================
    // Swapchain
    // =====================================================================================================

    private void CreateSwapchain()
    {
        KhrSurface.GetPhysicalDeviceSurfaceCapabilities(PhysicalDevice, Surface, out var caps);
        uint n = 0;
        KhrSurface.GetPhysicalDeviceSurfaceFormats(PhysicalDevice, Surface, &n, null);
        var formats = new SurfaceFormatKHR[n];
        fixed (SurfaceFormatKHR* p = formats) KhrSurface.GetPhysicalDeviceSurfaceFormats(PhysicalDevice, Surface, &n, p);
        // Plain (non-sRGB) 8-bit: what the games / Skia write is shown unchanged.
        var format = formats.FirstOrDefault(f => f.Format == Format.B8G8R8A8Unorm && f.ColorSpace == ColorSpaceKHR.SpaceSrgbNonlinearKhr,
            formats.FirstOrDefault(f => f.Format == Format.R8G8B8A8Unorm, formats[0]));
        KhrSurface.GetPhysicalDeviceSurfacePresentModes(PhysicalDevice, Surface, &n, null);
        var modes = new PresentModeKHR[n];
        fixed (PresentModeKHR* p = modes) KhrSurface.GetPhysicalDeviceSurfacePresentModes(PhysicalDevice, Surface, &n, p);
        SupportedPresentModes = modes;
        // V-Sync off = IMMEDIATE (what G-Sync/FreeSync setups expect: the driver or the display syncs); MAILBOX only
        // where immediate isn't offered.
        var mode = _vsync ? PresentModeKHR.FifoKhr
            : modes.Contains(PresentModeKHR.ImmediateKhr) ? PresentModeKHR.ImmediateKhr
            : modes.Contains(PresentModeKHR.MailboxKhr) ? PresentModeKHR.MailboxKhr : PresentModeKHR.FifoKhr;
        Extent2D extent;
        if (caps.CurrentExtent.Width != uint.MaxValue) extent = caps.CurrentExtent;
        else
        {
            var (w, h) = _window.PixelSize;
            extent = new Extent2D(Math.Clamp((uint)w, caps.MinImageExtent.Width, caps.MaxImageExtent.Width),
                Math.Clamp((uint)h, caps.MinImageExtent.Height, caps.MaxImageExtent.Height));
        }
        _createdForWindow = _window.PixelSize;
        if (extent.Width == 0 || extent.Height == 0) return;   // minimised: try again later
        uint images = Math.Max(caps.MinImageCount + 1, 3);
        if (caps.MaxImageCount > 0) images = Math.Min(images, caps.MaxImageCount);
        var usage = ImageUsageFlags.ColorAttachmentBit | ImageUsageFlags.TransferDstBit;
        if ((caps.SupportedUsageFlags & ImageUsageFlags.TransferSrcBit) != 0) usage |= ImageUsageFlags.TransferSrcBit;   // captures
        var old = _swapchain;
        var info = new SwapchainCreateInfoKHR
        {
            SType = StructureType.SwapchainCreateInfoKhr, Surface = Surface, MinImageCount = images,
            ImageFormat = format.Format, ImageColorSpace = format.ColorSpace, ImageExtent = extent, ImageArrayLayers = 1,
            ImageUsage = usage, ImageSharingMode = SharingMode.Exclusive,
            PreTransform = caps.CurrentTransform, CompositeAlpha = CompositeAlphaFlagsKHR.OpaqueBitKhr, PresentMode = mode,
            Clipped = true, OldSwapchain = old,
        };
        Check(KhrSwapchain.CreateSwapchain(Device, in info, null, out _swapchain), "vkCreateSwapchainKHR");
        DestroySwapchainResources();
        if (old.Handle != 0) KhrSwapchain.DestroySwapchain(Device, old, null);
        KhrSwapchain.GetSwapchainImages(Device, _swapchain, &n, null);
        _images = new VkImage[n];
        fixed (VkImage* p = _images) KhrSwapchain.GetSwapchainImages(Device, _swapchain, &n, p);
        _views = new ImageView[n];
        _renderFinished = new VkSemaphore[n];
        var semInfo = new SemaphoreCreateInfo { SType = StructureType.SemaphoreCreateInfo };
        for (int i = 0; i < n; i++)
        {
            _views[i] = CreateImageView(_images[i], format.Format, ImageAspectFlags.ColorBit);
            Check(Vk.CreateSemaphore(Device, in semInfo, null, out _renderFinished[i]), "vkCreateSemaphore");
        }
        bool changed = SwapchainFormat != format.Format || _loggedMode != mode;
        SwapchainFormat = format.Format;
        SwapchainColorSpace = format.ColorSpace;
        SwapchainExtent = extent;
        PresentMode = mode;
        _dirty = false;
        string line = $"Vulkan swapchain: {extent.Width}x{extent.Height} {format.Format}/{format.ColorSpace}, {n} images, " +
                      $"present mode {mode} (vsync {(_vsync ? "on" : "off")}; offered: {string.Join(", ", modes)})";
        if (changed) Log.Info(line); else Log.Debug(line);
        _loggedMode = mode;
        SwapchainRecreated?.Invoke();
    }

    private void DestroySwapchainResources()
    {
        foreach (var v in _views) Vk.DestroyImageView(Device, v, null);
        foreach (var s in _renderFinished) Vk.DestroySemaphore(Device, s, null);
        _views = [];
        _renderFinished = [];
        _images = [];
    }

    private long _acquireFailures;

    private void Recreate()
    {
        Vk.DeviceWaitIdle(Device);
        CreateSwapchain();
    }

    /// <summary>Forces a swapchain rebuild at the next frame (e.g. after a window move between displays).</summary>
    public void Invalidate() => _dirty = true;

    // =====================================================================================================
    // Frames
    // =====================================================================================================

    /// <summary>
    /// Starts a frame: waits for this slot's previous frame, acquires a swapchain image, begins the command buffer
    /// and clears the image to <see cref="ClearColor"/> (left in ColorAttachmentOptimal). Returns null when nothing can
    /// be drawn (window minimised); then skip the frame.
    /// </summary>
    public VulkanFrame? BeginFrame()
    {
        if (_current is not null) throw new InvalidOperationException("BeginFrame called twice without EndFrame");
        var (pw, ph) = _window.PixelSize;
        if (pw == 0 || ph == 0) return null;
        if (_dirty || _swapchain.Handle == 0 || (pw, ph) != _createdForWindow) Recreate();
        if (_swapchain.Handle == 0) return null;

        int slot = _frameIndex;
        Vk.WaitForFences(Device, 1, in _fences[slot], true, ulong.MaxValue);
        uint index = 0;
        var r = KhrSwapchain.AcquireNextImage(Device, _swapchain, ulong.MaxValue, _imageAvailable[slot], default, &index);
        if (r == Result.ErrorOutOfDateKhr)
        {
            Recreate();
            if (_swapchain.Handle == 0) return null;
            r = KhrSwapchain.AcquireNextImage(Device, _swapchain, ulong.MaxValue, _imageAvailable[slot], default, &index);
        }
        if (r == Result.SuboptimalKhr) _dirty = true;
        else if (r != Result.Success)
        {
            // Typically a minimised / hidden window whose surface has no size: skip frames quietly.
            if (_acquireFailures++ % 600 == 0) Log.Warn($"vkAcquireNextImageKHR: {r} (window minimised or resizing?)");
            _dirty = true;
            return null;
        }
        _acquireFailures = 0;
        Vk.ResetFences(Device, 1, in _fences[slot]);

        var cmd = _cmds[slot];
        Vk.ResetCommandBuffer(cmd, 0);
        var begin = new CommandBufferBeginInfo { SType = StructureType.CommandBufferBeginInfo, Flags = CommandBufferUsageFlags.OneTimeSubmitBit };
        Check(Vk.BeginCommandBuffer(cmd, in begin), "vkBeginCommandBuffer");

        var frame = _frames[slot];
        frame.CommandBuffer = cmd;
        frame.Image = _images[index];
        frame.ImageView = _views[index];
        frame.Extent = SwapchainExtent;
        frame.Format = SwapchainFormat;
        frame.FrameIndex = slot;
        frame.ImageIndex = index;
        frame.Number = _frameNumber++;
        frame.Layout = ImageLayout.Undefined;
        Transition(frame, ImageLayout.TransferDstOptimal);
        var clear = ClearColor;
        var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);
        Vk.CmdClearColorImage(cmd, frame.Image, ImageLayout.TransferDstOptimal, &clear, 1, &range);
        Transition(frame, ImageLayout.ColorAttachmentOptimal);
        _current = frame;
        return frame;
    }

    /// <summary>Finishes the frame: optional capture copy, transition to present, submit and present.</summary>
    public void EndFrame(VulkanFrame frame)
    {
        if (!ReferenceEquals(frame, _current)) throw new InvalidOperationException("EndFrame with a frame that isn't current");
        _current = null;
        var cmd = frame.CommandBuffer;
        string? capture = _capturePath;
        if (capture is not null)
        {
            _capturePath = null;
            if (!RecordCapture(frame)) capture = null;
        }
        Transition(frame, ImageLayout.PresentSrcKhr);
        Check(Vk.EndCommandBuffer(cmd), "vkEndCommandBuffer");

        int slot = frame.FrameIndex;
        var waitStage = PipelineStageFlags.AllCommandsBit;
        var acquired = _imageAvailable[slot];
        var rendered = _renderFinished[frame.ImageIndex];
        var submit = new SubmitInfo
        {
            SType = StructureType.SubmitInfo, WaitSemaphoreCount = 1, PWaitSemaphores = &acquired, PWaitDstStageMask = &waitStage,
            CommandBufferCount = 1, PCommandBuffers = &cmd, SignalSemaphoreCount = 1, PSignalSemaphores = &rendered,
        };
        Check(Vk.QueueSubmit(Queue, 1, in submit, _fences[slot]), "vkQueueSubmit");
        var swapchain = _swapchain;
        uint index = frame.ImageIndex;
        var present = new PresentInfoKHR
        {
            SType = StructureType.PresentInfoKhr, WaitSemaphoreCount = 1, PWaitSemaphores = &rendered,
            SwapchainCount = 1, PSwapchains = &swapchain, PImageIndices = &index,
        };
        var r = KhrSwapchain.QueuePresent(Queue, in present);
        if (r is Result.ErrorOutOfDateKhr or Result.SuboptimalKhr) _dirty = true;
        else if (r != Result.Success) Log.Warn($"vkQueuePresentKHR: {r}");

        if (capture is not null)
        {
            Vk.WaitForFences(Device, 1, in _fences[slot], true, ulong.MaxValue);
            SaveCapture(capture, frame.Extent, frame.Format);
        }
        _frameIndex = (_frameIndex + 1) % FramesInFlight;
    }

    /// <summary>Records a layout transition of the frame's swapchain image (from its current <see cref="VulkanFrame.Layout"/>).</summary>
    public void Transition(VulkanFrame frame, ImageLayout to)
    {
        if (frame.Layout == to) return;
        CmdImageBarrier(frame.CommandBuffer, frame.Image, frame.Layout, to);
        frame.Layout = to;
    }

    // =====================================================================================================
    // Capture
    // =====================================================================================================

    /// <summary>Saves the next presented swapchain image as a PNG (written synchronously after that frame).</summary>
    public void RequestCapture(string pngPath) => _capturePath = pngPath;

    /// <summary>Hands the next presented frame to <paramref name="onBitmap"/> (the bitmap is only valid during the
    /// call; copy or scale it). Used for thumbnail strips / contact sheets.</summary>
    public void RequestCapture(Action<SKBitmap> onBitmap) { _captureCallback = onBitmap; _capturePath = "<callback>"; }
    private Action<SKBitmap>? _captureCallback;

    private bool RecordCapture(VulkanFrame frame)
    {
        ulong size = (ulong)frame.Extent.Width * frame.Extent.Height * 4;
        if ((_swapUsageHasTransferSrc ??= SwapchainSupportsTransferSrc()) == false) { Log.Warn("Capture: swapchain images can't be copied"); return false; }
        if (_captureSize < size)
        {
            Vk.DeviceWaitIdle(Device);
            if (_captureBuffer.Handle != 0) { Vk.DestroyBuffer(Device, _captureBuffer, null); Vk.FreeMemory(Device, _captureMemory, null); }
            (_captureBuffer, _captureMemory) = CreateBuffer(size, BufferUsageFlags.TransferDstBit,
                MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit);
            _captureSize = size;
        }
        Transition(frame, ImageLayout.TransferSrcOptimal);
        var copy = new BufferImageCopy
        {
            ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            ImageExtent = new Extent3D(frame.Extent.Width, frame.Extent.Height, 1),
        };
        Vk.CmdCopyImageToBuffer(frame.CommandBuffer, frame.Image, ImageLayout.TransferSrcOptimal, _captureBuffer, 1, &copy);
        var barrier = new BufferMemoryBarrier
        {
            SType = StructureType.BufferMemoryBarrier, SrcAccessMask = AccessFlags.TransferWriteBit, DstAccessMask = AccessFlags.HostReadBit,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored, DstQueueFamilyIndex = Vk.QueueFamilyIgnored, Buffer = _captureBuffer, Size = Vk.WholeSize,
        };
        Vk.CmdPipelineBarrier(frame.CommandBuffer, PipelineStageFlags.TransferBit, PipelineStageFlags.HostBit, 0, 0, null, 1, &barrier, 0, null);
        return true;
    }

    private bool? _swapUsageHasTransferSrc;
    private bool SwapchainSupportsTransferSrc()
    {
        KhrSurface.GetPhysicalDeviceSurfaceCapabilities(PhysicalDevice, Surface, out var caps);
        return (caps.SupportedUsageFlags & ImageUsageFlags.TransferSrcBit) != 0;
    }

    private void SaveCapture(string path, Extent2D extent, Format format)
    {
        int w = (int)extent.Width, h = (int)extent.Height;
        void* mapped;
        Check(Vk.MapMemory(Device, _captureMemory, 0, (ulong)w * (ulong)h * 4, 0, &mapped), "vkMapMemory");
        try
        {
            using var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque));
            var src = (uint*)mapped;
            var dst = (uint*)bmp.GetPixels();
            bool rgba = format is Format.R8G8B8A8Unorm or Format.R8G8B8A8Srgb;
            for (long i = 0, n = (long)w * h; i < n; i++)
            {
                uint px = src[i];
                if (rgba) px = (px & 0xFF00FF00) | ((px & 0xFF) << 16) | ((px >> 16) & 0xFF);
                dst[i] = px | 0xFF000000;
            }
            if (_captureCallback is { } cb) { _captureCallback = null; cb(bmp); return; }
            var dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            using var data = bmp.Encode(SKEncodedImageFormat.Png, 100);
            using (var fs = File.Create(path)) data.SaveTo(fs);
            Log.Info($"Capture: {w}x{h} {format} -> {path}");
            CaptureSaved?.Invoke(path);
        }
        catch (Exception e) { Log.Error("Capture failed", e); }
        finally { Vk.UnmapMemory(Device, _captureMemory); }
    }

    // =====================================================================================================
    // Helpers for renderers
    // =====================================================================================================

    /// <summary>A memory type index allowed by <paramref name="typeBits"/> with all of <paramref name="flags"/>.</summary>
    public uint FindMemoryType(uint typeBits, MemoryPropertyFlags flags)
    {
        var mem = MemoryProperties;
        for (int i = 0; i < mem.MemoryTypeCount; i++)
            if ((typeBits & (1u << i)) != 0 && (mem.MemoryTypes[i].PropertyFlags & flags) == flags) return (uint)i;
        throw new InvalidOperationException($"no Vulkan memory type for bits {typeBits:X} with {flags}");
    }

    public DeviceMemory Allocate(MemoryRequirements req, MemoryPropertyFlags flags)
    {
        var info = new MemoryAllocateInfo { SType = StructureType.MemoryAllocateInfo, AllocationSize = req.Size, MemoryTypeIndex = FindMemoryType(req.MemoryTypeBits, flags) };
        Check(Vk.AllocateMemory(Device, in info, null, out var memory), "vkAllocateMemory");
        return memory;
    }

    /// <summary>A buffer with its own memory (bound). Host-visible buffers can be mapped with <see cref="Map"/>.</summary>
    public (VkBuffer Buffer, DeviceMemory Memory) CreateBuffer(ulong size, BufferUsageFlags usage, MemoryPropertyFlags memory)
    {
        var info = new BufferCreateInfo { SType = StructureType.BufferCreateInfo, Size = size, Usage = usage, SharingMode = SharingMode.Exclusive };
        Check(Vk.CreateBuffer(Device, in info, null, out var buffer), "vkCreateBuffer");
        Vk.GetBufferMemoryRequirements(Device, buffer, out var req);
        var mem = Allocate(req, memory);
        Check(Vk.BindBufferMemory(Device, buffer, mem, 0), "vkBindBufferMemory");
        return (buffer, mem);
    }

    /// <summary>A 2D image with its own device-local memory (bound), in Undefined layout.</summary>
    public (VkImage Image, DeviceMemory Memory) CreateImage(uint width, uint height, Format format, ImageUsageFlags usage,
        SampleCountFlags samples = SampleCountFlags.Count1Bit, uint mipLevels = 1, MemoryPropertyFlags memory = MemoryPropertyFlags.DeviceLocalBit)
    {
        var info = new ImageCreateInfo
        {
            SType = StructureType.ImageCreateInfo, ImageType = ImageType.Type2D, Format = format,
            Extent = new Extent3D(width, height, 1), MipLevels = mipLevels, ArrayLayers = 1, Samples = samples,
            Tiling = ImageTiling.Optimal, Usage = usage, SharingMode = SharingMode.Exclusive, InitialLayout = ImageLayout.Undefined,
        };
        Check(Vk.CreateImage(Device, in info, null, out var image), "vkCreateImage");
        Vk.GetImageMemoryRequirements(Device, image, out var req);
        var mem = Allocate(req, memory);
        Check(Vk.BindImageMemory(Device, image, mem, 0), "vkBindImageMemory");
        return (image, mem);
    }

    public ImageView CreateImageView(VkImage image, Format format, ImageAspectFlags aspect, uint mipLevels = 1)
    {
        var info = new ImageViewCreateInfo
        {
            SType = StructureType.ImageViewCreateInfo, Image = image, ViewType = ImageViewType.Type2D, Format = format,
            SubresourceRange = new ImageSubresourceRange(aspect, 0, mipLevels, 0, 1),
        };
        Check(Vk.CreateImageView(Device, in info, null, out var view), "vkCreateImageView");
        return view;
    }

    public void* Map(DeviceMemory memory, ulong offset = 0, ulong size = Vk.WholeSize)
    {
        void* p;
        Check(Vk.MapMemory(Device, memory, offset, size, 0, &p), "vkMapMemory");
        return p;
    }

    public ShaderModule CreateShaderModule(ReadOnlySpan<byte> spirv)
    {
        fixed (byte* p = spirv)
        {
            var info = new ShaderModuleCreateInfo { SType = StructureType.ShaderModuleCreateInfo, CodeSize = (nuint)spirv.Length, PCode = (uint*)p };
            Check(Vk.CreateShaderModule(Device, in info, null, out var module), "vkCreateShaderModule");
            return module;
        }
    }

    /// <summary>Records <paramref name="record"/> into a one-shot command buffer, submits it and waits (uploads, setup).</summary>
    public void ImmediateSubmit(Action<CommandBuffer> record)
    {
        var allocInfo = new CommandBufferAllocateInfo { SType = StructureType.CommandBufferAllocateInfo, CommandPool = CommandPool, Level = CommandBufferLevel.Primary, CommandBufferCount = 1 };
        Check(Vk.AllocateCommandBuffers(Device, in allocInfo, out var cmd), "vkAllocateCommandBuffers");
        var begin = new CommandBufferBeginInfo { SType = StructureType.CommandBufferBeginInfo, Flags = CommandBufferUsageFlags.OneTimeSubmitBit };
        Vk.BeginCommandBuffer(cmd, in begin);
        record(cmd);
        Vk.EndCommandBuffer(cmd);
        var fenceInfo = new FenceCreateInfo { SType = StructureType.FenceCreateInfo };
        Check(Vk.CreateFence(Device, in fenceInfo, null, out var fence), "vkCreateFence");
        var submit = new SubmitInfo { SType = StructureType.SubmitInfo, CommandBufferCount = 1, PCommandBuffers = &cmd };
        Check(Vk.QueueSubmit(Queue, 1, in submit, fence), "vkQueueSubmit");
        Vk.WaitForFences(Device, 1, in fence, true, ulong.MaxValue);
        Vk.DestroyFence(Device, fence, null);
        Vk.FreeCommandBuffers(Device, CommandPool, 1, in cmd);
    }

    /// <summary>A full image layout transition with a conservative (all commands, memory read/write) barrier.</summary>
    public void CmdImageBarrier(CommandBuffer cmd, VkImage image, ImageLayout from, ImageLayout to,
        ImageAspectFlags aspect = ImageAspectFlags.ColorBit, uint mipLevels = 1)
    {
        var b = new ImageMemoryBarrier
        {
            SType = StructureType.ImageMemoryBarrier, OldLayout = from, NewLayout = to,
            SrcAccessMask = AccessFlags.MemoryWriteBit, DstAccessMask = AccessFlags.MemoryReadBit | AccessFlags.MemoryWriteBit,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored, DstQueueFamilyIndex = Vk.QueueFamilyIgnored, Image = image,
            SubresourceRange = new ImageSubresourceRange(aspect, 0, mipLevels, 0, 1),
        };
        Vk.CmdPipelineBarrier(cmd, PipelineStageFlags.AllCommandsBit, PipelineStageFlags.AllCommandsBit, 0, 0, null, 0, null, 1, &b);
    }

    /// <summary>Waits until the GPU is idle (before destroying resources a frame in flight may use).</summary>
    public void WaitIdle() => Vk.DeviceWaitIdle(Device);

    public static void Check(Result r, string what)
    {
        if (r != Result.Success) throw new InvalidOperationException($"{what}: {r}");
    }

    public static string VersionString(uint v) => $"{(v >> 22) & 0x7F}.{(v >> 12) & 0x3FF}.{v & 0xFFF}";

    /// <summary>driverVersion decoded the vendor's way (NVIDIA 10.8.8.6 bits, Intel on Windows 18.14, else Vulkan style).</summary>
    public static string DriverVersionString(uint vendor, uint v) => vendor switch
    {
        0x10DE => $"{(v >> 22) & 0x3FF}.{(v >> 14) & 0xFF}.{(v >> 6) & 0xFF}.{v & 0x3F}",
        0x8086 when OperatingSystem.IsWindows() => $"{v >> 14}.{v & 0x3FFF}",
        _ => VersionString(v),
    };

    private HashSet<string> InstanceExtensions()
    {
        uint n = 0;
        Vk.EnumerateInstanceExtensionProperties((byte*)null, &n, null);
        var props = new ExtensionProperties[n];
        fixed (ExtensionProperties* p = props) Vk.EnumerateInstanceExtensionProperties((byte*)null, &n, p);
        return props.Select(e => Marshal.PtrToStringAnsi((nint)e.ExtensionName)!).ToHashSet();
    }

    private HashSet<string> InstanceLayers()
    {
        uint n = 0;
        Vk.EnumerateInstanceLayerProperties(&n, null);
        var props = new LayerProperties[n];
        fixed (LayerProperties* p = props) Vk.EnumerateInstanceLayerProperties(&n, p);
        return props.Select(e => Marshal.PtrToStringAnsi((nint)e.LayerName)!).ToHashSet();
    }

    private HashSet<string> DeviceExtensions(PhysicalDevice gpu)
    {
        uint n = 0;
        Vk.EnumerateDeviceExtensionProperties(gpu, (byte*)null, &n, null);
        var props = new ExtensionProperties[n];
        fixed (ExtensionProperties* p = props) Vk.EnumerateDeviceExtensionProperties(gpu, (byte*)null, &n, p);
        return props.Select(e => Marshal.PtrToStringAnsi((nint)e.ExtensionName)!).ToHashSet();
    }

    public void Dispose()
    {
        Vk.DeviceWaitIdle(Device);
        if (_captureBuffer.Handle != 0) { Vk.DestroyBuffer(Device, _captureBuffer, null); Vk.FreeMemory(Device, _captureMemory, null); }
        for (int i = 0; i < FramesInFlight; i++)
        {
            Vk.DestroyFence(Device, _fences[i], null);
            Vk.DestroySemaphore(Device, _imageAvailable[i], null);
        }
        DestroySwapchainResources();
        if (_swapchain.Handle != 0) KhrSwapchain.DestroySwapchain(Device, _swapchain, null);
        Vk.DestroyCommandPool(Device, CommandPool, null);
        Vk.DestroyDevice(Device, null);
        KhrSurface.DestroySurface(Instance, Surface, null);
        Vk.DestroyInstance(Instance, null);
    }
}
