using System;
using System.Collections.Generic;

namespace RainEffect
{
    /// <summary>One falling rain streak. Depth 0 = far (thin, slow, dim), 1 = near.</summary>
    public sealed class Streak
    {
        public double X, Y;
        public double VX, VY;
        public double Len;
        public double Width;
        public double Depth;
        public double Sway;       // per-streak wind jitter phase
        public double Bright;
    }

    /// <summary>A bead of water sitting on glass. Slides in ticks, not smoothly, like real water.</summary>
    public sealed class Droplet
    {
        public double X, Y, R;
        public double VY;
        public double Slip;        // seconds until the next slip
        public double Wobble;
        public double Mass;
        public IntPtr Owner;       // window it belongs to, IntPtr.Zero for bare desktop glass
        public double Floor;       // y where it leaves the glass
        public double Ceil;        // y where it entered
        public double Age;
        public bool Falling;       // left the glass and is now a falling drip
    }

    /// <summary>A rivulet running down the glass, leaving a wet trail behind it.</summary>
    public sealed class Runner
    {
        public double X, Y, VY, R, Mass;
        public double Floor;
        public IntPtr Owner;
        public double Age, Life;
        public double Wobble, WobblePhase;
        public double Brightness;
        public double TrailLen;
    }

    /// <summary>Expanding ring on the water surface, or a crown splash ring on the glass.</summary>
    public sealed class Ripple
    {
        public double X, Y, Age, Life, MaxR, Strength;
        public int Kind;           // 0 water surface, 1 crown, 2 cursor
    }

    /// <summary>Short lived spray particle: window-hit mist, ground splash, drip burst.</summary>
    public sealed class Splash
    {
        public double X, Y, VX, VY, R, Age, Life;
        public int Kind;           // 0 mist, 1 drop, 2 crown jet
        public double Gravity;
    }

    /// <summary>
    /// Water gathered on one tracked window: the film on its top edge, the beads inside it and
    /// the curtain that drips from its bottom edge. Coordinates are DIP in overlay space.
    /// </summary>
    public sealed class WindowWater
    {
        public IntPtr Hwnd;
        public double Left, Right, Top, Bottom;
        public bool Valid;
        public double PrevLeft, PrevTop;

        public double[] Cap;       // film thickness per column, in DIP
        public int CapCount;
        public double[] CapVel;

        public double Ridge;       // visible height of the water on the top edge
        public double SpillL, SpillR;
        public double Curtain;     // water hanging under the bottom edge
        public double DripTimer;

        public double W, H;
        public bool CornerL, CornerR;
    }

    /// <summary>
    /// The rain simulation. Everything lives in overlay DIP: streaks fall with a shared gusty
    /// wind, water collects on window top edges, runs down as rivulets, drips off bottom edges and
    /// finally feeds a water surface along the bottom of the screen whose height field sloshes,
    /// ripples under impacts and reflects the flashes.
    /// </summary>
    public sealed class RainEngine
    {
        public const double Spacing = 7.0;          // window edge sampling pitch
        private const double Gravity = 1500.0;      // DIP/s^2 for free drips
        private const int MaxStreaks = 5200;
        private const int MaxRunners = 220;
        private const int MaxDroplets = 160;
        private const int MaxSplash = 200;
        private const int MaxRipple = 70;
        private const double ParamStep = 8.0;       // water surface sampling pitch (rings are drawn separately)

        public readonly double Width;
        public readonly double Height;
        public RainSettings Settings;

        public Streak[] Streaks = new Streak[0];
        public int StreakCount;
        public List<Droplet> Droplets = new List<Droplet>();
        public List<Runner> Runners = new List<Runner>();
        public List<Ripple> Ripples = new List<Ripple>();
        public List<Splash> Splashes = new List<Splash>();
        public List<WindowWater> Windows = new List<WindowWater>();

        // Water surface along the bottom edge.
        public double[] SurfH = new double[0];     // height offset (positive = up)
        public double[] SurfV = new double[0];
        public int SurfCount;
        public double WaterDepth;                  // current visible depth in DIP
        public double TargetDepth;
        public double WaterTime;

        // Sky state.
        public double Flash;                       // 0..1 current lightning brightness
        public double[] BoltX = new double[0];
        public double[] BoltY = new double[0];
        public int BoltCount;
        public double WindNow;                     // current effective wind DIP/s
        public double Gust;

