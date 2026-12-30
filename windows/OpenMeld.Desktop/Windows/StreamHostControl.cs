using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OpenMeld.Desktop.Interop;
using OpenMeld.Desktop.Services;

namespace OpenMeld.Desktop.Windows;

/// <summary>
/// Hosts the custom-registered Win32 "OpenMeldStreamSurfaceWnd" HWND backed by C++20 D3D11VA
/// hardware decoding + native Win32 mouse/touch/scroll/pinch/keyboard/IME handling.
/// </summary>
public sealed class StreamHostControl : HwndHost
{
    private IntPtr _surfaceHandle = IntPtr.Zero;
    private IntPtr _hwnd = IntPtr.Zero;
    private NativeMethods.OmSurfaceEventCallback? _pinnedEventCb;
    private bool _pcImeEnabled = true;
    private int _lastStreamWidth;
    private int _lastStreamHeight;
    private int _lastPhysicalClientWidth;
    private int _lastPhysicalClientHeight;

    public event Action<byte, byte, byte, float, float, float, float, float, float, int, int, uint>? FastInputGenerated;
    public event Action<string>? ImeComposingChanged;
    public event Action<string>? ImeTextCommitted;
    public event Action? PasteRequested;
    public event Action<int, int>? VideoResolutionChanged;
    public event Action<int, int>? PhysicalClientSizeChanged;
    public event Action? SyncFrameNeeded;
    public event Action<float>? LumaUpdated;

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        _lastStreamWidth = 0;
        _lastStreamHeight = 0;
        _lastPhysicalClientWidth = 0;
        _lastPhysicalClientHeight = 0;
        _pinnedEventCb = OnNativeSurfaceEvent;
        _surfaceHandle = NativeMethods.om_surface_create(hwndParent.Handle, 640, 960, _pinnedEventCb);
        _hwnd = NativeMethods.om_surface_get_hwnd(_surfaceHandle);
        if (!_pcImeEnabled)
        {
            NativeMethods.SurfaceSetPcKeyboardModeSafe(_surfaceHandle, false);
        }
        SetRightClickMode(MeldPreferences.Instance.RightClickMode);
        MeldPreferences.Instance.RightClickModeChanged += SetRightClickMode;
        return new HandleRef(this, _hwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        MeldPreferences.Instance.RightClickModeChanged -= SetRightClickMode;
        if (_surfaceHandle != IntPtr.Zero)
        {
            NativeMethods.om_surface_destroy(_surfaceHandle);
            _surfaceHandle = IntPtr.Zero;
        }
        _hwnd = IntPtr.Zero;
        _pinnedEventCb = null;
        _lastStreamWidth = 0;
        _lastStreamHeight = 0;
        _lastPhysicalClientWidth = 0;
        _lastPhysicalClientHeight = 0;
    }

    protected override bool TabIntoCore(TraversalRequest request)
    {
        FocusNativeSurface();
        return true;
    }

    public bool IsNativeSurfaceFocused => _hwnd != IntPtr.Zero && NativeMethods.GetFocus() == _hwnd;
    public IntPtr SurfaceHwnd => _hwnd;

    public void FocusNativeSurface()
    {
        if (_hwnd != IntPtr.Zero && NativeMethods.GetFocus() != _hwnd)
        {
            NativeMethods.SetFocus(_hwnd);
        }
    }

    public void HoldPresentation(bool hold)
    {
        if (_surfaceHandle == IntPtr.Zero) return;
        NativeMethods.SurfaceHoldPresentationSafe(_surfaceHandle, hold);
    }

    public void SetPcKeyboardMode(bool pcImeEnabled)
    {
        _pcImeEnabled = pcImeEnabled;
        if (_surfaceHandle == IntPtr.Zero) return;
        NativeMethods.SurfaceSetPcKeyboardModeSafe(_surfaceHandle, pcImeEnabled);
    }

    private double _appliedCornerRadiusDip;

    public void ApplyRoundedCornerRegion(double cornerRadiusDip)
    {
        // Note: Do NOT apply legacy GDI SetWindowRgn(CreateRoundRectRgn) to OpenMeldStreamSurfaceWnd!
        // A non-rectangular GDI HRGN on a DXGI_SWAP_EFFECT_FLIP_DISCARD + ALLOW_TEARING child HWND
        // forces Windows DWM out of hardware DirectFlip/Independent Flip and blanks DWM/PrintWindow capture.
        // Outer rounded bezel framing is handled cleanly by _phoneBezelFrame.CornerRadius in WPF.
        if (_appliedCornerRadiusDip > 0.0 && _hwnd != IntPtr.Zero)
        {
            try { NativeMethods.SetWindowRgn(_hwnd, IntPtr.Zero, true); } catch { }
        }
        _appliedCornerRadiusDip = 0.0;
    }

    private void RefreshWin32RoundedRegion()
    {
    }

    public void SetRightClickMode(int mode)
    {
        if (_surfaceHandle == IntPtr.Zero) return;
        try
        {
            NativeMethods.om_surface_set_right_click_mode(_surfaceHandle, mode);
        }
        catch { }
    }

    public void SetAndroidImeCaret(float androidX, float androidY, float androidHeight)
    {
        if (_surfaceHandle != IntPtr.Zero)
        {
            NativeMethods.om_surface_set_android_caret(_surfaceHandle, androidX, androidY, androidHeight);
        }
    }

