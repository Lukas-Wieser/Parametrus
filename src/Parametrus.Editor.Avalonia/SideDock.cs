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
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.VisualTree;
using Avalonia.Media;

namespace Parametrus.Editor.Avalonia
{
    /// <summary>
    /// Main area: canvas plus panes (3D preview, inspector). Every pane is docked on its own: in a column left or right of
    /// the canvas (any order, e.g. far right with another pane next to it, or one pane each side), stacked with another pane
    /// in one column, or floating in its own window (movable, e.g. to a second screen). Columns and rows can be resized.
    /// </summary>
    public sealed class SideDock : Grid
    {
        public sealed class Pane
        {
            public string Title;
            public Control Content;
            internal DockPanel Root;
            internal Window Float;
            internal PaneHeader Header;
            internal double Width = 380, Weight = 1;
            internal int LastColumn = -1;
            internal bool Closed;
            public bool IsOpen => !Closed;
            internal bool LastLeft;
            public bool IsFloating => Float != null;
        }

        private readonly Control _canvas;
        private readonly List<Pane> _panes = new List<Pane>();
        // docked columns in screen order; the first _canvasAt columns are left of the canvas
        private readonly List<List<Pane>> _cols = new List<List<Pane>>();
        private int _canvasAt;
        private readonly List<(ColumnDefinition Def, List<Pane> Col, Grid Box)> _built = new List<(ColumnDefinition, List<Pane>, Grid)>();
        private bool _hidden;
        private bool _closable = true;

        public IReadOnlyList<Pane> Panes => _panes;
        public bool SideVisible => !_hidden && _cols.Count > 0;
        public bool AnyOpen => _panes.Any(p => !p.Closed);
        public event Action LayoutChanged;

        /// <summary>Panes get a close button (set false where no menu can bring them back).</summary>
        public bool Closable { get => _closable; set { _closable = value; foreach (var p in _panes) p.Header.Closable = value; } }

        /// <summary>Hides the pane (also a floating one). Closing the last open pane keeps the layout for later.</summary>
        public void ClosePane(Pane p)
        {
            if (p.Closed) return;
            RememberSizes();
            if (p.IsFloating) { TakeBack(p); } else Remove(p);
            p.Closed = true;
            Relayout();
        }

        /// <summary>Shows a closed pane again at its old place.</summary>
        public void OpenPane(Pane p)
        {
            if (!p.Closed) return;
            p.Closed = false;
            Reinsert(p);
            _hidden = false;
            Relayout();
        }

        public void SetPaneOpen(Pane p, bool open) { if (open) OpenPane(p); else ClosePane(p); }

        public SideDock(Control canvas, string layout, bool defaultLeft, params (string Title, Control Content)[] panes)
        {
            _canvas = canvas;
            foreach (var (title, content) in panes) _panes.Add(MakePane(title, content));
            if (!TryLoad(layout)) DefaultLayout(defaultLeft);
            Relayout(false);
        }

        /// <summary>All panes stacked in one column on the right (or left).</summary>
        private void DefaultLayout(bool left)
        {
            _cols.Clear();
            _cols.Add(_panes.ToList());
            _panes[0].Weight = 3; if (_panes.Count > 1) _panes[1].Weight = 2;
            _canvasAt = left ? 1 : 0;
        }

        public void ResetLayout()
        {
            foreach (var p in _panes.Where(p => p.IsFloating).ToList()) TakeBack(p);
            foreach (var q in _panes) q.Closed = false;
            DefaultLayout(false);
            _hidden = false;
            Relayout();
        }

        private Pane MakePane(string title, Control content)
        {
            var p = new Pane { Title = title, Content = content };
            var bar = new PaneHeader(title);
            bar.MenuRequested += at => DockMenu(p, at);
            bar.FloatRequested += () => { if (p.IsFloating) DockPane(p); else FloatPane(p); };
            bar.CloseRequested += () => ClosePane(p);
            bar.DragRequested += (e, at) => DragFloat(p, e, at);
            bar.UndockRequested += (e, at) =>
            {
                if (p.IsFloating || p.Closed) return;
                double scale = (VisualRoot as Window)?.RenderScaling ?? 1;
                var grab = new PixelPoint((int)(at.X * scale), (int)(at.Y * scale));
                var origin = p.Header.PointToScreen(at);
                FloatPane(p, new PixelPoint(origin.X - grab.X, origin.Y - grab.Y));
                DragFloat(p, e, at);
            };
            bar.RightRequested += () => Move(p, +1);
            bar.LeftRequested += () => Move(p, -1);
            p.Header = bar;
            DockPanel.SetDock(bar, Dock.Top);
            p.Root = new DockPanel { Children = { bar, content } };
            return p;
        }