        public double MouseX, MouseY;
        public bool MouseActive;
        private double mousePrevX, mousePrevY;
        private bool mouseWasActive;

        private readonly Rng rng;
        private double gustTimer;
        private double flashTimer;
        private double flashEnv;
        private double boltTimer;
        private double windPhase;
        private double accStreak;                  // fractional streak accumulator
        private double time;

        public RainEngine(double width, double height, RainSettings settings, int seed)
        {
            Width = Math.Max(64.0, width);
            Height = Math.Max(64.0, height);
            Settings = settings != null ? settings.Clone() : RainSettings.Default();
            rng = new Rng(seed);
            WindNow = Settings.WindSpeed(0.8);
            BuildSurface();
            ApplySettings(Settings);
            RebuildStreaks();
            TargetDepth = ComputeTargetDepth();
            WaterDepth = TargetDepth * 0.12;        // a shallow start, then the rain keeps filling it
            if (Settings.Puddle <= 0) WaterDepth = 0;
            SeedDroplets();
            gustTimer = 0.4;
            flashTimer = 6.0 + rng.Range(0.0, 9.0);
        }

        public double WaterLine
        {
            get
            {
                if (WaterDepth <= 0.5) return Height + 40.0;
                return Height - WaterDepth;
            }
        }

        private void BuildSurface()
        {
            SurfCount = (int)Math.Ceiling(Width / ParamStep) + 1;
            SurfH = new double[SurfCount];
            SurfV = new double[SurfCount];
        }

        private double ComputeTargetDepth()
        {
            if (Settings.Puddle <= 0) return 0.0;
            double baseDepth = Height * 0.125;
            return baseDepth * (0.28 + 1.00 * (Settings.Puddle / 100.0));
        }

        private void RebuildStreaks()
        {
            double area = Width * Height / 1000000.0;
            int target = (int)Math.Round(Settings.Density * area);
            if (target < 120) target = 120;
            if (target > MaxStreaks) target = MaxStreaks;
            if (Streaks.Length == target) return;

            Streak[] fresh = new Streak[target];
            int keep = Math.Min(StreakCount, target);
            for (int i = 0; i < keep; i++) fresh[i] = Streaks[i];
            for (int i = keep; i < target; i++)
            {
                Streak s = new Streak();
                SpawnStreak(s, true);
                fresh[i] = s;
            }
            Streaks = fresh;
            StreakCount = target;
        }

        private void SpawnStreak(Streak s, bool anywhere)
        {
            double depth = PickDepth();
            s.Depth = depth;
            s.X = rng.Range(-0.15, 1.05) * Width;
            s.Y = anywhere ? rng.Range(-0.1, 1.05) * Height : rng.Range(-0.25, -0.02) * Height;
            s.Len = Settings.StreakPixels(depth) * rng.Range(0.75, 1.3);
            s.Width = Settings.StreakWidth(depth);
            s.Sway = rng.Range(0.0, Math.PI * 2.0);
            s.Bright = 0.55 + 0.45 * depth;
            double fall = Settings.FallSpeed(depth);
            s.VY = fall * rng.Range(0.85, 1.15);
            s.VX = Settings.WindSpeed(depth);
        }

        private double PickDepth()
        {
            double r = rng.NextDouble();
            if (r < 0.55) return rng.Range(0.02, 0.34);
            if (r < 0.85) return rng.Range(0.34, 0.7);
            return rng.Range(0.7, 1.0);
        }

        private void SeedDroplets()
        {
            int count = (int)(Width * Height / 22000.0);
            if (count > 60) count = 60;
            for (int i = 0; i < count; i++)
            {
                Droplet d = new Droplet();
                d.X = rng.Range(0.0, Width);
                d.Y = rng.Range(0.0, Height * 0.92);
                d.R = rng.Range(1.6, 4.2) * (0.6 + Settings.DropSize * 0.2);
                d.Mass = d.R * d.R;
                d.Slip = rng.Range(0.2, 6.0);
                d.Wobble = rng.Range(0.0, Math.PI * 2.0);
                d.Floor = Height;
                Droplets.Add(d);
            }
        }

