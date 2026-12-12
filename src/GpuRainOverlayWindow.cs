using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using GdiRectangle = System.Drawing.Rectangle;
using SharpDX;
using SharpDX.Mathematics.Interop;
using D2D1 = SharpDX.Direct2D1;
using DComp = SharpDX.DirectComposition;
using DXGI = SharpDX.DXGI;

namespace RainEffect
{
    /// <summary>
    /// GPU-rendered monitor overlay for the rain effect: a click-through, always-on-top
    /// composition surface painted with Direct2D.
    ///
    /// The picture is built in four layers so the eye reads depth and wetness instead of a flat
    /// curtain of lines:
    ///   1. rain streaks, split into four depth buckets with different opacity and width,
    ///   2. the water surface along the bottom edge, whose height field is drawn as a real
    ///      polygon, so impacts push a visible wave into the skyline of the water,
    ///   3. water on glass: beads, the film on every window's top edge, the curtain that hangs
    ///      under a window and the rivulets running down,
    ///   4. lightning: a screen flash plus a drawn bolt and the highlight it throws on the water.
    /// </summary>
    public sealed class GpuRainOverlayWindow : IOverlay, IDisposable
    {
        private readonly GpuContext gpu;
        private readonly GdiRectangle bounds;
        private readonly double scale;
        private readonly int dipWidth;
        private readonly int dipHeight;
        private readonly IntPtr hwnd;
        private readonly DXGI.SwapChain1 swapChain;
        private readonly D2D1.Bitmap1 target;
        private readonly DComp.Target compositionTarget;
        private readonly DComp.Visual visual;
        private bool disposed;

        private readonly WindowTracker tracker;
        private readonly bool cpuOnly;

        // Brushes.
        private D2D1.SolidColorBrush rainFar;
        private D2D1.SolidColorBrush rainMid;
        private D2D1.SolidColorBrush rainNear;
        private D2D1.SolidColorBrush rainHead;
        private D2D1.SolidColorBrush dropBody;
        private D2D1.SolidColorBrush dropHi;
        private D2D1.SolidColorBrush filmBody;
        private D2D1.SolidColorBrush filmLine;
        private D2D1.SolidColorBrush runnerBody;
        private D2D1.SolidColorBrush runnerHi;
        private D2D1.SolidColorBrush splashMist;
        private D2D1.SolidColorBrush splashDrop;
        private D2D1.SolidColorBrush surfaceLine;
        private D2D1.SolidColorBrush surfaceFoam;
        private D2D1.SolidColorBrush rippleBrush;
        private D2D1.SolidColorBrush glintBrush;
        private D2D1.SolidColorBrush flashBrush;
        private D2D1.SolidColorBrush boltBrush;
        private D2D1.SolidColorBrush reflectBrush;
        private D2D1.LinearGradientBrush waterFill;
        private D2D1.LinearGradientBrush waterDeep;
        private D2D1.GradientStopCollection waterStops;
        private D2D1.GradientStopCollection deepStops;

        // Deterministic surface sparkles: fixed x, animated only in brightness.
        private double[] glintX = new double[0];
        private double[] glintY = new double[0];
        private double[] glintLen = new double[0];
        private double[] glintPhase = new double[0];
        private int glintCount;

        private int frames;
        private double simMs, renderMs;
        private double maxSimMs;

        public RainEngine Engine;

        public GdiRectangle Bounds { get { return bounds; } }
        public double Scale { get { return scale; } }

        public GpuRainOverlayWindow(GpuContext gpu, WindowTracker tracker, GdiRectangle physicalBounds, uint dpi,
            uint systemDpi, RainSettings settings, int seed)
        {
            this.gpu = gpu;
            this.tracker = tracker;
            bounds = physicalBounds;
            scale = dpi / 96.0;
            if (scale < 1) scale = 1;
            dipWidth = Math.Max(1, (int)Math.Round(physicalBounds.Width / scale));
            dipHeight = Math.Max(1, (int)Math.Round(physicalBounds.Height / scale));
            cpuOnly = false;

            int exStyle = Native.WS_EX_LAYERED | Native.WS_EX_NOREDIRECTIONBITMAP | Native.WS_EX_TRANSPARENT | Native.WS_EX_TOPMOST |
                          Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE;
            hwnd = Native.CreateWindowEx(exStyle, (IntPtr)OverlayWindowClass.Atom, IntPtr.Zero, Native.WS_POPUP,
                physicalBounds.X, physicalBounds.Y, physicalBounds.Width, physicalBounds.Height,
                IntPtr.Zero, IntPtr.Zero, Native.GetModuleHandle(null), IntPtr.Zero);
            if (hwnd == IntPtr.Zero)
            {
                throw new InvalidOperationException("CreateWindowEx failed: " + Marshal.GetLastWin32Error());
            }

            swapChain = gpu.CreateSwapChain(dipWidth, dipHeight);
            target = gpu.CreateTargetBitmap(swapChain);

            visual = gpu.CreateVisual();
            visual.Content = swapChain;
            RawMatrix3x2 transform = new RawMatrix3x2((float)scale, 0, 0, (float)scale, 0, 0);
            visual.SetTransform(ref transform);
            compositionTarget = gpu.CreateTarget(hwnd);
            compositionTarget.Root = visual;
            gpu.Commit();

            CreateBrushes();
            CreateGlints(seed);

            Engine = new RainEngine(dipWidth, dipHeight, settings, seed);

            DebugLog.Write("rain overlay hwnd=" + hwnd + " bounds=" + physicalBounds + " dpi=" + dpi +
                " scale=" + scale + " target=" + dipWidth + "x" + dipHeight +
                " exstyle=0x" + Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE).ToString("X8"));

