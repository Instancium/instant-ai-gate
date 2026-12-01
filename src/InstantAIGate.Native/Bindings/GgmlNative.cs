using System;
using System.Runtime.InteropServices;

namespace InstantAIGate.Native.Bindings;

/// <summary>
/// P/Invoke bindings for ggml-backend.h (dynamic backend loading, registry, and device enumeration).
/// Exports live in ggml.dll (Windows) / libggml.so (Linux) / libggml.dylib (macOS).
/// </summary>
internal static partial class GgmlNative
{
    private const string LibraryName = "ggml";

    #region Dynamic Backend Loading

    /// <summary>
    /// Loads a single backend from a dynamic library path and registers it.
    /// </summary>
    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    public static extern IntPtr ggml_backend_load(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    /// <summary>
    /// Unloads a dynamically loaded backend and unregisters it.
    /// </summary>
    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void ggml_backend_unload(IntPtr reg);

    /// <summary>
    /// Discovers and loads all known backend plugins (e.g. ggml-vulkan, ggml-cpu-*)
    /// from the executable / library directory.
    /// </summary>
    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void ggml_backend_load_all();

    /// <summary>
    /// Discovers and loads all known backend plugins from a specific directory path.
    /// </summary>
    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    public static extern void ggml_backend_load_all_from_path(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? dirPath);

    #endregion

    #region Backend Registry

    /// <summary>
    /// Gets the number of registered backends.
    /// </summary>
    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern nuint ggml_backend_reg_count();

    /// <summary>
    /// Gets a registered backend handle by index.
    /// </summary>
    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr ggml_backend_reg_get(nuint index);

    /// <summary>
    /// Gets a registered backend handle by name (e.g. "Vulkan", "CPU").
    /// </summary>
    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    public static extern IntPtr ggml_backend_reg_by_name(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    /// <summary>
    /// Gets the UTF-8 name pointer of a registered backend (do not free).
    /// </summary>
    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr ggml_backend_reg_name(IntPtr reg);

    /// <summary>
    /// Gets the number of devices exposed by a registered backend.
    /// </summary>
    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern nuint ggml_backend_reg_dev_count(IntPtr reg);

    /// <summary>
    /// Gets a device handle exposed by a registered backend at the given index.
    /// </summary>
    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr ggml_backend_reg_dev_get(IntPtr reg, nuint index);

    #endregion

    #region Device Enumeration & Properties

    /// <summary>
    /// Gets the total number of available backend devices.
    /// </summary>
    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern nuint ggml_backend_dev_count();

    /// <summary>
    /// Gets a backend device handle by index.
    /// </summary>
    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr ggml_backend_dev_get(nuint index);

    /// <summary>
    /// Gets a backend device handle by name.
    /// </summary>
    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    public static extern IntPtr ggml_backend_dev_by_name(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    /// <summary>
    /// Gets the first backend device matching the specified type.
    /// </summary>
    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr ggml_backend_dev_by_type(GgmlBackendDevType type);

    /// <summary>
    /// Gets the UTF-8 name pointer of a device (do not free).
    /// </summary>
    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr ggml_backend_dev_name(IntPtr device);

    /// <summary>
    /// Gets the UTF-8 description pointer of a device (do not free).
    /// </summary>
    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr ggml_backend_dev_description(IntPtr device);

    /// <summary>
    /// Queries free and total memory (in bytes) for the specified device.
    /// </summary>
    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void ggml_backend_dev_memory(IntPtr device, out nuint free, out nuint total);

    /// <summary>
    /// Gets the type of the specified device.
    /// </summary>
    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern GgmlBackendDevType ggml_backend_dev_type(IntPtr device);

    /// <summary>
    /// Populates the full properties structure for the specified device.
    /// </summary>
    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void ggml_backend_dev_get_props(IntPtr device, out GgmlBackendDevProps props);

    /// <summary>
    /// Gets the backend registry handle owning the specified device.
    /// </summary>
    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr ggml_backend_dev_backend_reg(IntPtr device);

    #endregion
}

/// <summary>
/// Backend device categories (matches enum ggml_backend_dev_type).
/// </summary>
internal enum GgmlBackendDevType
{
    Cpu = 0,
    Gpu = 1,
    Igpu = 2,
    Accel = 3,
    Meta = 4,
}

/// <summary>
/// Capabilities supported by a ggml backend device (matches struct ggml_backend_dev_caps).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct GgmlBackendDevCaps
{
    [MarshalAs(UnmanagedType.I1)]
    public bool Async;

    [MarshalAs(UnmanagedType.I1)]
    public bool HostBuffer;

    [MarshalAs(UnmanagedType.I1)]
    public bool BufferFromHostPtr;

    [MarshalAs(UnmanagedType.I1)]
    public bool Events;

    [MarshalAs(UnmanagedType.I1)]
    public bool MmapSupport;
}

/// <summary>
/// Properties of a ggml backend device (matches struct ggml_backend_dev_props).
/// String fields are unmanaged UTF-8 pointers owned by ggml; read with Marshal.PtrToStringUTF8.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct GgmlBackendDevProps
{
    public IntPtr Name;
    public IntPtr Description;
    public nuint MemoryFree;
    public nuint MemoryTotal;
    public GgmlBackendDevType Type;
    public IntPtr DeviceId;
    public GgmlBackendDevCaps Caps;
}