        public WindowWater EnsureWindow(IntPtr hwnd, double left, double top, double right, double bottom)
        {
            WindowWater w = null;
            for (int i = 0; i < Windows.Count; i++)
            {
                if (Windows[i].Hwnd == hwnd) { w = Windows[i]; break; }
            }
            if (w == null)
            {
                w = new WindowWater();
                w.Hwnd = hwnd;
                w.PrevLeft = left;
                w.PrevTop = top;
                Windows.Add(w);
            }
            w.Left = left; w.Top = top; w.Right = Math.Max(left + 8.0, right); w.Bottom = Math.Max(top + 8.0, bottom);
            w.W = w.Right - w.Left;
            w.H = w.Bottom - w.Top;
            w.Valid = true;
            int need = (int)Math.Ceiling(w.W / Spacing) + 2;
            if (need < 4) need = 4;
            if (w.Cap == null || w.CapCount != need)
            {
                w.Cap = new double[need];
                w.CapVel = new double[need];
                double ridge = 0.35 + 0.9 * (Settings.Flow / 100.0);
                for (int i = 0; i < need; i++) w.Cap[i] = rng.Range(0.0, ridge);
                w.Ridge = ridge;
                w.CapCount = need;
            }
            return w;
        }

        public void BeginWindowSync()
        {
            for (int i = 0; i < Windows.Count; i++) Windows[i].Valid = false;
        }

        public void EndWindowSync()
        {
            for (int i = Windows.Count - 1; i >= 0; i--)
            {
                if (!Windows[i].Valid)
                {
                    // Water on a closed window slides off instead of vanishing silently.
                    WindowWater w = Windows[i];
                    int burst = (int)Math.Min(6.0, 1.0 + w.Ridge * 3.0);
                    for (int k = 0; k < burst; k++)
                    {
                        AddSplash(rng.Range(w.Left, w.Right), w.Bottom, rng.Range(-40, 40), rng.Range(-120, -20), 1.2, 0.5, 0, Gravity);
                    }
                    Windows.RemoveAt(i);
                }
            }
        }

        public void ApplySettings(RainSettings settings)
        {
            Settings = settings.Clone();
            for (int i = 0; i < Windows.Count; i++)
            {
                WindowWater w = Windows[i];
                double ridge = 0.35 + 0.9 * (Settings.Flow / 100.0);
                w.Ridge = ridge;
            }
            RebuildStreaks();
            TargetDepth = ComputeTargetDepth();
            if (Settings.Flow <= 0)
            {
                Runners.Clear();
            }
            if (!Settings.Ripple)
            {
                Ripples.Clear();
            }
        }

        public void OnMouse(double x, double y)
        {
            MouseX = x;
            MouseY = y;
            MouseActive = true;
        }

        public void Update()
        {
            Update(1.0 / 60.0);
        }

        public void Update(double dt)
        {
            if (dt <= 0.0) return;
            if (dt > 0.05) dt = 0.05;
            time += dt;
            WaterTime += dt;

            UpdateSky(dt);
            UpdateStreaks(dt);
            UpdateWindows(dt);
            UpdateDroplets(dt);
            UpdateRunners(dt);
            UpdateSplashes(dt);
            UpdateRipples(dt);
            UpdateSurface(dt);
            UpdateMouse(dt);

            // The puddle rises the way snow piles up: a slow, visible fill instead of a jump cut.
            double rise = Height * 0.0042 * (0.55 + Settings.Puddle / 140.0);
            if (WaterDepth < TargetDepth) WaterDepth = Math.Min(TargetDepth, WaterDepth + rise * dt);
            else if (WaterDepth > TargetDepth) WaterDepth = Math.Max(TargetDepth, WaterDepth - rise * 0.26 * dt);
        }