        // ------------------------------------------------------------------ floating windows

        /// <summary>Content of a floating window: thin border plus invisible grips on the edges (the window has no frame of its own).</summary>
        private static Control FloatFrame(Window w, Control content)
        {
            const double g = 5;
            var grid = new Grid();
            grid.Children.Add(content);
            void Grip(WindowEdge edge, StandardCursorType cursor, HorizontalAlignment ha, VerticalAlignment va, double width, double height)
            {
                var b = new Border { Background = Brushes.Transparent, HorizontalAlignment = ha, VerticalAlignment = va, Cursor = new Cursor(cursor) };
                if (!double.IsNaN(width)) b.Width = width;
                if (!double.IsNaN(height)) b.Height = height;
                b.PointerPressed += (s, e) =>
                {
                    if (!e.GetCurrentPoint(b).Properties.IsLeftButtonPressed) return;
                    w.BeginResizeDrag(edge, e); e.Handled = true;
                };
                grid.Children.Add(b);
            }
            var L = HorizontalAlignment.Left; var R = HorizontalAlignment.Right; var HS = HorizontalAlignment.Stretch;
            var T = VerticalAlignment.Top; var B = VerticalAlignment.Bottom; var VS = VerticalAlignment.Stretch;
            double N = double.NaN;
            Grip(WindowEdge.West, StandardCursorType.SizeWestEast, L, VS, g, N);
            Grip(WindowEdge.East, StandardCursorType.SizeWestEast, R, VS, g, N);
            Grip(WindowEdge.North, StandardCursorType.SizeNorthSouth, HS, T, N, g);
            Grip(WindowEdge.South, StandardCursorType.SizeNorthSouth, HS, B, N, g);
            Grip(WindowEdge.NorthWest, StandardCursorType.TopLeftCorner, L, T, 2 * g, 2 * g);
            Grip(WindowEdge.NorthEast, StandardCursorType.TopRightCorner, R, T, 2 * g, 2 * g);
            Grip(WindowEdge.SouthWest, StandardCursorType.BottomLeftCorner, L, B, 2 * g, 2 * g);
            Grip(WindowEdge.SouthEast, StandardCursorType.BottomRightCorner, R, B, 2 * g, 2 * g);
            return new Border { BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(Color.FromArgb(120, 128, 128, 128)), Child = grid };
        }

        private sealed class DropTarget
        {
            public Rect Hint;
            public Action Apply;
        }

        private Border _hint;

