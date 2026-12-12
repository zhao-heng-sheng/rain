using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;

namespace RainEffect
{
    /// <summary>
    /// A visible top-level window, described in physical screen pixels.
    ///
    /// <see cref="VisibleSpans"/> holds the horizontal ranges of the window's top edge that are
    /// actually visible: everything above the window in z-order hides part of it. Snow only
    /// collects on the visible parts, and only those parts are painted.
    /// </summary>
    public sealed class WindowEdge
    {
        public IntPtr Hwnd;
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        /// <summary>False for windows that behave like the desktop (maximized, flush to the top).</summary>
        public bool Collectable;

        /// <summary>Visible x ranges along the top edge, as flat left/right pairs (physical px).</summary>
        public int[] VisibleSpans = new int[0];

        public bool IsVisibleAt(int x)
        {
            for (int i = 0; i < VisibleSpans.Length; i += 2)
            {
                if (x >= VisibleSpans[i] && x <= VisibleSpans[i + 1]) return true;
            }
            return false;
        }
    }

    /// <summary>
    /// Enumerates the visible top-level windows a few times per second.
    ///
    /// The tracker deliberately does NOT store any snow state: the snow that sits on a window
    /// belongs to the overlay that draws it, because bucket spacing and DPI differ per monitor.
    /// The tracker only reports geometry and z-order.
    /// </summary>
    public sealed class WindowTracker
    {
        private readonly List<WindowEdge> windows = new List<WindowEdge>();
        private readonly Dictionary<IntPtr, WindowEdge> previous = new Dictionary<IntPtr, WindowEdge>();