        private void UpdateSky(double dt)
        {
            windPhase += dt * 0.27;
            gustTimer -= dt;
            if (gustTimer <= 0.0)
            {
                Gust = (Settings.Gust / 100.0) * rng.Range(0.45, 1.55);
                gustTimer = rng.Range(0.55, 2.6);
            }
            Gust *= 1.0 - Math.Min(0.9, dt * 1.7);
            double breathe = Math.Sin(windPhase) * 0.35 + Math.Sin(windPhase * 2.31 + 1.2) * 0.15;
            WindNow = Settings.WindSpeed(0.8) * (1.0 + breathe * (0.35 + Settings.Gust / 160.0))
                      + Gust * 190.0 * (0.4 + Settings.Gust / 120.0);

            if (!Settings.Lightning)
            {
                flashEnv *= 1.0 - Math.Min(1.0, dt * 6.0);
                Flash = flashEnv;
                if (BoltCount > 0 && flashEnv < 0.02) BoltCount = 0;
                return;
            }
            flashTimer -= dt;
            if (flashTimer <= 0.0)
            {
                flashEnv = 1.0;
                flashTimer = rng.Range(5.0, 16.0);
                if (rng.Chance(0.55)) BuildBolt();
                boltTimer = rng.Range(0.06, 0.22);
            }
            if (boltTimer > 0.0)
            {
                boltTimer -= dt;
                // Double-strike flicker.
                flashEnv = 0.55 + 0.45 * Math.Abs(Math.Sin(time * 74.0));
            }
            else
            {
                flashEnv *= 1.0 - Math.Min(1.0, dt * 5.2);
            }
            Flash = flashEnv * flashEnv;
            if (BoltCount > 0)
            {
                boltTimer -= 0.0;
                boltTimer = Math.Max(0.0, boltTimer);
            }
            if (Flash < 0.015) BoltCount = 0;
        }

        private void BuildBolt()
        {
            int branches = 1;
            int seg = 14;
            BoltX = new double[seg * branches + 2];
            BoltY = new double[seg * branches + 2];
            BoltCount = seg;
            double x = rng.Range(Width * 0.15, Width * 0.85);
            double y = -10.0;
            double targetY = Height * rng.Range(0.28, 0.6);
            double stepY = (targetY - y) / seg;
            for (int i = 0; i < seg; i++)
            {
                BoltX[i] = x;
                BoltY[i] = y;
                y += stepY * rng.Range(0.8, 1.2);
                x += rng.Range(-26.0, 26.0);
            }
        }

        private void UpdateStreaks(double dt)
        {
            double line = WaterLine;
            for (int i = 0; i < StreakCount; i++)
            {
                Streak s = Streaks[i];
                double depth = s.Depth;
                s.Sway += dt * (1.1 + depth * 1.4);
                double wind = WindNow * (0.35 + 0.65 * depth) + Math.Sin(s.Sway) * 16.0 * depth;
                s.VX += (wind - s.VX) * Math.Min(1.0, dt * 2.6);
                s.VY = Settings.FallSpeed(depth) * (0.92 + 0.2 * Math.Sin(s.Sway * 0.7));
                s.X += s.VX * dt;
                s.Y += s.VY * dt;
                s.Len = Settings.StreakPixels(depth) * (0.8 + 0.35 * Math.Abs(s.VX) / (Math.Abs(s.VX) + 120.0));

                bool recycled = false;
                if (s.Y > Height + 40.0 || s.X < -80.0 || s.X > Width + 80.0)
                {
                    SpawnStreak(s, false);
                    recycled = true;
                }

                if (!recycled)
                {
                    // Hitting a window top edge: the drop stops here, wets the edge and puffs mist.
                    for (int k = 0; k < Windows.Count; k++)
                    {
                        WindowWater w = Windows[k];
                        if (s.X < w.Left || s.X > w.Right) continue;
                        if (s.Y >= w.Top && s.Y <= w.Top + 26.0 && s.VY > 0)
                        {
                            AddWindowImpact(w, s.X, depth);
                            SpawnStreak(s, false);
                            recycled = true;
                            break;
                        }
                    }
                }

                if (!recycled && s.Y > line && WaterDepth > 0.5)
                {
                    HitWater(s.X, s.VY, 0.35 + depth * 0.9);
                    SpawnStreak(s, false);
                }
            }
        }

