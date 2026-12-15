namespace InstantAIGate.Native.Telemetry;

using InstantAIGate.Core.Dtos.Infrastructure;
using InstantAIGate.Core.Interfaces.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

/// <summary>
/// Vendor-agnostic VRAM probe built on the Vulkan API.
/// Reports physical <c>DEVICE_LOCAL</c> VRAM visible to the <c>ggml-vulkan</c> backend on
/// NVIDIA, AMD, Intel, and MoltenVK hosts across Windows and Linux.
/// WHY DISCRETE-GPU FILTERING: hybrid laptops expose both a discrete GPU (for example 8 GB RTX)
/// and an integrated GPU whose <c>DEVICE_LOCAL</c> heap maps shared system RAM (for example 16 GB).
/// Summing both inflated reported VRAM to 24 GB and masked genuine discrete VRAM exhaustion.
/// </summary>
public sealed class VulkanVramProbe : IVramProbe, IDisposable
{
    private const uint VkStructureTypeApplicationInfo = 0;
    private const uint VkStructureTypeInstanceCreateInfo = 1;
    private const uint VkMemoryHeapDeviceLocalBit = 1;
    private const uint VkApiVersion11 = (1u << 22) | (1u << 12);
    private const uint VkPhysicalDeviceTypeIntegratedGpu = 1;
    private const uint VkPhysicalDeviceTypeDiscreteGpu = 2;
    private const uint VkPhysicalDeviceTypeCpu = 4;
    private const int VkPhysicalDevicePropertiesBufferSize = 2048;
    private const int VkPhysicalDeviceTypeByteOffset = 16;
    private const int MaxPhysicalDevices = 16;
    private const int MaxMemoryHeaps = 16;
    private const string ProviderName = "Vulkan (ggml-vulkan backend)";

    private static readonly string[] LibraryCandidates = OperatingSystem.IsWindows()
        ? ["vulkan-1.dll", "vulkan-1"]
        : ["libvulkan.so.1", "libvulkan.so"];

    private readonly ILogger<VulkanVramProbe> _logger;
    private readonly object _syncLock = new();
    private IntPtr _libraryHandle;
    private VkCreateInstanceProc? _vkCreateInstance;
    private VkDestroyInstanceProc? _vkDestroyInstance;
    private VkEnumeratePhysicalDevicesProc? _vkEnumeratePhysicalDevices;
    private VkGetPhysicalDevicePropertiesProc? _vkGetPhysicalDeviceProperties;
    private VkGetPhysicalDeviceMemoryPropertiesProc? _vkGetPhysicalDeviceMemoryProperties;
    private long _cachedTotalBytes;
    private bool _cacheValid;
    private bool _functionsFailed;
    private bool _disposed;

    public VulkanVramProbe(ILogger<VulkanVramProbe>? logger = null)
    {
        _logger = logger ?? NullLogger<VulkanVramProbe>.Instance;
    }

    public VramProbeResult Probe()
    {
        if (_disposed)
        {
            return VramProbeResult.Unavailable;
        }

        lock (_syncLock)
        {
            if (_cacheValid)
            {
                return new VramProbeResult(_cachedTotalBytes, 0, 0, ProviderName, true);
            }

            if (_functionsFailed)
            {
                return VramProbeResult.Unavailable;
            }

            try
            {
                if (!TryResolveFunctions())
                {
                    _functionsFailed = true;
                    return VramProbeResult.Unavailable;
                }

                long totalBytes = EnumerateDeviceLocalHeapBytes();
                if (totalBytes <= 0)
                {
                    _functionsFailed = true;
                    return VramProbeResult.Unavailable;
                }

                _cachedTotalBytes = totalBytes;
                _cacheValid = true;
                return new VramProbeResult(totalBytes, 0, 0, ProviderName, true);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Vulkan VRAM probe failed; reporting unified-memory fallback.");
                _functionsFailed = true;
                return VramProbeResult.Unavailable;
            }
        }
    }

