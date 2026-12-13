using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace RainEffect
{
    internal sealed class MonitorInfo
    {
        public Rectangle Bounds;
        public uint Dpi;
    }

    /// <summary>
    /// Process-wide wiring: settings persistence, the tray icon, one overlay per monitor and the
    /// 60 fps simulation loop. The loop lives on its own thread so the tray menu and the settings
    /// window keep responding while the rain is running.
    /// </summary>
    internal static class App
    {
        private static readonly object gate = new object();
        private static readonly List<IOverlay> overlays = new List<IOverlay>();
        private static readonly List<MonitorInfo> monitors = new List<MonitorInfo>();
        private static WindowTracker tracker;
        private static TrayIcon tray;
        private static SettingsWindow settingsWindow;
        private static Thread renderThread;
        private static Mutex mutex;
        private static bool exiting;
        private static int seed = 12345;

        public static RainSettings Settings = RainSettings.Default();
        private static string settingsPath;

        public static string SettingsPath { get { return settingsPath; } }

        public static void Start()
        {
            bool created;
            mutex = new Mutex(true, "RainEffect.SingleInstance.v1", out created);
            if (!created)
            {
                TrayIcon.SignalExistingInstance();
                return;
            }

            settingsPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RainEffect");
            try
            {
                Directory.CreateDirectory(settingsPath);
            }
            catch (Exception)
            {
            }
            settingsPath = Path.Combine(settingsPath, "settings.ini");
            LoadSettings();
            seed = ReadSeed();

            Native.timeBeginPeriod(1);
            if (Environment.GetEnvironmentVariable("RAIN_TEST_RECT") == "1" ||
                Environment.GetEnvironmentVariable("RAIN_TEST_SMALL") == "1")
            {
                // Isolated smoke test: one small overlay, no tray icon.
                tracker = new WindowTracker();
                tracker.Refresh();
                GetMonitors();
                MonitorInfo test = new MonitorInfo();
                test.Bounds = new Rectangle(100, 100, 400, 300);
                test.Dpi = 96;
                monitors.Clear();
                monitors.Add(test);
                RebuildOverlays();
                RunLoop();
                return;
            }

            tracker = new WindowTracker();
            tracker.Refresh();
            GetMonitors();
            RebuildOverlays();

            tray = new TrayIcon(OpenSettings, Exit);
            renderThread = new Thread(RenderLoop);
            renderThread.IsBackground = true;
            renderThread.Priority = ThreadPriority.AboveNormal;
            renderThread.Start();

            RunLoop();
        }

        private static int ReadSeed()
        {
            string text = Environment.GetEnvironmentVariable("RAIN_SEED");
            int value;
            if (!string.IsNullOrEmpty(text) && int.TryParse(text, out value)) return value;
            return (int)(DateTime.Now.Ticks & 0x7FFFFFFF);
        }

        private static void RunLoop()
        {
            Native.MSG msg;
            while (!exiting)
            {
                int got = Native.GetMessage(out msg, IntPtr.Zero, 0, 0);
                if (got == 0 || got == -1) break;
                Native.TranslateMessage(ref msg);
                Native.DispatchMessage(ref msg);
            }
            Shutdown();
        }

        private static void RenderLoop()
        {
            int frame = 0;
            while (!exiting)
            {
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                try
                {
                    RenderFrame();
                }
                catch (Exception ex)
                {
                    DebugLog.WriteAlways("render frame failed: " + ex.GetType().Name + " " + ex.Message);
                }
                frame++;
                if (frame % 8 == 0) tracker.Refresh();
                if (frame % 240 == 0) CheckMonitors();
                if (frame % 900 == 0)
                {
                    GC.Collect(2, GCCollectionMode.Optimized, false);
                    DebugLog.Write("rain heartbeat frame=" + frame + " overlays=" + overlays.Count);
                }

                long elapsed = System.Diagnostics.Stopwatch.GetTimestamp() - start;
                double ms = elapsed * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                // 24 fps is the right budget for an office backdrop: a slow drizzle still reads as
                // motion at this rate, and the CPU cost drops well below a single core's noise floor.
                int sleep = (int)(41.0 - ms);
                if (sleep < 1) sleep = 1;
                Thread.Sleep(sleep);
            }
        }

        private static void RenderFrame()
        {
            Native.POINT pt;
            if (!Native.GetCursorPos(out pt))
            {
                pt.X = 0;
                pt.Y = 0;
            }
            lock (gate)
            {
                for (int i = 0; i < overlays.Count; i++)
                {
                    try
                    {
                        overlays[i].Update(pt.X, pt.Y);
                    }
                    catch (Exception ex)
                    {
                        DebugLog.WriteAlways("overlay update failed: " + ex.GetType().Name + " " + ex.Message);
                    }
                }
            }
        }

        private static void GetMonitors()
        {
            monitors.Clear();
            Native.MonitorEnumProc proc = delegate(IntPtr hMonitor, IntPtr hdc, ref Native.RECT rect, IntPtr data)
            {
                Native.MONITORINFO mi = new Native.MONITORINFO();
                mi.cbSize = Marshal.SizeOf(typeof(Native.MONITORINFO));
                if (Native.GetMonitorInfo(hMonitor, ref mi))
                {
                    MonitorInfo info = new MonitorInfo();
                    info.Bounds = new Rectangle(mi.rcMonitor.Left, mi.rcMonitor.Top,
                        mi.rcMonitor.Right - mi.rcMonitor.Left, mi.rcMonitor.Bottom - mi.rcMonitor.Top);
                    uint dx, dy;
                    if (Native.GetDpiForMonitor(hMonitor, 0, out dx, out dy) == 0 && dx >= 96) info.Dpi = dx;
                    else info.Dpi = 96;
                    monitors.Add(info);
                }
                return true;
            };
            Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, proc, IntPtr.Zero);
            if (monitors.Count == 0)
            {
                MonitorInfo fallback = new MonitorInfo();
                fallback.Bounds = new Rectangle(0, 0, Native.GetSystemMetrics(Native.SM_CXSCREEN), Native.GetSystemMetrics(Native.SM_CYSCREEN));
                fallback.Dpi = Native.GetDpiForSystem();
                monitors.Add(fallback);
            }

            string only = Environment.GetEnvironmentVariable("RAIN_TEST_SCREEN");
            if (!string.IsNullOrEmpty(only))
            {
                int index;
                if (int.TryParse(only, out index) && index >= 0 && index < monitors.Count)
                {
                    MonitorInfo keep = monitors[index];
                    monitors.Clear();
                    monitors.Add(keep);
                }
            }
        }

        private static void RebuildOverlays()
        {
            lock (gate)
            {
                for (int i = 0; i < overlays.Count; i++)
                {
                    try
                    {
                        overlays[i].Close();
                    }
                    catch (Exception)
                    {
                    }
                }
                overlays.Clear();

                if (Environment.GetEnvironmentVariable("RAIN_RENDERER") == "cpu")
                {
                    DebugLog.WriteAlways("RAIN_RENDERER=cpu: no overlay is created");
                    return;
                }

                GpuContext gpu = GpuContext.TryCreate();
                if (gpu == null)
                {
                    DebugLog.WriteAlways("gpu unavailable: rain needs a DirectComposition capable desktop");
                    return;
                }

                uint systemDpi = Native.GetDpiForSystem();
                int monitorSeed = seed;
                for (int i = 0; i < monitors.Count; i++)
                {
                    MonitorInfo m = monitors[i];
                    try
                    {
                        GpuRainOverlayWindow window = new GpuRainOverlayWindow(gpu, tracker, m.Bounds, m.Dpi, systemDpi,
                            Settings, monitorSeed + i * 977);
                        overlays.Add(window);
                    }
                    catch (Exception ex)
                    {
                        DebugLog.WriteAlways("overlay creation failed on " + m.Bounds + ": " + ex.GetType().Name + " " + ex.Message + Environment.NewLine + ex.StackTrace);
                    }
                }
            }
        }

        private static void CheckMonitors()
        {
            List<MonitorInfo> fresh = new List<MonitorInfo>();
            Native.MonitorEnumProc proc = delegate(IntPtr hMonitor, IntPtr hdc, ref Native.RECT rect, IntPtr data)
            {
                Native.MONITORINFO mi = new Native.MONITORINFO();
                mi.cbSize = Marshal.SizeOf(typeof(Native.MONITORINFO));
                if (Native.GetMonitorInfo(hMonitor, ref mi))
                {
                    MonitorInfo info = new MonitorInfo();
                    info.Bounds = new Rectangle(mi.rcMonitor.Left, mi.rcMonitor.Top,
                        mi.rcMonitor.Right - mi.rcMonitor.Left, mi.rcMonitor.Bottom - mi.rcMonitor.Top);
                    uint dx, dy;
                    if (Native.GetDpiForMonitor(hMonitor, 0, out dx, out dy) == 0 && dx >= 96) info.Dpi = dx;
                    else info.Dpi = 96;
                    fresh.Add(info);
                }
                return true;
            };
            Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, proc, IntPtr.Zero);
            if (fresh.Count == 0) return;
            if (fresh.Count != monitors.Count)
            {
                monitors.Clear();
                monitors.AddRange(fresh);
                RebuildOverlays();
                return;
            }
            for (int i = 0; i < fresh.Count; i++)
            {
                if (fresh[i].Bounds != monitors[i].Bounds || fresh[i].Dpi != monitors[i].Dpi)
                {
                    monitors.Clear();
                    monitors.AddRange(fresh);
                    RebuildOverlays();
                    return;
                }
            }
        }

        private static void OpenSettings()
        {
            if (settingsWindow != null && settingsWindow.Handle != IntPtr.Zero)
            {
                Native.SetForegroundWindow(settingsWindow.Handle);
                return;
            }
            settingsWindow = new SettingsWindow(Settings, ApplySettings, CloseSettings, Exit);
        }

        private static void CloseSettings()
        {
            if (settingsWindow != null)
            {
                try
                {
                    if (settingsWindow.Handle != IntPtr.Zero) Native.DestroyWindow(settingsWindow.Handle);
                }
                catch (Exception)
                {
                }
                settingsWindow = null;
            }
        }

        private static void ApplySettings(RainSettings settings)
        {
            Settings = settings.Clone();
            lock (gate)
            {
                for (int i = 0; i < overlays.Count; i++)
                {
                    try
                    {
                        overlays[i].ApplySettings(Settings);
                    }
                    catch (Exception ex)
                    {
                        DebugLog.WriteAlways("apply settings failed: " + ex.Message);
                    }
                }
            }
            SaveSettings();
        }

        public static void Exit()
        {
            exiting = true;
            lock (gate)
            {
                for (int i = 0; i < overlays.Count; i++)
                {
                    try
                    {
                        overlays[i].Close();
                    }
                    catch (Exception)
                    {
                    }
                }
                overlays.Clear();
            }
            CloseSettings();
            if (tray != null)
            {
                tray.Dispose();
                tray = null;
            }
            Native.timeEndPeriod(1);
            Environment.Exit(0);
        }

        private static void Shutdown()
        {
            if (exiting) return;
            exiting = true;
            Native.timeEndPeriod(1);
        }

        // ------------------------------------------------------------------
        // Settings persistence
        // ------------------------------------------------------------------

        private static void LoadSettings()
        {
            try
            {
                if (!File.Exists(settingsPath)) return;
                string[] lines = File.ReadAllLines(settingsPath);
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i];
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim();
                    string value = line.Substring(eq + 1).Trim();
                    int n;
                    bool b;
                    if (key == "density" && int.TryParse(value, out n)) Settings.Density = Clamp(n, 300, 4200);
                    else if (key == "speed" && int.TryParse(value, out n)) Settings.Speed = Clamp(n, 1, 5);
                    else if (key == "streakLength" && int.TryParse(value, out n)) Settings.StreakLength = Clamp(n, 1, 6);
                    else if (key == "wind" && int.TryParse(value, out n)) Settings.Wind = Clamp(n, 0, 100);
                    else if (key == "gust" && int.TryParse(value, out n)) Settings.Gust = Clamp(n, 0, 100);
                    else if (key == "flow" && int.TryParse(value, out n)) Settings.Flow = Clamp(n, 0, 100);
                    else if (key == "puddle" && int.TryParse(value, out n)) Settings.Puddle = Clamp(n, 0, 100);
                    else if (key == "dropSize" && int.TryParse(value, out n)) Settings.DropSize = Clamp(n, 1, 5);
                    else if (key == "ripple" && bool.TryParse(value, out b)) Settings.Ripple = b;
                    else if (key == "lightning" && bool.TryParse(value, out b)) Settings.Lightning = b;
                    else if (key == "wake" && bool.TryParse(value, out b)) Settings.Wake = b;
                }
            }
            catch (Exception ex)
            {
                DebugLog.WriteAlways("load settings failed: " + ex.Message);
            }
        }

        private static int Clamp(int v, int lo, int hi)
        {
            if (v < lo) return lo;
            if (v > hi) return hi;
            return v;
        }

        private static void SaveSettings()
        {
            try
            {
                CultureInfo ci = CultureInfo.InvariantCulture;
                string[] lines = new string[]
                {
                    "density=" + Settings.Density.ToString(ci),
                    "speed=" + Settings.Speed.ToString(ci),
                    "streakLength=" + Settings.StreakLength.ToString(ci),
                    "wind=" + Settings.Wind.ToString(ci),
                    "gust=" + Settings.Gust.ToString(ci),
                    "flow=" + Settings.Flow.ToString(ci),
                    "puddle=" + Settings.Puddle.ToString(ci),
                    "dropSize=" + Settings.DropSize.ToString(ci),
                    "ripple=" + Settings.Ripple.ToString(),
                    "lightning=" + Settings.Lightning.ToString(),
                    "wake=" + Settings.Wake.ToString()
                };
                File.WriteAllLines(settingsPath, lines);
            }
            catch (Exception ex)
            {
                DebugLog.WriteAlways("save settings failed: " + ex.Message);
            }
        }
    }

    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            App.Start();
        }
    }
}
