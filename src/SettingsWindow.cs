using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace RainEffect
{
    /// <summary>
    /// Native Win32 settings window, painted with GDI+ (no WinForms dependency, same approach as
    /// the overlay itself). Rows are laid out from the slider and toggle lists, so adding a knob
    /// only means adding one entry. Dragging a slider applies live: the rain density, the wind and
    /// the puddle depth all respond while the mouse is still down.
    /// </summary>
    internal sealed class SettingsWindow : IDisposable
    {
        private sealed class Slider
        {
            public string Label;
            public double Min, Max, Step, Value;
            public string Unit;
        }

        private sealed class Toggle
        {
            public string Label;
            public string Hint;
            public bool On;
        }

        private const int DesignWidth = 424;
        private const int HeaderHeight = 78;
        private const int SliderRow = 58;
        private const int ToggleRow = 42;
        private const int FooterHeight = 74;
        private const int Pad = 18;

        private readonly List<Slider> sliders = new List<Slider>();
        private readonly List<Toggle> toggles = new List<Toggle>();
        private readonly Action<RainSettings> applied;
        private readonly Action closed;
        private readonly Action exit;
        private readonly RainSettings working;

        private IntPtr hwnd;
        private int dragSlider = -1;
        private int hoverSlider = -1;
        private int hoverButton = -1;
        private bool disposed;
        private float scale = 1f;
        private int designHeight = 640;

        private RectangleF[] trackRect = new RectangleF[0];
        private RectangleF[] toggleRect = new RectangleF[0];
        private RectangleF[] buttonRect = new RectangleF[3];

        private Bitmap backBuffer;
        private Font titleFont, subFont, labelFont, valueFont, buttonFont;
        private IntPtr cursorHand, cursorArrow;

        private static ushort classAtom;
        private static IntPtr classNamePtr;
        private static Native.WndProcDelegate procKeepAlive;
        private static readonly List<SettingsWindow> instances = new List<SettingsWindow>();

        public SettingsWindow(RainSettings current, Action<RainSettings> applied, Action closed, Action exit)
        {
            this.applied = applied;
            this.closed = closed;
            this.exit = exit;
            working = current.Clone();

            Slider s;

            s = new Slider(); s.Label = "雨丝数量"; s.Min = 300; s.Max = 4200; s.Step = 100; s.Value = working.Density; sliders.Add(s);
            s = new Slider(); s.Label = "下落速度"; s.Min = 1; s.Max = 5; s.Step = 1; s.Value = working.Speed; sliders.Add(s);
            s = new Slider(); s.Label = "雨丝长度"; s.Min = 1; s.Max = 6; s.Step = 1; s.Value = working.StreakLength; sliders.Add(s);
            s = new Slider(); s.Label = "风力"; s.Min = 0; s.Max = 100; s.Step = 2; s.Value = working.Wind; s.Unit = "%"; sliders.Add(s);
            s = new Slider(); s.Label = "阵风强度"; s.Min = 0; s.Max = 100; s.Step = 2; s.Value = working.Gust; s.Unit = "%"; sliders.Add(s);
            s = new Slider(); s.Label = "玻璃水流"; s.Min = 0; s.Max = 100; s.Step = 2; s.Value = working.Flow; s.Unit = "%"; sliders.Add(s);
            s = new Slider(); s.Label = "地面积水"; s.Min = 0; s.Max = 100; s.Step = 2; s.Value = working.Puddle; s.Unit = "%"; sliders.Add(s);
            s = new Slider(); s.Label = "水滴大小"; s.Min = 1; s.Max = 5; s.Step = 1; s.Value = working.DropSize; sliders.Add(s);

            Toggle t;
            t = new Toggle(); t.Label = "水面涟漪"; t.Hint = "雨滴落水扩散出环形波纹"; t.On = working.Ripple; toggles.Add(t);
            t = new Toggle(); t.Label = "闪电"; t.Hint = "偶发闪光并把水面照亮"; t.On = working.Lightning; toggles.Add(t);
            t = new Toggle(); t.Label = "鼠标搅水"; t.Hint = "光标划过积水面会推开波浪"; t.On = working.Wake; toggles.Add(t);

            layoutTokens(current);

            EnsureClass();
            CreateWindow();
        }

        private void layoutTokens(RainSettings current)
        {
            // Cheap guard against a stale value: keep the working copy in sync with the sliders.
            if (sliders[0].Value != current.Density) sliders[0].Value = current.Density;
        }

        public IntPtr Handle { get { return hwnd; } }

        private static void EnsureClass()
        {
            if (classAtom != 0) return;
            try
            {
                Native.SetThreadDpiAwarenessContext(new IntPtr(-4));
            }
            catch (Exception)
            {
            }
            procKeepAlive = new Native.WndProcDelegate(WndProc);
            classNamePtr = Marshal.StringToHGlobalUni("RainEffectSettingsWindow");
            Native.WNDCLASS wc = new Native.WNDCLASS();
            wc.lpfnWndProc = Marshal.GetFunctionPointerForDelegate(procKeepAlive);
            wc.hInstance = Native.GetModuleHandle(null);
            wc.lpszClassName = classNamePtr;
            wc.hCursor = Native.LoadCursor(IntPtr.Zero, new IntPtr(32512));
            wc.hbrBackground = IntPtr.Zero;
            classAtom = Native.RegisterClass(ref wc);
            if (classAtom == 0)
            {
                throw new InvalidOperationException("settings class registration failed: " + Marshal.GetLastWin32Error());
            }
        }

        private void CreateWindow()
        {
            Native.POINT pt;
            Native.GetCursorPos(out pt);
            Native.RECT work = new Native.RECT();
            IntPtr mon = Native.MonitorFromPoint(new Native.POINT(pt.X, pt.Y), 2);
            Native.MONITORINFO mi = new Native.MONITORINFO();
            mi.cbSize = Marshal.SizeOf(typeof(Native.MONITORINFO));
            uint dpi = 96;
            uint dpiY;
            if (mon != IntPtr.Zero && Native.GetMonitorInfo(mon, ref mi))
            {
                work = mi.rcWork;
                Native.GetDpiForMonitor(mon, 0, out dpi, out dpiY);
            }
            else
            {
                work.Right = Native.GetSystemMetrics(Native.SM_CXSCREEN);
                work.Bottom = Native.GetSystemMetrics(Native.SM_CYSCREEN);
            }

            float dpiScale = Math.Max(1f, dpi / 96f);
            designHeight = HeaderHeight + sliders.Count * SliderRow + toggles.Count * ToggleRow + 12 + FooterHeight;
            int availW = Math.Max(320, work.Right - work.Left - 60);
            int availH = Math.Max(320, work.Bottom - work.Top - 90);
            float fit = Math.Min(1f, Math.Min(availW / (DesignWidth * dpiScale), availH / (designHeight * dpiScale)));
            if (fit < 0.5f) fit = 0.5f;
            scale = dpiScale * fit;

            int width = (int)Math.Round(DesignWidth * scale);
            int height = (int)Math.Round(designHeight * scale);

            int style = Native.WS_OVERLAPPED | Native.WS_CAPTION | Native.WS_SYSMENU | Native.WS_MINIMIZEBOX;
            Native.RECT rc = new Native.RECT();
            rc.Right = width;
            rc.Bottom = height;
            Native.AdjustWindowRectEx(ref rc, style, false, 0);
            int winW = rc.Right - rc.Left;
            int winH = rc.Bottom - rc.Top;
            int x = work.Left + (work.Right - work.Left - winW) / 2;
            int y = work.Top + (work.Bottom - work.Top - winH) / 2;

            hwnd = Native.CreateWindowExString(0, "RainEffectSettingsWindow", "细雨特效设置",
                style, x, y, winW, winH, IntPtr.Zero, IntPtr.Zero, Native.GetModuleHandle(null), IntPtr.Zero);
            if (hwnd == IntPtr.Zero)
            {
                throw new InvalidOperationException("settings window creation failed: " + Marshal.GetLastWin32Error());
            }
            instances.Add(this);
            Layout();
            Native.ShowWindow(hwnd, 5);
            Native.SetForegroundWindow(hwnd);
        }

        // ------------------------------------------------------------------
        // Layout
        // ------------------------------------------------------------------

        private float S(float v)
        {
            return v * scale;
        }

        private void Layout()
        {
            float width = DesignWidth * scale;
            float y = HeaderHeight * scale;
            trackRect = new RectangleF[sliders.Count];
            toggleRect = new RectangleF[toggles.Count];
            for (int i = 0; i < sliders.Count; i++)
            {
                RectangleF row = new RectangleF(Pad * scale, y + 4 * scale, width - 2 * Pad * scale, (SliderRow - 8) * scale);
                trackRect[i] = new RectangleF(row.Left + 14 * scale, row.Top + 34 * scale,
                    row.Width - 28 * scale, 6 * scale);
                y += SliderRow * scale;
            }
            y += 12 * scale;
            for (int i = 0; i < toggles.Count; i++)
            {
                RectangleF row = new RectangleF(Pad * scale, y, width - 2 * Pad * scale, ToggleRow * scale);
                toggleRect[i] = new RectangleF(row.Right - 14 * scale - 46 * scale, row.Top + (ToggleRow * scale - 24 * scale) / 2f,
                    46 * scale, 24 * scale);
                y += ToggleRow * scale;
            }
            float footerY = (designHeight - FooterHeight + 16) * scale;
            buttonRect[0] = new RectangleF(Pad * scale, footerY, 108 * scale, 40 * scale);
            buttonRect[1] = new RectangleF(width - Pad * scale - 116 * scale, footerY, 116 * scale, 40 * scale);
            buttonRect[2] = new RectangleF(buttonRect[1].Left - 12 * scale - 96 * scale, footerY, 96 * scale, 40 * scale);

            DisposeFonts();
            float px = 96f * scale;
            titleFont = new Font("Microsoft YaHei UI", 15f * scale, FontStyle.Bold, GraphicsUnit.Pixel);
            subFont = new Font("Microsoft YaHei UI", 10.5f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            labelFont = new Font("Microsoft YaHei UI", 12f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            valueFont = new Font("Microsoft YaHei UI", 12f * scale, FontStyle.Bold, GraphicsUnit.Pixel);
            buttonFont = new Font("Microsoft YaHei UI", 12f * scale, FontStyle.Bold, GraphicsUnit.Pixel);
        }

        private void DisposeFonts()
        {
            if (titleFont != null) titleFont.Dispose();
            if (subFont != null) subFont.Dispose();
            if (labelFont != null) labelFont.Dispose();
            if (valueFont != null) valueFont.Dispose();
            if (buttonFont != null) buttonFont.Dispose();
            titleFont = subFont = labelFont = valueFont = buttonFont = null;
        }

        // ------------------------------------------------------------------
        // Message pump
        // ------------------------------------------------------------------

        private static IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            SettingsWindow self = FromHandle(hWnd);
            if (self == null) return Native.DefWindowProc(hWnd, msg, wParam, lParam);

            if (msg == Native.WM_PAINT)
            {
                self.Paint();
                return IntPtr.Zero;
            }
            if (msg == Native.WM_ERASEBKGND) return (IntPtr)1;
            if (msg == Native.WM_LBUTTONDOWN || msg == Native.WM_MOUSEMOVE || msg == Native.WM_LBUTTONUP)
            {
                int x = (short)((long)lParam & 0xFFFF);
                int y = (short)(((long)lParam >> 16) & 0xFFFF);
                if (msg == Native.WM_LBUTTONDOWN) self.OnMouseDown(x, y);
                else if (msg == Native.WM_MOUSEMOVE) self.OnMouseMove(x, y);
                else self.OnMouseUp(x, y);
                return IntPtr.Zero;
            }
            if (msg == Native.WM_CLOSE)
            {
                Native.DestroyWindow(hWnd);
                return IntPtr.Zero;
            }
            if (msg == Native.WM_DESTROY)
            {
                self.Dispose();
                return IntPtr.Zero;
            }
            return Native.DefWindowProc(hWnd, msg, wParam, lParam);
        }

        private static SettingsWindow FromHandle(IntPtr hwnd)
        {
            for (int i = 0; i < instances.Count; i++)
            {
                if (instances[i].hwnd == hwnd) return instances[i];
            }
            return null;
        }

        // ------------------------------------------------------------------
        // Interaction
        // ------------------------------------------------------------------

        private float ToDesignX(int px)
        {
            return px / scale;
        }

        private float ToDesignY(int px)
        {
            return px / scale;
        }

        private void ApplyWorking()
        {
            working.Density = (int)Math.Round(sliders[0].Value);
            working.Speed = (int)Math.Round(sliders[1].Value);
            working.StreakLength = (int)Math.Round(sliders[2].Value);
            working.Wind = (int)Math.Round(sliders[3].Value);
            working.Gust = (int)Math.Round(sliders[4].Value);
            working.Flow = (int)Math.Round(sliders[5].Value);
            working.Puddle = (int)Math.Round(sliders[6].Value);
            working.DropSize = (int)Math.Round(sliders[7].Value);
            working.Ripple = toggles[0].On;
            working.Lightning = toggles[1].On;
            working.Wake = toggles[2].On;
            if (applied != null) applied(working.Clone());
        }

        private void OnMouseDown(int px, int py)
        {
            float x = ToDesignX(px);
            float y = ToDesignY(py);

            for (int i = 0; i < buttonRect.Length; i++)
            {
                RectangleF r = new RectangleF(buttonRect[i].X / scale, buttonRect[i].Y / scale,
                    buttonRect[i].Width / scale, buttonRect[i].Height / scale);
                if (r.Contains(x, y))
                {
                    if (i == 0)
                    {
                        RainSettings def = RainSettings.Default();
                        sliders[0].Value = def.Density;
                        sliders[1].Value = def.Speed;
                        sliders[2].Value = def.StreakLength;
                        sliders[3].Value = def.Wind;
                        sliders[4].Value = def.Gust;
                        sliders[5].Value = def.Flow;
                        sliders[6].Value = def.Puddle;
                        sliders[7].Value = def.DropSize;
                        toggles[0].On = def.Ripple;
                        toggles[1].On = def.Lightning;
                        toggles[2].On = def.Wake;
                        ApplyWorking();
                    }
                    else if (i == 1)
                    {
                        if (exit != null) exit();
                    }
                    else
                    {
                        if (closed != null) closed();
                    }
                    Invalidate();
                    return;
                }
            }

            for (int i = 0; i < toggles.Count; i++)
            {
                RectangleF r = new RectangleF(toggleRect[i].X / scale, toggleRect[i].Y / scale,
                    toggleRect[i].Width / scale, toggleRect[i].Height / scale);
                r.Inflate(6, 6);
                if (r.Contains(x, y))
                {
                    toggles[i].On = !toggles[i].On;
                    ApplyWorking();
                    Invalidate();
                    return;
                }
            }

            for (int i = 0; i < sliders.Count; i++)
            {
                RectangleF t = trackRect[i];
                RectangleF hit = new RectangleF(t.X / scale - 4, t.Y / scale - 16, t.Width / scale + 8, t.Height / scale + 32);
                if (hit.Contains(x, y))
                {
                    dragSlider = i;
                    Native.SetCapture(hwnd);
                    SetSliderFromX(i, x);
                    return;
                }
            }
        }

        private void OnMouseMove(int px, int py)
        {
            float x = ToDesignX(px);
            float y = ToDesignY(py);
            if (dragSlider >= 0)
            {
                SetSliderFromX(dragSlider, x);
                return;
            }
            int oldSlider = hoverSlider;
            int oldButton = hoverButton;
            hoverSlider = -1;
            hoverButton = -1;
            for (int i = 0; i < sliders.Count; i++)
            {
                RectangleF t = trackRect[i];
                RectangleF hit = new RectangleF(t.X / scale - 4, t.Y / scale - 16, t.Width / scale + 8, t.Height / scale + 32);
                if (hit.Contains(x, y)) { hoverSlider = i; break; }
            }
            for (int i = 0; i < buttonRect.Length; i++)
            {
                RectangleF r = new RectangleF(buttonRect[i].X / scale, buttonRect[i].Y / scale,
                    buttonRect[i].Width / scale, buttonRect[i].Height / scale);
                if (r.Contains(x, y)) { hoverButton = i; break; }
            }
            bool hand = hoverSlider >= 0 || hoverButton >= 0;
            if (hand)
            {
                if (cursorHand == IntPtr.Zero) cursorHand = Native.LoadCursor(IntPtr.Zero, new IntPtr(32649));
                if (cursorHand != IntPtr.Zero) Native.SetCursor(cursorHand);
            }
            if (oldSlider != hoverSlider || oldButton != hoverButton) Invalidate();
        }

        private void OnMouseUp(int px, int py)
        {
            if (dragSlider >= 0)
            {
                dragSlider = -1;
                Native.ReleaseCapture();
            }
        }

        private void SetSliderFromX(int index, float designX)
        {
            Slider s = sliders[index];
            RectangleF t = trackRect[index];
            float left = t.X / scale;
            float width = Math.Max(1f, t.Width / scale);
            double f = (designX - left) / width;
            if (f < 0) f = 0;
            if (f > 1) f = 1;
            double raw = s.Min + (s.Max - s.Min) * f;
            double stepped = s.Min + Math.Round((raw - s.Min) / s.Step) * s.Step;
            if (stepped < s.Min) stepped = s.Min;
            if (stepped > s.Max) stepped = s.Max;
            if (Math.Abs(stepped - s.Value) < 0.0001) return;
            s.Value = stepped;
            ApplyWorking();
            Invalidate();
        }

        private void Invalidate()
        {
            if (hwnd != IntPtr.Zero) Native.InvalidateRect(hwnd, IntPtr.Zero, false);
        }

        // ------------------------------------------------------------------
        // Painting
        // ------------------------------------------------------------------

        private void Paint()
        {
            Native.PAINTSTRUCT ps = new Native.PAINTSTRUCT();
            IntPtr hdc = Native.BeginPaint(hwnd, out ps);
            Native.RECT rc;
            Native.GetClientRect(hwnd, out rc);
            int w = Math.Max(1, rc.Right - rc.Left);
            int h = Math.Max(1, rc.Bottom - rc.Top);

            if (backBuffer == null || backBuffer.Width != w || backBuffer.Height != h)
            {
                if (backBuffer != null) backBuffer.Dispose();
                backBuffer = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            }
            using (Graphics g = Graphics.FromImage(backBuffer))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                Render(g, w, h);
            }
            using (Graphics screen = Graphics.FromHdc(hdc))
            {
                screen.DrawImageUnscaled(backBuffer, 0, 0);
            }
            Native.EndPaint(hwnd, ref ps);
        }

        private void Render(Graphics g, int width, int height)
        {
            Rectangle full = new Rectangle(0, 0, width, height);
            using (LinearGradientBrush bg = new LinearGradientBrush(full,
                Color.FromArgb(255, 9, 22, 33), Color.FromArgb(255, 18, 48, 64), 90f))
            {
                g.FillRectangle(bg, full);
            }
            // Faint rain texture in the header: diagonal streaks behind the title.
            using (Pen hint = new Pen(Color.FromArgb(26, 120, 200, 255), Math.Max(1f, 1.1f * scale)))
            {
                for (int i = 0; i < 26; i++)
                {
                    float x = (i * 37 + 11) % width;
                    float y = (i * 13) % (int)(HeaderHeight * scale);
                    float len = (18 + (i * 7) % 26) * scale;
                    g.DrawLine(hint, x, y, x - len * 0.35f, y + len);
                }
            }

            using (SolidColorBrushHolder holder = new SolidColorBrushHolder())
            {
                using (Font f = titleFont)
                {
                    if (f != null)
                    {
                        g.DrawString("细雨特效", f, holder.Brush(Color.FromArgb(255, 236, 248, 255)), Pad * scale, 16 * scale);
                    }
                }
                if (subFont != null)
                {
                    g.DrawString("雨丝、玻璃水流、积水与涟漪 · 拖动即时生效", subFont,
                        holder.Brush(Color.FromArgb(180, 150, 205, 235)), Pad * scale, 46 * scale);
                }
            }

            for (int i = 0; i < sliders.Count; i++)
            {
                Slider s = sliders[i];
                RectangleF t = trackRect[i];
                RectangleF card = new RectangleF(Pad * scale, t.Top - 34 * scale, width - 2 * Pad * scale, (SliderRow - 8) * scale);
                FillRoundRect(g, card, 10 * scale, Color.FromArgb(20, 255, 255, 255), Color.FromArgb(26, 140, 210, 255));
                if (labelFont != null)
                {
                    g.DrawString(s.Label, labelFont, Brushes.White, card.Left + 14 * scale, card.Top + 10 * scale);
                }
                if (valueFont != null)
                {
                    string text = FormatValue(s);
                    SizeF size = g.MeasureString(text, valueFont);
                    using (SolidColorBrushHolder holder = new SolidColorBrushHolder())
                    {
                        g.DrawString(text, valueFont, holder.Brush(Color.FromArgb(255, 96, 208, 255)),
                            card.Right - 14 * scale - size.Width, card.Top + 10 * scale);
                    }
                }

                FillRoundRect(g, t, t.Height / 2f, Color.FromArgb(46, 255, 255, 255), Color.FromArgb(0, 0, 0, 0));
                float f = (float)((s.Value - s.Min) / Math.Max(0.0001, s.Max - s.Min));
                float thumbX = t.Left + t.Width * f;
                RectangleF fill = new RectangleF(t.Left, t.Top, Math.Max(t.Height, t.Width * f), t.Height);
                if (fill.Width > 2)
                {
                    using (LinearGradientBrush lg = new LinearGradientBrush(
                        new RectangleF(t.Left, t.Top - 1, Math.Max(4f, t.Width), t.Height + 2),
                        Color.FromArgb(255, 41, 182, 246), Color.FromArgb(255, 140, 236, 255), 0f))
                    {
                        FillRoundRect(g, fill, t.Height / 2f, lg);
                    }
                }
                float r = 8.5f * scale;
                using (SolidColorBrushHolder holder = new SolidColorBrushHolder())
                {
                    g.FillEllipse(holder.Brush(Color.FromArgb(60, 120, 220, 255)),
                        thumbX - r - 3 * scale, t.Top + t.Height / 2f - r - 3 * scale, (r + 3 * scale) * 2, (r + 3 * scale) * 2);
                    g.FillEllipse(holder.Brush(Color.White),
                        thumbX - r, t.Top + t.Height / 2f - r, r * 2, r * 2);
                }
            }

            float toggleTop = trackRect.Length > 0 ? trackRect[trackRect.Length - 1].Bottom + 34 * scale : HeaderHeight * scale;
            for (int i = 0; i < toggles.Count; i++)
            {
                Toggle t = toggles[i];
                RectangleF r = toggleRect[i];
                if (labelFont != null)
                {
                    g.DrawString(t.Label, labelFont, Brushes.White, Pad * scale + 14 * scale, r.Top + 3 * scale);
                }
                if (subFont != null)
                {
                    g.DrawString(t.Hint, subFont, Brushes.Gray, Pad * scale + 14 * scale, r.Top + 22 * scale);
                }
                FillRoundRect(g, r, r.Height / 2f,
                    t.On ? Color.FromArgb(255, 41, 182, 246) : Color.FromArgb(46, 255, 255, 255), Color.FromArgb(0, 0, 0, 0));
                float knob = r.Height - 6 * scale;
                float kx = t.On ? r.Right - knob - 3 * scale : r.Left + 3 * scale;
                using (SolidColorBrushHolder holder = new SolidColorBrushHolder())
                {
                    g.FillEllipse(holder.Brush(Color.White), kx, r.Top + 3 * scale, knob, knob);
                }
                toggleTop += ToggleRow * scale;
            }

            DrawButton(g, 0, "恢复默认", false);
            DrawButton(g, 2, "应用", false);
            DrawButton(g, 1, "退出", false);
        }

        private void DrawButton(Graphics g, int index, string text, bool primary)
        {
            RectangleF r = buttonRect[index];
            bool hover = hoverButton == index;
            if (index == 2 && !hover)
            {
                using (LinearGradientBrush lg = new LinearGradientBrush(
                    new RectangleF(r.Left, r.Top, r.Width, r.Height),
                    Color.FromArgb(255, 41, 182, 246), Color.FromArgb(255, 24, 133, 186), 0f))
                {
                    FillRoundRect(g, r, 9 * scale, lg);
                }
            }
            else
            {
                FillRoundRect(g, r, 9 * scale,
                    index == 2 ? Color.FromArgb(255, 96, 214, 255) : Color.FromArgb(26, 255, 255, 255),
                    Color.FromArgb(hover ? 200 : 90, 140, 210, 255));
            }
            if (buttonFont != null)
            {
                SizeF size = g.MeasureString(text, buttonFont);
                using (SolidColorBrushHolder holder = new SolidColorBrushHolder())
                {
                    Color ink = index == 2 ? Color.FromArgb(255, 6, 22, 32) : Color.FromArgb(255, 226, 244, 255);
                    g.DrawString(text, buttonFont, holder.Brush(ink),
                        r.Left + (r.Width - size.Width) / 2f, r.Top + (r.Height - size.Height) / 2f);
                }
            }
        }

        private string FormatValue(Slider s)
        {
            double v = s.Value;
            string text = s.Step >= 1 ? ((int)Math.Round(v)).ToString() : v.ToString("0.##");
            if (!string.IsNullOrEmpty(s.Unit)) text += s.Unit;
            return text;
        }

        private static GraphicsPath RoundRect(RectangleF r, float radius)
        {
            GraphicsPath path = new GraphicsPath();
            float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            if (d <= 0.5f)
            {
                path.AddRectangle(r);
                return path;
            }
            path.AddArc(r.Left, r.Top, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        private static void FillRoundRect(Graphics g, RectangleF r, float radius, Color fill, Color border)
        {
            using (GraphicsPath path = RoundRect(r, radius))
            {
                if (fill.A > 0)
                {
                    using (SolidBrush b = new SolidBrush(fill)) g.FillPath(b, path);
                }
                if (border.A > 0)
                {
                    using (Pen p = new Pen(border, 1f)) g.DrawPath(p, path);
                }
            }
        }

        private static void FillRoundRect(Graphics g, RectangleF r, float radius, Brush fill)
        {
            using (GraphicsPath path = RoundRect(r, radius))
            {
                g.FillPath(fill, path);
            }
        }

        private sealed class SolidColorBrushHolder : IDisposable
        {
            private readonly List<SolidBrush> brushes = new List<SolidBrush>();

            public Brush Brush(Color c)
            {
                SolidBrush b = new SolidBrush(c);
                brushes.Add(b);
                return b;
            }

            public void Dispose()
            {
                for (int i = 0; i < brushes.Count; i++) brushes[i].Dispose();
                brushes.Clear();
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            instances.Remove(this);
            DisposeFonts();
            if (backBuffer != null) backBuffer.Dispose();
            backBuffer = null;
            hwnd = IntPtr.Zero;
        }
    }
}
