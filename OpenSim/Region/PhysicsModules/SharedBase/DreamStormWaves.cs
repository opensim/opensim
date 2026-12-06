/*
 * Copyright (c) Contributors, http://opensimulator.org/
 * See CONTRIBUTORS.TXT for a full list of copyright holders.
 *
 * Redistribution and use in source and binary forms, with or without
 * modification, are permitted provided that the following conditions are met:
 *     * Redistributions of source code must retain the above copyright
 *       notice, this list of conditions and the following disclaimer.
 *     * Redistributions in binary form must reproduce the above copyright
 *       notice, this list of conditions and the following disclaimer in the
 *       documentation and/or other materials provided with the distribution.
 *     * Neither the name of the OpenSimulator Project nor the
 *       names of its contributors may be used to endorse or promote products
 *       derived from this software without specific prior written permission.
 *
 * THIS SOFTWARE IS PROVIDED BY THE DEVELOPERS ``AS IS'' AND ANY
 * EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED
 * WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
 * DISCLAIMED. IN NO EVENT SHALL THE CONTRIBUTORS BE LIABLE FOR ANY
 * DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES
 * (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES;
 * LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND
 * ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
 * (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS
 * SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
 */


using System;
using OpenMetaverse;

namespace OpenSim.Region.PhysicsModules.SharedBase
{
    /// <summary>
    /// Sea waves as a sum of four Gerstner waves: height and surface normal
    /// at any point, any time, with no grid. Positions are grid-wide metres
    /// (region origin + local) and time is Unix seconds, so neighbouring
    /// regions agree at their border without talking to each other.
    /// One style value runs from a long slow ocean swell (0) to a short
    /// choppy sea (1).
    /// </summary>
    public sealed class DreamStormWaves
    {
        private const int WaveCount = 4;
        private const double Gravity = 9.81;

        // Each wave's length and turn from the main direction, relative to the first wave.
        private static readonly double[] s_lengthRatio = { 1.0, 0.61, 0.37, 0.23 };
        private static readonly double[] s_turnDegrees = { 0.0, 25.0, -35.0, 60.0 };
        private static readonly double[] s_phase = { 0.0, 1.7, 4.1, 2.9 };

        private readonly double[] m_dirX = new double[WaveCount];
        private readonly double[] m_dirY = new double[WaveCount];
        private readonly double[] m_k = new double[WaveCount];       // wave number, 2 pi / length
        private readonly double[] m_omega = new double[WaveCount];   // angular speed, deep water sqrt(g k)
        private readonly double[] m_amp = new double[WaveCount];
        private readonly double[] m_steep = new double[WaveCount];   // Gerstner Q, horizontal pull toward crests

        /// <summary>Highest crest above mean water, in metres.</summary>
        public float MaxHeight { get; }

        public bool Enabled { get { return MaxHeight > 0f; } }

        /// <param name="waveHeight">Crest-to-trough height of the biggest combined wave, metres.</param>
        /// <param name="waveStyle">0 = long slow swell, 1 = short choppy sea.</param>
        /// <param name="directionDegrees">Direction the waves travel, compass degrees (0 = north, 90 = east).</param>
        public DreamStormWaves(float waveHeight, float waveStyle, float directionDegrees)
        {
            double style = Math.Clamp(waveStyle, 0f, 1f);
            double height = Math.Max(0f, waveHeight);

            double mainLength = Lerp(120.0, 12.0, style);
            double steepness = Lerp(0.15, 0.7, style);
            double spread = Lerp(0.4, 1.0, style);

            double ampSum = 0;
            for (int i = 0; i < WaveCount; i++)
                ampSum += s_lengthRatio[i];

            for (int i = 0; i < WaveCount; i++)
            {
                double length = mainLength * s_lengthRatio[i];
                double heading = (directionDegrees + s_turnDegrees[i] * spread) * Math.PI / 180.0;
                m_dirX[i] = Math.Sin(heading);
                m_dirY[i] = Math.Cos(heading);
                m_k[i] = 2.0 * Math.PI / length;
                m_omega[i] = Math.Sqrt(Gravity * m_k[i]);
                // Longer waves carry more height, as on a real sea.
                m_amp[i] = 0.5 * height * s_lengthRatio[i] / ampSum;
                // Q * k * A summed over the waves stays below 1, or the crests loop over.
                m_steep[i] = m_amp[i] > 0 ? steepness / (m_k[i] * m_amp[i] * WaveCount) : 0;
            }
            MaxHeight = (float)(0.5 * height);
        }