    /// <summary>
    /// Returns the aspect-fitted video sub-rectangle inside this control in WPF DIPs.
    /// </summary>
    public Rect GetVideoRectDip()
    {
        double aw = Math.Max(1.0, ActualWidth);
        double ah = Math.Max(1.0, ActualHeight);
        if (_surfaceHandle == IntPtr.Zero)
        {
            return new Rect(0, 0, aw, ah);
        }
        try
        {
            NativeMethods.om_surface_get_video_rect(_surfaceHandle, out float px, out float py, out float pw, out float ph);
            if (pw > 1f && ph > 1f)
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                double sx = dpi.DpiScaleX > 0.1 ? dpi.DpiScaleX : 1.0;
                double sy = dpi.DpiScaleY > 0.1 ? dpi.DpiScaleY : 1.0;
                return new Rect(px / sx, py / sy, pw / sx, ph / sy);
            }
        }
        catch { }
        return new Rect(0, 0, aw, ah);
    }

    /// <summary>
    /// Returns the exact Win32 physical client pixel dimensions of the underlying child HWND.
    /// </summary>
    public (int WidthPx, int HeightPx) GetPhysicalClientSize()
    {
        if (_hwnd != IntPtr.Zero && NativeMethods.GetClientRect(_hwnd, out var rc) && rc.Width > 0 && rc.Height > 0)
        {
            return (rc.Width, rc.Height);
        }
        var dpi = VisualTreeHelper.GetDpi(this);
        double sx = dpi.DpiScaleX > 0.1 ? dpi.DpiScaleX : 1.0;
        double sy = dpi.DpiScaleY > 0.1 ? dpi.DpiScaleY : 1.0;
        return ((int)Math.Round(Math.Max(0.0, ActualWidth) * sx), (int)Math.Round(Math.Max(0.0, ActualHeight) * sy));
    }

    /// <summary>
    /// Zero-copy H.264 NAL submission directly from unmanaged transport buffer without byte[] heap allocation or Marshal.Copy.
    /// </summary>
    public void SubmitH264NalPtr(IntPtr nalPtr, int nalLen, long ptsUs, int streamWidth = 0, int streamHeight = 0)
    {
        IntPtr surf = _surfaceHandle;
        if (surf == IntPtr.Zero || nalPtr == IntPtr.Zero || nalLen <= 0) return;
        if (streamWidth > 0 && streamHeight > 0 && (streamWidth != _lastStreamWidth || streamHeight != _lastStreamHeight))
        {
            _lastStreamWidth = streamWidth;
            _lastStreamHeight = streamHeight;
            try { NativeMethods.om_surface_set_stream_size(surf, streamWidth, streamHeight); } catch { }
        }
        NativeMethods.om_surface_submit_h264(surf, nalPtr, (uint)nalLen, ptsUs);
    }

    public unsafe void SubmitH264Nal(byte[] nalBytes, long ptsUs, int streamWidth = 0, int streamHeight = 0)
    {
        if (_surfaceHandle == IntPtr.Zero || nalBytes.Length == 0) return;
        fixed (byte* ptr = nalBytes)
        {
            SubmitH264NalPtr((IntPtr)ptr, nalBytes.Length, ptsUs, streamWidth, streamHeight);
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
        if (_surfaceHandle != IntPtr.Zero && _hwnd != IntPtr.Zero)
        {
            // NOTE: WPF HwndHost.OnWindowPositionChanged receives rcBoundingBox ALREADY in physical device pixels,
            // and base.OnWindowPositionChanged resizes _hwnd via SetWindowPos. Querying GetClientRect(_hwnd) directly
            // guarantees 1:1 physical pixel alignment with Win32 WM_LBUTTONDOWN / WM_MOUSEMOVE on ALL DPI scales!
            int newW = 0;
            int newH = 0;
            if (NativeMethods.GetClientRect(_hwnd, out var clientRc) && clientRc.Width > 16 && clientRc.Height > 16)
            {
                newW = clientRc.Width;
                newH = clientRc.Height;
            }
            else if (rcBoundingBox.Width > 16 && rcBoundingBox.Height > 16)
            {
                newW = Math.Max(64, (int)Math.Round(rcBoundingBox.Width));
                newH = Math.Max(64, (int)Math.Round(rcBoundingBox.Height));
            }

            if (newW > 16 && newH > 16)
            {
                NativeMethods.om_surface_resize(_surfaceHandle, newW, newH);
                if (newW != _lastPhysicalClientWidth || newH != _lastPhysicalClientHeight)
                {
                    _lastPhysicalClientWidth = newW;
                    _lastPhysicalClientHeight = newH;
                    PhysicalClientSizeChanged?.Invoke(newW, newH);
                }
            }
            if (_appliedCornerRadiusDip > 0.5)
            {
                RefreshWin32RoundedRegion();
            }
        }
    }

    private uint GetLastTimingUsSafe()
    {
        if (_surfaceHandle == IntPtr.Zero) return 0u;
        try
        {
            return NativeMethods.om_surface_get_last_timing_us(_surfaceHandle);
        }
        catch
        {
            return 0u;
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
                uint timingUs = GetLastTimingUsSafe();
                FastInputGenerated?.Invoke(
                    (byte)kind, (byte)action, (byte)pointerCount,
                    x1, y1, x2, y2, scrollX, scrollY, keycode, metaState, timingUs);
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
            case NativeMethods.OM_SURFACE_EVENT_SYNC_FRAME_NEEDED:
                SyncFrameNeeded?.Invoke();
                break;
            case NativeMethods.OM_SURFACE_EVENT_LUMA_UPDATED:
                LumaUpdated?.Invoke(x1);
                break;
        }
    }
}