        private void AddWindowImpact(WindowWater w, double x, double depth)
        {
            int idx = (int)((x - w.Left) / Spacing);
            if (idx < 0 || idx >= w.CapCount) return;
            w.Cap[idx] = Math.Min(9.0, w.Cap[idx] + 0.22 + 0.5 * depth);
            if (!Settings.Ripple) return;

            // A ring on the window's top edge, exactly like the one the puddle gets;
            // far streaks are too faint to deserve one, which keeps the edge calm.
            if (depth > 0.26)
            {
                AddRipple(x, w.Top + 1.0, 12.0 + 26.0 * depth, 0.30 + 0.26 * depth, 1);
            }

            // Soft spray plus two tiny beads that fall back onto the edge.
            int n = rng.RangeI(2, 3);
            for (int i = 0; i < n; i++)
            {
                AddSplash(x + rng.Range(-6, 6), w.Top + rng.Range(-2, 2),
                          rng.Range(-42, 42), rng.Range(-104, -30),
                          rng.Range(0.5, 1.1), rng.Range(0.3, 0.55), 0, 900.0);
            }
        }

        private void UpdateWindows(double dt)
        {
            double flow = Settings.Flow / 100.0;
            for (int k = 0; k < Windows.Count; k++)
            {
                WindowWater w = Windows[k];
                if (w.Cap == null) continue;
                double dx = w.Left - w.PrevLeft;
                double dy = w.Top - w.PrevTop;
                bool moved = Math.Abs(dx) > 0.01 || Math.Abs(dy) > 0.01;

                double evap = flow > 0 ? 0.045 + 0.16 * flow : 0.5;
                for (int i = 0; i < w.CapCount; i++)
                {
                    double v = w.Cap[i];
                    double left = i > 0 ? w.Cap[i - 1] : v;
                    double right = i + 1 < w.CapCount ? w.Cap[i + 1] : v;
                    // Water spreads sideways along the rain gutter before it spills.
                    double spread = (left + right - 2.0 * v) * 2.4;
                    v += spread * dt;
                    v -= evap * dt;
                    if (v < 0.0) v = 0.0;
                    w.Cap[i] = v;

                    if (moved)
                    {
                        // A window that is dragged shakes its water loose.
                        double shake = Math.Min(6.0, Math.Sqrt(dx * dx + dy * dy) * 0.6);
                        w.Cap[i] = v + rng.Range(0.0, shake * 0.25);
                    }
                }

                // Overflow: the film above the ridge slides off an edge or drips in the middle.
                if (flow > 0.01)
                {
                    double ridge = w.Ridge;
                    for (int i = 0; i < w.CapCount; i++)
                    {
                        double over = w.Cap[i] - ridge;
                        if (over <= 0.0) continue;
                        w.Cap[i] -= over * 0.55;
                        double x = w.Left + i * Spacing;
                        bool atL = i < 3;
                        bool atR = i > w.CapCount - 4;
                        if (atL || atR)
                        {
                            if (atL) w.SpillL += over * 0.12; else w.SpillR += over * 0.12;
                        }
                        if (rng.Chance(Math.Min(0.35, 0.02 + over * 0.22 + flow * 0.12)))
                        {
                            SpawnRunner(x + rng.Range(-2.0, 2.0), w.Top + 1.0, w, 0.8 + over * 0.8);
                        }
                    }
                }

                // Side spill becomes a rivulet hugging the window frame.
                if (w.SpillL > 1.0)
                {
                    SpawnRunner(w.Left + 0.8, w.Top + 2.0, w, 1.0 + w.SpillL * 0.4);
                    w.SpillL = 0.0;
                }
                if (w.SpillR > 1.0)
                {
                    SpawnRunner(w.Right - 0.8, w.Top + 2.0, w, 1.0 + w.SpillR * 0.4);
                    w.SpillR = 0.0;
                }

                // Bottom curtain: water hangs, swells, then drips off in bursts.
                w.Curtain = Math.Min(4.2, w.Curtain + flow * dt * (0.35 + rng.NextDouble() * 0.5) - dt * 0.25);
                if (w.Curtain < 0.0) w.Curtain = 0.0;
                w.DripTimer -= dt;
                if (w.DripTimer <= 0.0 && flow > 0.02)
                {
                    w.DripTimer = rng.Range(0.12, 0.85) / (0.35 + flow);
                    double dripX = rng.Range(w.Left + 6.0, w.Right - 6.0);
                    double mass = 0.7 + w.Curtain * 0.5 + rng.Range(0.0, 0.6);
                    AddSplash(dripX, w.Bottom, rng.Range(-12, 12), rng.Range(10, 60), mass * 1.5, 0.9, 1, Gravity);
                    if (Settings.Ripple && rng.Chance(0.5))
                    {
                        AddRipple(dripX, w.Bottom + mass * 1.2, rng.Range(5.0, 13.0), 0.14, 1);
                    }
                }

                w.PrevLeft = w.Left;
                w.PrevTop = w.Top;
            }
        }

