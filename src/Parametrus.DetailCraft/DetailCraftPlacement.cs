// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using Parametrus.Core.Geometry;

namespace Parametrus.DetailCraft
{
    /// <summary>A member as DetailCraft stores it: its line, the turn about it and where the line sits on the section.</summary>
    public sealed class DcPlacement
    {
        public Point3 Start { get; set; }
        public Point3 End { get; set; }
        /// <summary>Degrees about the member, 0 … 360.</summary>
        public double Rotation { get; set; }
        /// <summary>"top", "middle" or "bottom".</summary>
        public string Position { get; set; }

        /// <summary>
        /// The Parametrus/Tekla placement (start/end, Rotation, Position Plane and Depth with offsets; same rules as
        /// member_frame in profiles.py) in DetailCraft's terms. Where the offset is exactly half the depth the input line
        /// is kept and DetailCraft's "top"/"bottom" is used, so members still meet at their points.
        /// </summary>
        public static DcPlacement Of(Point3 start, Point3 end, DcProfile profile, string rotation = "TOP", double rotationOffset = 0,
            string plane = "MIDDLE", double planeOffset = 0, string depth = "MIDDLE", double depthOffset = 0)
        {
            var d = end - start;
            if (d.Length < 1e-9) throw new ArgumentException("Start and end point are equal.");
            var x = d * (1.0 / d.Length);
            var up = new Vector3(0, 0, 1);
            var f = Math.Abs(x.Z) < 1 - 1e-9 ? Unit(up - x * x.Z) : new Vector3(x.Z > 0 ? -1 : 1, 0, 0);
            var l = Cross(f, x);
            var rot = (rotation ?? "TOP").ToUpperInvariant();
            var v = rot == "FRONT" ? l * -1 : rot == "BACK" ? l : rot == "BELOW" ? f * -1 : f;
            bool upright = rot == "TOP" || rot == "BELOW";
            double extF = upright ? profile.H : profile.B, extL = upright ? profile.B : profile.H;
            var pl = (plane ?? "MIDDLE").ToUpperInvariant();
            var dp = (depth ?? "MIDDLE").ToUpperInvariant();
            var offL = pl == "LEFT" ? extL / 2 : pl == "RIGHT" ? -extL / 2 : 0;
            var offF = dp == "FRONT" ? extF / 2 : dp == "BEHIND" ? -extF / 2 : 0;
            var off = Turn(l * (offL + planeOffset) + f * (offF + depthOffset), x, rotationOffset);
            v = Turn(v, x, rotationOffset);

            // DetailCraft's frame: v0 up (global X for a vertical member), u0 = v0 × x; its rotation turns v towards -u
            var v0 = Math.Abs(x.Z) > 0.999999 ? new Vector3(1, 0, 0) : Unit(up - x * x.Z);
            var u0 = Cross(v0, x);
            var angle = Math.Atan2(-Dot(v, u0), Dot(v, v0)) * 180 / Math.PI + profile.Turn;
            angle = Math.Round((angle % 360 + 360) % 360, 3) % 360;

            var a = angle * Math.PI / 180;
            var dcV = u0 * -Math.Sin(a) + v0 * Math.Cos(a);       // DetailCraft's "top" direction of this member
            // the section's depth axis there: the profile's H, except for a turn of 90° (equal angles only: H = B)
            var along = Dot(off, dcV);
            var position = "middle";
            if (Math.Abs(Math.Abs(along) - profile.H / 2) < 0.01)
            {
                position = along < 0 ? "top" : "bottom";
                off = off - dcV * along;
            }
            return new DcPlacement { Start = Round(start + off), End = Round(end + off), Rotation = angle, Position = position };
        }

        private static Vector3 Unit(Vector3 a) => a * (1.0 / a.Length);
        private static double Dot(Vector3 a, Vector3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
        private static Vector3 Cross(Vector3 a, Vector3 b) => new Vector3(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
        private static Vector3 Turn(Vector3 v, Vector3 axis, double degrees)
        {
            if (degrees == 0) return v;
            double a = degrees * Math.PI / 180, c = Math.Cos(a), s = Math.Sin(a);
            return v * c + Cross(axis, v) * s + axis * (Dot(axis, v) * (1 - c));
        }
        private static Point3 Round(Point3 p) => new Point3(R(p.X), R(p.Y), R(p.Z));
        private static double R(double v) => Math.Round(v, 3) + 0.0;
    }
}
