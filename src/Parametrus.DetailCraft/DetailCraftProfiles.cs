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

namespace Parametrus.DetailCraft
{
    /// <summary>A profile as DetailCraft knows it: its catalogue name, its size and how it is turned there.</summary>
    public sealed class DcProfile
    {
        public DcProfile(string name, double h, double b, double turn) { Name = name; H = h; B = b; Turn = turn; }
        public string Name { get; }
        /// <summary>Depth and width in mm (the section's box).</summary>
        public double H { get; }
        public double B { get; }
        /// <summary>Degrees DetailCraft's section has to be turned about the member so it lies like the Tekla/Parametrus one.</summary>
        public double Turn { get; }
    }

    /// <summary>
    /// Parametrus profile names to DetailCraft catalogue names. Only sections DetailCraft has: IPE, HEA, HEB, UPN, equal
    /// angles, CHS, SHS/RHS (hot and cold formed) and flat bars. No C/Z cold-formed sections.
    /// </summary>
    public static class DetailCraftProfiles
    {
        // size:h:b, same values as blender/parametrus_bridge/profiles.py (checked by a test)
        internal static readonly Dictionary<string, string> Series = new Dictionary<string, string>
        {
            { "IPE", "80:80:46 100:100:55 120:120:64 140:140:73 160:160:82 180:180:91 200:200:100 220:220:110 240:240:120 270:270:135 300:300:150 330:330:160 360:360:170 400:400:180 450:450:190 500:500:200 550:550:210 600:600:220" },
            { "HEA", "100:96:100 120:114:120 140:133:140 160:152:160 180:171:180 200:190:200 220:210:220 240:230:240 260:250:260 280:270:280 300:290:300 320:310:300 340:330:300 360:350:300 400:390:300 450:440:300 500:490:300 550:540:300 600:590:300 650:640:300 700:690:300 800:790:300 900:890:300 1000:990:300" },
            { "HEB", "100:100:100 120:120:120 140:140:140 160:160:160 180:180:180 200:200:200 220:220:220 240:240:240 260:260:260 280:280:280 300:300:300 320:320:300 340:340:300 360:360:300 400:400:300 450:450:300 500:500:300 550:550:300 600:600:300 650:650:300 700:700:300 800:800:300 900:900:300 1000:1000:300" },
            { "UPN", "50:50:38 65:65:42 80:80:45 100:100:50 120:120:55 140:140:60 160:160:65 180:180:70 200:200:75 220:220:80 240:240:85 260:260:90 280:280:95 300:300:100 320:320:100 350:350:100 380:380:102 400:400:110" },
        };

        private const string Num = @"(\d+(?:\.\d+)?)";

        /// <summary>The DetailCraft profile for a Parametrus name, or null.</summary>
        public static DcProfile Find(string text)
        {
            var k = (text ?? "").Replace(" ", "").ToUpperInvariant().Replace('*', 'X').Replace(',', '.');
            var alias = Regex.Match(k, @"^HE(\d+)([AB])$");
            if (alias.Success) k = "HE" + alias.Groups[2].Value + alias.Groups[1].Value;      // HE300A -> HEA300
            if (Regex.IsMatch(k, @"^U\d+$")) k = "UPN" + k.Substring(1);

            foreach (var s in Series)
            {
                if (!k.StartsWith(s.Key, StringComparison.Ordinal)) continue;
                foreach (var row in s.Value.Split(' '))
                {
                    var f = row.Split(':');
                    // Parametrus (as Tekla) has the web of a U on the left, DetailCraft on the right
                    if (s.Key + f[0] == k) return new DcProfile(k, D(f[1]), D(f[2]), s.Key == "UPN" ? 180 : 0);
                }
                return null;
            }
            var m = Regex.Match(k, "^L" + Num + "X(?:" + Num + "X)?" + Num + "$");
            if (m.Success)
            {
                double a = D(m.Groups[1].Value), b = m.Groups[2].Success ? D(m.Groups[2].Value) : a, t = D(m.Groups[3].Value);
                return Math.Abs(a - b) > 1e-9 ? null : new DcProfile($"EA{N(a)}x{N(a)}x{T(t)}", a, a, 90);
            }
            m = Regex.Match(k, "^CHS" + Num + "X" + Num + "$");
            if (m.Success)
            {
                var d = D(m.Groups[1].Value);
                return new DcProfile($"CHS{T(d)}x{T(D(m.Groups[2].Value))}", d, d, 0);
            }
            m = Regex.Match(k, "^(CF|HF)RHS" + Num + "X(?:" + Num + "X)?" + Num + "$");
            if (m.Success)
            {
                double h = D(m.Groups[2].Value), b = m.Groups[3].Success ? D(m.Groups[3].Value) : h, t = D(m.Groups[4].Value);
                var series = (m.Groups[1].Value == "CF" ? "CF" : "") + (Math.Abs(h - b) < 1e-9 ? "SHS" : "RHS");
                return new DcProfile($"{series}{N(h)}x{N(b)}x{T(t)}", h, b, 0);
            }
            m = Regex.Match(k, "^(?:PL|PLT)" + Num + "X" + Num + "$");
            if (m.Success)
            {
                double t = D(m.Groups[1].Value), w = D(m.Groups[2].Value);
                return new DcProfile($"PL{N(t)}x{N(w)}", t, w, 0);
            }
            return null;
        }

        private static double D(string s) => double.Parse(s, CultureInfo.InvariantCulture);
        private static string N(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);
        private static string T(double v) => v.ToString("0.0#", CultureInfo.InvariantCulture);
    }
}
