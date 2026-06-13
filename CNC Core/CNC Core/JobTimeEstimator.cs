/*
 * JobTimeEstimator.cs - part of CNC Core library
 *
 * v0.47 / 2026-06-11 / Io Engineering (Terje Io)
 *
 */

/*

Copyright (c) 2026, Io Engineering (Terje Io)
All rights reserved.

Redistribution and use in source and binary forms, with or without modification,
are permitted provided that the following conditions are met:

· Redistributions of source code must retain the above copyright notice, this
list of conditions and the following disclaimer.

· Redistributions in binary form must reproduce the above copyright notice, this
list of conditions and the following disclaimer in the documentation and/or
other materials provided with the distribution.

· Neither the name of the copyright holder nor the names of its contributors may
be used to endorse or promote products derived from this software without
specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND
ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED
WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT OWNER OR CONTRIBUTORS BE LIABLE FOR
ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES
(INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES;
LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON
ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS
SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.

*/

using System;
using System.Collections.Generic;
using System.Windows.Media.Media3D;
using CNC.GCode;

namespace CNC.Core
{
    /// <summary>
    /// Estimates total job run time and a per-line cumulative time profile by walking the
    /// resolved motion emitted by <see cref="GCodeEmulator"/> (positions and feed are both
    /// normalised to mm / mm-per-min by the parser). This is a constant-velocity model — it
    /// ignores acceleration/deceleration; the live ETA in JobControl applies an adaptive
    /// correction (actual vs. estimated elapsed) that absorbs acceleration drift and feed
    /// override. Feed moves use the modal feed rate; rapids use the machine max-rate settings
    /// ($110-$112); arcs use true arc length; splines are approximated by chord length; G4
    /// dwells are added via <see cref="AddDwell"/>. Rotary-only moves contribute no time.
    /// Results drive the status-bar percent/ETA and are exposed for remote monitoring.
    /// </summary>
    public class JobTimeEstimator
    {
        private double motionTotal;                                 // accumulated motion seconds
        private double dwellTotal;                                  // accumulated dwell seconds
        private readonly double[] rapidRate = new double[3];        // mm/min for X,Y,Z ($110-$112)
        private bool rapidRatesKnown;
        private bool profileBroken;                                 // recorded lines not strictly ascending
        private uint lastLine;

        private readonly List<uint> lines = new List<uint>();          // motion source lines (append order)
        private readonly List<double> cumulative = new List<double>(); // motion seconds elapsed at end of that line
        private readonly List<uint> dwellLines = new List<uint>();     // dwell source lines
        private readonly List<double> dwellSecs = new List<double>();  // dwell seconds at that line
        private uint[] dwellKeys;                                       // sorted dwell lines (built in Conclude)
        private double[] dwellPrefix;                                   // prefix sum of dwell seconds

        /// <summary>Total estimated run time in seconds (motion + dwells).</summary>
        public double TotalSeconds { get { return motionTotal + dwellTotal; } }

        /// <summary>Total estimated run time.</summary>
        public TimeSpan EstimatedRunTime { get { return TimeSpan.FromSeconds(TotalSeconds); } }

        /// <summary>True when a usable total estimate was produced.</summary>
        public bool HasEstimate { get { return TotalSeconds > 0d; } }

        /// <summary>
        /// True when the per-line cumulative profile is strictly increasing in source-line order
        /// and can be indexed by the controller-reported line. False for programs that reorder
        /// execution (e.g. expanded subroutine CALLs), where callers should fall back to a
        /// block-fraction position.
        /// </summary>
        public bool HasUsableProfile { get { return !profileBroken && lines.Count > 0; } }

        /// <summary>True when the rapid-rate settings ($110-$112) were available at the last Reset.</summary>
        public bool RapidRatesKnown { get { return rapidRatesKnown; } }

        /// <summary>Resets accumulators and (re)reads the rapid-rate settings. Call before a fresh pass.</summary>
        public void Reset()
        {
            motionTotal = dwellTotal = 0d;
            profileBroken = false;
            lastLine = 0;
            lines.Clear();
            cumulative.Clear();
            dwellLines.Clear();
            dwellSecs.Clear();
            dwellKeys = null;
            dwellPrefix = null;

            rapidRatesKnown = true;
            for (int axis = 0; axis < 3; axis++)
            {
                double r = GrblSettings.GetDouble((GrblSetting)((int)GrblSetting.MaxFeedRateBase + axis));
                if (double.IsNaN(r) || r <= 0d)
                {
                    rapidRate[axis] = 0d;
                    rapidRatesKnown = false;
                }
                else
                    rapidRate[axis] = r;
            }
        }

        /// <summary>Accumulates the estimated duration of one resolved motion action.</summary>
        public void Add(RunAction cmd, GCodeEmulator emu)
        {
            double seconds = MoveSeconds(cmd, emu);

            if (seconds > 0d && !double.IsNaN(seconds) && !double.IsInfinity(seconds))
            {
                motionTotal += seconds;

                uint line = cmd.Token == null ? 0 : cmd.Token.LineNumber;
                if (lines.Count > 0 && lines[lines.Count - 1] == line)
                    cumulative[cumulative.Count - 1] = motionTotal;   // additional motion on the same line
                else
                {
                    if (line < lastLine)
                        profileBroken = true;
                    lastLine = line;
                    lines.Add(line);
                    cumulative.Add(motionTotal);
                }
            }
        }

