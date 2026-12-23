// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Parametrus.Core.Geometry;
using Parametrus.Core.Graph;
using Parametrus.Core.Nodes;

namespace Parametrus.Editor.Avalonia
{
    /// <summary>Wireframe 3D preview of the geometry in a graph: toolbar with standard views, orbit, pan, zoom.</summary>
    public sealed class PreviewView : DockPanel
    {
        private readonly GraphCanvas _canvas;
        private readonly PreviewSurface _view = new PreviewSurface();
        private readonly CheckBox _selectedOnly = new CheckBox { Content = "Selected only", VerticalAlignment = VerticalAlignment.Center, FontSize = 11 };
        private readonly CheckBox _points = new CheckBox { Content = "Points", IsChecked = false, VerticalAlignment = VerticalAlignment.Center, FontSize = 11 };
        private bool _pending;

        public PreviewSurface Surface => _view;
        /// <summary>Points checkbox (off by default).</summary>
        public bool ShowPoints { get => _points.IsChecked == true; set => _points.IsChecked = value; }

        public PreviewView(GraphCanvas canvas)
        {
            _canvas = canvas;
            Background = EditorTheme.Panel;
            var bar = new WrapPanel { Margin = new Thickness(4, 3) };
            void B(string text, string tip, Action a)
            {
                var b = new Button { Content = text, Padding = new Thickness(6, 1), Margin = new Thickness(0, 0, 3, 3), FontSize = 11 };
                ToolTip.SetTip(b, tip);
                b.Click += (s, e) => a();
                bar.Children.Add(b);
            }
            B("3D", "Isometric view", () => _view.SetView(-35, 30));
            B("Top", "Plan view (from +Z)", () => _view.SetView(0, 90));
            B("Bottom", "View from below", () => _view.SetView(0, -90));
            B("Front", "Front view (looking +Y)", () => _view.SetView(0, 0));
            B("Back", "Back view (looking −Y)", () => _view.SetView(180, 0));
            B("Left", "Left view (looking +X)", () => _view.SetView(-90, 0));
            B("Right", "Right view (looking −X)", () => _view.SetView(90, 0));
            B("Fit", "Zoom to all geometry (or double-click)", () => _view.Fit());
            _selectedOnly.IsCheckedChanged += (s, e) => Schedule();
            _points.IsCheckedChanged += (s, e) => Schedule();
            bar.Children.Add(_selectedOnly);
            bar.Children.Add(_points);
            DockPanel.SetDock(bar, Dock.Top);
            Children.Add(bar);
            var hint = new TextBlock
            {
                Text = "Left drag = rotate · right/middle drag = pan · wheel = zoom · double-click = fit",
                Foreground = EditorTheme.TextDim, FontSize = 10.5, Margin = new Thickness(6, 1, 6, 3), TextTrimming = TextTrimming.CharacterEllipsis,
            };
            DockPanel.SetDock(hint, Dock.Bottom);
            Children.Add(hint);
            Children.Add(new Border { Child = _view, BorderBrush = EditorTheme.NodeBorder, BorderThickness = new Thickness(1, 1, 0, 0) });

            _canvas.Solved += (s, e) => Schedule();
            _canvas.SelectionChanged += (s, e) => Schedule();
            _canvas.PreviewChanged += (s, e) => Schedule();
            PreviewColors.Changed += () => Schedule();
            PropertyChanged += (s, e) => { if (e.Property == IsVisibleProperty && IsVisible) Schedule(true); };
            AttachedToVisualTree += (s, e) => Schedule(true);
        }

        public void Schedule(bool fit = false)
        {
            if (_pending) return;
            _pending = true;
            Dispatcher.UIThread.Post(() => { _pending = false; Collect(fit); }, DispatcherPriority.Background);
        }