        private readonly uint ownProcessId = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;

        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int DWMWA_CLOAKED = 14;
        private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumProc callback, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);
        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int index);
        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
        [DllImport("user32.dll")]
        private static extern bool IsZoomed(IntPtr hWnd);
        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint flags);
        [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO info);
        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hWnd, int attribute, out int value, int size);
        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hWnd, int attribute, out RECT value, int size);

        private delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);
        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        public List<WindowEdge> Windows { get { return windows; } }

        /// <summary>Number of refreshes so far; used to detect changes.</summary>
        public int Version { get; private set; }

        /// <summary>Refresh the set of windows, their z-order and their visible top edges.</summary>
        public void Refresh()
        {
            // Remember the geometry of the last round before it is replaced: the overlays use
            // it to tell a move or a resize from a window that simply stayed where it was.
            CommitSnapshot();

            windows.Clear();

            // EnumWindows enumerates from the topmost window downwards, which is exactly the
            // order needed to work out what covers what.
            EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
            {
                if (!IsWindowVisible(hWnd) || IsIconic(hWnd)) return true;

                uint pid;
                GetWindowThreadProcessId(hWnd, out pid);
                if (pid == ownProcessId) return true;

                int ex = GetWindowLong(hWnd, GWL_EXSTYLE);
                if ((ex & WS_EX_TOOLWINDOW) != 0) return true;
                if ((ex & WS_EX_NOACTIVATE) != 0) return true;
                if ((ex & WS_EX_TRANSPARENT) != 0) return true;

                int cloaked;
                if (DwmGetWindowAttribute(hWnd, DWMWA_CLOAKED, out cloaked, 4) == 0 && cloaked != 0) return true;

                RECT bounds;
                if (DwmGetWindowAttribute(hWnd, DWMWA_EXTENDED_FRAME_BOUNDS, out bounds, Marshal.SizeOf(typeof(RECT))) != 0)
                {
                    if (!GetWindowRect(hWnd, out bounds)) return true;
                }

                WindowEdge edge = new WindowEdge();
                edge.Hwnd = hWnd;
                edge.Left = bounds.Left;
                edge.Top = bounds.Top;
                edge.Right = bounds.Right;
                edge.Bottom = bounds.Bottom;

                // Even windows that cannot hold snow still hide the windows behind them.
                ComputeVisibleSpans(edge);

                bool collectable = true;
                int width = bounds.Right - bounds.Left;
                int height = bounds.Bottom - bounds.Top;
                if (width < 120 || height < 80) collectable = false;
                if (bounds.Top < 0) collectable = false;

                // Maximized or screen-flush windows behave like the desktop itself: no volume,
                // no snow cap.
                if (IsZoomed(hWnd)) collectable = false;
                IntPtr monitor = MonitorFromWindow(hWnd, 2);
                if (monitor != IntPtr.Zero)
                {
                    MONITORINFO mi = new MONITORINFO();
                    mi.cbSize = Marshal.SizeOf(typeof(MONITORINFO));
                    if (GetMonitorInfo(monitor, ref mi) && bounds.Top <= mi.rcMonitor.Top + 2) collectable = false;
                }
                edge.Collectable = collectable;

                windows.Add(edge);
                return true;
            }, IntPtr.Zero);

            Version++;

            DebugLog.Write("tracker windows=" + windows.Count +
                " collectable=" + CountCollectable());
        }

        private int CountCollectable()
        {
            int n = 0;
            for (int i = 0; i < windows.Count; i++)
            {
                if (windows[i].Collectable) n++;
            }
            return n;
        }

        /// <summary>
        /// Works out which parts of this window's top edge are not covered by a window that
        /// sits above it in z-order.
        /// </summary>
        private void ComputeVisibleSpans(WindowEdge edge)
        {
            List<int> blocked = new List<int>();

            for (int i = 0; i < windows.Count; i++)
            {
                WindowEdge upper = windows[i];
                if (upper.Hwnd == edge.Hwnd) break;

                // The upper window hides this one only where it actually covers the top edge.
                if (upper.Bottom <= edge.Top) continue;
                if (upper.Top > edge.Top) continue;

                int left = Math.Max(upper.Left, edge.Left);
                int right = Math.Min(upper.Right, edge.Right);
                if (right > left) blocked.Add(left);
                if (right > left) blocked.Add(right);
            }

            if (blocked.Count == 0)
            {
                edge.VisibleSpans = new int[] { edge.Left, edge.Right };
                return;
            }

            // Sort the blocked intervals so the subtraction below walks them left to right.
            int pairs = blocked.Count / 2;
            int[] order = new int[pairs];
            for (int i = 0; i < pairs; i++) order[i] = i;
            for (int i = 0; i < pairs - 1; i++)
            {
                for (int j = i + 1; j < pairs; j++)
                {
                    if (blocked[order[j] * 2] < blocked[order[i] * 2])
                    {
                        int t = order[i];
                        order[i] = order[j];
                        order[j] = t;
                    }
                }
            }

            List<int> spans = new List<int>();
            int cursor = edge.Left;
            for (int i = 0; i < pairs; i++)
            {
                int left = blocked[order[i] * 2];
                int right = blocked[order[i] * 2 + 1];
                if (left > cursor)
                {
                    spans.Add(cursor);
                    spans.Add(left);
                }
                if (right > cursor) cursor = right;
            }
            if (cursor < edge.Right)
            {
                spans.Add(cursor);
                spans.Add(edge.Right);
            }

            edge.VisibleSpans = spans.ToArray();
        }

        /// <summary>Returns the previous geometry of a window, or null when it is new.</summary>
        public WindowEdge FindPrevious(IntPtr hwnd)
        {
            WindowEdge edge;
            if (previous.TryGetValue(hwnd, out edge)) return edge;
            return null;
        }

        /// <summary>
        /// Reads the real geometry of one window in physical pixels. The overlays poll this
        /// every frame so the snow sees the actual per-frame movement of the window, not the
        /// displacement since the last (much slower) z-order refresh. Returns false when the
        /// window is gone or cannot be measured, which the caller treats as "it disappeared".
        /// </summary>
        public bool TryGetBounds(IntPtr hwnd, out int left, out int top, out int right, out int bottom)
        {
            left = top = right = bottom = 0;
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return false;
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return false;

            RECT rect;
            if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out rect, Marshal.SizeOf(typeof(RECT))) != 0)
            {
                if (!GetWindowRect(hwnd, out rect)) return false;
            }
            if (rect.Right <= rect.Left || rect.Bottom <= rect.Top) return false;

            left = rect.Left;
            top = rect.Top;
            right = rect.Right;
            bottom = rect.Bottom;
            return true;
        }

        /// <summary>Remembers the current geometry so the next refresh can detect movement.</summary>
        public void CommitSnapshot()
        {
            previous.Clear();
            for (int i = 0; i < windows.Count; i++)
            {
                previous[windows[i].Hwnd] = windows[i];
            }
        }
    }
}
