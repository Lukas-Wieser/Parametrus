// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.


using System;
using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Media;
using Parametrus.Core.Data;
using Parametrus.Core.Geometry;

namespace Parametrus.Editor.Avalonia
{
    /// <summary>Kind of data an input or output takes (symbol next to the port).</summary>
    public enum PortTypeKind
    {
        Generic, Number, Integer, Boolean, Text, Enum, Interval, Path,
        Point, Vector, Plane, Line, Polyline,
        Part, Assembly, Grid, Drawing, View, DrawingObject, HostObject,
    }

    /// <summary>
    /// Small line symbols for the data type of a port (like the parameter icons of Grasshopper): drawn between the port
    /// dot and its label, in the label colour, only with node details (LOD). Host types are recognised by name so the
    /// editor needs no reference to Tekla, FreeCAD or Blender.
    /// </summary>
    public static class PortTypeIcons
    {
        /// <summary>Size of a symbol and the gap to the label.</summary>
        public const double Size = 11, Gap = 3;

        private static readonly ConcurrentDictionary<Type, PortTypeKind> _kinds = new ConcurrentDictionary<Type, PortTypeKind>();

        private static readonly IBrush[] _kindBrush = BuildBrushes();
        private static IBrush[] BuildBrushes()
        {
            var a = new IBrush[Enum.GetValues(typeof(PortTypeKind)).Length];
            IBrush B(string hex) => new SolidColorBrush(Color.Parse(hex));
            foreach (PortTypeKind k in Enum.GetValues(typeof(PortTypeKind)))
                a[(int)k] = k switch
                {
                    PortTypeKind.Number or PortTypeKind.Integer or PortTypeKind.Interval => B("#5B9DF5"),
                    PortTypeKind.Text or PortTypeKind.Enum => B("#E0B050"),
                    PortTypeKind.Boolean => B("#6FCF97"),
                    PortTypeKind.Point or PortTypeKind.Vector or PortTypeKind.Plane or PortTypeKind.Line or PortTypeKind.Polyline => B("#B58AF0"),
                    PortTypeKind.Path => B("#8A93A0"),
                    PortTypeKind.Generic => null,
                    _ => B("#F0915A"),       // host objects (part, assembly, grid, drawing ...)
                };
            return a;
        }

        /// <summary>Colour of the port ring for this data type (null = generic, no ring).</summary>
        public static IBrush ColorOf(PortTypeKind k) => _kindBrush[(int)k];

        public static PortTypeKind KindOf(Type t) => t == null ? PortTypeKind.Generic : _kinds.GetOrAdd(t, Classify);

