// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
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
            var (off, _, v) = Frame(start, end, profile, rotation, rotationOffset, plane, planeOffset, depth, depthOffset);
            return InDetailCraft(start, end, off, v, profile);
        }

        /// <summary>
        /// A poly beam as one straight member per segment (no mitres, no arcs). The first segment is placed like a beam,
        /// the section is then carried along by the bends only (as polybeam_rings in profiles.py), so it does not twist.
        /// </summary>
        public static List<DcPlacement> Polyline(IReadOnlyList<Point3> points, DcProfile profile, string rotation = "TOP", double rotationOffset = 0,
            string plane = "MIDDLE", double planeOffset = 0, string depth = "MIDDLE", double depthOffset = 0)
        {
            var pts = new List<Point3>();
            foreach (var p in points)
                if (pts.Count == 0 || (p - pts[pts.Count - 1]).Length > 1e-6) pts.Add(p);
            if (pts.Count < 2) throw new ArgumentException("At least 2 different points are required.");

            var (off, u, v) = Frame(pts[0], pts[1], profile, rotation, rotationOffset, plane, planeOffset, depth, depthOffset);
            double offU = Dot(off, u), offV = Dot(off, v);
            var w = Unit(pts[1] - pts[0]);
            var members = new List<DcPlacement>();
            for (int i = 0; i + 1 < pts.Count; i++)
            {
                var x = Unit(pts[i + 1] - pts[i]);
                var axis = Cross(w, x);
                if (axis.Length > 1e-12)
                {
                    var angle = Math.Atan2(axis.Length, Dot(w, x)) * 180 / Math.PI;
                    u = Turn(u, Unit(axis), angle);
                    v = Turn(v, Unit(axis), angle);
                }
                else if (Dot(w, x) < 0) u = u * -1;
                w = x;
                members.Add(InDetailCraft(pts[i], pts[i + 1], u * offU + v * offV, v, profile));
            }
            return members;
        }

        /// <summary>A flat plate member whose thickness lies along <paramref name="normal"/>, centred on its line.</summary>
        internal static DcPlacement Flat(Point3 start, Point3 end, Vector3 normal, DcProfile profile) =>
            InDetailCraft(start, end, new Vector3(0, 0, 0), normal, profile);

        /// <summary>Offset of the section from the input line and its axes, as member_frame in profiles.py.</summary>
        private static (Vector3 off, Vector3 u, Vector3 v) Frame(Point3 start, Point3 end, DcProfile profile, string rotation,
            double rotationOffset, string plane, double planeOffset, string depth, double depthOffset)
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
            return (off, Cross(v, x), v);
        }

        private static DcPlacement InDetailCraft(Point3 start, Point3 end, Vector3 off, Vector3 v, DcProfile profile)
        {
            var x = Unit(end - start);
            var up = new Vector3(0, 0, 1);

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