    private bool TryResolveFunctions()
    {
        if (_vkCreateInstance != null &&
            _vkDestroyInstance != null &&
            _vkEnumeratePhysicalDevices != null &&
            _vkGetPhysicalDeviceProperties != null &&
            _vkGetPhysicalDeviceMemoryProperties != null)
        {
            return true;
        }

        foreach (string libraryName in LibraryCandidates)
        {
            if (!NativeLibrary.TryLoad(libraryName, out IntPtr handle) || handle == IntPtr.Zero)
            {
                continue;
            }

            if (NativeLibrary.TryGetExport(handle, "vkCreateInstance", out IntPtr createPtr) &&
                NativeLibrary.TryGetExport(handle, "vkDestroyInstance", out IntPtr destroyPtr) &&
                NativeLibrary.TryGetExport(handle, "vkEnumeratePhysicalDevices", out IntPtr enumeratePtr) &&
                NativeLibrary.TryGetExport(handle, "vkGetPhysicalDeviceProperties", out IntPtr propsPtr) &&
                NativeLibrary.TryGetExport(handle, "vkGetPhysicalDeviceMemoryProperties", out IntPtr memoryPropsPtr))
            {
                _libraryHandle = handle;
                _vkCreateInstance = Marshal.GetDelegateForFunctionPointer<VkCreateInstanceProc>(createPtr);
                _vkDestroyInstance = Marshal.GetDelegateForFunctionPointer<VkDestroyInstanceProc>(destroyPtr);
                _vkEnumeratePhysicalDevices = Marshal.GetDelegateForFunctionPointer<VkEnumeratePhysicalDevicesProc>(enumeratePtr);
                _vkGetPhysicalDeviceProperties = Marshal.GetDelegateForFunctionPointer<VkGetPhysicalDevicePropertiesProc>(propsPtr);
                _vkGetPhysicalDeviceMemoryProperties =
                    Marshal.GetDelegateForFunctionPointer<VkGetPhysicalDeviceMemoryPropertiesProc>(memoryPropsPtr);
                return true;
            }

            NativeLibrary.Free(handle);
        }

        _logger.LogDebug("Vulkan runtime library not found; skipping Vulkan VRAM probe.");
        return false;
    }