            SyncWindows();
            Render();
            Native.ShowWindow(hwnd, Native.SW_SHOWNOACTIVATE);
            Native.SetWindowPos(hwnd, new IntPtr(Native.HWND_TOPMOST), 0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        }

        private void CreateBrushes()
        {
            D2D1.DeviceContext ctx = gpu.Context;
            rainFar = new D2D1.SolidColorBrush(ctx, new Color4(0.62f, 0.78f, 0.95f, 1f));
            rainFar.Opacity = 0.10f;
            rainMid = new D2D1.SolidColorBrush(ctx, new Color4(0.70f, 0.85f, 1.0f, 1f));
            rainMid.Opacity = 0.19f;
            rainNear = new D2D1.SolidColorBrush(ctx, new Color4(0.80f, 0.91f, 1.0f, 1f));
            rainNear.Opacity = 0.30f;
            rainHead = new D2D1.SolidColorBrush(ctx, new Color4(0.92f, 0.97f, 1.0f, 1f));
            rainHead.Opacity = 0.5f;

            dropBody = new D2D1.SolidColorBrush(ctx, new Color4(0.52f, 0.74f, 0.92f, 1f));
            dropBody.Opacity = 0.22f;
            dropHi = new D2D1.SolidColorBrush(ctx, new Color4(1f, 1f, 1f, 1f));
            dropHi.Opacity = 0.5f;

            filmBody = new D2D1.SolidColorBrush(ctx, new Color4(0.56f, 0.80f, 0.96f, 1f));
            filmBody.Opacity = 0.30f;
            filmLine = new D2D1.SolidColorBrush(ctx, new Color4(0.85f, 0.95f, 1f, 1f));
            filmLine.Opacity = 0.45f;

            runnerBody = new D2D1.SolidColorBrush(ctx, new Color4(0.58f, 0.83f, 1f, 1f));
            runnerBody.Opacity = 0.34f;
            runnerHi = new D2D1.SolidColorBrush(ctx, new Color4(1f, 1f, 1f, 1f));
            runnerHi.Opacity = 0.62f;

            splashMist = new D2D1.SolidColorBrush(ctx, new Color4(0.78f, 0.90f, 1f, 1f));
            splashMist.Opacity = 0.32f;
            splashDrop = new D2D1.SolidColorBrush(ctx, new Color4(0.88f, 0.96f, 1f, 1f));
            splashDrop.Opacity = 0.46f;

            surfaceLine = new D2D1.SolidColorBrush(ctx, new Color4(0.74f, 0.93f, 1f, 1f));
            surfaceLine.Opacity = 0.68f;
            surfaceFoam = new D2D1.SolidColorBrush(ctx, new Color4(0.95f, 0.99f, 1f, 1f));
            surfaceFoam.Opacity = 0.30f;
            rippleBrush = new D2D1.SolidColorBrush(ctx, new Color4(0.85f, 0.96f, 1f, 1f));
            rippleBrush.Opacity = 0.5f;
            glintBrush = new D2D1.SolidColorBrush(ctx, new Color4(1f, 1f, 1f, 1f));
            glintBrush.Opacity = 0.22f;
            reflectBrush = new D2D1.SolidColorBrush(ctx, new Color4(0.02f, 0.07f, 0.11f, 1f));
            reflectBrush.Opacity = 0.30f;
            flashBrush = new D2D1.SolidColorBrush(ctx, new Color4(0.85f, 0.93f, 1f, 1f));
            flashBrush.Opacity = 0f;
            boltBrush = new D2D1.SolidColorBrush(ctx, new Color4(0.97f, 0.99f, 1f, 1f));
            boltBrush.Opacity = 1f;

            float[] pos = new float[] { 0f, 0.30f, 1f };
            Color4[] cols = new Color4[]
            {
                new Color4(0.42f, 0.68f, 0.82f, 0.10f),
                new Color4(0.22f, 0.50f, 0.70f, 0.40f),
                new Color4(0.04f, 0.13f, 0.20f, 0.74f)
            };
            waterStops = gpu.CreateStops(pos, cols);
            float[] pos2 = new float[] { 0f, 1f };
            Color4[] cols2 = new Color4[]
            {
                new Color4(0.03f, 0.10f, 0.16f, 0.10f),
                new Color4(0.01f, 0.05f, 0.09f, 0.55f)
            };
            deepStops = gpu.CreateStops(pos2, cols2);

            D2D1.LinearGradientBrushProperties p = new D2D1.LinearGradientBrushProperties();
            p.StartPoint = new RawVector2(0f, dipHeight * 0.8f);
            p.EndPoint = new RawVector2(0f, dipHeight);
            waterFill = new D2D1.LinearGradientBrush(ctx, p, waterStops);
            waterDeep = new D2D1.LinearGradientBrush(ctx, p, deepStops);
        }

