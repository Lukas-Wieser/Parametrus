// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Parametrus.Core.Geometry;

namespace Parametrus.DetailCraft
{
    /// <summary>
    /// A contour plate as DetailCraft flat plate members. Its assistant interface takes a plate only as a line with
    /// "PL{t}x{w}" (no outline), so a rectangle is one member and a right-angled outline (notches) is split into several.
    /// Other shapes are not possible.
    /// </summary>
    public static class DetailCraftPlates
    {
        private const double Tolerance = 0.5;   // mm

        public static List<(DcProfile Profile, DcPlacement Placement)> Of(IReadOnlyList<Point3> outline, string thickness,
            string depth = "MIDDLE", double depthOffset = 0)
        {
            var m = Regex.Match((thickness ?? "").Replace(" ", "").ToUpperInvariant().Replace(',', '.'), @"^(?:PLT|PL)?(\d+(?:\.\d+)?)");
            if (!m.Success) throw new ArgumentException($"'{thickness}' is not a plate thickness (e.g. PL20).");
            var t = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);

            var pts = outline.ToList();
            if (pts.Count > 3 && (pts[0] - pts[pts.Count - 1]).Length < Tolerance) pts.RemoveAt(pts.Count - 1);
            if (pts.Count < 3) throw new ArgumentException("A plate needs at least 3 points.");

            // Newell normal, pointing up unless the plate stands upright (as plate_solid in profiles.py)
            double nx = 0, ny = 0, nz = 0;
            for (int i = 0; i < pts.Count; i++)
            {
                Point3 c = pts[i], d = pts[(i + 1) % pts.Count];
                nx += (c.Y - d.Y) * (c.Z + d.Z);
                ny += (c.Z - d.Z) * (c.X + d.X);
                nz += (c.X - d.X) * (c.Y + d.Y);
            }
            var size = Math.Sqrt(nx * nx + ny * ny + nz * nz);
            if (size < 1e-6) throw new ArgumentException("The plate points lie on a line.");
            var n = new Vector3(nx / size, ny / size, nz / size);
            if (Math.Abs(n.Z) > 1e-6 && n.Z < 0) n = n * -1;

            var first = pts[1] - pts[0];
            var e1 = first * (1.0 / first.Length);
            var e2 = new Vector3(n.Y * e1.Z - n.Z * e1.Y, n.Z * e1.X - n.X * e1.Z, n.X * e1.Y - n.Y * e1.X);
            var flat = pts.Select(p => p - pts[0]).Select(d => (a: Dot(d, e1), b: Dot(d, e2), off: Dot(d, n))).ToList();
            if (flat.Any(f => Math.Abs(f.off) > Tolerance)) throw new ArgumentException("The plate points are not in one plane.");
            for (int i = 0; i < flat.Count; i++)
            {
                var (p, q) = (flat[i], flat[(i + 1) % flat.Count]);
                if (Math.Abs(p.a - q.a) > Tolerance && Math.Abs(p.b - q.b) > Tolerance)
                    throw new ArgumentException("Plate outlines are not possible through the assistant interface: only rectangles and right-angled outlines can be built.");
            }

            // strips along e1 or along e2, whichever needs fewer plates
            var along = Strips(flat.Select(f => (f.a, f.b)).ToList());
            var across = Strips(flat.Select(f => (f.b, f.a)).ToList()).Select(r => (a0: r.b0, a1: r.b1, b0: r.a0, b1: r.a1)).ToList();
            var rects = across.Count < along.Count ? across : along;

            var dp = (depth ?? "MIDDLE").ToUpperInvariant();
            var shift = (dp == "FRONT" ? t / 2 : dp == "BEHIND" ? -t / 2 : 0) + depthOffset;
            var res = new List<(DcProfile, DcPlacement)>();
            foreach (var r in rects)
            {
                double la = r.a1 - r.a0, lb = r.b1 - r.b0, ma = (r.a0 + r.a1) / 2, mb = (r.b0 + r.b1) / 2;
                bool alongA = la >= lb;
                Point3 At(double a, double b) => pts[0] + e1 * a + e2 * b + n * shift;
                var start = alongA ? At(r.a0, mb) : At(ma, r.b0);
                var end = alongA ? At(r.a1, mb) : At(ma, r.b1);
                var width = Math.Round(alongA ? lb : la, 2);
                var profile = new DcProfile("PL" + Num(t) + "x" + Num(width), t, width, 0);
                res.Add((profile, DcPlacement.Flat(start, end, n, profile)));
            }
            return res;
        }

        /// <summary>A right-angled polygon cut into rectangles: strips between neighbouring a-values, equal neighbours joined.</summary>
        private static List<(double a0, double a1, double b0, double b1)> Strips(List<(double a, double b)> poly)
        {
            var cuts = new List<double>();
            foreach (var a in poly.Select(p => p.a).OrderBy(a => a))
                if (cuts.Count == 0 || a - cuts[cuts.Count - 1] > Tolerance) cuts.Add(a);

            var done = new List<(double a0, double a1, double b0, double b1)>();
            for (int i = 0; i + 1 < cuts.Count; i++)
            {
                var mid = (cuts[i] + cuts[i + 1]) / 2;
                var bs = Enumerable.Range(0, poly.Count)
                    .Select(k => (p: poly[k], q: poly[(k + 1) % poly.Count]))
                    .Where(e => Math.Min(e.p.a, e.q.a) < mid && Math.Max(e.p.a, e.q.a) > mid)
                    .Select(e => e.p.b).OrderBy(b => b).ToList();
                for (int j = 0; j + 1 < bs.Count; j += 2)
                {
                    if (bs[j + 1] - bs[j] <= Tolerance) continue;
                    var k = done.FindIndex(r => Math.Abs(r.a1 - cuts[i]) <= Tolerance && Math.Abs(r.b0 - bs[j]) <= Tolerance && Math.Abs(r.b1 - bs[j + 1]) <= Tolerance);
                    if (k >= 0) done[k] = (done[k].a0, cuts[i + 1], done[k].b0, done[k].b1);
                    else done.Add((cuts[i], cuts[i + 1], bs[j], bs[j + 1]));
                }
            }
            return done;
        }

        private static double Dot(Vector3 a, Vector3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
        private static string Num(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);
    }
}