    private unsafe long EnumerateDeviceLocalHeapBytes()
    {
        var appInfo = new VkApplicationInfo
        {
            SType = VkStructureTypeApplicationInfo,
            PNext = IntPtr.Zero,
            PApplicationName = IntPtr.Zero,
            ApplicationVersion = 0,
            PEngineName = IntPtr.Zero,
            EngineVersion = 0,
            ApiVersion = VkApiVersion11
        };

        var createInfo = new VkInstanceCreateInfo
        {
            SType = VkStructureTypeInstanceCreateInfo,
            PNext = IntPtr.Zero,
            Flags = 0,
            PApplicationInfo = &appInfo,
            EnabledLayerCount = 0,
            PpEnabledLayerNames = null,
            EnabledExtensionCount = 0,
            PpEnabledExtensionNames = null
        };

        IntPtr instance;
        if (_vkCreateInstance!(&createInfo, IntPtr.Zero, &instance) != 0 || instance == IntPtr.Zero)
        {
            return 0;
        }

        try
        {
            uint deviceCount = 0;
            if (_vkEnumeratePhysicalDevices!(instance, &deviceCount, null) != 0 || deviceCount == 0)
            {
                return 0;
            }

            uint readCount = Math.Min(deviceCount, MaxPhysicalDevices);
            IntPtr* devices = stackalloc IntPtr[(int)readCount];
            if (_vkEnumeratePhysicalDevices!(instance, &readCount, devices) != 0 || readCount == 0)
            {
                return 0;
            }

            byte* devicePropsBuf = stackalloc byte[VkPhysicalDevicePropertiesBufferSize];
            var deviceCaps = new List<(uint DeviceType, long PrimaryDeviceLocalBytes)>((int)readCount);

            for (uint deviceIndex = 0; deviceIndex < readCount; deviceIndex++)
            {
                new Span<byte>(devicePropsBuf, VkPhysicalDevicePropertiesBufferSize).Clear();
                _vkGetPhysicalDeviceProperties!(devices[deviceIndex], devicePropsBuf);
                uint deviceType = *(uint*)(devicePropsBuf + VkPhysicalDeviceTypeByteOffset);

                VkPhysicalDeviceMemoryProperties memProps = default;
                _vkGetPhysicalDeviceMemoryProperties!(devices[deviceIndex], &memProps);
                uint heapCount = Math.Min(memProps.MemoryHeapCount, MaxMemoryHeaps);

                // WHY LARGEST HEAP PER DEVICE: prevents double-counting small PCIe BAR
                // DEVICE_LOCAL|HOST_VISIBLE alias heaps (~256 MB) on the same GPU while still
                // summing across multi-GPU discrete configurations.
                long largestDeviceLocalHeap = 0;
                for (uint heapIndex = 0; heapIndex < heapCount; heapIndex++)
                {
                    ulong heapSize = memProps.MemoryHeaps[heapIndex * 2];
                    uint heapFlags = (uint)(memProps.MemoryHeaps[(heapIndex * 2) + 1] & 0xFFFFFFFFUL);
                    if ((heapFlags & VkMemoryHeapDeviceLocalBit) != 0 && (long)heapSize > largestDeviceLocalHeap)
                    {
                        largestDeviceLocalHeap = (long)heapSize;
                    }
                }

                if (largestDeviceLocalHeap > 0)
                {
                    deviceCaps.Add((deviceType, largestDeviceLocalHeap));
                }
            }

            long discreteTotal = 0;
            foreach (var cap in deviceCaps)
            {
                if (cap.DeviceType == VkPhysicalDeviceTypeDiscreteGpu)
                {
                    discreteTotal += cap.PrimaryDeviceLocalBytes;
                }
            }

            if (discreteTotal > 0)
            {
                return discreteTotal;
            }

            long nonCpuTotal = 0;
            foreach (var cap in deviceCaps)
            {
                if (cap.DeviceType == VkPhysicalDeviceTypeIntegratedGpu || cap.DeviceType != VkPhysicalDeviceTypeCpu)
                {
                    nonCpuTotal += cap.PrimaryDeviceLocalBytes;
                }
            }

            return nonCpuTotal;
        }
        finally
        {
            _vkDestroyInstance!(instance, IntPtr.Zero);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        lock (_syncLock)
        {
            _vkCreateInstance = null;
            _vkDestroyInstance = null;
            _vkEnumeratePhysicalDevices = null;
            _vkGetPhysicalDeviceProperties = null;
            _vkGetPhysicalDeviceMemoryProperties = null;
            if (_libraryHandle != IntPtr.Zero)
            {
                try
                {
                    NativeLibrary.Free(_libraryHandle);
                }
                catch
                {
                }
                _libraryHandle = IntPtr.Zero;
            }
        }
    }

    #region Vulkan interop

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private unsafe delegate int VkCreateInstanceProc(VkInstanceCreateInfo* pCreateInfo, IntPtr pAllocator, IntPtr* pInstance);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void VkDestroyInstanceProc(IntPtr instance, IntPtr pAllocator);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private unsafe delegate int VkEnumeratePhysicalDevicesProc(IntPtr instance, uint* pPhysicalDeviceCount, IntPtr* pPhysicalDevices);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private unsafe delegate void VkGetPhysicalDevicePropertiesProc(IntPtr physicalDevice, byte* pProperties);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private unsafe delegate void VkGetPhysicalDeviceMemoryPropertiesProc(IntPtr physicalDevice, VkPhysicalDeviceMemoryProperties* pMemoryProperties);

    /// <summary>VkApplicationInfo: versions are packed uint32 (VK_MAKE_VERSION), not nested structs.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct VkApplicationInfo
    {
        public uint SType;
        public IntPtr PNext;
        public IntPtr PApplicationName;
        public uint ApplicationVersion;
        public IntPtr PEngineName;
        public uint EngineVersion;
        public uint ApiVersion;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct VkInstanceCreateInfo
    {
        public uint SType;
        public IntPtr PNext;
        public uint Flags;
        public VkApplicationInfo* PApplicationInfo;
        public uint EnabledLayerCount;
        public IntPtr* PpEnabledLayerNames;
        public uint EnabledExtensionCount;
        public IntPtr* PpEnabledExtensionNames;
    }

    /// <summary>
    /// Exact Vulkan C ABI layout for <c>VkPhysicalDeviceMemoryProperties</c> (520 bytes):
    /// offset 0: uint32 memoryTypeCount;
    /// offset 4: VkMemoryType[32] (32 x 8 = 256 bytes, 4-byte aligned -> 64 uints);
    /// offset 260: uint32 memoryHeapCount;
    /// offset 264: VkMemoryHeap[16] (16 x 16 = 256 bytes, 8-byte aligned -> 32 ulongs).
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = 520)]
    private unsafe struct VkPhysicalDeviceMemoryProperties
    {
        [FieldOffset(0)]
        public uint MemoryTypeCount;

        [FieldOffset(4)]
        public fixed uint MemoryTypes[64];

        [FieldOffset(260)]
        public uint MemoryHeapCount;

        [FieldOffset(264)]
        public fixed ulong MemoryHeaps[MaxMemoryHeaps * 2];
    }

    #endregion
}