        private void SpawnRunner(double x, double y, WindowWater w, double mass)
        {
            if (Runners.Count >= MaxRunners) return;
            if (Settings.Flow <= 0) return;
            Runner r = new Runner();
            r.X = x;
            r.Y = y;
            r.Mass = mass;
            r.R = 1.4 + Math.Sqrt(mass) * 1.9;
            r.VY = 12.0 + mass * 14.0;
            r.Floor = w.Bottom;
            r.Owner = w.Hwnd;
            r.Age = 0.0;
            r.Life = rng.Range(5.0, 14.0);
            r.Wobble = rng.Range(0.2, 1.1);
            r.WobblePhase = rng.Range(0.0, Math.PI * 2.0);
            r.Brightness = 0.55 + Math.Min(0.45, mass * 0.1);
            r.TrailLen = rng.Range(10.0, 30.0);
            Runners.Add(r);
        }

        private void UpdateDroplets(double dt)
        {
            double floor = WaterLine;
            for (int i = Droplets.Count - 1; i >= 0; i--)
            {
                Droplet d = Droplets[i];
                d.Age += dt;
                if (d.Falling)
                {
                    d.VY += Gravity * dt;
                    d.Y += d.VY * dt;
                    if (d.Y > floor && WaterDepth > 0.5)
                    {
                        HitWater(d.X, d.VY, 0.4);
                        Droplets.RemoveAt(i);
                        continue;
                    }
                    if (d.Y > Height + 30.0)
                    {
                        Droplets.RemoveAt(i);
                        continue;
                    }
                    continue;
                }

                d.Slip -= dt;
                if (d.Slip <= 0.0)
                {
                    // Water sticks, then lets go: short bursts of motion, not a smooth glide.
                    d.VY = Math.Min(70.0 + d.R * 26.0, d.VY + rng.Range(18.0, 60.0));
                    d.Slip = rng.Range(0.25, 2.2) * (1.0 + (Settings.Flow <= 0 ? 3.0 : 0.0));
                }
                else
                {
                    d.VY *= 1.0 - Math.Min(1.0, dt * 5.0);
                }
                d.Y += d.VY * dt;
                d.Wobble += dt * 1.6;
                d.X += Math.Sin(d.Wobble) * 4.5 * dt;

                // Merge nearby beads: this is what makes a window look like it is raining on.
                for (int j = i - 1; j >= 0; j--)
                {
                    Droplet o = Droplets[j];
                    if (o.Falling) continue;
                    double dx = o.X - d.X;
                    double dy = o.Y - d.Y;
                    if (dx * dx + dy * dy < (d.R + o.R) * (d.R + o.R) * 0.55)
                    {
                        double m = d.Mass + o.Mass;
                        d.X = (d.X * d.Mass + o.X * o.Mass) / m;
                        d.Y = (d.Y * d.Mass + o.Y * o.Mass) / m;
                        d.Mass = m;
                        d.R = Math.Min(11.0, Math.Sqrt(m) * 0.85);
                        d.VY = Math.Max(d.VY, o.VY) + 6.0;
                        Droplets.RemoveAt(j);
                        i--;
                        break;
                    }
                }

                if (d.Y > floor - 1.0)
                {
                    if (WaterDepth > 0.5)
                    {
                        HitWater(d.X, 90.0, 0.3);
                    }
                    Droplets.RemoveAt(i);
                    continue;
                }

                if (d.R > 9.5 && Settings.Flow > 0.05 && rng.Chance(dt * 0.6))
                {
                    Runner r = new Runner();
                    r.X = d.X; r.Y = d.Y; r.Mass = d.Mass / 18.0;
                    r.R = d.R * 0.7;
                    r.VY = d.VY + 30.0;
                    r.Floor = floor;
                    r.Owner = d.Owner;
                    r.Age = 0.0;
                    r.Life = rng.Range(6.0, 16.0);
                    r.Wobble = rng.Range(0.3, 1.0);
                    r.WobblePhase = rng.Range(0.0, 6.28);
                    r.Brightness = 0.7;
                    r.TrailLen = 26.0;
                    if (Runners.Count < MaxRunners) Runners.Add(r);
                    Droplets.RemoveAt(i);
                }
            }
        }

