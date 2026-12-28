using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Interop;
using OpenMeld.Desktop.Interop;

namespace OpenMeld.Desktop.Windows;

/// <summary>
/// Pure Win32 child HWND hosting Direct3D 11 + MediaFoundation hardware H.264 rendering
/// and intercepting Windows IMM32 IME composition/commit events for cursor-following Chinese input.
/// </summary>
public sealed class StreamHostControl : HwndHost
{
    private IntPtr _hwnd = IntPtr.Zero;
    private IntPtr _renderer = IntPtr.Zero;

    public event Action<string>? ImeComposingChanged;
    public event Action<string>? ImeTextCommitted;

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        _hwnd = NativeMethods.CreateWindowExW(
            0,
            "Static",
            "",
            NativeMethods.WS_CHILD | NativeMethods.WS_VISIBLE | NativeMethods.WS_CLIPCHILDREN,
            0, 0, 640, 960,
            hwndParent.Handle,
            IntPtr.Zero,
            IntPtr.Zero,
            IntPtr.Zero);

        _renderer = NativeMethods.om_video_renderer_create(_hwnd, 640, 960);
        return new HandleRef(this, _hwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        if (_renderer != IntPtr.Zero)
        {
            NativeMethods.om_video_renderer_destroy(_renderer);
            _renderer = IntPtr.Zero;
        }
        if (hwnd.Handle != IntPtr.Zero)
        {
            NativeMethods.DestroyWindow(hwnd.Handle);
        }
        _hwnd = IntPtr.Zero;
    }

    public void FocusNativeSurface()
    {
        if (_hwnd != IntPtr.Zero)
        {
            NativeMethods.SetFocus(_hwnd);
        }
    }

    public void UpdateImeCaretPosition(int x, int y, int height)
    {
        if (_hwnd != IntPtr.Zero)
        {
            NativeMethods.om_ime_set_caret_pos(_hwnd, x, y, height);
        }
    }

    public unsafe void SubmitH264Nal(byte[] nalBytes, long ptsUs)
    {
        if (_renderer == IntPtr.Zero || nalBytes.Length == 0) return;
        fixed (byte* ptr = nalBytes)
        {
            NativeMethods.om_video_renderer_submit_h264(_renderer, (IntPtr)ptr, (uint)nalBytes.Length, ptsUs);
        }
    }

    protected override void OnWindowPositionChanged(System.Windows.Rect rcBoundingBox)
    {
        base.OnWindowPositionChanged(rcBoundingBox);
        if (_renderer != IntPtr.Zero && rcBoundingBox.Width > 16 && rcBoundingBox.Height > 16)
        {
            NativeMethods.om_video_renderer_resize(_renderer, (int)rcBoundingBox.Width, (int)rcBoundingBox.Height);
        }
    }

    protected override IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_IME_COMPOSITION)
        {
            long lp = lParam.ToInt64();
            IntPtr himc = NativeMethods.ImmGetContext(hwnd);
            if (himc != IntPtr.Zero)
            {
                try
                {
                    if ((lp & NativeMethods.GCS_COMPSTR) != 0)
                    {
                        string comp = ReadImmString(himc, NativeMethods.GCS_COMPSTR);
                        ImeComposingChanged?.Invoke(comp);
                    }
                    if ((lp & NativeMethods.GCS_RESULTSTR) != 0)
                    {
                        string committed = ReadImmString(himc, NativeMethods.GCS_RESULTSTR);
                        if (!string.IsNullOrEmpty(committed))
                        {
                            ImeTextCommitted?.Invoke(committed);
                            handled = true;
                        }
                    }
                }
                finally
                {
                    NativeMethods.ImmReleaseContext(hwnd, himc);
                }
            }
        }
        return base.WndProc(hwnd, msg, wParam, lParam, ref handled);
    }

    private static string ReadImmString(IntPtr himc, uint flag)
    {
        int byteLen = NativeMethods.ImmGetCompositionStringW(himc, flag, null, 0);
        if (byteLen <= 0) return string.Empty;
        byte[] buf = new byte[byteLen];
        NativeMethods.ImmGetCompositionStringW(himc, flag, buf, (uint)byteLen);
        return Encoding.Unicode.GetString(buf);
    }
}