        private void CreateGlints(int seed)
        {
            Rng rng = new Rng(seed * 31 + 7);
            glintCount = Math.Max(8, (int)(dipWidth / 90.0));
            glintX = new double[glintCount];
            glintY = new double[glintCount];
            glintLen = new double[glintCount];
            glintPhase = new double[glintCount];
            for (int i = 0; i < glintCount; i++)
            {
                glintX[i] = rng.Range(0.0, dipWidth);
                glintY[i] = rng.Range(0.18, 0.95);
                glintLen[i] = rng.Range(18.0, 90.0);
                glintPhase[i] = rng.Range(0.0, Math.PI * 2.0);
            }
        }

        // ------------------------------------------------------------------
        // Window tracking
        // ------------------------------------------------------------------

        private readonly double[] spanTmp = new double[2];

        private void SyncWindows()
        {
            Engine.BeginWindowSync();
            List<WindowEdge> list = tracker.Windows;
            for (int i = 0; i < list.Count; i++)
            {
                WindowEdge edge = list[i];
                if (!edge.Collectable) continue;
                int l, t, r, b;
                if (!tracker.TryGetBounds(edge.Hwnd, out l, out t, out r, out b))
                {
                    l = edge.Left; t = edge.Top; r = edge.Right; b = edge.Bottom;
                }
                if (r <= bounds.Left || l >= bounds.Right || t < bounds.Top || t > bounds.Bottom) continue;
                double left = (Math.Max(l, bounds.Left) - bounds.X) / scale;
                double right = (Math.Min(r, bounds.Right) - bounds.X) / scale;
                double top = (t - bounds.Y) / scale;
                double bottom = (Math.Min(b, bounds.Bottom) - bounds.Y) / scale;
                if (right - left < 12.0) continue;
                Engine.EnsureWindow(edge.Hwnd, left, top, right, bottom);
            }
            Engine.EndWindowSync();
        }

        public void Update(double cursorX, double cursorY)
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            SyncWindows();
            double localX = (cursorX - bounds.X) / scale;
            double localY = (cursorY - bounds.Y) / scale;
            Engine.OnMouse(localX, localY);
            Engine.Update();
            long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
            Render();
            long t2 = System.Diagnostics.Stopwatch.GetTimestamp();

            double hz = System.Diagnostics.Stopwatch.Frequency / 1000.0;
            simMs = (t1 - t0) / hz;
            renderMs = (t2 - t1) / hz;
            if (simMs > maxSimMs) maxSimMs = simMs;

            frames++;
            if (frames % 180 == 0)
            {
                DebugLog.Write("rain frames=" + frames + " simMs=" + simMs.ToString("0.00") +
                    " renderMs=" + renderMs.ToString("0.00") + " maxSimMs=" + maxSimMs.ToString("0.00") +
                    " streaks=" + Engine.StreakCount + " drops=" + Engine.CountDroplets() +
                    " runners=" + Engine.Runners.Count + " windows=" + Engine.Windows.Count +
                    " ripples=" + Engine.Ripples.Count + " depth=" + Engine.WaterDepth.ToString("0.0") +
                    " flash=" + Engine.Flash.ToString("0.00"));
            }
        }

        public void ApplySettings(RainSettings settings)
        {
            Engine.ApplySettings(settings);
        }

        public void Close()
        {
            Dispose();
        }

        // ------------------------------------------------------------------
        // Rendering
        // ------------------------------------------------------------------

