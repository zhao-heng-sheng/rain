using System;
using System.Collections.Generic;
using System.Drawing;

namespace RainEffect
{
    /// <summary>
    /// Tunables shared by the engine, the renderer and the settings window. Values are stored the
    /// way the sliders show them (1..5, 0..100, ...) and converted to physical units by the
    /// helpers below, so a saved profile stays readable.
    /// </summary>
    public sealed class RainSettings
    {
        public int Density = 450;       // streaks per million DIP^2 (office-quiet default)
        public int Speed = 2;           // 1..5 fall speed multiplier
        public int StreakLength = 2;    // 1..6 streak length
        public int Wind = 16;           // 0..100 steady wind
        public int Gust = 18;           // 0..100 gust strength
        public int Flow = 55;           // 0..100 water running down glass
        public int Puddle = 48;         // 0..100 water on the bottom edge
        public int DropSize = 2;        // 1..5 droplet radius
        public bool Ripple = true;      // water-surface rings
        public bool Lightning = false;  // occasional flash + bolt
        public bool Wake = true;        // the cursor stirs the water

        public RainSettings Clone()
        {
            RainSettings s = new RainSettings();
            s.Density = Density;
            s.Speed = Speed;
            s.StreakLength = StreakLength;
            s.Wind = Wind;
            s.Gust = Gust;
            s.Flow = Flow;
            s.Puddle = Puddle;
            s.DropSize = DropSize;
            s.Ripple = Ripple;
            s.Lightning = Lightning;
            s.Wake = Wake;
            return s;
        }

        public static RainSettings Default()
        {
            return new RainSettings();
        }

        /// <summary>Fall speed in DIP per second for a streak of the given depth (0 far .. 1 near).</summary>
        public double FallSpeed(double depth)
        {
            double baseSpeed = 420.0 + Speed * 190.0;
            return baseSpeed * (0.5 + 0.8 * depth);
        }

        /// <summary>Visual streak length in DIP.</summary>
        public double StreakPixels(double depth)
        {
            double len = 5.0 + StreakLength * 5.0;
            return len * (0.62 + 0.65 * depth);
        }

        /// <summary>Streak core width in DIP.</summary>
        public double StreakWidth(double depth)
        {
            return (0.55 + DropSize * 0.18) * (0.5 + 0.9 * depth);
        }

        /// <summary>Steady wind in DIP/s applied to a streak of the given depth.</summary>
        public double WindSpeed(double depth)
        {
            return (Wind / 100.0) * 320.0 * (0.4 + 0.8 * depth);
        }
    }

    /// <summary>Deterministic, cheap, well distributed random source (xorshift128).</summary>
    public sealed class Rng
    {
        private uint x, y, z, w;

        public Rng(int seed)
        {
            unchecked
            {
                uint s = (uint)(seed * 2654435761u) | 1u;
                x = s;
                y = s * 1812433253u + 1u;
                z = y * 1812433253u + 1u;
                w = z * 1812433253u + 1u;
            }
        }

        public uint NextUInt()
        {
            unchecked
            {
                uint t = x ^ (x << 11);
                x = y; y = z; z = w;
                w = w ^ (w >> 19) ^ (t ^ (t >> 8));
                return w;
            }
        }

        public double NextDouble()
        {
            return (NextUInt() >> 8) * (1.0 / 16777216.0);
        }

        public double Range(double a, double b)
        {
            return a + (b - a) * NextDouble();
        }

        public int RangeI(int a, int b)
        {
            if (b <= a) return a;
            return a + (int)(NextUInt() % (uint)(b - a + 1));
        }

        public bool Chance(double p)
        {
            return NextDouble() < p;
        }
    }

    internal static class Fx
    {
        public static double Clamp(double v, double lo, double hi)
        {
            if (v < lo) return lo;
            if (v > hi) return hi;
            return v;
        }

        public static double SmoothStep(double edge0, double edge1, double x)
        {
            if (edge1 <= edge0) return x < edge0 ? 0.0 : 1.0;
            double t = Clamp((x - edge0) / (edge1 - edge0), 0.0, 1.0);
            return t * t * (3.0 - 2.0 * t);
        }

        public static double Lerp(double a, double b, double t)
        {
            return a + (b - a) * t;
        }

        public static double EaseOut(double t)
        {
            return 1.0 - (1.0 - t) * (1.0 - t);
        }
    }
}
