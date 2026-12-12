using System;
using System.Drawing;
using System.Runtime.InteropServices;

namespace RainEffect
{
    /// <summary>Common surface for monitor overlays (GPU or software rendered).</summary>
    public interface IOverlay
    {
        Rectangle Bounds { get; }
        double Scale { get; }
        void Update(double cursorX, double cursorY);
        void ApplySettings(RainSettings settings);
        void Close();
    }

    /// <summary>Registers the shared, click-through overlay window class.</summary>
    internal static class OverlayWindowClass
    {
        private static ushort atom;
        private static IntPtr namePtr;
        private static Native.WndProcDelegate procKeepAlive;

        public static ushort Atom
        {
            get
            {
                Ensure();
                return atom;
            }
        }

        private static void Ensure()
        {
            if (atom != 0) return;
            procKeepAlive = new Native.WndProcDelegate(WndProc);
            namePtr = Marshal.StringToHGlobalUni("RainEffectOverlayWindow");
            Native.WNDCLASS wc = new Native.WNDCLASS();
            wc.lpfnWndProc = Marshal.GetFunctionPointerForDelegate(procKeepAlive);
            wc.hInstance = Native.GetModuleHandle(null);
            wc.lpszClassName = namePtr;
            atom = Native.RegisterClass(ref wc);
            if (atom == 0)
            {
                throw new InvalidOperationException("RegisterClass failed: " + Marshal.GetLastWin32Error());
            }
        }

        private static IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == Native.WM_NCHITTEST) return new IntPtr(Native.HTTRANSPARENT);
            return Native.DefWindowProc(hWnd, msg, wParam, lParam);
        }
    }
}