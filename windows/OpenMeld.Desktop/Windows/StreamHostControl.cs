using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OpenMeld.Desktop.Interop;

namespace OpenMeld.Desktop.Windows;

/// <summary>
/// Hosts the custom-registered Win32 "OpenMeldStreamSurfaceWnd" HWND backed by C++20 D3D11
/// aspect-ratio shader rendering + native Win32 mouse/touch/scroll/pinch/keyboard/IMM32 IME handling.
/// Zero WPF Airspace overlay conflicts!
/// </summary>
public sealed class StreamHostControl : HwndHost
{
    private IntPtr _surfaceHandle = IntPtr.Zero;
    private IntPtr _hwnd = IntPtr.Zero;
    private NativeMethods.OmSurfaceEventCallback? _pinnedEventCb;

    public event Action<byte, byte, byte, float, float, float, float, float, float, int, int>? FastInputGenerated;
    public event Action<string>? ImeComposingChanged;
    public event Action<string>? ImeTextCommitted;
    public event Action? PasteRequested;
    public event Action<int, int>? VideoResolutionChanged;

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        _pinnedEventCb = OnNativeSurfaceEvent;
        _surfaceHandle = NativeMethods.om_surface_create(hwndParent.Handle, 640, 960, _pinnedEventCb);
        _hwnd = NativeMethods.om_surface_get_hwnd(_surfaceHandle);
        return new HandleRef(this, _hwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        if (_surfaceHandle != IntPtr.Zero)
        {
            NativeMethods.om_surface_destroy(_surfaceHandle);
            _surfaceHandle = IntPtr.Zero;
        }
        _hwnd = IntPtr.Zero;
        _pinnedEventCb = null;
    }

    protected override bool TabIntoCore(TraversalRequest request)
    {
        FocusNativeSurface();
        return true;
    }

    public bool IsNativeSurfaceFocused => _hwnd != IntPtr.Zero && NativeMethods.GetFocus() == _hwnd;

    public void FocusNativeSurface()
    {
        if (_hwnd != IntPtr.Zero)
        {
            NativeMethods.SetFocus(_hwnd);
        }
    }

    public void SetAndroidImeCaret(float androidX, float androidY, float androidHeight)
    {
        if (_surfaceHandle != IntPtr.Zero)
        {
            NativeMethods.om_surface_set_android_caret(_surfaceHandle, androidX, androidY, androidHeight);
        }
    }

    public unsafe void SubmitH264Nal(byte[] nalBytes, long ptsUs)
    {
        if (_surfaceHandle == IntPtr.Zero || nalBytes.Length == 0) return;
        fixed (byte* ptr = nalBytes)
        {
            NativeMethods.om_surface_submit_h264(_surfaceHandle, (IntPtr)ptr, (uint)nalBytes.Length, ptsUs);
        }
    }

    public BitmapSource? CaptureLosslessScreenshot()
    {
        if (_surfaceHandle == IntPtr.Zero) return null;
        int needed = NativeMethods.om_surface_capture_bgra(_surfaceHandle, null, 0, out int w, out int h);
        if (needed <= 0 || w <= 0 || h <= 0) return null;
        byte[] bgra = new byte[needed];
        if (NativeMethods.om_surface_capture_bgra(_surfaceHandle, bgra, (uint)bgra.Length, out w, out h) <= 0)
        {
            return null;
        }
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, bgra, w * 4);
        bmp.Freeze();
        return bmp;
    }

    protected override void OnWindowPositionChanged(Rect rcBoundingBox)
    {
        base.OnWindowPositionChanged(rcBoundingBox);
        if (_surfaceHandle != IntPtr.Zero && rcBoundingBox.Width > 16 && rcBoundingBox.Height > 16)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            int physW = Math.Max(64, (int)Math.Round(rcBoundingBox.Width * dpi.DpiScaleX));
            int physH = Math.Max(64, (int)Math.Round(rcBoundingBox.Height * dpi.DpiScaleY));
            NativeMethods.om_surface_resize(_surfaceHandle, physW, physH);
        }
    }

    private void OnNativeSurfaceEvent(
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
        IntPtr textUtf16)
    {
        switch (eventType)
        {
            case NativeMethods.OM_SURFACE_EVENT_FAST_INPUT:
                FastInputGenerated?.Invoke(
                    (byte)kind, (byte)action, (byte)pointerCount,
                    x1, y1, x2, y2, scrollX, scrollY, keycode, metaState);
                break;
            case NativeMethods.OM_SURFACE_EVENT_IME_COMPOSING:
                ImeComposingChanged?.Invoke(textUtf16 != IntPtr.Zero ? (Marshal.PtrToStringUni(textUtf16) ?? "") : "");
                break;
            case NativeMethods.OM_SURFACE_EVENT_IME_COMMIT:
                if (textUtf16 != IntPtr.Zero)
                {
                    string? txt = Marshal.PtrToStringUni(textUtf16);
                    if (!string.IsNullOrEmpty(txt))
                    {
                        ImeTextCommitted?.Invoke(txt);
                    }
                }
                break;
            case NativeMethods.OM_SURFACE_EVENT_PASTE_REQUEST:
                PasteRequested?.Invoke();
                break;
            case NativeMethods.OM_SURFACE_EVENT_RESOLUTION_CHANGED:
                VideoResolutionChanged?.Invoke((int)x1, (int)y1);
                break;
        }
    }
}