        private void UpdateRunners(double dt)
        {
            for (int i = Runners.Count - 1; i >= 0; i--)
            {
                Runner r = Runners[i];
                r.Age += dt;
                double friction = 1.0 - Math.Min(0.9, dt * 1.1 / (0.6 + r.Mass * 0.4));
                r.VY += Gravity * 0.55 * dt * (0.5 + r.Mass * 0.08);
                r.VY *= friction;
                double terminal = 210.0 + Math.Sqrt(r.Mass) * 130.0;
                if (r.VY > terminal) r.VY = terminal;
                r.WobblePhase += dt * (2.0 + r.Wobble * 2.4);
                r.X += Math.Sin(r.WobblePhase) * r.Wobble * 22.0 * dt;
                r.Y += r.VY * dt;
                r.TrailLen = Math.Min(140.0, r.TrailLen + r.VY * dt * 0.9);

                // Runners swallow each other, which is why a real window shows a few fat streams
                // instead of many thin lines.
                for (int j = i - 1; j >= 0; j--)
                {
                    Runner o = Runners[j];
                    if (o.Owner != r.Owner) continue;
                    double dx = o.X - r.X;
                    double dy = o.Y - r.Y;
                    double reach = (r.R + o.R) * 1.6;
                    if (dx * dx + dy * dy < reach * reach)
                    {
                        r.Mass += o.Mass * 0.8;
                        r.R = Math.Min(10.0, 1.4 + Math.Sqrt(r.Mass) * 1.9);
                        r.VY = Math.Max(r.VY, o.VY) * 1.04;
                        r.Brightness = Math.Min(1.0, r.Brightness + 0.06);
                        Runners.RemoveAt(j);
                        i--;
                        break;
                    }
                }

                if (r.Y >= r.Floor || r.Age > r.Life)
                {
                    // Leaves the glass and falls as a visible drip.
                    AddSplash(r.X, r.Floor, rng.Range(-14, 14), r.VY * 0.12, 1.4 + r.R * 0.25, 0.55, 1, Gravity);
                    if (Settings.Ripple && rng.Chance(0.6))
                    {
                        AddRipple(r.X, r.Floor + 2.0, 6.0 + r.R, 0.12, 1);
                    }
                    Runners.RemoveAt(i);
                    continue;
                }

                if (r.X < -20.0 || r.X > Width + 20.0) Runners.RemoveAt(i);
            }
        }

        private void AddSplash(double x, double y, double vx, double vy, double r, double life, int kind, double gravity)
        {
            if (!Settings.Ripple && kind == 0) return;
            if (Splashes.Count >= MaxSplash) return;
            Splash s = new Splash();
            s.X = x; s.Y = y; s.VX = vx; s.VY = vy;
            s.R = r; s.Life = life; s.Age = 0.0; s.Kind = kind; s.Gravity = gravity;
            Splashes.Add(s);
        }

        private void UpdateSplashes(double dt)
        {
            for (int i = Splashes.Count - 1; i >= 0; i--)
            {
                Splash s = Splashes[i];
                s.Age += dt;
                s.VY += s.Gravity * dt;
                s.X += s.VX * dt;
                s.Y += s.VY * dt;
                if (s.Age >= s.Life || s.Y > Height + 40.0)
                {
                    Splashes.RemoveAt(i);
                }
            }
        }

        private void AddRipple(double x, double y, double maxR, double strength, int kind)
        {
            if (Ripples.Count >= MaxRipple) return;
            Ripple r = new Ripple();
            r.X = x; r.Y = y; r.Age = 0.0;
            r.Life = 0.62 + maxR * 0.026;
            r.MaxR = maxR;
            r.Strength = strength;
            r.Kind = kind;
            Ripples.Add(r);
        }

        private void UpdateRipples(double dt)
        {
            for (int i = Ripples.Count - 1; i >= 0; i--)
            {
                Ripple r = Ripples[i];
                r.Age += dt;
                if (r.Age >= r.Life) Ripples.RemoveAt(i);
            }
        }