        private void Render()
        {
            D2D1.DeviceContext ctx = gpu.Context;
            int step = 0;
            try
            {
                step = 1;
                ctx.Target = target;
                step = 2;
                ctx.BeginDraw();
                step = 3;
                ctx.Clear(null);

                if (Environment.GetEnvironmentVariable("RAIN_PROBE") == "1")
                {
                    step = 4;
                    ctx.EndDraw();
                    swapChain.Present(0, DXGI.PresentFlags.None);
                    return;
                }

                bool deep = Environment.GetEnvironmentVariable("RAIN_PROBE") == "2";
                long pa, pb;
                step = 5;
                DrawRain(ctx);
                if (deep) ctx.Flush(out pa, out pb);
                step = 6;
                DrawSurface(ctx);
                if (deep) ctx.Flush(out pa, out pb);
                step = 7;
                DrawWaterReflections(ctx);
                if (deep) ctx.Flush(out pa, out pb);
                step = 8;
                DrawSplashes(ctx);
                if (deep) ctx.Flush(out pa, out pb);
                step = 9;
                DrawDroplets(ctx);
                if (deep) ctx.Flush(out pa, out pb);
                step = 10;
                DrawWindows(ctx);
                if (deep) ctx.Flush(out pa, out pb);
                step = 11;
                DrawRunners(ctx);
                if (deep) ctx.Flush(out pa, out pb);
                step = 12;
                DrawFlash(ctx);
                if (deep) ctx.Flush(out pa, out pb);
                step = 13;
                ctx.Transform = new RawMatrix3x2(1, 0, 0, 1, 0, 0);
                step = 14;
                ctx.EndDraw();
                step = 15;
                swapChain.Present(0, DXGI.PresentFlags.None);
            }
            catch (Exception ex)
            {
                DebugLog.WriteAlways("render step=" + step + " " + ex.GetType().Name + ": " + ex.Message);
                if (step <= 2) throw;
            }
        }

        private void DrawRain(D2D1.DeviceContext ctx)
        {
            int count = Engine.StreakCount;
            Streak[] s = Engine.Streaks;
            // Four opacity buckets, one brush state change each.
            for (int bucket = 0; bucket < 4; bucket++)
            {
                D2D1.SolidColorBrush brush;
                if (bucket == 0) brush = rainFar;
                else if (bucket == 1) brush = rainMid;
                else if (bucket == 2) brush = rainNear;
                else brush = rainNear;
                if (bucket == 3) brush.Opacity = 0.38f;

                for (int i = 0; i < count; i++)
                {
                    Streak k = s[i];
                    int b;
                    if (k.Depth < 0.25) b = 0;
                    else if (k.Depth < 0.5) b = 1;
                    else if (k.Depth < 0.75) b = 2;
                    else b = 3;
                    if (b != bucket) continue;
                    double ux = k.VX;
                    double uy = k.VY;
                    double mag = Math.Sqrt(ux * ux + uy * uy);
                    if (mag < 0.001) mag = 1.0;
                    ux /= mag; uy /= mag;
                    float x0 = (float)k.X;
                    float y0 = (float)k.Y;
                    float x1 = (float)(k.X - ux * k.Len);
                    float y1 = (float)(k.Y - uy * k.Len);
                    // A slight bow along the fall path sells air resistance without a per-streak path object.
                    float bow = (float)(Math.Sin(k.Sway + k.Y * 0.006) * (0.6 + 1.1 * k.Depth));
                    float mx = (x0 + x1) * 0.5f + bow;
                    float my = (y0 + y1) * 0.5f;
                    float w = (float)k.Width;
                    if (w < 0.45f) w = 0.45f;
                    if (float.IsNaN(w) || float.IsInfinity(w)) w = 0.8f;
                    ctx.DrawLine(new RawVector2(x0, y0), new RawVector2(mx, my), brush, w);
                    ctx.DrawLine(new RawVector2(mx, my), new RawVector2(x1, y1), brush, w * 0.75f);
                }
                if (bucket == 3) brush.Opacity = 0.30f;
            }

            // Bright heads only on the near layer: cheap but reads as motion blur.
            for (int i = 0; i < count; i++)
            {
                Streak k = s[i];
                if (k.Depth < 0.78) continue;
                float r = (float)(k.Width * 1.4);
                ctx.FillEllipse(new D2D1.Ellipse(new RawVector2((float)k.X, (float)k.Y), r, r * 1.7f), rainHead);
            }
        }