        /// <summary>Collects points, lines, polylines and planes of all enabled nodes with preview on (and IPreviewSource geometry).</summary>
        public void Collect(bool fit)
        {
            var selected = new HashSet<Node>(_canvas.Selection);
            var items = new List<PreviewSurface.Item>();
            foreach (var n in _canvas.Graph.Nodes)
            {
                if (!n.Enabled || !n.Preview) continue;
                bool sel = selected.Contains(n);
                if (_selectedOnly.IsChecked == true && !sel) continue;
                void Add(object o, Color color)
                {
                    switch (o)
                    {
                        case Point3 p: if (_points.IsChecked == true) items.Add(new PreviewSurface.Item { Points = new[] { p }, IsPoint = true, Color = color, Selected = sel }); break;
                        case Line3 l: items.Add(new PreviewSurface.Item { Points = new[] { l.Start, l.End }, Color = color, Selected = sel }); break;
                        case Polyline3 pl: if (pl.Points.Count > 1) items.Add(new PreviewSurface.Item { Points = pl.Points.ToArray(), Color = color, Selected = sel }); break;
                        case Plane3 pn:
                        {
                            var o0 = pn.Origin; var x = pn.XAxis * 300; var y = pn.YAxis * 300;
                            items.Add(new PreviewSurface.Item { Points = new[] { o0 + x, o0 }, Color = Color.FromRgb(0xE0, 0x50, 0x50), Selected = sel });
                            items.Add(new PreviewSurface.Item { Points = new[] { o0 + y, o0 }, Color = Color.FromRgb(0x50, 0xC0, 0x60), Selected = sel });
                            break;
                        }
                    }
                }
                // colours: node's own preview colour > category colour (settings); custom nodes hand down their content's colours
                foreach (var (g, c) in PreviewColors.GeometryOf(n)) Add(g, c);
            }
            _view.SetItems(items, fit);
        }
    }

    /// <summary>
    /// Orthographic wireframe renderer (no 3D engine needed, same as the WPF editor). The picture is rasterised on a worker
    /// thread into a bitmap, so rotating stays responsive with large models; identical geometry is drawn only once.
    /// </summary>
    public sealed class PreviewSurface : Control
    {
        public sealed class Item
        {
            public Point3[] Points;
            public bool IsPoint;
            public Color Color;
            public bool Selected;
        }

        private Scene _scene = Scene.Empty;
        private double _yaw = -35 * Math.PI / 180, _pitch = 30 * Math.PI / 180;
        private double _scale = 0.05;
        private Vector _pan;
        private Point3 _center;
        private Point _last;
        private enum Mode { None, Orbit, Pan }
        private Mode _mode;
        private bool _everFitted;
        private static Color BackColor => EditorTheme.Light ? Color.FromRgb(0xE9, 0xEC, 0xEF) : Color.FromRgb(0x17, 0x1A, 0x1E);
        private bool _rendering, _dirty;
        private WriteableBitmap _bmp;
        private int[] _buffer;
        private int _bw, _bh;

        public PreviewSurface()
        {
            ClipToBounds = true;
            Focusable = true;
            Cursor = new Cursor(StandardCursorType.Cross);
        }

        public int ItemCount => _scene.Count;
        /// <summary>Rendered frames (for tests).</summary>
        public int Frames { get; private set; }

        public void SetItems(List<Item> items, bool fit)
        {
            _scene = Scene.Build(items);
            if (fit || !_everFitted) Fit();
            else RequestRender();
        }

        public void SetView(double yawDeg, double pitchDeg)
        {
            _yaw = yawDeg * Math.PI / 180;
            _pitch = pitchDeg * Math.PI / 180;
            Fit();
        }

        private (Vector3 right, Vector3 up) Basis()
        {
            double cy = Math.Cos(_yaw), sy = Math.Sin(_yaw), cp = Math.Cos(_pitch), sp = Math.Sin(_pitch);
            return (new Vector3(cy, sy, 0), new Vector3(-sy * sp, cy * sp, cp));
        }

        public void Fit()
        {
            _everFitted = _scene.Count > 0 || _everFitted;
            var sc = _scene;
            if (sc.Count == 0) { _center = Point3.Origin; _pan = new Vector(); _scale = 0.05; RequestRender(); return; }
            _center = new Point3((sc.MinX + sc.MaxX) / 2, (sc.MinY + sc.MaxY) / 2, (sc.MinZ + sc.MaxZ) / 2);
            var (r, u) = Basis();
            double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
            void Acc(double[] a)
            {
                for (int i = 0; i + 2 < a.Length; i += 3)
                {
                    double dx = a[i] - _center.X, dy = a[i + 1] - _center.Y, dz = a[i + 2] - _center.Z;
                    double x = dx * r.X + dy * r.Y + dz * r.Z, y = dx * u.X + dy * u.Y + dz * u.Z;
                    if (x < minX) minX = x; if (x > maxX) maxX = x; if (y < minY) minY = y; if (y > maxY) maxY = y;
                }
            }
            foreach (var b in sc.Batches) { Acc(b.Seg); Acc(b.Pts); }
            double w = Math.Max(1, maxX - minX), h = Math.Max(1, maxY - minY);
            double aw = Math.Max(50, Bounds.Width - 40), ah = Math.Max(50, Bounds.Height - 40);
            _scale = Math.Min(aw / w, ah / h);
            if (double.IsInfinity(_scale) || _scale <= 0) _scale = 0.05;
            _pan = new Vector(-(minX + maxX) / 2 * _scale, (minY + maxY) / 2 * _scale);
            RequestRender();
        }

