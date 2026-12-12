namespace InstantAIGate.Native.Telemetry;

using InstantAIGate.Core.Dtos.Infrastructure;
using InstantAIGate.Core.Interfaces.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

/// <summary>
/// Vendor-agnostic Windows VRAM probe built on DXGI COM interop:
/// CreateDXGIFactory1 -> EnumAdapters1 -> IDXGIAdapter1::GetDesc1 (capacity, name,
/// software-adapter filter) and IDXGIAdapter3::QueryVideoMemoryInfo (budget and
/// process-attributed usage). Device-wide usage is refined via PDH when available.
/// </summary>
public sealed class WindowsVramProbe : IVramProbe, IDisposable
{
    private const uint DxgiAdapterFlagSoftware = 2;
    private const uint DxgiMemorySegmentGroupLocal = 0;
    private const int MaxAdapterCount = 64;
    private static readonly TimeSpan ReinitThrottle = TimeSpan.FromSeconds(30);
    private readonly ILogger<WindowsVramProbe> _logger;
    private readonly PdhGpuMemoryReader _pdhReader = new();
    private readonly object _syncLock = new();
    private List<AdapterEntry>? _adapters;
    private bool _initFailed;
    private DateTimeOffset _lastInitAttempt = DateTimeOffset.MinValue;
    private bool _disposed;

    public WindowsVramProbe(ILogger<WindowsVramProbe>? logger = null)
    {
        _logger = logger ?? NullLogger<WindowsVramProbe>.Instance;
    }