        private void DrawSurface(D2D1.DeviceContext ctx)
        {
            double depth = Engine.WaterDepth;
            if (depth <= 0.6) return;
            double line = Engine.WaterLine;
            int n = Engine.SurfCount;
            if (n < 3) return;

            D2D1.PathGeometry pg = new D2D1.PathGeometry(gpu.D2dFactory);
            try
            {
                using (D2D1.GeometrySink sink = pg.Open())
                {
                    sink.BeginFigure(new RawVector2(0f, (float)dipHeight), D2D1.FigureBegin.Filled);
                    for (int i = 0; i < n; i++)
                    {
                        double x = i * (Engine.Width / (n - 1));
                        sink.AddLine(new RawVector2((float)x, (float)(line - Engine.SurfH[i])));
                    }
                    sink.AddLine(new RawVector2((float)dipWidth, (float)dipHeight));
                    sink.EndFigure(D2D1.FigureEnd.Closed);
                    sink.Close();
                }

            D2D1.LinearGradientBrushProperties p = new D2D1.LinearGradientBrushProperties();
            p.StartPoint = new RawVector2(0f, (float)(line - 8.0));
            p.EndPoint = new RawVector2(0f, (float)dipHeight);
            waterFill.StartPoint = p.StartPoint;
            waterFill.EndPoint = p.EndPoint;
            waterDeep.StartPoint = p.StartPoint;
            waterDeep.EndPoint = new RawVector2(0f, (float)(line + depth * 1.4));

            ctx.FillGeometry(pg, waterFill);
            ctx.FillGeometry(pg, waterDeep);

            // The waterline itself: a bright, slightly broken edge that rides the height field.
            float lw = 1.1f;
            for (int i = 0; i + 1 < n; i++)
            {
                double x0 = i * (Engine.Width / (n - 1));
                double x1 = (i + 1) * (Engine.Width / (n - 1));
                double h0 = Engine.SurfH[i];
                double h1 = Engine.SurfH[i + 1];
                double slope = Math.Abs(h1 - h0);
                if (i % 2 == 0)
                {
                    surfaceLine.Opacity = (float)Math.Min(0.75, 0.35 + slope * 0.5);
                    ctx.DrawLine(new RawVector2((float)x0, (float)(line - h0)),
                                 new RawVector2((float)x1, (float)(line - h1)), surfaceLine, lw);
                }
                else if (slope > 1.2)
                {
                    surfaceFoam.Opacity = (float)Math.Min(0.4, slope * 0.12);
                    ctx.DrawLine(new RawVector2((float)x0, (float)(line - h0 - 1.0)),
                                 new RawVector2((float)x1, (float)(line - h1 - 1.0)), surfaceFoam, 1.6f);
                }
            }
            surfaceLine.Opacity = 0.68f;

            // A second, lower waterline: the far shore of the puddle, darker and calmer.
            surfaceFoam.Opacity = 0.10f;
            for (int i = 0; i + 1 < n; i += 2)
            {
                double x0 = i * (Engine.Width / (n - 1));
                double x1 = (i + 2 < n ? i + 2 : n - 1) * (Engine.Width / (n - 1));
                double y = line + depth * 0.55;
                ctx.DrawLine(new RawVector2((float)x0, (float)(y - Engine.SurfH[i] * 0.35)),
                             new RawVector2((float)x1, (float)(y - Engine.SurfH[i] * 0.35)), surfaceFoam, 1.0f);
            }
            surfaceFoam.Opacity = 0.30f;

            // Sparkles riding the surface.
            for (int i = 0; i < glintCount; i++)
            {
                double yy = line + Engine.WaterDepth * glintY[i];
                int idx = (int)(glintX[i] / Engine.Width * (n - 1));
                if (idx < 0) idx = 0;
                if (idx >= n) idx = n - 1;
                yy -= Engine.SurfH[idx] * 0.8;
                double tw = 0.35 + 0.65 * Math.Abs(Math.Sin(Engine.WaterTime * 1.7 + glintPhase[i]));
                glintBrush.Opacity = (float)(0.16 * tw);
                double len = glintLen[i] * (0.6 + 0.5 * tw);
                double x = glintX[i] + Math.Sin(Engine.WaterTime * 0.4 + glintPhase[i]) * 7.0;
                ctx.DrawLine(new RawVector2((float)x, (float)yy),
                             new RawVector2((float)(x + len), (float)yy), glintBrush, 1.2f);
            }
            glintBrush.Opacity = 0.22f;

            // Ripples.
            for (int i = 0; i < Engine.Ripples.Count; i++)
            {
                Ripple r = Engine.Ripples[i];
                double t = r.Age / r.Life;
                if (t >= 1.0) continue;
                double rad = r.MaxR * Fx.EaseOut(t);
                double alpha = r.Strength * (1.0 - t) * (1.0 - t);
                rippleBrush.Opacity = (float)Fx.Clamp(alpha, 0.0, 0.6);
                double rx = rad;
                double ry = r.Kind == 0 ? Math.Max(1.2, rad * 0.30) : Math.Max(1.0, rad);
                ctx.DrawEllipse(new D2D1.Ellipse(new RawVector2((float)r.X, (float)r.Y), (float)rx, (float)ry),
                    rippleBrush, 1.0f);
                if (rad > 9.0 && r.Kind == 0)
                {
                    rippleBrush.Opacity = (float)Fx.Clamp(alpha * 0.5, 0.0, 0.35);
                    ctx.DrawEllipse(new D2D1.Ellipse(new RawVector2((float)r.X, (float)r.Y),
                        (float)(rx * 0.55), (float)(ry * 0.55)), rippleBrush, 0.9f);
                }
            }
            rippleBrush.Opacity = 0.5f;
            pg.Dispose();
            }
            finally
            {
                // nothing to unwind: the geometry is released above
            }
        }