        /// <summary>Adds a G4 dwell (in seconds) attributed to the given source line.</summary>
        public void AddDwell(uint line, double seconds)
        {
            if (seconds <= 0d || double.IsNaN(seconds) || double.IsInfinity(seconds))
                return;

            dwellTotal += seconds;
            dwellLines.Add(line);
            dwellSecs.Add(seconds);
        }

        /// <summary>Finalises the dwell profile. Call once after the motion pass + dwell scan.</summary>
        public void Conclude()
        {
            int n = dwellLines.Count;
            dwellKeys = new uint[n];
            dwellPrefix = new double[n];

            var order = new int[n];
            for (int i = 0; i < n; i++)
                order[i] = i;
            Array.Sort(order, (a, b) => dwellLines[a].CompareTo(dwellLines[b]));

            double run = 0d;
            for (int i = 0; i < n; i++)
            {
                run += dwellSecs[order[i]];
                dwellKeys[i] = dwellLines[order[i]];
                dwellPrefix[i] = run;
            }
        }

        /// <summary>
        /// Estimated seconds elapsed once the given source line has completed: motion time up to
        /// that line plus all dwells up to that line. Returns 0 when no usable profile exists.
        /// </summary>
        public double SecondsAtLine(uint line)
        {
            if (!HasUsableProfile)
                return 0d;

            return MotionSecondsAtLine(line) + DwellSecondsAtLine(line);
        }

        private double MotionSecondsAtLine(uint line)
        {
            int idx = GreatestAtOrBelow(lines, line);
            return idx < 0 ? 0d : cumulative[idx];
        }

        private double DwellSecondsAtLine(uint line)
        {
            if (dwellKeys == null || dwellKeys.Length == 0)
                return 0d;

            int lo = 0, hi = dwellKeys.Length - 1, idx = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                if (dwellKeys[mid] <= line) { idx = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            return idx < 0 ? 0d : dwellPrefix[idx];
        }

        private static int GreatestAtOrBelow(List<uint> keys, uint line)
        {
            int lo = 0, hi = keys.Count - 1, idx = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                if (keys[mid] <= line) { idx = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            return idx;
        }

        private double MoveSeconds(RunAction cmd, GCodeEmulator emu)
        {
            if (cmd.Token == null)
                return 0d;

            double length;

            if (cmd.Token is GCArc arc)
                length = ArcLength(arc, cmd, emu);
            else if (cmd.Token is GCAxisCommand9)
            {
                if (cmd.Token.Command == Commands.G0)
                    return RapidSeconds(cmd);
                length = Distance(cmd.Start, cmd.End);
            }
            else if (cmd.Token is GCCubicSpline || cmd.Token is GCQuadraticSpline)
                length = Distance(cmd.Start, cmd.End);   // chord-length approximation
            else
                return 0d;

            double rateMmMin = emu.Feedrate;   // already normalised to mm/min by the parser

            return length <= 0d || rateMmMin <= 0d ? 0d : length / rateMmMin * 60d;
        }

        private double RapidSeconds(RunAction cmd)
        {
            // Each axis is independently rate-limited; the move takes as long as its slowest axis.
            double[] d =
            {
                Math.Abs(cmd.End.X - cmd.Start.X),
                Math.Abs(cmd.End.Y - cmd.Start.Y),
                Math.Abs(cmd.End.Z - cmd.Start.Z)
            };

            double minutes = 0d;
            for (int axis = 0; axis < 3; axis++)
            {
                if (d[axis] > 0d && rapidRate[axis] > 0d)
                    minutes = Math.Max(minutes, d[axis] / rapidRate[axis]);
            }

            return minutes * 60d;
        }

        private static double Distance(Point3D a, Point3D b)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y, dz = b.Z - a.Z;
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        private static double Component(Point3D p, int axis)
        {
            return axis == 0 ? p.X : (axis == 1 ? p.Y : p.Z);
        }

        private static double ArcLength(GCArc arc, RunAction cmd, GCodeEmulator emu)
        {
            GCPlane plane = emu.Plane;
            bool isRelative = emu.DistanceMode == DistanceMode.Incremental;
            double[] start = { cmd.Start.X, cmd.Start.Y, cmd.Start.Z };

            double[] center = arc.GetCenter(plane, start, isRelative);

            double r0 = start[plane.Axis0] - center[0];
            double r1 = start[plane.Axis1] - center[1];
            double radius = Math.Sqrt(r0 * r0 + r1 * r1);

            double sweep = arc.GetSweepAngle(plane, start, isRelative);
            if (arc.P > 1)                                              // multi-turn arc: P full turns
                sweep += Math.PI * 2d * (arc.P - 1);

            double arcLength = radius * sweep;
            double dLinear = Component(cmd.End, plane.AxisLinear) - Component(cmd.Start, plane.AxisLinear);

            return Math.Sqrt(arcLength * arcLength + dLinear * dLinear); // helical length
        }
    }
}
