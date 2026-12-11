using System.Runtime.InteropServices;

namespace TrackFerry.CoreBridge.Native;

/// <summary>
/// Rust `tf-core` 原生库 P/Invoke C-ABI 绑定，与 `native-core/include/tf_core.h` 逐函数 1:1 对齐。
/// 当尚未部署 `tf_core.dll` 时，通过 <see cref="IsAvailable"/> 优雅检测并回退。
/// </summary>
public static class TfCoreNative
{
    private const string LibraryName = "tf_core";
    private static readonly Lazy<bool> s_isAvailable = new(ProbeLibrary, isThreadSafe: true);

    public static bool IsAvailable => s_isAvailable.Value;

    private static bool ProbeLibrary()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        if (NativeLibrary.TryLoad(LibraryName, typeof(TfCoreNative).Assembly, null, out var handle))
        {
            NativeLibrary.Free(handle);
            return true;
        }
        return false;
    }

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern IntPtr tf_core_create(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? dataDirUtf8);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern void tf_core_destroy(IntPtr coreHandle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern void tf_core_free_string(IntPtr utf8Ptr);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern IntPtr tf_core_enter_sandbox(SafeTfCoreHandle coreHandle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern IntPtr tf_core_configure_sandbox_faults(
        SafeTfCoreHandle coreHandle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string faultJsonUtf8);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern IntPtr tf_core_configure_server(
        SafeTfCoreHandle coreHandle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string profileJsonUtf8);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern IntPtr tf_core_refresh_route(
        SafeTfCoreHandle coreHandle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string transportUtf8);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern IntPtr tf_core_search_library(
        SafeTfCoreHandle coreHandle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string queryUtf8,
        uint limit);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern IntPtr tf_core_queue_command(
        SafeTfCoreHandle coreHandle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string cmdJsonUtf8);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern IntPtr tf_core_get_lyrics(
        SafeTfCoreHandle coreHandle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string trackIdUtf8);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern IntPtr tf_core_locate_lyric(
        SafeTfCoreHandle coreHandle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string trackIdUtf8,
        ulong positionMs);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern IntPtr tf_core_cache_status(
        SafeTfCoreHandle coreHandle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string trackIdUtf8,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string qualityUtf8);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern IntPtr tf_core_state_snapshot(SafeTfCoreHandle coreHandle);

    /// <summary>
    /// 消费 Rust 分配的 UTF-8 JSON 字符串并自动释放底层内存。
    /// </summary>
    public static string ConsumeJsonString(IntPtr rawPtr)
    {
        if (rawPtr == IntPtr.Zero) return string.Empty;
        try
        {
            return Marshal.PtrToStringUTF8(rawPtr) ?? string.Empty;
        }
        finally
        {
            tf_core_free_string(rawPtr);
        }
    }
}