        private void DrawWaterReflections(D2D1.DeviceContext ctx)
        {
            if (Engine.WaterDepth <= 0.6) return;
            double line = Engine.WaterLine;
            // Every window above the puddle throws a soft dark reflection into it; the ripple
            // height field bends that reflection instead of sliding a flat rectangle around.
            int n = Engine.SurfCount;
            for (int i = 0; i < Engine.Windows.Count; i++)
            {
                WindowWater w = Engine.Windows[i];
                if (w.Bottom < line - 4.0) continue;
                double top = Math.Max(line - 6.0, w.Top);
                if (top > Engine.Height) continue;
                reflectBrush.Opacity = 0.10f;
                ctx.FillRectangle(new RawRectangleF((float)w.Left, (float)top, (float)w.Right, (float)dipHeight), reflectBrush);
                // Bright lip where the reflection meets the waterline.
                int idx = (int)(w.Left / Engine.Width * (n - 1));
                double h = idx >= 0 && idx < n ? Engine.SurfH[idx] : 0.0;
                surfaceLine.Opacity = 0.16f;
                ctx.DrawLine(new RawVector2((float)w.Left, (float)(line - h + 1.0)),
                             new RawVector2((float)w.Right, (float)(line - h + 1.0)), surfaceLine, 0.8f);
                surfaceLine.Opacity = 0.68f;
            }
            reflectBrush.Opacity = 0.30f;
        }

        private void DrawSplashes(D2D1.DeviceContext ctx)
        {
            for (int i = 0; i < Engine.Splashes.Count; i++)
            {
                Splash s = Engine.Splashes[i];
                double t = s.Age / s.Life;
                if (t >= 1.0) continue;
                double fade = 1.0 - t;
                if (s.Kind == 0)
                {
                    splashMist.Opacity = (float)(0.22 * fade);
                    double r = s.R * (0.6 + t * 1.4);
                    ctx.FillEllipse(new D2D1.Ellipse(new RawVector2((float)s.X, (float)s.Y), (float)r, (float)r), splashMist);
                }
                else
                {
                    splashDrop.Opacity = (float)(0.5 * fade);
                    double mag = Math.Sqrt(s.VX * s.VX + s.VY * s.VY);
                    if (mag < 0.001) mag = 1.0;
                    double ux = s.VX / mag, uy = s.VY / mag;
                    double len = s.R * (2.4 + (s.Kind == 2 ? 2.0 : 0.6));
                    ctx.DrawLine(new RawVector2((float)(s.X - ux * len), (float)(s.Y - uy * len)),
                                 new RawVector2((float)s.X, (float)s.Y), splashDrop,
                                 (float)Math.Max(0.7, s.R * 0.75));
                }
            }
            splashMist.Opacity = 0.32f;
            splashDrop.Opacity = 0.46f;
        }

        private void DrawDroplets(D2D1.DeviceContext ctx)
        {
            for (int i = 0; i < Engine.Droplets.Count; i++)
            {
                Droplet d = Engine.Droplets[i];
                double stretch = d.Falling ? 1.9 : 1.0 + Math.Min(0.5, d.VY / 260.0);
                double rx = d.R;
                double ry = d.R * (1.08 + 0.22 * stretch);
                dropBody.Opacity = (float)Math.Min(0.34, 0.14 + d.R * 0.016);
                ctx.FillEllipse(new D2D1.Ellipse(new RawVector2((float)d.X, (float)d.Y), (float)rx, (float)ry), dropBody);
                dropHi.Opacity = 0.42f;
                ctx.FillEllipse(new D2D1.Ellipse(new RawVector2((float)(d.X - rx * 0.32), (float)(d.Y - ry * 0.36)),
                    (float)Math.Max(0.4, rx * 0.34), (float)Math.Max(0.4, ry * 0.30)), dropHi);
                if (d.R > 5.0)
                {
                    dropHi.Opacity = 0.18f;
                    ctx.FillEllipse(new D2D1.Ellipse(new RawVector2((float)(d.X + rx * 0.28), (float)(d.Y + ry * 0.42)),
                        (float)Math.Max(0.3, rx * 0.22), (float)Math.Max(0.3, ry * 0.18)), dropHi);
                }
            }
            dropBody.Opacity = 0.22f;
            dropHi.Opacity = 0.5f;
        }