        /// <summary>Impulse into the water surface plus the ring and spray it throws up.</summary>
        private void HitWater(double x, double vy, double strength)
        {
            if (WaterDepth <= 0.5) return;
            int idx = (int)(x / ParamStep);
            if (idx < 0) idx = 0;
            if (idx >= SurfCount) idx = SurfCount - 1;
            double push = Math.Min(26.0, 3.5 + vy * 0.035) * strength;
            SurfV[idx] -= push;
            if (idx > 0) SurfV[idx - 1] -= push * 0.55;
            if (idx + 1 < SurfCount) SurfV[idx + 1] -= push * 0.55;

            if (Settings.Ripple)
            {
                AddRipple(x, WaterLine + 1.5, 10.0 + strength * 26.0, 0.18 + 0.2 * strength, 0);
            }
            if (Settings.Ripple)
            {
                int n = 2 + (int)(strength * 2.0);
                for (int i = 0; i < n; i++)
                {
                    AddSplash(x + rng.Range(-5, 5), WaterLine + rng.Range(0, 3),
                              rng.Range(-60, 60), rng.Range(-210, -60) * strength,
                              rng.Range(0.4, 1.5), rng.Range(0.3, 0.62), 2, 1400.0);
                }
            }
        }

        private void UpdateSurface(double dt)
        {
            if (SurfCount < 3) return;
            double tension = 62.0;
            double damp = 2.6;
            double step = Math.Min(dt, 0.033);
            for (int i = 0; i < SurfCount; i++)
            {
                double h = SurfH[i];
                double v = SurfV[i];
                double left = SurfH[i > 0 ? i - 1 : i];
                double right = SurfH[i + 1 < SurfCount ? i + 1 : i];
                double force = (left + right - 2.0 * h) * tension;
                v += force * step;
                v -= h * 12.0 * step;          // pull back to flat
                v *= 1.0 - Math.Min(0.9, damp * step);
                h += v * step;
                if (h > 26.0) h = 26.0;
                if (h < -26.0) h = -26.0;
                SurfH[i] = h;
                SurfV[i] = v;
            }
            // Keep the far left and right edges calm so the water does not crawl up the sides.
            SurfH[0] *= 0.92;
            SurfV[0] *= 0.92;
            SurfH[SurfCount - 1] *= 0.92;
            SurfV[SurfCount - 1] *= 0.92;
        }

        private void UpdateMouse(double dt)
        {
            if (!Settings.Wake)
            {
                mouseWasActive = MouseActive;
                mousePrevX = MouseX;
                mousePrevY = MouseY;
                return;
            }
            double line = WaterLine;
            bool inWater = MouseActive && MouseY > line - 6.0;
            if (inWater && WaterDepth > 0.5)
            {
                double speed = 0.0;
                if (mouseWasActive)
                {
                    double dx = MouseX - mousePrevX;
                    double dy = MouseY - mousePrevY;
                    speed = Math.Sqrt(dx * dx + dy * dy);
                }
                int idx = (int)(MouseX / ParamStep);
                if (idx > 0 && idx < SurfCount - 1)
                {
                    double push = Math.Min(18.0, 0.6 + speed * 0.35);
                    SurfV[idx] -= push;
                    SurfV[idx - 1] -= push * 0.5;
                    SurfV[idx + 1] -= push * 0.5;
                    if (Settings.Ripple && speed > 2.0 && rng.Chance(Math.Min(0.5, speed * 0.02)))
                    {
                        AddRipple(MouseX, line + 1.0, 14.0 + speed * 0.6, Math.Min(0.4, 0.08 + speed * 0.006), 2);
                    }
                    if (Settings.Ripple && speed > 6.0 && rng.Chance(0.3))
                    {
                        AddSplash(MouseX + rng.Range(-6, 6), line, rng.Range(-50, 50), rng.Range(-160, -40),
                                  rng.Range(0.5, 1.3), rng.Range(0.25, 0.5), 2, 1400.0);
                    }
                }
            }
            mouseWasActive = MouseActive;
            mousePrevX = MouseX;
            mousePrevY = MouseY;
            MouseActive = false;
        }

        public int CountDroplets()
        {
            return Droplets.Count;
        }
    }
}