        /// <summary>
        /// Compass direction (0 = north, 90 = east) the viewer's big water ripples
        /// travel for a region environment's wave1Dir. The viewer's water shader
        /// scrolls its big-wave texture by +wave1Dir * time, so the pattern moves
        /// toward -wave1Dir. Returns NaN for a zero vector.
        /// </summary>
        public static float CompassFromViewerWaveDir(Vector2 wave1Dir)
        {
            if (wave1Dir.X * wave1Dir.X + wave1Dir.Y * wave1Dir.Y < 1e-8f)
                return float.NaN;
            double deg = Math.Atan2(-wave1Dir.X, -wave1Dir.Y) * 180.0 / Math.PI;
            return (float)(deg < 0 ? deg + 360.0 : deg);
        }

        /// <summary>Unix time in seconds, the shared wave clock.</summary>
        public static double Now()
        {
            return (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds;
        }

        /// <summary>Water surface above (or below) mean water level at a grid-wide x,y.</summary>
        public float HeightAt(double x, double y, double time)
        {
            if (!Enabled)
                return 0f;
            FindSource(x, y, time, out double sx, out double sy);
            double h = 0;
            for (int i = 0; i < WaveCount; i++)
                h += m_amp[i] * Math.Cos(Phase(i, sx, sy, time));
            return (float)h;
        }

        /// <summary>Unit surface normal at a grid-wide x,y; straight up when the sea is flat.</summary>
        public Vector3 NormalAt(double x, double y, double time)
        {
            if (!Enabled)
                return Vector3.UnitZ;
            FindSource(x, y, time, out double sx, out double sy);
            // Exact normal: the cross product of the surface's slopes along x and y at the rest
            // point. GPU Gems 1 ch. 1 drops the terms between waves, which tilts a choppy sea.
            double xx = 1, xy = 0, xz = 0;   // slope along x
            double yx = 0, yy = 1, yz = 0;   // slope along y
            for (int i = 0; i < WaveCount; i++)
            {
                double phase = Phase(i, sx, sy, time);
                double wa = m_k[i] * m_amp[i];
                double qc = m_steep[i] * wa * Math.Cos(phase);
                double s = wa * Math.Sin(phase);
                xx -= qc * m_dirX[i] * m_dirX[i];
                xy -= qc * m_dirX[i] * m_dirY[i];
                xz -= s * m_dirX[i];
                yx -= qc * m_dirX[i] * m_dirY[i];
                yy -= qc * m_dirY[i] * m_dirY[i];
                yz -= s * m_dirY[i];
            }
            double nx = xy * yz - xz * yy;
            double ny = xz * yx - xx * yz;
            double nz = xx * yy - xy * yx;
            Vector3 n = new Vector3((float)nx, (float)ny, (float)nz);
            n.Normalize();
            return n;
        }

        private double Phase(int i, double x, double y, double time)
        {
            return m_k[i] * (m_dirX[i] * x + m_dirY[i] * y) - m_omega[i] * time + s_phase[i];
        }

        // Gerstner waves move surface points sideways toward the crests. Find
        // the rest point that ends up over x,y by fixed-point steps; each step
        // shrinks the error by the steepness (at most 0.7); eight leave under 6%.
        private void FindSource(double x, double y, double time, out double sx, out double sy)
        {
            sx = x;
            sy = y;
            for (int pass = 0; pass < 8; pass++)
            {
                double dx = 0, dy = 0;
                for (int i = 0; i < WaveCount; i++)
                {
                    // Height is A cos(phase), so the pull toward the crest is -Q A sin(phase).
                    double c = -m_steep[i] * m_amp[i] * Math.Sin(Phase(i, sx, sy, time));
                    dx += m_dirX[i] * c;
                    dy += m_dirY[i] * c;
                }
                sx = x - dx;
                sy = y - dy;
            }
        }

        private static double Lerp(double a, double b, double t)
        {
            return a + (b - a) * t;
        }
    }
}