        private void DrawWindows(D2D1.DeviceContext ctx)
        {
            if (Engine.Settings.Flow <= 0) return;
            for (int i = 0; i < Engine.Windows.Count; i++)
            {
                WindowWater w = Engine.Windows[i];
                double ridge = Math.Min(4.2, w.Ridge * 1.5);

                // Film on the top edge: a filled ribbon whose crest follows the per-column water.
                if (w.Cap != null && w.CapCount > 2)
                {
                    D2D1.PathGeometry pg = new D2D1.PathGeometry(gpu.D2dFactory);
                    using (D2D1.GeometrySink sink = pg.Open())
                    {
                        sink.BeginFigure(new RawVector2((float)w.Left, (float)(w.Top + 1.0)), D2D1.FigureBegin.Filled);
                        for (int k = 0; k < w.CapCount; k++)
                        {
                            double x = w.Left + k * RainEngine.Spacing;
                            if (x > w.Right) break;
                            double h = Math.Min(ridge, w.Cap[k] * 1.25);
                            sink.AddLine(new RawVector2((float)x, (float)(w.Top - h)));
                        }
                        sink.AddLine(new RawVector2((float)w.Right, (float)(w.Top + 1.0)));
                        sink.EndFigure(D2D1.FigureEnd.Closed);
                        sink.Close();
                    }
                    filmBody.Opacity = 0.30f;
                    ctx.FillGeometry(pg, filmBody);
                    // Crest highlight.
                    filmLine.Opacity = 0.35f;
                    for (int k = 0; k + 1 < w.CapCount; k++)
                    {
                        double x0 = w.Left + k * RainEngine.Spacing;
                        double x1 = w.Left + (k + 1) * RainEngine.Spacing;
                        if (x1 > w.Right) break;
                        double h0 = Math.Min(ridge, w.Cap[k] * 1.25);
                        double h1 = Math.Min(ridge, w.Cap[k + 1] * 1.25);
                        if (h0 < 0.4 && h1 < 0.4) continue;
                        ctx.DrawLine(new RawVector2((float)x0, (float)(w.Top - h0)),
                                     new RawVector2((float)x1, (float)(w.Top - h1)), filmLine, 0.9f);
                    }
                    pg.Dispose();
                }

                // Corner spill: water hugging the left and right frame.
                filmLine.Opacity = 0.30f;
                double spillLen = Math.Min(w.H * 0.5, 8.0 + (w.SpillL + w.SpillR) * 26.0 + 10.0);
                filmBody.Opacity = 0.20f;
                ctx.FillRectangle(new RawRectangleF((float)w.Left, (float)w.Top, (float)(w.Left + 1.6), (float)(w.Top + spillLen)), filmBody);
                ctx.FillRectangle(new RawRectangleF((float)(w.Right - 1.6), (float)w.Top, (float)w.Right, (float)(w.Top + spillLen)), filmBody);
                ctx.DrawLine(new RawVector2((float)(w.Left + 0.8), (float)w.Top),
                             new RawVector2((float)(w.Left + 0.8), (float)(w.Top + spillLen)), filmLine, 0.8f);
                ctx.DrawLine(new RawVector2((float)(w.Right - 0.8), (float)w.Top),
                             new RawVector2((float)(w.Right - 0.8), (float)(w.Top + spillLen)), filmLine, 0.8f);

                // Curtain under the bottom edge plus the beads that are about to fall.
                if (w.Curtain > 0.15 && w.Bottom < dipHeight - 2.0)
                {
                    filmBody.Opacity = (float)Math.Min(0.26, 0.06 + w.Curtain * 0.05);
                    ctx.FillRectangle(new RawRectangleF((float)w.Left, (float)w.Bottom,
                        (float)w.Right, (float)(w.Bottom + w.Curtain * 1.4)), filmBody);
                    filmLine.Opacity = 0.26f;
                    ctx.DrawLine(new RawVector2((float)w.Left, (float)w.Bottom),
                                 new RawVector2((float)w.Right, (float)w.Bottom), filmLine, 0.8f);

                    // Hanging drops: 3-7 per window, swaying as they swell.
                    int beads = (int)Math.Min(7.0, 2.0 + w.W / 220.0);
                    for (int b = 0; b < beads; b++)
                    {
                        double bx = w.Left + (b + 0.5) * w.W / beads;
                        double phase = Engine.WaterTime * 2.2 + b * 1.7 + w.Left;
                        double sway = Math.Sin(phase) * 0.8;
                        double r = 1.0 + (0.5 + 0.5 * Math.Sin(phase * 1.7)) * w.Curtain * 0.5;
                        dropBody.Opacity = 0.30f;
                        ctx.FillEllipse(new D2D1.Ellipse(new RawVector2((float)(bx + sway), (float)(w.Bottom + r)),
                            (float)r, (float)(r * 1.5)), dropBody);
                        dropHi.Opacity = 0.35f;
                        ctx.FillEllipse(new D2D1.Ellipse(new RawVector2((float)(bx + sway - r * 0.3), (float)(w.Bottom + r * 0.7)),
                            (float)Math.Max(0.3, r * 0.32), (float)Math.Max(0.3, r * 0.4)), dropHi);
                    }
                    dropBody.Opacity = 0.22f;
                    dropHi.Opacity = 0.5f;
                }
            }
            filmBody.Opacity = 0.30f;
            filmLine.Opacity = 0.45f;
        }

