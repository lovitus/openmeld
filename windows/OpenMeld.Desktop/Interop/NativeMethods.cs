using System.Runtime.InteropServices;
using System.Text;

namespace OpenMeld.Desktop.Interop;

public static class NativeMethods
{
    private const string FfiDll = "meld_ffi.dll";
    private const string ShellDll = "openmeld_shell.dll";

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void OnControlJsonCallback(IntPtr userData, IntPtr serialUtf8, IntPtr controlJsonUtf8);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void OnBinaryFrameCallback(IntPtr userData, IntPtr serialUtf8, byte frameType, IntPtr dataPtr, UIntPtr dataLen);

    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    public delegate int OmFetchRangeCallback(
        string relativePath,
        ulong offset,
        uint length,
        IntPtr outBuffer,
        out uint outRead);

    // ==================== Rust Core FFI (meld_ffi.dll) ====================
    [DllImport(FfiDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr meld_engine_create(ushort ipcPort);

    [DllImport(FfiDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void meld_engine_destroy(IntPtr handle);

    [DllImport(FfiDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void meld_string_free(IntPtr ptr);

    [DllImport(FfiDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void meld_buffer_free(IntPtr ptr, UIntPtr len);

    [DllImport(FfiDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern long meld_debug_live_allocations();

    [DllImport(FfiDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void meld_register_callbacks(
        IntPtr handle,
        IntPtr userData,
        OnControlJsonCallback? onControl,
        OnBinaryFrameCallback? onBinary);

    [DllImport(FfiDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr meld_list_adb_devices_json(IntPtr handle);

    [DllImport(FfiDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr meld_pair_wireless_adb(IntPtr handle, byte[] hostPort, byte[] code);

    [DllImport(FfiDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr meld_enforce_safe_min_volume(IntPtr handle, byte[] serial);

    [DllImport(FfiDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr meld_connect_usb_device(IntPtr handle, byte[] serial, byte[] dexPath, byte[] apkPath);

    [DllImport(FfiDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr meld_connect_tcp_endpoint(IntPtr handle, byte[] serialLabel, byte[] hostPort);

    [DllImport(FfiDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int meld_set_mounted_sync_root(IntPtr handle, byte[] serial, byte[] mountPath);

    [DllImport(FfiDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr meld_send_control_json(IntPtr handle, byte[] serial, byte[] controlJson);

    [DllImport(FfiDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int meld_send_fast_input(
        IntPtr handle,
        byte[] serial,
        byte kind,
        int displayId,
        byte action,
        byte pointerCount,
        float x1,
        float y1,
        float x2,
        float y2,
        float scrollX,
        float scrollY,
        int keycode,
        int metaState);

    [DllImport(FfiDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int meld_set_clipboard(
        IntPtr handle,
        byte[] serial,
        byte[] mime,
        byte[]? textUtf8,
        byte[]? imagePngB64);

    [DllImport(FfiDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr meld_fs_list_dir_json(IntPtr handle, byte[] serial, byte[] remotePath);

    [DllImport(FfiDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int meld_fs_read_range(
        IntPtr handle,
        byte[] serial,
        byte[] remotePath,
        ulong offset,
        uint length,
        out IntPtr outPtr,
        out UIntPtr outLen);

    [DllImport(FfiDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int meld_fs_write_file(
        IntPtr handle,
        byte[] serial,
        byte[] remotePath,
        byte[] data,
        UIntPtr dataLen);

    [DllImport(FfiDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr meld_inspect_package_json(byte[] packagePath);

    [DllImport(FfiDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr meld_install_package_json(IntPtr handle, byte[] serial, byte[] packagePath);

    [DllImport(FfiDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr meld_start_web_host(IntPtr handle, ushort port, byte[] webRootDir);

    [DllImport(FfiDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int meld_stop_web_host(IntPtr handle);

    // ==================== Safe Non-Leaking UTF-8 Helpers ====================
    public static byte[] Utf8Z(string s)
    {
        int len = Encoding.UTF8.GetByteCount(s);
        var buf = new byte[len + 1];
        Encoding.UTF8.GetBytes(s, 0, s.Length, buf, 0);
        return buf;
    }

    private static string ConsumeRustString(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return "{\"ok\":false,\"error\":\"null pointer\"}";
        try
        {
            return Marshal.PtrToStringUTF8(ptr) ?? "{}";
        }
        finally
        {
            meld_string_free(ptr);
        }
    }

    public static string ListAdbDevicesJson(IntPtr h) => ConsumeRustString(meld_list_adb_devices_json(h));
    public static string PairWirelessAdb(IntPtr h, string hp, string code) => ConsumeRustString(meld_pair_wireless_adb(h, Utf8Z(hp), Utf8Z(code)));
    public static string EnforceSafeMinVolume(IntPtr h, string serial) => ConsumeRustString(meld_enforce_safe_min_volume(h, Utf8Z(serial)));
    public static string ConnectUsbDevice(IntPtr h, string serial, string dex, string apk) => ConsumeRustString(meld_connect_usb_device(h, Utf8Z(serial), Utf8Z(dex), Utf8Z(apk)));
    public static string ConnectTcpEndpoint(IntPtr h, string label, string hp) => ConsumeRustString(meld_connect_tcp_endpoint(h, Utf8Z(label), Utf8Z(hp)));
    public static string SendControlJson(IntPtr h, string serial, string json) => ConsumeRustString(meld_send_control_json(h, Utf8Z(serial), Utf8Z(json)));
    public static string FsListDirJson(IntPtr h, string serial, string remotePath) => ConsumeRustString(meld_fs_list_dir_json(h, Utf8Z(serial), Utf8Z(remotePath)));
    public static string InspectPackageJson(string pkgPath) => ConsumeRustString(meld_inspect_package_json(Utf8Z(pkgPath)));
    public static string InstallPackageJson(IntPtr h, string serial, string pkgPath) => ConsumeRustString(meld_install_package_json(h, Utf8Z(serial), Utf8Z(pkgPath)));
    public static string StartWebHost(IntPtr h, ushort port, string rootDir) => ConsumeRustString(meld_start_web_host(h, port, Utf8Z(rootDir)));

    // ==================== Native C++ Shell & D3D11/WASAPI (openmeld_shell.dll) ====================
    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr om_video_renderer_create(IntPtr targetHwnd, int initialWidth, int initialHeight);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int om_video_renderer_submit_h264(IntPtr handle, IntPtr nalData, uint nalLen, long ptsUs);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void om_video_renderer_resize(IntPtr handle, int viewWidth, int viewHeight);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void om_video_renderer_destroy(IntPtr handle);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr om_audio_player_create(uint sampleRate, ushort channels, float initialSafeVolume);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int om_audio_player_set_volume(IntPtr handle, float volume0To1);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int om_audio_player_submit_pcm16(IntPtr handle, IntPtr pcmData, uint byteLen);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void om_audio_player_destroy(IntPtr handle);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    public static extern IntPtr om_cf_mount_device(
        string deviceId,
        string displayName,
        string localRootPath,
        OmFetchRangeCallback fetchCallback);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    public static extern int om_cf_create_placeholder(
        string localRootPath,
        string relativeName,
        int isDirectory,
        ulong fileSize,
        long modifiedUnixMs);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void om_cf_unmount_device(IntPtr mountHandle);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void om_ime_set_caret_pos(IntPtr hwnd, int caretX, int caretY, int caretHeight);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void om_window_apply_fluent_chrome(IntPtr hwnd, int darkMode);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    public static extern IntPtr om_vcam_start(string friendlyName);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void om_vcam_stop(IntPtr vcamHandle);

    // ==================== Win32 Child HWND, IMM32 & Clipboard Listeners ====================
    public const int WS_CHILD = 0x40000000;
    public const int WS_VISIBLE = 0x10000000;
    public const int WS_CLIPCHILDREN = 0x02000000;
    public const int WM_IME_STARTCOMPOSITION = 0x010D;
    public const int WM_IME_ENDCOMPOSITION = 0x010E;
    public const int WM_IME_COMPOSITION = 0x010F;
    public const int WM_CLIPBOARDUPDATE = 0x031D;
    public const uint GCS_COMPSTR = 0x0008;
    public const uint GCS_RESULTSTR = 0x0800;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr CreateWindowExW(
        int exStyle, string className, string windowName, int style,
        int x, int y, int width, int height,
        IntPtr hwndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr SetFocus(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    [DllImport("imm32.dll")]
    public static extern IntPtr ImmGetContext(IntPtr hwnd);

    [DllImport("imm32.dll")]
    public static extern bool ImmReleaseContext(IntPtr hwnd, IntPtr himc);

    [DllImport("imm32.dll", CharSet = CharSet.Unicode)]
    public static extern int ImmGetCompositionStringW(IntPtr himc, uint dwIndex, byte[]? lpBuf, uint dwBufLen);
}
