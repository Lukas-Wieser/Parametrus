// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Path = Avalonia.Controls.Shapes.Path;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Parametrus.Core.Graph;
using Parametrus.Core.Nodes;

namespace Parametrus.Editor.Avalonia
{
    /// <summary>
    /// Node icons of the WPF editor (16×16 design grid), drawn with Avalonia. The icon table is not duplicated: the WPF
    /// source file Parametrus.Editor/NodeIcons.cs is embedded and its entries ("id" = "s:/f:/sf:/t:...") are read at start-up,
    /// so a new icon added there shows up in both editors.
    /// </summary>
    public static class NodeIcons
    {
        private static Dictionary<string, string> _map;

        /// <summary>id → definition ("s:" stroke path, "f:" fill path, "sf:stroke|fill", "t:" text).</summary>
        public static IReadOnlyDictionary<string, string> Map => _map ?? (_map = Load());

        private static Dictionary<string, string> Load()
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                using (var s = typeof(NodeIcons).Assembly.GetManifestResourceStream("Parametrus.Editor.Avalonia.NodeIcons.wpf.cs"))
                {
                    if (s == null) return map;
                    var src = new StreamReader(s, Encoding.UTF8).ReadToEnd();
                    Parse(src, map);
                }
            }
            catch { }
            return map;
        }

        private static readonly Regex Literal = new Regex("\"((?:[^\"\\\\]|\\\\.)*)\"", RegexOptions.Compiled);

        /// <summary>Reads const strings and the [\"id\"] = expr entries (string literals and consts joined by +).</summary>
        public static void Parse(string src, IDictionary<string, string> map)
        {
            var consts = new Dictionary<string, string>();
            foreach (Match m in Regex.Matches(src, "private const string (\\w+) = \"((?:[^\"\\\\]|\\\\.)*)\";"))
                consts[m.Groups[1].Value] = Regex.Unescape(m.Groups[2].Value);
            var entry = new Regex("\\[\"([^\"]+)\"\\]\\s*=\\s*((?:\"(?:[^\"\\\\]|\\\\.)*\"|\\w+)(?:\\s*\\+\\s*(?:\"(?:[^\"\\\\]|\\\\.)*\"|\\w+))*)");
            foreach (Match m in entry.Matches(src))
            {
                var sb = new StringBuilder();
                bool ok = true;
                foreach (var part in Regex.Split(m.Groups[2].Value, "\\s*\\+\\s*(?=(?:[^\"]*\"[^\"]*\")*[^\"]*$)"))
                {
                    var p = part.Trim();
                    var lit = Literal.Match(p);
                    if (lit.Success && lit.Index == 0) sb.Append(Regex.Unescape(lit.Groups[1].Value));
                    else if (consts.TryGetValue(p, out var c)) sb.Append(c);
                    else { ok = false; break; }
                }
                if (ok) map[m.Groups[1].Value] = sb.ToString();
            }
        }

        /// <summary>Icon definition of a node; the one-node-for-all-hosts nodes ("multi.tekla.model.beam") use the icon of a member.</summary>
        private static string Lookup(NodeInfo info)
        {
            if (info == null) return null;
            if (Map.TryGetValue(info.Id, out var def)) return def;
            if ((def = NodeRegistry.IconOf(info.Id)) != null) return def;
            if (info.Id.StartsWith("multi.", StringComparison.OrdinalIgnoreCase))
                foreach (var m in Parametrus.Core.Hosting.HostNodes.Equivalents(info.Id))
                    if (Map.TryGetValue(m, out def)) return def;
            return null;
        }

        public static bool Has(string id) => id != null && (Map.ContainsKey(id) || NodeRegistry.IconOf(id) != null || (id.StartsWith("multi.", StringComparison.OrdinalIgnoreCase) && Parametrus.Core.Hosting.HostNodes.Equivalents(id).Any(Map.ContainsKey)));

        /// <summary>Creates the icon of a node (size in px, coloured with the brush).</summary>
        public static Control Create(NodeInfo info, IBrush brush, double size = 16)
        {
            var def = Lookup(info);
            if (def == null && info != null && ComponentLibrary.Find(info.Id) is ComponentDefinition cd)
                def = "t:" + (string.IsNullOrWhiteSpace(cd.Symbol) ? "★" : cd.Symbol.Trim());
            if (def == null) return Text(EditorTheme.Glyph(info?.Category), brush, size);
            try
            {
                if (def.StartsWith("t:", StringComparison.Ordinal)) return Text(def.Substring(2), brush, size);
                var canvas = new Canvas { Width = 16, Height = 16 };
                if (def.StartsWith("sf:", StringComparison.Ordinal))
                {
                    var parts = def.Substring(3).Split('|');
                    canvas.Children.Add(Fill(parts[1], brush, 0.85));
                    canvas.Children.Add(Stroke(parts[0], brush));
                }
                else if (def.StartsWith("f:", StringComparison.Ordinal)) canvas.Children.Add(Fill(def.Substring(2), brush, 1));
                else canvas.Children.Add(Stroke(def.Substring(2), brush));
                return new Viewbox { Width = size, Height = size, Child = canvas };
            }
            catch (Exception)
            {
                return Text(EditorTheme.Glyph(info?.Category), brush, size);
            }
        }

        private sealed class Parsed { public Geometry Stroke, Fill; public string Text; }
        private static readonly Dictionary<string, Parsed> _parsed = new Dictionary<string, Parsed>();

        /// <summary>Draws the icon of a node into <paramref name="r"/> (node headers of the canvas).</summary>
        public static void Draw(DrawingContext ctx, NodeInfo info, IBrush brush, Rect r)
        {
            var key = info?.Id ?? "";
            if (!_parsed.TryGetValue(key, out var p))
            {
                p = new Parsed();
                var def = Lookup(info);
                if (def == null && info != null && ComponentLibrary.Find(info.Id) is ComponentDefinition cd)
                    def = "t:" + (string.IsNullOrWhiteSpace(cd.Symbol) ? "★" : cd.Symbol.Trim());
                try
                {
                    if (def == null) p.Text = EditorTheme.Glyph(info?.Category);
                    else if (def.StartsWith("t:", StringComparison.Ordinal)) p.Text = def.Substring(2);
                    else if (def.StartsWith("sf:", StringComparison.Ordinal)) { var parts = def.Substring(3).Split('|'); p.Stroke = StreamGeometry.Parse(parts[0]); p.Fill = StreamGeometry.Parse(parts[1]); }
                    else if (def.StartsWith("f:", StringComparison.Ordinal)) p.Fill = StreamGeometry.Parse(def.Substring(2));
                    else p.Stroke = StreamGeometry.Parse(def.Substring(2));
                }
                catch (Exception) { p = new Parsed { Text = EditorTheme.Glyph(info?.Category) }; }
                _parsed[key] = p;
            }
            if (p.Text != null)
            {
                var len = p.Text.Length;
                var fs = r.Height * (len <= 1 ? 0.85 : len == 2 ? 0.65 : len == 3 ? 0.5 : 0.4);
                var ft = new FormattedText(p.Text, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Bold), fs, brush);
                ctx.DrawText(ft, new Point(r.Center.X - ft.Width / 2, r.Center.Y - ft.Height / 2));
                return;
            }
            using (ctx.PushTransform(Matrix.CreateScale(r.Width / 16, r.Height / 16) * Matrix.CreateTranslation(r.X, r.Y)))
            {
                if (p.Fill != null) ctx.DrawGeometry(brush, null, p.Fill);
                if (p.Stroke != null) ctx.DrawGeometry(null, new Pen(brush, 1.5, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), p.Stroke);
            }
        }

        /// <summary>Ids whose path data does not parse (checked by a test).</summary>
        public static IEnumerable<string> InvalidIcons()
        {
            foreach (var kv in Map)
            {
                if (kv.Value.StartsWith("t:", StringComparison.Ordinal)) continue;
                var body = kv.Value.Substring(kv.Value.IndexOf(':') + 1);
                bool ok = true;
                foreach (var part in body.Split('|'))
                    try { StreamGeometry.Parse(part); } catch { ok = false; }
                if (!ok) yield return kv.Key;
            }
        }

        private static Path Stroke(string data, IBrush brush) => new Path
        {
            Data = StreamGeometry.Parse(data), Stroke = brush, StrokeThickness = 1.5,
            StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round,
        };

        private static Path Fill(string data, IBrush brush, double opacity) => new Path { Data = StreamGeometry.Parse(data), Fill = brush, Opacity = opacity };

        private static Control Text(string text, IBrush brush, double size)
        {
            var len = text?.Length ?? 1;
            var fs = len <= 1 ? size * 0.95 : len == 2 ? size * 0.7 : len == 3 ? size * 0.5 : size * 0.4;
            return new Border
            {
                Width = size, Height = size,
                Child = new TextBlock
                {
                    Text = text, Foreground = brush, FontSize = fs, FontWeight = FontWeight.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                },
            };
        }
    }
}