        private void DrawRunners(D2D1.DeviceContext ctx)
        {
            for (int i = 0; i < Engine.Runners.Count; i++)
            {
                Runner r = Engine.Runners[i];
                double r0 = Math.Max(0.8, r.R);
                // Wet trail: long faint stroke, then a bright core near the bead.
                runnerBody.Opacity = (float)Math.Min(0.34, 0.12 + r.Brightness * 0.16);
                ctx.DrawLine(new RawVector2((float)r.X, (float)(r.Y - r.TrailLen)),
                             new RawVector2((float)r.X, (float)r.Y), runnerBody, (float)(r0 * 0.9));
                runnerBody.Opacity = 0.30f;
                ctx.DrawLine(new RawVector2((float)r.X, (float)(r.Y - r.TrailLen * 0.32)),
                             new RawVector2((float)r.X, (float)r.Y), runnerBody, (float)(r0 * 1.3));

                dropBody.Opacity = 0.30f;
                ctx.FillEllipse(new D2D1.Ellipse(new RawVector2((float)r.X, (float)r.Y),
                    (float)r0, (float)(r0 * (1.15 + Math.Min(0.4, r.VY / 400.0)))), dropBody);
                runnerHi.Opacity = 0.55f;
                ctx.FillEllipse(new D2D1.Ellipse(new RawVector2((float)(r.X - r0 * 0.32), (float)(r.Y - r0 * 0.36)),
                    (float)Math.Max(0.35, r0 * 0.32), (float)Math.Max(0.35, r0 * 0.34)), runnerHi);
            }
            runnerBody.Opacity = 0.34f;
            runnerHi.Opacity = 0.62f;
            dropBody.Opacity = 0.22f;
        }

        private void DrawFlash(D2D1.DeviceContext ctx)
        {
            double flash = Engine.Flash;
            if (flash <= 0.004) return;
            flashBrush.Opacity = (float)Math.Min(0.16, 0.16 * flash);
            ctx.FillRectangle(new RawRectangleF(0, 0, dipWidth, dipHeight), flashBrush);
            flashBrush.Opacity = 0f;

            if (Engine.BoltCount > 2)
            {
                boltBrush.Opacity = (float)Math.Min(0.9, flash * 1.4);
                for (int i = 0; i + 1 < Engine.BoltCount; i++)
                {
                    ctx.DrawLine(new RawVector2((float)Engine.BoltX[i], (float)Engine.BoltY[i]),
                                 new RawVector2((float)Engine.BoltX[i + 1], (float)Engine.BoltY[i + 1]), boltBrush, 2.2f);
                }
                boltBrush.Opacity = (float)Math.Min(0.2, flash * 0.3);
                for (int i = 0; i + 1 < Engine.BoltCount; i++)
                {
                    ctx.DrawLine(new RawVector2((float)Engine.BoltX[i], (float)Engine.BoltY[i]),
                                 new RawVector2((float)Engine.BoltX[i + 1], (float)Engine.BoltY[i + 1]), boltBrush, 11f);
                }
                boltBrush.Opacity = 1f;
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (waterFill != null) waterFill.Dispose();
            if (waterDeep != null) waterDeep.Dispose();
            if (waterStops != null) waterStops.Dispose();
            if (deepStops != null) deepStops.Dispose();
            D2D1.SolidColorBrush[] all = new D2D1.SolidColorBrush[]
            {
                rainFar, rainMid, rainNear, rainHead, dropBody, dropHi, filmBody, filmLine,
                runnerBody, runnerHi, splashMist, splashDrop, surfaceLine, surfaceFoam,
                rippleBrush, glintBrush, flashBrush, boltBrush, reflectBrush
            };
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i] != null) all[i].Dispose();
            }
            if (target != null) target.Dispose();
            if (compositionTarget != null) compositionTarget.Dispose();
            if (visual != null) visual.Dispose();
            if (swapChain != null) swapChain.Dispose();
            if (hwnd != IntPtr.Zero) Native.DestroyWindow(hwnd);
        }
    }
}
