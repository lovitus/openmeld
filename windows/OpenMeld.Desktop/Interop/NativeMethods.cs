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
    public delegate void OmSurfaceEventCallback(
        int eventType,
        int kind,
        int action,
        int pointerCount,
        float x1,
        float y1,
        float x2,
        float y2,
        float scrollX,
        float scrollY,
        int keycode,
        int metaState,
        IntPtr textUtf16);

    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    public delegate int OmFetchRangeCallback(
        string relativePath,
        ulong offset,
        uint length,
        IntPtr outBuffer,
        out uint outRead);

    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    public delegate int OmFetchDirEntriesCallback(
        string relativeDirPath,
        IntPtr outTableUtf16,
        uint maxChars);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate void OmCallUplinkCallback(IntPtr pcm16le640b, uint byteLen);

    public const int OM_SURFACE_EVENT_FAST_INPUT = 1;
    public const int OM_SURFACE_EVENT_IME_COMPOSING = 2;
    public const int OM_SURFACE_EVENT_IME_COMMIT = 3;
    public const int OM_SURFACE_EVENT_PASTE_REQUEST = 4;
    public const int OM_SURFACE_EVENT_RESOLUTION_CHANGED = 5;
    public const int OM_SURFACE_EVENT_SYNC_FRAME_NEEDED = 6;
    public const int OM_SURFACE_EVENT_LUMA_UPDATED = 7;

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
    public static extern int meld_send_fast_input_timed(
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
        int metaState,
        uint timingUs);

    [DllImport(FfiDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int meld_send_call_audio_uplink(
        IntPtr handle,
        byte[] serial,
        IntPtr pcm16lePtr,
        UIntPtr pcmLen);

    [DllImport(FfiDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr meld_generate_wireless_adb_qr_json(IntPtr handle);

    [DllImport(FfiDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr meld_generate_connect_code_json(ushort versionCode);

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

    [DllImport(FfiDll, EntryPoint = "meld_fs_write_file", CallingConvention = CallingConvention.Cdecl)]
    public static extern int meld_fs_write_file_ptr(
        IntPtr handle,
        byte[] serial,
        byte[] remotePath,
        IntPtr dataPtr,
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
    public static string GenerateWirelessAdbQrJson(IntPtr h) => ConsumeRustString(meld_generate_wireless_adb_qr_json(h));
    public static string GenerateConnectCodeJson(ushort versionCode = 1) => ConsumeRustString(meld_generate_connect_code_json(versionCode));

    // ==================== Native C++ Interactive Surface, D3D11, WASAPI & Cloud Files ====================
    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr om_surface_create(
        IntPtr parentHwnd,
        int initialWidth,
        int initialHeight,
        OmSurfaceEventCallback eventCb);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr om_surface_get_hwnd(IntPtr handle);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int om_surface_submit_h264(IntPtr handle, IntPtr nalData, uint nalLen, long ptsUs);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void om_surface_set_stream_size(IntPtr handle, int streamWidth, int streamHeight);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void om_surface_resize(IntPtr handle, int viewWidth, int viewHeight);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void om_surface_set_android_caret(IntPtr handle, float androidX, float androidY, float androidH);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int om_surface_capture_bgra(IntPtr handle, byte[]? outBgra, uint capacity, out int outW, out int outH);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint om_surface_get_last_timing_us(IntPtr handle);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void om_surface_set_right_click_mode(IntPtr handle, int mode);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void om_surface_get_video_rect(IntPtr handle, out float outX, out float outY, out float outW, out float outH);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void om_surface_destroy(IntPtr handle);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr om_audio_player_create(uint sampleRate, ushort channels, float initialSafeVolume);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int om_audio_player_set_volume(IntPtr handle, float volume0To1);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int om_audio_player_submit_pcm16(IntPtr handle, IntPtr pcmData, uint byteLen);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void om_audio_player_destroy(IntPtr handle);

    // Full-Duplex 16 kHz WASAPI Call Audio Engine
    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr om_call_audio_create(OmCallUplinkCallback uplinkCb, float initialSafeVolume);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int om_call_audio_submit_downlink_pcm16(IntPtr handle, IntPtr pcmData, uint byteLen);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void om_call_audio_set_mute(IntPtr handle, int muted);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int om_call_audio_set_volume(IntPtr handle, float volume0To1);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void om_call_audio_destroy(IntPtr handle);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    public static extern IntPtr om_cf_mount_device_v2(
        string deviceId,
        string displayName,
        string localRootPath,
        OmFetchRangeCallback fetchDataCallback,
        OmFetchDirEntriesCallback fetchDirCallback);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    public static extern int om_cf_create_placeholder(
        string localDirPath,
        string relativeName,
        int isDirectory,
        ulong fileSize,
        long modifiedUnixMs);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    public static extern int om_cf_enable_dir_population(string localDirPath);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void om_cf_unmount_device(IntPtr mountHandle);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void om_window_apply_fluent_chrome(IntPtr hwnd, int darkMode);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    public static extern IntPtr om_vcam_start(string friendlyName);

    [DllImport(ShellDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void om_vcam_stop(IntPtr vcamHandle);

    // ==================== Win32 Window Sizing, Monitors, Desktop Shell & Clipboard ====================
    public const int WM_GETMINMAXINFO = 0x0024;
    public const int WM_SIZING = 0x0214;
    public const int WM_ENTERSIZEMOVE = 0x0231;
    public const int WM_EXITSIZEMOVE = 0x0232;
    public const int WM_CLIPBOARDUPDATE = 0x031D;

    public const int WMSZ_LEFT = 1;
    public const int WMSZ_RIGHT = 2;
    public const int WMSZ_TOP = 3;
    public const int WMSZ_TOPLEFT = 4;
    public const int WMSZ_TOPRIGHT = 5;
    public const int WMSZ_BOTTOM = 6;
    public const int WMSZ_BOTTOMLEFT = 7;
    public const int WMSZ_BOTTOMRIGHT = 8;

    public const int GWL_STYLE = -16;
    public const int GWL_EXSTYLE = -20;
    public const int GWLP_HWNDPARENT = -8;
    public const long WS_MAXIMIZEBOX = 0x00010000L;
    public const long WS_EX_TRANSPARENT = 0x00000020L;
    public const long WS_EX_TOOLWINDOW = 0x00000080L;
    public const long WS_EX_NOACTIVATE = 0x08000000L;

    public const uint MONITOR_DEFAULTTONEAREST = 0x00000002;
    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOMOVE = 0x0002;
    public const uint SWP_NOACTIVATE = 0x0010;

    [StructLayout(LayoutKind.Sequential)]
    public struct Win32Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Win32Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Win32MinMaxInfo
    {
        public Win32Point ptReserved;
        public Win32Point ptMaxSize;
        public Win32Point ptMaxPosition;
        public Win32Point ptMinTrackSize;
        public Win32Point ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct Win32MonitorInfo
    {
        public int cbSize;
        public Win32Rect rcMonitor;
        public Win32Rect rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr SetFocus(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern IntPtr GetFocus();

    [DllImport("user32.dll")]
    public static extern bool GetClientRect(IntPtr hWnd, out Win32Rect lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool GetWindowRect(IntPtr hwnd, out Win32Rect lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool GetCursorPos(out Win32Point lpPoint);

    [DllImport("user32.dll")]
    public static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    public static extern IntPtr MonitorFromPoint(Win32Point pt, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool GetMonitorInfoW(IntPtr hMonitor, ref Win32MonitorInfo lpmi);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr FindWindowExW(IntPtr hwndParent, IntPtr hwndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    public static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern uint RegisterWindowMessageW(string lpString);

    public static Win32Rect GetMonitorWorkAreaForWindow(IntPtr hwnd)
    {
        IntPtr hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        var mi = new Win32MonitorInfo { cbSize = Marshal.SizeOf<Win32MonitorInfo>() };
        if (hMon != IntPtr.Zero && GetMonitorInfoW(hMon, ref mi))
        {
            return mi.rcWork;
        }
        return new Win32Rect { Left = 0, Top = 0, Right = 1920, Bottom = 1040 };
    }

    public static Win32Rect GetMonitorWorkAreaForPoint(Win32Point pt)
    {
        IntPtr hMon = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
        var mi = new Win32MonitorInfo { cbSize = Marshal.SizeOf<Win32MonitorInfo>() };
        if (hMon != IntPtr.Zero && GetMonitorInfoW(hMon, ref mi))
        {
            return mi.rcWork;
        }
        return new Win32Rect { Left = 0, Top = 0, Right = 1920, Bottom = 1040 };
    }

    /// <summary>
    /// Locates Windows Explorer's SHELLDLL_DefView desktop wallpaper host (Progman or WorkerW)
    /// so pinned desktop widgets remain visible across Win+D ("Show Desktop").
    /// </summary>
    public static IntPtr FindDesktopShellView()
    {
        IntPtr progman = FindWindowW("Progman", null);
        if (progman != IntPtr.Zero)
        {
            IntPtr defView = FindWindowExW(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (defView != IntPtr.Zero) return defView;
        }
        IntPtr worker = IntPtr.Zero;
        while ((worker = FindWindowExW(IntPtr.Zero, worker, "WorkerW", null)) != IntPtr.Zero)
        {
            IntPtr defView = FindWindowExW(worker, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (defView != IntPtr.Zero) return defView;
        }
        return IntPtr.Zero;
    }
}