        private static PortTypeKind Classify(Type t)
        {
            t = Nullable.GetUnderlyingType(t) ?? t;
            if (t.IsGenericParameter || t == typeof(object)) return PortTypeKind.Generic;
            if (t == typeof(double) || t == typeof(float) || t == typeof(decimal)) return PortTypeKind.Number;
            if (t == typeof(int) || t == typeof(long) || t == typeof(short) || t == typeof(byte) || t == typeof(uint) || t == typeof(ulong)) return PortTypeKind.Integer;
            if (t == typeof(bool)) return PortTypeKind.Boolean;
            if (t == typeof(string) || t == typeof(char)) return PortTypeKind.Text;
            if (t.IsEnum) return PortTypeKind.Enum;
            if (t == typeof(Interval)) return PortTypeKind.Interval;
            if (t == typeof(DataPath)) return PortTypeKind.Path;
            if (t == typeof(Point3)) return PortTypeKind.Point;
            if (t == typeof(Vector3)) return PortTypeKind.Vector;
            if (t == typeof(Plane3)) return PortTypeKind.Plane;
            if (t == typeof(Line3)) return PortTypeKind.Line;
            if (t == typeof(Polyline3)) return PortTypeKind.Polyline;

            var ns = t.Namespace ?? "";
            var name = t.Name;
            if (ns == "Tekla.Structures.Geometry3d")
                return name == "Point" ? PortTypeKind.Point : name == "Vector" ? PortTypeKind.Vector
                    : name == "CoordinateSystem" || name == "GeometricPlane" ? PortTypeKind.Plane
                    : name == "LineSegment" || name == "Line" ? PortTypeKind.Line
                    : name == "PolyLine" || name == "Polycurve" ? PortTypeKind.Polyline : PortTypeKind.Generic;
            if (ns.StartsWith("Tekla.Structures.Model", StringComparison.Ordinal))
                return name == "Assembly" ? PortTypeKind.Assembly : name == "Grid" || name == "GridPlane" ? PortTypeKind.Grid : PortTypeKind.Part;
            if (ns.StartsWith("Tekla.Structures.Drawing", StringComparison.Ordinal))
                return name.EndsWith("Drawing", StringComparison.Ordinal) ? PortTypeKind.Drawing
                    : name == "View" || name == "ViewBase" || name == "ContainerView" ? PortTypeKind.View : PortTypeKind.DrawingObject;
            if (ns.StartsWith("Parametrus.FreeCAD", StringComparison.Ordinal) || ns.StartsWith("Parametrus.Blender", StringComparison.Ordinal) || ns.StartsWith("Parametrus.DetailCraft", StringComparison.Ordinal) || ns.StartsWith("Parametrus.Bridge", StringComparison.Ordinal))
                return name.EndsWith("Object", StringComparison.Ordinal) ? PortTypeKind.HostObject : PortTypeKind.Generic;
            return PortTypeKind.Generic;
        }

        /// <summary>Readable name of a kind (port hints).</summary>
        public static string Name(PortTypeKind k) => k switch
        {
            PortTypeKind.Generic => "any",
            PortTypeKind.DrawingObject => "drawing object",
            PortTypeKind.HostObject => "host object",
            _ => k.ToString().ToLowerInvariant(),
        };