        private struct NativePoint { public int X, Y; }
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint pt);
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);

        /// <summary>Windows: pointer position (screen pixels) and whether the primary button is still held. Elsewhere null.</summary>
        private static (PixelPoint Pos, bool Down)? NativePointer()
        {
            if (!System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows)) return null;
            try
            {
                if (!GetCursorPos(out var pt)) return null;
                int button = GetSystemMetrics(23) != 0 ? 0x02 : 0x01;   // SM_SWAPBUTTON
                return (new PixelPoint(pt.X, pt.Y), (GetAsyncKeyState(button) & 0x8000) != 0);
            }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// Moves the floating window with the pane bar. BeginMoveDrag returns at once (Windows posts the move loop), so the
        /// drag is watched by a timer: near the canvas edge, the outer edge of the dock area or another pane a frame shows
        /// where the pane would dock; releasing the button docks it there. Without a native pointer query (Linux, macOS)
        /// the pane docks when the window rests for a moment over a target.
        /// </summary>
        private void DragFloat(Pane p, PointerPressedEventArgs e, Point headerPos)
        {
            var w = p.Float;
            if (w == null) return;
            var grab = new PixelPoint((int)(headerPos.X * w.RenderScaling), (int)(headerPos.Y * w.RenderScaling));
            DropTarget current = null;
            var idle = System.Diagnostics.Stopwatch.StartNew();
            var timer = new global::Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
            EventHandler<PixelPointEventArgs> moved = null;

            void Finish(bool apply)
            {
                timer.Stop();
                w.PositionChanged -= moved;
                ShowHint(null);
                if (apply && current != null && p.Float == w) current.Apply();
            }
            void Update(PixelPoint cursor)
            {
                current = FindDrop(p, this.PointToClient(cursor));
                ShowHint(current?.Hint);
            }

            moved = (s, a) => { idle.Restart(); if (NativePointer() == null) Update(w.Position + grab); };
            timer.Tick += (s, a) =>
            {
                if (p.Float != w) { Finish(false); return; }
                var native = NativePointer();
                if (native.HasValue)
                {
                    Update(native.Value.Pos);
                    if (!native.Value.Down) Finish(true);
                }
                else if (idle.ElapsedMilliseconds > 400 && current != null) Finish(true);
                else if (idle.ElapsedMilliseconds > 3000) Finish(false);
            };
            w.PositionChanged += moved;
            w.BeginMoveDrag(e);
            timer.Start();
        }

        private void ShowHint(Rect? r)
        {
            if (_hint == null) return;
            _hint.IsVisible = r.HasValue;
            if (!r.HasValue) return;
            _hint.Margin = new Thickness(r.Value.X, r.Value.Y, 0, 0);
            _hint.Width = Math.Max(0, r.Value.Width); _hint.Height = Math.Max(0, r.Value.Height);
        }

        private Rect RectOf(Control c)
        {
            var o = c.TranslatePoint(new Point(0, 0), this);
            return o.HasValue ? new Rect(o.Value, c.Bounds.Size) : default;
        }

        /// <summary>Docking target for a pane dragged to <paramref name="c"/> (in dock coordinates), or null.</summary>
        private DropTarget FindDrop(Pane p, Point c)
        {
            const double edge = 60;
            var dock = new Rect(Bounds.Size);
            if (c.Y < -edge || c.Y > dock.Height + edge || c.X < -edge || c.X > dock.Width + edge) return null;
            if (_hidden) return null;
            foreach (var o in _panes)
            {
                if (o == p || o.IsFloating || o.Closed) continue;
                var r = RectOf(o.Root);
                if (r.Width <= 0 || !r.Contains(c)) continue;
                int ci = ColumnOf(o);
                if (ci < 0) continue;
                bool left = ci < _canvasAt;
                double q = r.Width / 4;
                if (c.X < r.X + q) return new DropTarget { Hint = new Rect(r.X, r.Y, q, r.Height), Apply = () => PlaceColumn(p, ci, left) };
                if (c.X > r.Right - q) return new DropTarget { Hint = new Rect(r.Right - q, r.Y, q, r.Height), Apply = () => PlaceColumn(p, ci + 1, left) };
                return new DropTarget { Hint = r, Apply = () => Stack(p, o) };
            }
            double w = Math.Max(200, Math.Min(p.Width, dock.Width / 2));
            if (c.X < edge) return new DropTarget { Hint = new Rect(0, 0, w, dock.Height), Apply = () => PlaceColumn(p, 0, true) };
            if (c.X > dock.Width - edge) return new DropTarget { Hint = new Rect(dock.Width - w, 0, w, dock.Height), Apply = () => PlaceColumn(p, int.MaxValue, false) };
            var cr = RectOf(_canvas);
            if (cr.Width <= 0) return null;
            if (c.X >= cr.X - 20 && c.X < cr.X + edge)
                return new DropTarget { Hint = new Rect(cr.X, cr.Y, Math.Min(w, cr.Width / 2), cr.Height), Apply = () => PlaceColumn(p, _canvasAt, true) };
            if (c.X <= cr.Right + 20 && c.X > cr.Right - edge)
                return new DropTarget { Hint = new Rect(cr.Right - Math.Min(w, cr.Width / 2), cr.Y, Math.Min(w, cr.Width / 2), cr.Height), Apply = () => PlaceColumn(p, _canvasAt, false) };
            return null;
        }

        private void DockMenu(Pane p, Control at)
        {
            var items = new List<MenuItem>();
            MenuItem I(string text, Action a) { var m = new MenuItem { Header = text }; m.Click += (s, e) => a(); items.Add(m); return m; }
            I("Far left", () => PlaceColumn(p, 0, true));
            I("Left, next to the canvas", () => PlaceColumn(p, _canvasAt, true));
            I("Right, next to the canvas", () => PlaceColumn(p, _canvasAt, false));
            I("Far right", () => PlaceColumn(p, int.MaxValue, false));
            foreach (var o in _panes.Where(o => o != p && !o.IsFloating))
                I("Together with " + o.Title, () => Stack(p, o));
            I(p.IsFloating ? "Dock again" : "Own window", () => { if (p.IsFloating) DockPane(p); else FloatPane(p); });
            var cm = new ContextMenu { ItemsSource = items };
            cm.Open(at);
        }

        private int ColumnOf(Pane p) => _cols.FindIndex(c => c.Contains(p));

        /// <summary>Takes the pane out of its column (and drops the column when it gets empty).</summary>
        private void Remove(Pane p)
        {
            int ci = ColumnOf(p);
            if (ci < 0) return;
            p.LastColumn = ci; p.LastLeft = ci < _canvasAt;
            _cols[ci].Remove(p);
            if (_cols[ci].Count == 0)
            {
                _cols.RemoveAt(ci);
                if (ci < _canvasAt) _canvasAt--;
            }
        }

        /// <summary>Puts the pane in a column of its own at <paramref name="index"/> (screen order, clamped to the side).</summary>
        private void PlaceColumn(Pane p, int index, bool left)
        {
            p.Closed = false;
            if (p.IsFloating) TakeBack(p); else { RememberSizes(); Remove(p); }
            index = left ? Math.Max(0, Math.Min(index, _canvasAt)) : Math.Max(_canvasAt, Math.Min(index, _cols.Count));
            _cols.Insert(index, new List<Pane> { p });
            if (left) _canvasAt++;
            _hidden = false;
            Relayout();
        }

        private void Stack(Pane p, Pane with)
        {
            p.Closed = false;
            if (p.IsFloating) TakeBack(p); else { RememberSizes(); Remove(p); }
            int ci = ColumnOf(with);
            if (ci < 0) { _cols.Add(new List<Pane> { p }); }
            else _cols[ci].Add(p);
            _hidden = false;
            Relayout();
        }

        /// <summary>One step left (-1) or right (+1): out of a shared column, past the neighbour column or across the canvas.</summary>
        public void Move(Pane p, int dir)
        {
            if (p.IsFloating) { DockPane(p); return; }
            RememberSizes();
            int ci = ColumnOf(p);
            bool left = ci < _canvasAt;
            if (_cols[ci].Count > 1)
            {
                _cols[ci].Remove(p);
                int at = dir < 0 ? ci : ci + 1;
                _cols.Insert(at, new List<Pane> { p });
                if (left) _canvasAt++;
            }
            else if (dir < 0 && ci == _canvasAt) _canvasAt++;               // first right column jumps over the canvas
            else if (dir > 0 && ci == _canvasAt - 1) _canvasAt--;           // last left column jumps over the canvas
            else
            {
                int j = ci + dir;
                if (j < 0 || j >= _cols.Count) return;
                (_cols[ci], _cols[j]) = (_cols[j], _cols[ci]);
            }
            _hidden = false;
            Relayout();
        }

        public void ToggleSide()
        {
            if (_cols.Count == 0 && _panes.All(p => !p.IsFloating)) { foreach (var p in _panes.ToList()) OpenPane(p); _hidden = false; return; }
            if (_cols.Count == 0) return;
            RememberSizes();
            _hidden = !_hidden;
            Relayout();
        }

        public void FloatPane(Pane p, PixelPoint? at = null)
        {
            p.Closed = false;
            if (p.IsFloating) { p.Float.Activate(); return; }
            RememberSizes();
            var size = p.Root.Bounds.Size;
            Remove(p);
            Detach(p.Root);
            var w = new Window
            {
                [!Window.BackgroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Parametrus.Panel"),
                Title = "Parametrus – " + p.Title, Icon = AvaloniaEditor.Icon(),
                SystemDecorations = SystemDecorations.None,   // no Windows frame at all: the pane bar moves the window, the edge grips resize it
                Width = Math.Max(320, size.Width), Height = Math.Max(240, size.Height),
            };
            w.Content = FloatFrame(w, p.Root);
            if (at.HasValue) { w.WindowStartupLocation = WindowStartupLocation.Manual; w.Position = at.Value; }
            p.Float = w;
            p.Header.Floating = true;
            w.Closing += (s, e) =>
            {
                if (p.Float != w) return;      // DockPane already took the content back
                p.Float = null;
                w.Content = null;
                p.Header.Floating = false;
                Reinsert(p);
                Relayout();
            };
            if (VisualRoot is Window owner) w.Show(owner); else w.Show();
            Relayout();
        }

        public void DockPane(Pane p)
        {
            if (!p.IsFloating) return;
            TakeBack(p);
            Reinsert(p);
            _hidden = false;
            Relayout();
        }

        /// <summary>Closes the floating window of the pane (the pane is then in no column).</summary>
        private void TakeBack(Pane p)
        {
            if (!p.IsFloating) return;
            var w = p.Float;
            p.Float = null;
            w.Content = null;
            w.Close();
            p.Header.Floating = false;
        }

        /// <summary>Back to the place the pane had before it floated.</summary>
        private void Reinsert(Pane p)
        {
            bool left = p.LastColumn >= 0 && p.LastLeft;
            int at = p.LastColumn < 0 ? _cols.Count : p.LastColumn;
            at = left ? Math.Min(at, _canvasAt) : Math.Max(_canvasAt, Math.Min(at, _cols.Count));
            _cols.Insert(at, new List<Pane> { p });
            if (left) _canvasAt++;
        }

        private static void Detach(Control c)
        {
            switch (c.Parent)
            {
                case Panel panel: panel.Children.Remove(c); break;
                case ContentControl cc: cc.Content = null; break;
                case Decorator d: d.Child = null; break;
            }
        }

        /// <summary>Takes the current column widths and row heights over into the panes.</summary>
        private void RememberSizes()
        {
            if (_hidden) return;
            foreach (var (def, col, box) in _built)
            {
                if (def.ActualWidth > 0) foreach (var p in col) p.Width = def.ActualWidth;
                if (col.Count > 1 && col.All(p => p.Root.Bounds.Height > 0))
                    foreach (var p in col) p.Weight = Math.Max(0.1, p.Root.Bounds.Height);
            }
        }

        private GridSplitter Splitter(bool rows)
        {
            var s = rows
                ? new GridSplitter { Height = 5, Classes = { "pane" }, ResizeDirection = GridResizeDirection.Rows }
                : new GridSplitter { Width = 5, Classes = { "pane" }, ResizeDirection = GridResizeDirection.Columns };
            s.DragCompleted += (o, e) => { RememberSizes(); LayoutChanged?.Invoke(); };
            return s;
        }

        /// <summary>
        /// Splitter between two columns (GridSplitter resized the wrong columns when two panes sit side by side). Next to the
        /// canvas only the pane column changes (the canvas takes the rest); between two pane columns their sum stays the same.
        /// </summary>
        private Control ColumnSplitter(int index)
        {
            var s = new Border { Width = 5, Classes = { "columnSplitter" }, Cursor = new global::Avalonia.Input.Cursor(global::Avalonia.Input.StandardCursorType.SizeWestEast) };
            double startX = 0, wl = 0, wr = 0;
            bool drag = false;
            ColumnDefinition L() => ColumnDefinitions[index - 1];
            ColumnDefinition R() => ColumnDefinitions[index + 1];
            s.PointerPressed += (o, e) =>
            {
                if (!e.GetCurrentPoint(s).Properties.IsLeftButtonPressed) return;
                drag = true; startX = e.GetPosition(this).X;
                wl = L().ActualWidth; wr = R().ActualWidth;
                e.Pointer.Capture(s); e.Handled = true;
            };
            s.PointerMoved += (o, e) =>
            {
                if (!drag) return;
                double dx = e.GetPosition(this).X - startX;
                var l = L(); var r = R();
                if (l.Width.IsStar)
                    r.Width = new GridLength(Math.Max(r.MinWidth, Math.Min(wr - dx, wr + wl - l.MinWidth)));
                else if (r.Width.IsStar)
                    l.Width = new GridLength(Math.Max(l.MinWidth, Math.Min(wl + dx, wl + wr - r.MinWidth)));
                else
                {
                    dx = Math.Max(l.MinWidth - wl, Math.Min(dx, wr - r.MinWidth));
                    l.Width = new GridLength(wl + dx); r.Width = new GridLength(wr - dx);
                }
                e.Handled = true;
            };
            void End(object o, global::Avalonia.Input.PointerEventArgs e)
            {
                if (!drag) return;
                drag = false; e.Pointer.Capture(null);
                RememberSizes(); LayoutChanged?.Invoke();
            }
            s.PointerReleased += End;
            s.PointerCaptureLost += (o, e) => { if (drag) { drag = false; RememberSizes(); LayoutChanged?.Invoke(); } };
            return s;
        }

        private void Relayout(bool notify = true)
        {
            foreach (var p in _panes.Where(p => !p.IsFloating)) Detach(p.Root);
            foreach (var p in _panes) p.Header.Closable = _closable;
            Children.Clear();
            ColumnDefinitions.Clear();
            _built.Clear();

            void AddColumn(List<Pane> col)
            {
                var box = new Grid();
                for (int i = 0; i < col.Count; i++)
                {
                    if (i > 0)
                    {
                        box.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                        var hs = Splitter(true);
                        SetRow(hs, box.RowDefinitions.Count - 1);
                        box.Children.Add(hs);
                    }
                    box.RowDefinitions.Add(new RowDefinition(new GridLength(col[i].Weight, GridUnitType.Star)) { MinHeight = 60 });
                    SetRow(col[i].Root, box.RowDefinitions.Count - 1);
                    box.Children.Add(col[i].Root);
                }
                var def = new ColumnDefinition(new GridLength(col[0].Width)) { MinWidth = 160 };
                ColumnDefinitions.Add(def);
                SetColumn(box, ColumnDefinitions.Count - 1);
                Children.Add(box);
                _built.Add((def, col, box));
            }
            void AddSplitter()
            {
                ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
                var s = ColumnSplitter(ColumnDefinitions.Count - 1);
                SetColumn(s, ColumnDefinitions.Count - 1);
                Children.Add(s);
            }

            bool show = !_hidden;
            for (int i = 0; show && i < _canvasAt; i++) { AddColumn(_cols[i]); AddSplitter(); }
            ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star) { MinWidth = 200 });
            SetColumn(_canvas, ColumnDefinitions.Count - 1);
            Children.Add(_canvas);
            for (int i = _canvasAt; show && i < _cols.Count; i++) { AddSplitter(); AddColumn(_cols[i]); }
            _hint ??= new Border
            {
                IsHitTestVisible = false, IsVisible = false, ZIndex = 100,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                Background = new SolidColorBrush(Color.FromArgb(60, 0x3D, 0x9B, 0xFF)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x3D, 0x9B, 0xFF)), BorderThickness = new Thickness(2),
            };
            SetColumnSpan(_hint, Math.Max(1, ColumnDefinitions.Count));
            Children.Add(_hint);
            if (notify) LayoutChanged?.Invoke();
        }

        // ------------------------------------------------------------------ saving

        /// <summary>Layout as text: "canvasIndex;col;col;…", col = "width:title*weight/title*weight"; hidden panes start with "!".</summary>
        public string Serialize()
        {
            RememberSizes();
            var ci = CultureInfo.InvariantCulture;
            var parts = new List<string> { (_hidden ? "!" : "") + _canvasAt.ToString(ci) };
            foreach (var col in _cols)
                parts.Add(Math.Round(col[0].Width).ToString(ci) + ":" + string.Join("/", col.Select(p => p.Title + "*" + Math.Round(p.Weight, 2).ToString(ci))));
            var closed = _panes.Where(p => p.Closed).Select(p => p.Title).ToList();
            if (closed.Count > 0) parts.Add("~" + string.Join("/", closed));
            return string.Join(";", parts);
        }

        private bool TryLoad(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            try
            {
                var ci = CultureInfo.InvariantCulture;
                var parts = s.Split(';');
                bool hidden = parts[0].StartsWith("!");
                int canvasAt = int.Parse(parts[0].TrimStart('!'), ci);
                var cols = new List<List<Pane>>();
                var seen = new HashSet<Pane>();
                var closedTitles = new HashSet<string>();
                foreach (var part in parts.Skip(1))
                {
                    if (part.StartsWith("~")) { foreach (var t in part.Substring(1).Split('/')) closedTitles.Add(t); continue; }
                    int c = part.IndexOf(':');
                    double w = double.Parse(part.Substring(0, c), ci);
                    var col = new List<Pane>();
                    foreach (var item in part.Substring(c + 1).Split('/'))
                    {
                        int k = item.LastIndexOf('*');
                        var p = _panes.FirstOrDefault(x => x.Title == item.Substring(0, k));
                        if (p == null || !seen.Add(p)) continue;
                        p.Width = Math.Max(160, w);
                        p.Weight = Math.Max(0.1, double.Parse(item.Substring(k + 1), ci));
                        col.Add(p);
                    }
                    if (col.Count > 0) cols.Add(col);
                    else if (cols.Count < canvasAt) canvasAt--;
                }
                foreach (var p in _panes) p.Closed = !seen.Contains(p) && closedTitles.Contains(p.Title);
                foreach (var p in _panes.Where(p => !seen.Contains(p) && !p.Closed)) cols.Add(new List<Pane> { p });   // new pane: right
                _cols.Clear();
                _cols.AddRange(cols);
                _canvasAt = Math.Max(0, Math.Min(canvasAt, _cols.Count));
                _hidden = hidden;
                return true;
            }
            catch (Exception) { _cols.Clear(); return false; }
        }
    }
}