    public VramProbeResult Probe()
    {
        if (_disposed || !OperatingSystem.IsWindows())
        {
            return VramProbeResult.Unavailable;
        }

        lock (_syncLock)
        {
            try
            {
                EnsureAdaptersInitialized();
                if (_adapters is null || _adapters.Count == 0)
                {
                    return VramProbeResult.Unavailable;
                }

                long dedicatedTotal = 0;
                long largestDedicated = 0;
                long budget = 0;
                long currentUsage = 0;
                string providerName = "DXGI (Windows)";

                foreach (AdapterEntry entry in _adapters)
                {
                    long adapterDedicated = (long)(ulong)entry.Description.DedicatedVideoMemory;
                    dedicatedTotal += adapterDedicated;
                    if (adapterDedicated >= largestDedicated && !string.IsNullOrWhiteSpace(entry.Description.Description))
                    {
                        largestDedicated = adapterDedicated;
                        providerName = $"DXGI: {entry.Description.Description.Trim()}";
                    }

                    if (entry.Adapter3 is null)
                    {
                        continue;
                    }

                    if (entry.Adapter3.QueryVideoMemoryInfo(0, DxgiMemorySegmentGroupLocal, out D3DQueryVideoMemoryInfo info) == 0)
                    {
                        budget += (long)info.Budget;
                        currentUsage += (long)info.CurrentUsage;
                    }
                }

                long totalBytes = dedicatedTotal > 0 ? dedicatedTotal : budget;
                if (totalBytes <= 0)
                {
                    return VramProbeResult.Unavailable;
                }

                long deviceUsedBytes = _pdhReader.TryGetDeviceDedicatedUsageBytes(out long pdhUsedBytes)
                    ? pdhUsedBytes
                    : currentUsage;
                return new VramProbeResult(totalBytes, deviceUsedBytes, currentUsage, providerName, true);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "DXGI VRAM probe failed; reporting unified-memory fallback.");
                return VramProbeResult.Unavailable;
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private void EnsureAdaptersInitialized()
    {
        if (_adapters is not null)
        {
            return;
        }

        if (_initFailed && DateTimeOffset.UtcNow - _lastInitAttempt < ReinitThrottle)
        {
            return;
        }

        _lastInitAttempt = DateTimeOffset.UtcNow;
        _adapters = TryEnumerateAdapters();
        _initFailed = _adapters is null || _adapters.Count == 0;
    }

    [SupportedOSPlatform("windows")]
    private List<AdapterEntry>? TryEnumerateAdapters()
    {
        Guid factoryRiid = typeof(IDXGIFactory1).GUID;
        if (CreateDXGIFactory1(ref factoryRiid, out IntPtr factoryPtr) != 0 || factoryPtr == IntPtr.Zero)
        {
            return null;
        }

        var result = new List<AdapterEntry>();
        try
        {
            object factoryRcw = Marshal.GetObjectForIUnknown(factoryPtr);
            try
            {
                if (factoryRcw is not IDXGIFactory1 factory)
                {
                    return null;
                }

                for (uint index = 0; index < MaxAdapterCount; index++)
                {
                    if (factory.EnumAdapters1(index, out IntPtr adapterPtr) != 0 || adapterPtr == IntPtr.Zero)
                    {
                        break;
                    }

                    try
                    {
                        object adapterRcw = Marshal.GetObjectForIUnknown(adapterPtr);
                        if (adapterRcw is IDXGIAdapter1 adapter1 && adapter1.GetDesc1(out DxgiAdapterDesc1 desc) == 0 &&
                            (desc.Flags & DxgiAdapterFlagSoftware) == 0)
                        {
                            result.Add(new AdapterEntry(adapter1, adapterRcw as IDXGIAdapter3, desc));
                        }
                        else
                        {
                            Marshal.ReleaseComObject(adapterRcw);
                        }
                    }
                    finally
                    {
                        Marshal.Release(adapterPtr);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(factoryRcw);
            }
        }
        finally
        {
            Marshal.Release(factoryPtr);
        }

        return result;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _pdhReader.Dispose();
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        lock (_syncLock)
        {
            if (_adapters is null)
            {
                return;
            }

            foreach (AdapterEntry entry in _adapters)
            {
                try
                {
                    Marshal.ReleaseComObject(entry.Adapter);
                }
                catch
                {
                }
            }

            _adapters = null;
        }
    }

    private sealed record AdapterEntry(IDXGIAdapter1 Adapter, IDXGIAdapter3? Adapter3, DxgiAdapterDesc1 Description);

    #region DXGI interop
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct DxgiAdapterDesc1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public long AdapterLuid;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct D3DQueryVideoMemoryInfo
    {
        public ulong Budget;
        public ulong CurrentUsage;
        public ulong AvailableForReservation;
        public ulong CurrentReservation;
    }

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);

    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IDXGIFactory1
    {
        // IDXGIObject (vtable slots 3..6)
        [PreserveSig] int SetPrivateData(ref Guid name, uint dataSize, IntPtr pData);
        [PreserveSig] int SetPrivateDataInterface(ref Guid name, IntPtr pUnknown);
        [PreserveSig] int GetPrivateData(ref Guid name, ref uint dataSize, IntPtr pData);
        [PreserveSig] int GetParent(ref Guid riid, out IntPtr ppParent);

        // IDXGIFactory (vtable slots 7..11)
        [PreserveSig] int EnumAdapters(uint adapter, out IntPtr ppAdapter);
        [PreserveSig] int MakeWindowAssociation(IntPtr windowHandle, uint flags);
        [PreserveSig] int GetWindowAssociation(out IntPtr pWindowHandle);
        [PreserveSig] int CreateSwapChain(IntPtr pDevice, IntPtr pDesc, out IntPtr ppSwapChain);
        [PreserveSig] int CreateSoftwareAdapter(IntPtr module, out IntPtr ppAdapter);

        // IDXGIFactory1 (vtable slots 12..13)
        [PreserveSig] int EnumAdapters1(uint adapter, out IntPtr ppAdapter);
        [PreserveSig] [return: MarshalAs(UnmanagedType.Bool)] bool IsCurrent();
    }

    [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IDXGIAdapter1
    {
        // IDXGIObject (vtable slots 3..6)
        [PreserveSig] int SetPrivateData(ref Guid name, uint dataSize, IntPtr pData);
        [PreserveSig] int SetPrivateDataInterface(ref Guid name, IntPtr pUnknown);
        [PreserveSig] int GetPrivateData(ref Guid name, ref uint dataSize, IntPtr pData);
        [PreserveSig] int GetParent(ref Guid riid, out IntPtr ppParent);

        // IDXGIAdapter (vtable slots 7..9)
        [PreserveSig] int EnumOutputs(uint output, out IntPtr ppOutput);
        [PreserveSig] int GetDesc(IntPtr pDesc);
        [PreserveSig] int CheckInterfaceSupport(ref Guid interfaceName, out long umdVersion);

        // IDXGIAdapter1 (vtable slot 10)
        [PreserveSig] int GetDesc1(out DxgiAdapterDesc1 pDesc);
    }

    [ComImport, Guid("6459a394-9ef0-4413-9469-bad981e37a2b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IDXGIAdapter3
    {
        // IDXGIObject (vtable slots 3..6)
        [PreserveSig] int SetPrivateData(ref Guid name, uint dataSize, IntPtr pData);
        [PreserveSig] int SetPrivateDataInterface(ref Guid name, IntPtr pUnknown);
        [PreserveSig] int GetPrivateData(ref Guid name, ref uint dataSize, IntPtr pData);
        [PreserveSig] int GetParent(ref Guid riid, out IntPtr ppParent);

        // IDXGIAdapter (vtable slots 7..9)
        [PreserveSig] int EnumOutputs(uint output, out IntPtr ppOutput);
        [PreserveSig] int GetDesc(IntPtr pDesc);
        [PreserveSig] int CheckInterfaceSupport(ref Guid interfaceName, out long umdVersion);

        // IDXGIAdapter1 (vtable slot 10)
        [PreserveSig] int GetDesc1(out DxgiAdapterDesc1 pDesc);

        // IDXGIAdapter2 (vtable slot 11)
        [PreserveSig] int GetDesc2(IntPtr pDesc);

        // IDXGIAdapter3 (vtable slots 12..14)
        [PreserveSig] int RegisterHardwareContentProtectionTeardownStatusEvent(IntPtr hEvent, out uint cookie);
        [PreserveSig] void UnregisterHardwareContentProtectionTeardownStatus(uint cookie);
        [PreserveSig] int QueryVideoMemoryInfo(uint nodeIndex, uint memorySegmentGroup, out D3DQueryVideoMemoryInfo pVideoMemoryInfo);
    }
    #endregion
}