        protected override void OnSizeChanged(SizeChangedEventArgs e)
        {
            base.OnSizeChanged(e);
            if (e.PreviousSize.Width < 60 || e.PreviousSize.Height < 60) Fit(); else RequestRender();
        }

        private void RequestRender()
        {
            if (_rendering) { _dirty = true; return; }
            StartRender();
        }

        private double RenderScaling => TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;

        private void StartRender()
        {
            if (Bounds.Width < 1 || Bounds.Height < 1) { InvalidateVisual(); return; }
            double s = RenderScaling;
            int w = (int)Math.Ceiling(Bounds.Width * s), h = (int)Math.Ceiling(Bounds.Height * s);
            var (r, u) = Basis();
            var cam = new Camera { R = r, U = u, Center = _center, Scale = _scale, PanX = _pan.X, PanY = _pan.Y, W = Bounds.Width, H = Bounds.Height, Sx = s, Sy = s };
            var scene = _scene;
            if (_buffer == null || _buffer.Length != w * h) _buffer = new int[w * h];
            var buf = _buffer;
            _rendering = true;
            _dirty = false;
            Task.Run(() => Raster.Render(scene, cam, w, h, buf)).ContinueWith(t =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    _rendering = false;
                    if (t.Exception == null)
                    {
                        if (_bmp == null || _bw != w || _bh != h)
                        {
                            _bmp?.Dispose();
                            // 96 dpi, so that the bitmap size is in pixels: with 96 * s only a part of the picture was drawn (enlarged) at 150 % or 200 %
                            _bmp = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
                            _bw = w; _bh = h;
                        }
                        using (var fb = _bmp.Lock())
                        {
                            for (int y = 0; y < h; y++)
                            {
                                // buffer is 0x00RRGGBB; Bgra8888 needs alpha 0xFF
                                var row = new int[w];
                                for (int x = 0; x < w; x++) row[x] = buf[y * w + x] | unchecked((int)0xFF000000);
                                System.Runtime.InteropServices.Marshal.Copy(row, 0, fb.Address + y * fb.RowBytes, w);
                            }
                        }
                        Frames++;
                        InvalidateVisual();
                    }
                    if (_dirty) StartRender();
                });
            });
        }

        public override void Render(DrawingContext dc)
        {
            dc.FillRectangle(new SolidColorBrush(BackColor), new Rect(Bounds.Size));
            if (_bmp != null) dc.DrawImage(_bmp, new Rect(0, 0, _bw / RenderScaling, _bh / RenderScaling));
            var (r, u) = Basis();
            var o = new Point(34, Bounds.Height - 34);
            void Axis(Vector3 a, Color col, string label)
            {
                var v = new Vector(a.X * r.X + a.Y * r.Y + a.Z * r.Z, -(a.X * u.X + a.Y * u.Y + a.Z * u.Z)) * 22;
                var br = new SolidColorBrush(col);
                dc.DrawLine(new Pen(br, 2), o, o + v);
                var ft = new FormattedText(label, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, 10, br);
                dc.DrawText(ft, o + v * 1.25 - new Vector(3, 6));
            }
            Axis(Vector3.XAxis, Color.FromRgb(0xE0, 0x50, 0x50), "X");
            Axis(Vector3.YAxis, Color.FromRgb(0x50, 0xC0, 0x60), "Y");
            Axis(Vector3.ZAxis, Color.FromRgb(0x50, 0x90, 0xE0), "Z");
            if (_scene.Count == 0)
                dc.DrawText(new FormattedText("No geometry – points, lines and polylines appear here.", System.Globalization.CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight, Typeface.Default, 11, EditorTheme.TextDim) { MaxTextWidth = Math.Max(50, Bounds.Width - 24) }, new Point(12, 12));
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            Focus();
            var pt = e.GetCurrentPoint(this);
            if (pt.Properties.IsLeftButtonPressed && e.ClickCount == 2) { Fit(); e.Handled = true; return; }
            _mode = pt.Properties.IsLeftButtonPressed ? Mode.Orbit : Mode.Pan;
            _last = pt.Position;
            e.Pointer.Capture(this);
            e.Handled = true;
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            if (_mode == Mode.None) return;
            var p = e.GetPosition(this);
            var d = p - _last;
            _last = p;
            if (_mode == Mode.Orbit)
            {
                _yaw -= d.X * 0.01;
                _pitch = Math.Max(-Math.PI / 2, Math.Min(Math.PI / 2, _pitch + d.Y * 0.01));
            }
            else _pan += d;
            RequestRender();
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            _mode = Mode.None;
            e.Pointer.Capture(null);
            e.Handled = true;
        }

        protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
        {
            base.OnPointerWheelChanged(e);
            var f = e.Delta.Y > 0 ? 1.15 : 1 / 1.15;
            var m = e.GetPosition(this) - new Point(Bounds.Width / 2, Bounds.Height / 2);
            _pan = m - (m - _pan) * f;   // zoom about the cursor
            _scale *= f;
            RequestRender();
            e.Handled = true;
        }

        // ------------------------------------------------------------ scene (immutable, shared with the worker)
        private sealed class Batch
        {
            public int Color;          // 0xRRGGBB
            public double Alpha = 1;
            public bool Thick;
            public double PointSize;   // half size in DIPs
            public double[] Seg = new double[0];   // x0,y0,z0,x1,y1,z1 per segment
            public double[] Pts = new double[0];   // x,y,z per point
        }

        private sealed class Scene
        {
            public static readonly Scene Empty = new Scene { Batches = new Batch[0] };
            public Batch[] Batches;
            public int Count;
            public double MinX, MaxX, MinY, MaxY, MinZ, MaxZ;

            private static long Q(double v) => (long)Math.Round(v * 100);

            /// <summary>Removes duplicates (same geometry from several nodes; a selected copy wins), groups by colour, adds the ground grid.</summary>
            public static Scene Build(List<Item> items)
            {
                var unique = new Dictionary<object, Item>();
                var order = new List<object>();
                foreach (var it in items)
                {
                    if (it.Points == null || it.Points.Length == 0) continue;
                    object key;
                    var p = it.Points;
                    if (it.IsPoint) key = (0, Q(p[0].X), Q(p[0].Y), Q(p[0].Z));
                    else if (p.Length == 2)
                    {
                        var (a, b) = (Q(p[0].X), Q(p[0].Y)).CompareTo((Q(p[1].X), Q(p[1].Y))) <= 0 ? (p[0], p[1]) : (p[1], p[0]);
                        key = (1, Q(a.X), Q(a.Y), Q(a.Z), Q(b.X), Q(b.Y), Q(b.Z));
                    }
                    else key = "P" + string.Join(";", p.Select(q => Q(q.X) + "," + Q(q.Y) + "," + Q(q.Z)));
                    if (unique.TryGetValue(key, out var have))
                    {
                        if (it.Selected && !have.Selected) unique[key] = it;
                        continue;
                    }
                    unique[key] = it;
                    order.Add(key);
                }

                var sc = new Scene { Count = order.Count, MinX = double.MaxValue, MinY = double.MaxValue, MinZ = double.MaxValue, MaxX = double.MinValue, MaxY = double.MinValue, MaxZ = double.MinValue };
                var groups = new Dictionary<(bool, Color), (List<double> seg, List<double> pts)>();
                var batches = new List<Batch>();
                foreach (var k in order)
                {
                    var it = unique[k];
                    var gk = (it.Selected, it.Selected ? PreviewColors.Selection : it.Color);
                    if (!groups.TryGetValue(gk, out var g)) groups[gk] = g = (new List<double>(), new List<double>());
                    foreach (var q in it.Points)
                    {
                        if (q.X < sc.MinX) sc.MinX = q.X; if (q.X > sc.MaxX) sc.MaxX = q.X;
                        if (q.Y < sc.MinY) sc.MinY = q.Y; if (q.Y > sc.MaxY) sc.MaxY = q.Y;
                        if (q.Z < sc.MinZ) sc.MinZ = q.Z; if (q.Z > sc.MaxZ) sc.MaxZ = q.Z;
                    }
                    if (it.IsPoint) { g.pts.Add(it.Points[0].X); g.pts.Add(it.Points[0].Y); g.pts.Add(it.Points[0].Z); continue; }
                    for (int i = 1; i < it.Points.Length; i++)
                    {
                        var a = it.Points[i - 1]; var b = it.Points[i];
                        g.seg.Add(a.X); g.seg.Add(a.Y); g.seg.Add(a.Z); g.seg.Add(b.X); g.seg.Add(b.Y); g.seg.Add(b.Z);
                    }
                }

                // ground grid around the geometry (drawn first)
                if (sc.Count > 0)
                {
                    double step = Math.Pow(10, Math.Floor(Math.Log10(Math.Max(sc.MaxX - sc.MinX, sc.MaxY - sc.MinY) + 1))) / 5;
                    if (step < 100) step = 100;
                    double gx0 = Math.Floor(sc.MinX / step) * step - step, gx1 = Math.Ceiling(sc.MaxX / step) * step + step;
                    double gy0 = Math.Floor(sc.MinY / step) * step - step, gy1 = Math.Ceiling(sc.MaxY / step) * step + step, z0 = sc.MinZ;
                    if ((gx1 - gx0) / step < 200 && (gy1 - gy0) / step < 200)
                    {
                        var grid = new List<double>();
                        for (double x = gx0; x <= gx1 + 1e-6; x += step) grid.AddRange(new[] { x, gy0, z0, x, gy1, z0 });
                        for (double y = gy0; y <= gy1 + 1e-6; y += step) grid.AddRange(new[] { gx0, y, z0, gx1, y, z0 });
                        batches.Add(new Batch { Color = EditorTheme.Light ? 0x000000 : 0xFFFFFF, Alpha = 0x30 / 255.0, Seg = grid.ToArray() });
                    }
                }
                // unselected first, selected on top
                foreach (var kv in groups.OrderBy(g => g.Key.Item1 ? 1 : 0))
                {
                    var c = kv.Key.Item2;
                    batches.Add(new Batch
                    {
                        Color = (c.R << 16) | (c.G << 8) | c.B, Thick = kv.Key.Item1, PointSize = kv.Key.Item1 ? 3 : 2,
                        Seg = kv.Value.seg.ToArray(), Pts = kv.Value.pts.ToArray(),
                    });
                }
                sc.Batches = batches.ToArray();
                return sc;
            }
        }

        private struct Camera
        {
            public Vector3 R, U;
            public Point3 Center;
            public double Scale, PanX, PanY, W, H, Sx, Sy;
        }

        /// <summary>Software rasteriser: anti-aliased lines (Wu) and square points into a Bgr32 buffer.</summary>
        private static class Raster
        {
            public static void Render(Scene sc, Camera c, int w, int h, int[] buf)
            {
                int bg = (BackColor.R << 16) | (BackColor.G << 8) | BackColor.B;
                for (int i = 0; i < buf.Length; i++) buf[i] = bg;
                double cx = c.W / 2 + c.PanX, cy = c.H / 2 + c.PanY;
                foreach (var b in sc.Batches)
                {
                    var s = b.Seg;
                    for (int i = 0; i + 5 < s.Length; i += 6)
                    {
                        Project(s[i], s[i + 1], s[i + 2], ref c, cx, cy, out var x0, out var y0);
                        Project(s[i + 3], s[i + 4], s[i + 5], ref c, cx, cy, out var x1, out var y1);
                        if (!Clip(ref x0, ref y0, ref x1, ref y1, w, h)) continue;
                        Line(buf, w, h, x0, y0, x1, y1, b.Color, b.Alpha);
                        if (b.Thick)
                        {
                            if (Math.Abs(x1 - x0) >= Math.Abs(y1 - y0)) Line(buf, w, h, x0, y0 + 1, x1, y1 + 1, b.Color, b.Alpha);
                            else Line(buf, w, h, x0 + 1, y0, x1 + 1, y1, b.Color, b.Alpha);
                        }
                    }
                    var p = b.Pts;
                    int hs = Math.Max(1, (int)Math.Round(b.PointSize * c.Sx));
                    for (int i = 0; i + 2 < p.Length; i += 3)
                    {
                        Project(p[i], p[i + 1], p[i + 2], ref c, cx, cy, out var x, out var y);
                        int px = (int)Math.Round(x), py = (int)Math.Round(y);
                        if (px < -hs || py < -hs || px >= w + hs || py >= h + hs) continue;
                        for (int yy = Math.Max(0, py - hs); yy < Math.Min(h, py + hs); yy++)
                        for (int xx = Math.Max(0, px - hs); xx < Math.Min(w, px + hs); xx++)
                            buf[yy * w + xx] = b.Color;
                    }
                }
            }

            private static void Project(double X, double Y, double Z, ref Camera c, double cx, double cy, out double x, out double y)
            {
                double dx = X - c.Center.X, dy = Y - c.Center.Y, dz = Z - c.Center.Z;
                x = (cx + (dx * c.R.X + dy * c.R.Y + dz * c.R.Z) * c.Scale) * c.Sx;
                y = (cy - (dx * c.U.X + dy * c.U.Y + dz * c.U.Z) * c.Scale) * c.Sy;
            }

            /// <summary>Liang–Barsky clipping to the bitmap (with a margin of one pixel).</summary>
            private static bool Clip(ref double x0, ref double y0, ref double x1, ref double y1, int w, int h)
            {
                if (double.IsNaN(x0) || double.IsNaN(y0) || double.IsNaN(x1) || double.IsNaN(y1)) return false;
                double t0 = 0, t1 = 1, dx = x1 - x0, dy = y1 - y0;
                bool Edge(double p, double q)
                {
                    if (p == 0) return q >= 0;
                    double r = q / p;
                    if (p < 0) { if (r > t1) return false; if (r > t0) t0 = r; }
                    else { if (r < t0) return false; if (r < t1) t1 = r; }
                    return true;
                }
                if (!Edge(-dx, x0 + 1) || !Edge(dx, w - x0) || !Edge(-dy, y0 + 1) || !Edge(dy, h - y0)) return false;
                double nx0 = x0 + t0 * dx, ny0 = y0 + t0 * dy, nx1 = x0 + t1 * dx, ny1 = y0 + t1 * dy;
                x0 = nx0; y0 = ny0; x1 = nx1; y1 = ny1;
                return true;
            }

            private static void Plot(int[] buf, int w, int h, int x, int y, int color, double a)
            {
                if ((uint)x >= (uint)w || (uint)y >= (uint)h || a <= 0) return;
                int i = y * w + x, d = buf[i];
                int dr = (d >> 16) & 0xFF, dg = (d >> 8) & 0xFF, db = d & 0xFF;
                int sr = (color >> 16) & 0xFF, sg = (color >> 8) & 0xFF, sb = color & 0xFF;
                buf[i] = ((int)(dr + (sr - dr) * a) << 16) | ((int)(dg + (sg - dg) * a) << 8) | (int)(db + (sb - db) * a);
            }

            private static double Frac(double x) => x - Math.Floor(x);

            /// <summary>Xiaolin Wu's anti-aliased line.</summary>
            private static void Line(int[] buf, int w, int h, double x0, double y0, double x1, double y1, int color, double alpha)
            {
                bool steep = Math.Abs(y1 - y0) > Math.Abs(x1 - x0);
                if (steep) { (x0, y0) = (y0, x0); (x1, y1) = (y1, x1); }
                if (x0 > x1) { (x0, x1) = (x1, x0); (y0, y1) = (y1, y0); }
                double dx = x1 - x0, dy = y1 - y0;
                double grad = dx < 1e-9 ? 1 : dy / dx;
                void P(int x, int y, double a)
                {
                    if (steep) Plot(buf, w, h, y, x, color, a * alpha); else Plot(buf, w, h, x, y, color, a * alpha);
                }
                // first end point
                double xend = Math.Round(x0), yend = y0 + grad * (xend - x0), xgap = 1 - Frac(x0 + 0.5);
                int xp1 = (int)xend, yp1 = (int)Math.Floor(yend);
                P(xp1, yp1, (1 - Frac(yend)) * xgap);
                P(xp1, yp1 + 1, Frac(yend) * xgap);
                double inter = yend + grad;
                // second end point
                xend = Math.Round(x1); yend = y1 + grad * (xend - x1); xgap = Frac(x1 + 0.5);
                int xp2 = (int)xend, yp2 = (int)Math.Floor(yend);
                P(xp2, yp2, (1 - Frac(yend)) * xgap);
                P(xp2, yp2 + 1, Frac(yend) * xgap);
                for (int x = xp1 + 1; x < xp2; x++)
                {
                    int iy = (int)Math.Floor(inter);
                    double f = inter - iy;
                    P(x, iy, 1 - f);
                    P(x, iy + 1, f);
                    inter += grad;
                }
            }
        }
    }
}