        /// <summary>
        /// Draws the symbol of a port type, vertically centred on <paramref name="cy"/>, starting at <paramref name="x"/>.
        /// <paramref name="text"/> makes the few text symbols (numbers, text) with the canvas' own cache.
        /// </summary>
        public static void Draw(DrawingContext ctx, PortTypeKind k, double x, double cy, IBrush brush, Func<string, double, IBrush, FormattedText> text)
        {
            var pen = new Pen(brush, 1.15, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
            double ox = x + 0.5, oy = cy - Size / 2 + 0.5;     // 10 x 10 drawing area
            Point P(double px, double py) => new Point(ox + px, oy + py);
            void L(double x0, double y0, double x1, double y1) => ctx.DrawLine(pen, P(x0, y0), P(x1, y1));
            void Dot(double px, double py, double r) => ctx.DrawEllipse(brush, null, P(px, py), r, r);
            void Poly(bool fill, params double[] c)
            {
                var g = new StreamGeometry();
                using (var gc = g.Open())
                {
                    gc.BeginFigure(P(c[0], c[1]), fill);
                    for (int i = 2; i + 1 < c.Length; i += 2) gc.LineTo(P(c[i], c[i + 1]));
                    gc.EndFigure(true);
                }
                ctx.DrawGeometry(fill ? brush : null, fill ? null : pen, g);
            }
            void Txt(string s, double size)
            {
                var t = text(s, size, brush);
                ctx.DrawText(t, new Point(x + Size / 2 - t.Width / 2, cy - t.Height / 2));
            }

            switch (k)
            {
                case PortTypeKind.Number: Txt("1.5", 7.5); break;
                case PortTypeKind.Integer: Txt("12", 8); break;
                case PortTypeKind.Text: Txt("Ab", 8); break;
                case PortTypeKind.Path: Txt("{}", 8.5); break;
                case PortTypeKind.Boolean:
                    ctx.DrawRectangle(null, pen, new Rect(P(0, 2.5), P(10, 7.5)), 2.5, 2.5);
                    Dot(7.5, 5, 1.6);
                    break;
                case PortTypeKind.Enum:
                    Dot(1, 1.5, 0.9); Dot(1, 5, 0.9); Dot(1, 8.5, 0.9);
                    L(3.5, 1.5, 9.5, 1.5); L(3.5, 5, 9.5, 5); L(3.5, 8.5, 9.5, 8.5);
                    break;
                case PortTypeKind.Interval:
                    L(0.5, 2, 0.5, 8); L(9.5, 2, 9.5, 8); L(0.5, 5, 9.5, 5);
                    break;
                case PortTypeKind.Point:
                    L(1, 1, 9, 9); L(9, 1, 1, 9); Dot(5, 5, 1.6);
                    break;
                case PortTypeKind.Vector:
                    L(1, 9, 9, 1); L(4.5, 1, 9, 1); L(9, 1, 9, 5.5);
                    break;
                case PortTypeKind.Plane:
                    Poly(false, 0, 9, 3, 4.5, 10, 4.5, 7, 9);
                    L(5, 6.8, 5, 0.5); Dot(5, 6.8, 1.1);
                    break;
                case PortTypeKind.Line:
                    L(1.5, 8.5, 8.5, 1.5); Dot(1.5, 8.5, 1.5); Dot(8.5, 1.5, 1.5);
                    break;
                case PortTypeKind.Polyline:
                    L(0.5, 8.5, 3.5, 2); L(3.5, 2, 6.5, 8); L(6.5, 8, 9.5, 1.5);
                    Dot(3.5, 2, 1.1); Dot(6.5, 8, 1.1);
                    break;
                case PortTypeKind.Part:     // I-profile
                    Poly(true, 0.5, 0.5, 9.5, 0.5, 9.5, 2.4, 6, 2.4, 6, 7.6, 9.5, 7.6, 9.5, 9.5, 0.5, 9.5, 0.5, 7.6, 4, 7.6, 4, 2.4, 0.5, 2.4);
                    break;
                case PortTypeKind.Assembly:     // frame of three members
                    L(1, 9.5, 1, 1.5); L(9, 9.5, 9, 1.5); L(0, 1.5, 10, 1.5);
                    Dot(1, 1.5, 1.3); Dot(9, 1.5, 1.3);
                    break;
                case PortTypeKind.Grid:
                    L(3, 0.5, 3, 9.5); L(7, 0.5, 7, 9.5); L(0.5, 3, 9.5, 3); L(0.5, 7, 9.5, 7);
                    break;
                case PortTypeKind.Drawing:      // sheet with a folded corner
                    Poly(false, 1, 0.5, 6.5, 0.5, 9, 3, 9, 9.5, 1, 9.5);
                    L(6.5, 0.5, 6.5, 3); L(6.5, 3, 9, 3);
                    break;
                case PortTypeKind.View:         // sheet with a view frame
                    ctx.DrawRectangle(null, pen, new Rect(P(0.5, 1), P(9.5, 9)));
                    ctx.DrawRectangle(brush, null, new Rect(P(2.5, 3), P(6.5, 6.5)));
                    break;
                case PortTypeKind.DrawingObject:    // dimension line
                    L(0.5, 2, 0.5, 8); L(9.5, 2, 9.5, 8); L(0.5, 5, 9.5, 5);
                    L(0.5, 5, 2.5, 3.6); L(0.5, 5, 2.5, 6.4); L(9.5, 5, 7.5, 3.6); L(9.5, 5, 7.5, 6.4);
                    break;
                case PortTypeKind.HostObject:   // cube
                    Poly(false, 5, 0.5, 9.5, 2.8, 9.5, 7.4, 5, 9.7, 0.5, 7.4, 0.5, 2.8);
                    L(0.5, 2.8, 5, 5.1); L(9.5, 2.8, 5, 5.1); L(5, 5.1, 5, 9.7);
                    break;
                default:                        // generic: hexagon
                    Poly(false, 5, 0.3, 9.3, 2.7, 9.3, 7.3, 5, 9.7, 0.7, 7.3, 0.7, 2.7);
                    break;
            }
        }
    }
}
