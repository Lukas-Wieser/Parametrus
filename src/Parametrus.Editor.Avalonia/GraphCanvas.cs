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
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Parametrus.Core.Data;
using Parametrus.Core.Graph;
using Parametrus.Core.Hosting;
using Parametrus.Core.Nodes;
using Parametrus.Core.Serialization;
using Parametrus.Scripting;

namespace Parametrus.Editor.Avalonia
{
    /// <summary>
    /// Node graph canvas, drawn in one pass (no control per node): pan (middle/right drag), zoom (wheel), select (click,
    /// rubber band), move, connect (drag from port to port), widgets of input nodes (slider, toggle, button, text box, picker).
    /// </summary>
    public sealed partial class GraphCanvas : Control
    {
        private const double RowH = 18, PortR = 4.5, MinW = 130, WidgetH = 22, PanelMinH = 28;

        public NodeGraph Graph { get; private set; } = new NodeGraph();
        public HashSet<Node> Selection { get; } = new HashSet<Node>();
        private bool _autoSolve = true;
        /// <summary>Solve after every change. Off: a lock badge at the top left of the canvas shows it (click it to switch back on).</summary>
        public bool AutoSolve
        {
            get => _autoSolve;
            set
            {
                if (_autoSolve == value) return;
                _autoSolve = value;
                InvalidateVisual();
                AutoSolveChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        /// <summary>Switches automatic solving on or off; switching on solves what changed meanwhile.</summary>
        public void SetAutoSolve(bool on)
        {
            AutoSolve = on;
            if (on) RequestSolve();
        }
        public event EventHandler AutoSolveChanged;
        /// <summary>When true nothing is solved (component editor without live preview).</summary>
        public bool SolveDisabled { get; set; }
        public SolveReport LastReport { get; private set; }

        public event EventHandler SelectionChanged;
        public event EventHandler Solved;
        public event EventHandler DirtyChanged;
        /// <summary>Request to show the add-node search at a world position.</summary>
        public event Action<Point> AddNodeRequested;
        /// <summary>Request to edit something with a text dialog: (title, current text, apply).</summary>
        public event Action<string, string, Action<string>> EditTextRequested;
        /// <summary>Preview visibility of nodes changed (no solve needed).</summary>
        public event EventHandler PreviewChanged;
        /// <summary>Short message for the status bar.</summary>
        public event Action<string> StatusMessage;

        private Matrix _view = Matrix.Identity;
        private readonly DispatcherTimer _solveTimer;
        /// <summary>Steps the loading watermark while a solution runs (only ticks while the UI thread waits for the host).</summary>
        private readonly DispatcherTimer _spinTimer;
        private int _spinStep;
        private bool _dirty;

        // interaction
        private enum Drag { None, Pan, Move, Wire, Box, Slider, Resize }
        private Drag _drag;
        private Point _dragStartScreen, _lastScreen, _boxStart;
        private Port _wireFrom;
        private List<Port> _wireFromAll = new List<Port>();
        private PanelNode _resizeNode;
        private Point _wireEnd;
        private SliderNode _sliderNode;
        /// <summary>Value under the mouse while a slider with "apply on release" is dragged.</summary>
        private double _sliderPending;
        /// <summary>Pressed on the number: nothing changes until the mouse moves (a double click edits the number).</summary>
        private bool _sliderArmed;
        private bool _sliderSnapshot;
        private SliderNode _hoverSliderButton;
        private Dictionary<Node, Point> _moveStart;
        private Node _movePrimary;
        /// <summary>Node under the mouse (subtle highlight; ports keep their own highlight).</summary>
        private Node _hoverNode;
        private Node _hoverHostNode;
        private string _hoverHostPrefix;
        /// <summary>Wire dropped on empty canvas while the node suggestions are open: drawn to the drop point.</summary>
        private Port _pendingFrom;
        private Point _pendingEnd;
        private Flyout _suggestFlyout;
        /// <summary>Value Picker dropdown: opened on release (not while the pointer is captured), closed on zoom/pan.</summary>
        private ContextMenu _pickerMenu;
        private ValuePickerNode _pickerPending, _pickerClosedNode;
        private DateTime _pickerClosedAt;
        private static readonly IBrush SnapGuide = new SolidColorBrush(Color.FromArgb(0xC0, 0x4F, 0xC3, 0xF7));
        // snap guides (world): vertical line at X from Y0 to Y1, horizontal line at Y from X0 to X1
        private (double At, double From, double To)? _guideV, _guideH;

        /// <summary>
        /// Offset of the moved nodes after snapping the grabbed node to edges and centres of the other nodes (Alt = off).
        /// Shows dashed guide lines while snapped.
        /// </summary>
        private Vector Snap(Vector d, bool off)
        {
            _guideV = _guideH = null;
            if (off || _movePrimary == null || !_moveStart.TryGetValue(_movePrimary, out var o)) return d;
            var pb = LayoutOf(_movePrimary).Bounds;
            double w = pb.Width, h = pb.Height, ox = pb.X - _movePrimary.X, oy = pb.Y - _movePrimary.Y;
            double px = o.X + ox + d.X, py = o.Y + oy + d.Y;
            double tol = 8 / Math.Max(0.15, Zoom);
            double bestX = tol, bestY = tol, sx = 0, sy = 0;
            Rect? hx = null, hy = null; double lx = 0, ly = 0;
            var view = new Rect(ToWorld(new Point(0, 0)), ToWorld(new Point(Bounds.Width, Bounds.Height)));
            foreach (var n in Graph.Nodes)
            {
                if (_moveStart.ContainsKey(n)) continue;
                var b = LayoutOf(n).Bounds;
                if (!b.Intersects(view)) continue;      // only what can be seen
                foreach (var (mine, other) in new[] { (px, b.X), (px + w, b.Right), (px, b.Right), (px + w, b.X), (px + w / 2, b.Center.X) })
                    if (Math.Abs(mine - other) < bestX) { bestX = Math.Abs(mine - other); sx = other - mine; hx = b; lx = other; }
                foreach (var (mine, other) in new[] { (py, b.Y), (py + h, b.Bottom), (py, b.Bottom), (py + h, b.Y), (py + h / 2, b.Center.Y) })
                    if (Math.Abs(mine - other) < bestY) { bestY = Math.Abs(mine - other); sy = other - mine; hy = b; ly = other; }
            }
            if (hx is Rect rx) { d = new Vector(d.X + sx, d.Y); _guideV = (lx, Math.Min(py, rx.Y) - 20, Math.Max(py + h, rx.Bottom) + 20); }
            if (hy is Rect ry) { d = new Vector(d.X, d.Y + sy); _guideH = (ly, Math.Min(px + sx, ry.X) - 20, Math.Max(px + sx + w, ry.Right) + 20); }
            return d;
        }

        public GraphCanvas()
        {
            Focusable = true;
            ClipToBounds = true;
            _solveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
            _solveTimer.Tick += (s, e) => { _solveTimer.Stop(); SolveNow(); };
            _spinTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(SpinStepMs) };
            _spinTimer.Tick += (s, e) =>
            {
                if (!IsSolving) { _spinTimer.Stop(); InvalidateVisual(); return; }
                _spinStep = (_spinStep + 1) % SpinSpokes;
                if (ShowsSolving) InvalidateVisual();
            };
            Attach(Graph);
            // nodes dragged from the ribbon
            DragDrop.SetAllowDrop(this, true);
            AddHandler(DragDrop.DragOverEvent, (s, e) =>
            {
                e.DragEffects = e.DataTransfer.Contains(NodeRibbon.DragFormat) ? DragDropEffects.Copy : DragDropEffects.None;
                e.Handled = true;
            });
            AddHandler(DragDrop.DropEvent, (s, e) =>
            {
                if (!(e.DataTransfer.TryGetValue(NodeRibbon.DragFormat) is string id)) return;
                var info = NodeRegistry.All.FirstOrDefault(i => i.Id == id);
                if (info == null) return;
                AddNode(info, ToWorld(e.GetPosition(this)));
                Focus();
                e.Handled = true;
            });
        }

        public bool IsDirty
        {
            get => _dirty;
            set { if (_dirty != value) { _dirty = value; DirtyChanged?.Invoke(this, EventArgs.Empty); } }
        }

        private void Attach(NodeGraph g)
        {
            g.SolveRequested += (s, e) => RequestSolve();
        }

        public void LoadGraph(NodeGraph g) => LoadGraph(g, true);

        private void LoadGraph(NodeGraph g, bool resetView)
        {
            var selected = new HashSet<Guid>(Selection.Select(n => n.Id));
            ClosePickerMenu();
            _pickerPending = null;
            Graph = g ?? new NodeGraph();
            Attach(Graph);
            Selection.Clear();
            if (resetView)
            {
                _undo.Clear(); _redo.Clear();
                IsDirty = false;
                if (Bounds.Width > 0) ZoomToFit(); else LayoutUpdated += FitOnce;
            }
            else foreach (var n in Graph.Nodes.Where(n => selected.Contains(n.Id))) Selection.Add(n);
            SelectionChanged?.Invoke(this, EventArgs.Empty);
            UndoChanged?.Invoke(this, EventArgs.Empty);
            RequestSolve();
            InvalidateVisual();
        }

        // ------------------------------------------------------------------ undo (snapshots of the serialized graph)

        private readonly Stack<string> _undo = new Stack<string>();
        private readonly Stack<string> _redo = new Stack<string>();
        private bool _movedSinceSnapshot;
        public event EventHandler UndoChanged;
        public bool CanUndo => _undo.Count > 0;
        public bool CanRedo => _redo.Count > 0;

        /// <summary>Remembers the current graph; call before every change.</summary>
        public void Snapshot()
        {
            _undo.Push(GraphSerializer.Serialize(Graph));
            if (_undo.Count > 100)
            {
                var keep = _undo.Take(100).Reverse().ToList();
                _undo.Clear();
                foreach (var k in keep) _undo.Push(k);
            }
            _redo.Clear();
            UndoChanged?.Invoke(this, EventArgs.Empty);
        }

        public void Undo() => Restore(_undo, _redo);
        public void Redo() => Restore(_redo, _undo);

        private void Restore(Stack<string> from, Stack<string> to)
        {
            if (from.Count == 0) return;
            to.Push(GraphSerializer.Serialize(Graph));
            var before = new HashSet<Guid>(Graph.Nodes.Select(n => n.Id));
            var res = GraphSerializer.Deserialize(from.Pop());
            LoadGraph(res.Graph, false);
            if (Selection.Count == 0)   // e.g. undo of a delete: select what came back
                SetSelection(Graph.Nodes.Where(n => !before.Contains(n.Id)).ToArray());
            IsDirty = true;
        }

        private void FitOnce(object s, EventArgs e)
        {
            if (Bounds.Width <= 0) return;
            LayoutUpdated -= FitOnce;
            ZoomToFit();
        }

        public void NewGraph() => LoadGraph(new NodeGraph());

        private bool _suppressSolve, _skipResolveOnce;

        /// <summary>
        /// A change from outside (an AI agent): the graph is replaced, undoable like a user edit, view and selection stay.
        /// <paramref name="solve"/> false: nothing is solved now (e.g. the graph writes to a host program); F5 solves.
        /// </summary>
        public void ApplyExternal(NodeGraph g, bool solve)
        {
            Snapshot();
            if (!solve)
            {
                _solveTimer.Stop();
                if (IsSolving) { _skipResolveOnce = true; CancelSolve(); }
            }
            _suppressSolve = !solve;
            try { LoadGraph(g, false); }
            finally { _suppressSolve = false; }
            IsDirty = true;
        }

        public void RequestSolve()
        {
            if (!AutoSolve || _suppressSolve) { InvalidateVisual(); return; }
            if (IsSolving)
            {
                // a change while the solution waits for the host: stop it at the next command, then solve again
                _solveAgain = true;
                SolveControl.CancelRequested = true;
                return;
            }
            // slow graphs (host commands): wait for the end of a slider drag or typing instead of solving every step
            _solveTimer.Interval = TimeSpan.FromMilliseconds(LastReport != null && LastReport.Duration.TotalMilliseconds > 300 ? 300 : 30);
            _solveTimer.Stop();
            _solveTimer.Start();
        }

        /// <summary>A solution is running (the window stays usable while it waits for the host program).</summary>
        public bool IsSolving { get; private set; }
        public DateTime SolveStarted { get; private set; }
        /// <summary>The last solution was stopped before all nodes were solved.</summary>
        public bool LastSolveCancelled { get; private set; }
        private bool _solveAgain;

        /// <summary>Stops the running solution after the current host command; the nodes not reached stay unsolved.</summary>
        public void CancelSolve()
        {
            if (!IsSolving) return;
            _solveAgain = false;
            SolveControl.CancelRequested = true;
        }

        public SolveReport SolveNow()
        {
            if (SolveDisabled) { InvalidateVisual(); return LastReport; }
            if (IsSolving) { _solveAgain = true; SolveControl.CancelRequested = true; return LastReport; }
            IsSolving = true;
            SolveStarted = DateTime.UtcNow;
            LastSolveCancelled = false;
            _solveAgain = false;
            _spinStep = 0;
            _spinTimer.Start();
            var graph = Graph;
            try { LastReport = graph.Solve(); }
            catch (SolveCancelledException) { LastSolveCancelled = true; }
            catch (Exception ex) { LastReport = null; Console.Error.WriteLine("Solve failed: " + ex); }
            finally { IsSolving = false; _spinTimer.Stop(); }
            InvalidateVisual();
            Solved?.Invoke(this, EventArgs.Empty);
            if ((_solveAgain || graph != Graph) && !_skipResolveOnce) { _solveAgain = false; _solveTimer.Stop(); _solveTimer.Start(); }
            _skipResolveOnce = false;
            return LastReport;
        }

        static GraphCanvas()
        {
            SolveControl.Wait = WaitResponsive;
        }

        /// <summary>
        /// Runs slow work (a host command) on a worker thread; meanwhile the UI thread keeps handling input and drawing,
        /// so the user can pan, edit or cancel. Changes made meanwhile cancel the solution (see <see cref="RequestSolve"/>).
        /// </summary>
        private static object WaitResponsive(Func<object> work)
        {
            if (!Dispatcher.UIThread.CheckAccess()) return work();
            var task = System.Threading.Tasks.Task.Run(work);
            if (!((IAsyncResult)task).AsyncWaitHandle.WaitOne(40))
            {
                var frame = new DispatcherFrame();
                task.ContinueWith(_ => Dispatcher.UIThread.Post(() => frame.Continue = false, DispatcherPriority.Send));
                Dispatcher.UIThread.PushFrame(frame);
            }
            return task.GetAwaiter().GetResult();
        }

        public SolveReport Recompute()
        {
            Graph.ExpireAll();
            return SolveNow();
        }

        /// <summary>Marks the graph as changed (dirty, solve, redraw). Call <see cref="Snapshot"/> before the change.</summary>
        public void MarkChanged(bool solve = true) => Changed(solve);

        private void Changed(bool solve = true)
        {
            IsDirty = true;
            if (solve) RequestSolve();
            InvalidateVisual();
        }

        // ------------------------------------------------------------------ coordinates

        private double Zoom => _view.M11;
        private Point ToWorld(Point screen) => _view.Invert().Transform(screen);
        private Point ToScreen(Point world) => _view.Transform(world);

        public Point ScreenCenterWorld => ToWorld(new Point(Bounds.Width / 2, Bounds.Height / 2));

        public void ZoomToFit()
        {
            if (Graph.Nodes.Count == 0 || Bounds.Width <= 0) { _view = Matrix.CreateTranslation(40, 40); InvalidateVisual(); return; }
            var r = Graph.Nodes.Select(LayoutOf).Select(l => l.Bounds).Aggregate((a, b) => a.Union(b)).Inflate(40);
            var z = Math.Max(0.02, Math.Min(1.5, Math.Min(Bounds.Width / r.Width, Bounds.Height / r.Height)));
            _view = Matrix.CreateTranslation(-r.X, -r.Y) * Matrix.CreateScale(z, z) *
                    Matrix.CreateTranslation((Bounds.Width - r.Width * z) / 2, (Bounds.Height - r.Height * z) / 2);
            InvalidateVisual();
        }

        // ------------------------------------------------------------------ layout

        private sealed class NodeLayout
        {
            public Node Node;
            /// <summary>0 full, 1 compact (icon and name), 2 icon only; collapsed nodes have one merged dot per side.</summary>
            public int Level;
            public Rect Bounds, Header, Widget, MoreRow;
            public int MoreCount; public bool MoreOpen;
            /// <summary>Host buttons at the bottom of a multi-host node (Tekla / FreeCAD / Blender).</summary>
            public readonly List<(string Prefix, string Name, MultiHostNode.ToggleState State, Rect R)> HostBtns = new List<(string, string, MultiHostNode.ToggleState, Rect)>();
            public readonly List<(InputPort Port, Point Pos)> Ins = new List<(InputPort, Point)>();
            public readonly List<(OutputPort Port, Point Pos)> Outs = new List<(OutputPort, Point)>();
            /// <summary>Unscaled layout (drawn under a scale transform about the node origin); this layout is the scaled one.</summary>
            public NodeLayout Local;
        }

        /// <summary>Size of the node UI (1 = 100 %), from View > Appearance > UI sizes; node positions are not scaled.</summary>
        public static double NodeScale => UiSettings.NodeScale;

        private static Rect ScaleRect(Rect r, Point o, double k) => new Rect(o.X + (r.X - o.X) * k, o.Y + (r.Y - o.Y) * k, r.Width * k, r.Height * k);
        private static Point ScalePt(Point p, Point o, double k) => new Point(o.X + (p.X - o.X) * k, o.Y + (p.Y - o.Y) * k);

        private NodeLayout LayoutOf(Node n)
        {
            var l = LocalLayoutOf(n);
            var k = NodeScale;
            var o = new Point(n.X, n.Y);
            var g = new NodeLayout { Node = n, Level = l.Level, Local = l,
                Bounds = ScaleRect(l.Bounds, o, k), Header = ScaleRect(l.Header, o, k), Widget = l.Widget == default ? default : ScaleRect(l.Widget, o, k) };
            foreach (var i in l.Ins) g.Ins.Add((i.Port, ScalePt(i.Pos, o, k)));
            g.MoreCount = l.MoreCount; g.MoreOpen = l.MoreOpen; if (l.MoreCount > 0) g.MoreRow = ScaleRect(l.MoreRow, o, k);
            foreach (var x in l.Outs) g.Outs.Add((x.Port, ScalePt(x.Pos, o, k)));
            foreach (var b in l.HostBtns) g.HostBtns.Add((b.Prefix, b.Name, b.State, ScaleRect(b.R, o, k)));
            return g;
        }

        private static readonly Typeface Face = new Typeface("Inter");
        private readonly Dictionary<(string, double, IBrush, FontWeight), FormattedText> _textCache = new Dictionary<(string, double, IBrush, FontWeight), FormattedText>();

        /// <summary>Text layout, cached per canvas (FormattedText is not shared between windows): building FormattedText for every label in every frame made dragging stutter on big graphs.</summary>
        private FormattedText Txt(string s, double size, IBrush b, FontWeight w = FontWeight.Normal)
        {
            var key = (s ?? "", size, b, w);
            if (_textCache.TryGetValue(key, out var t)) return t;
            if (_textCache.Count > 20000) _textCache.Clear();
            t = new FormattedText(key.Item1, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(Face.FontFamily, FontStyle.Normal, w), size, b);
            _textCache[key] = t;
            return t;
        }

        /// <summary>Header icon and title size (View > Appearance > UI sizes), in node units before NodeScale.</summary>
        private static double IconW => UiSettings.HeaderIconSize;
        private static double HeaderFont => UiSettings.HeaderFontSize;
        /// <summary>Header icon of a (scaled) layout, in world coordinates.</summary>
        private static Rect IconRect(NodeLayout l)
        {
            double k = NodeScale;
            return new Rect(l.Header.X + (l.Level == 2 ? 7 : 5) * k, l.Header.Y + (HeaderH - IconW) / 2 * k, IconW * k, IconW * k);
        }

        private const double HostBarH = 24, HostGap = 4;
        private static double HeaderH => Math.Ceiling(Math.Max(22, Math.Max(IconW, HeaderFont * 1.35) + 6));
        /// <summary>Room for the "preview off" mark at the right end of the header.</summary>
        private static double MarkW(Node n) => n.Preview ? 0 : 14;

        private double WidgetHeight(Node n)
        {
            switch (n)
            {
                case SliderNode _: case ToggleNode _: case ButtonNode _: case ValuePickerNode _: case BooleanParamNode _: return WidgetH + 4;
                case PanelNode p: return Math.Max(PanelMinH, p.BoxHeight);
                case ParamNode pn when !(pn is DataParamNode):
                {
                    var lines = Math.Max(1, Math.Min(8, ParamText(pn).Split('\n').Length));
                    return lines * 14 + 10;
                }
            }
            return 0;
        }

        private readonly Dictionary<(string, double, double, IBrush), FormattedText> _boxCache = new Dictionary<(string, double, double, IBrush), FormattedText>();

        /// <summary>Wrapped text of a text box / param box, cached (long panel texts were laid out in every frame).</summary>
        private FormattedText BoxText(string text, double w, double h, IBrush b)
        {
            var key = (text, Math.Round(w), Math.Round(h), b);
            if (_boxCache.TryGetValue(key, out var t)) return t;
            if (_boxCache.Count > 2000) _boxCache.Clear();
            t = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Face, 11, b) { MaxTextWidth = Math.Max(1, key.Item2), MaxTextHeight = Math.Max(1, key.Item3) };
            _boxCache[key] = t;
            return t;
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Parametrus.Core.Data.DataTree, string> _paramText = new System.Runtime.CompilerServices.ConditionalWeakTable<Parametrus.Core.Data.DataTree, string>();

        /// <summary>Stored values of the input of a Params node, one per line (cached per data tree).</summary>
        private static string ParamText(Node n) =>
            n.Inputs.Count == 0 || n.Inputs[0].PersistentData == null ? "" :
            _paramText.GetValue(n.Inputs[0].PersistentData, d => string.Join("\n", d.AllData().Select(o => o == null ? "" : DisplayFormatter.Format(o))));

        private static string CollapsedTitle(Node n) => n is RemoteNodeBase rn ? rn.Key : n.DisplayName;

        private const int OptionalFoldMin = 3;
        private readonly HashSet<Node> _optionalOpen = new HashSet<Node>();

        /// <summary>Inputs to show: unconnected optional inputs without data fold into one "n optional inputs" row when there are at least OptionalFoldMin of them.</summary>
        private List<InputPort> VisibleInputs(Node n, out int hidden, out bool open)
        {
            bool Foldable(InputPort p) => !p.IsRequired && !p.IsConnected && (p.PersistentData == null || p.PersistentData.IsEmpty) && p.Modifier == PortModifier.None && !p.IsMissing;
            int cnt = n.Inputs.Count(Foldable);
            open = _optionalOpen.Contains(n);
            if (n.Collapse != 0 || n is PanelNode || cnt < OptionalFoldMin) { hidden = 0; return n.Inputs.ToList(); }
            hidden = cnt;
            return open ? n.Inputs.ToList() : n.Inputs.Where(p => !Foldable(p)).ToList();
        }

        private NodeLayout LocalLayoutOf(Node n)
        {
            var l = new NodeLayout { Node = n, Level = Math.Max(0, Math.Min(2, n.Collapse)) };
            if (l.Level > 0)
            {
                double cw = (l.Level == 2 ? IconW + 14 : Math.Min(170, Txt(CollapsedTitle(n), HeaderFont - 1, null, FontWeight.SemiBold).Width) + IconW + 20) + MarkW(n);
                l.Bounds = l.Header = new Rect(n.X, n.Y, cw, HeaderH);
                var pin = new Point(n.X, n.Y + HeaderH / 2);
                var pout = new Point(n.X + cw, n.Y + HeaderH / 2);
                foreach (var i in n.Inputs) l.Ins.Add((i, pin));
                foreach (var o in n.Outputs) l.Outs.Add((o, pout));
                return l;
            }
            double w = Math.Max(MinW, Txt(n.DisplayName, HeaderFont, null, FontWeight.SemiBold).Width + 24 + IconW + 4 + MarkW(n));
            double inW = n.Inputs.Count == 0 ? 0 : n.Inputs.Max(p => Txt(p.DisplayName + (p.IsConnected || p.PersistentData == null || p.PersistentData.IsEmpty ? "" : " •"), 11, null).Width + ModifiersW(p.Modifier, ExprOf(p))) + TypeW;
            double outW = n.Outputs.Count == 0 ? 0 : n.Outputs.Max(p => Txt(p.DisplayName, 11, null).Width + ModifiersW(p.Modifier, ExprOf(p))) + TypeW;
            w = Math.Max(w, inW + outW + 40);
            if (n is PanelNode pn)
            {
                // text box: no port rows, the box sits right under the header with the ports at its sides
                w = Math.Max(Math.Max(MinW, Txt(n.DisplayName, HeaderFont, null, FontWeight.SemiBold).Width + 24 + IconW + 4 + MarkW(n)), pn.BoxWidth + 16);
                double bh = WidgetHeight(n);
                l.Bounds = new Rect(n.X, n.Y, w, HeaderH + bh + 6);
                l.Header = new Rect(n.X, n.Y, w, HeaderH);
                l.Widget = new Rect(n.X + 8, n.Y + HeaderH + 4, w - 16, bh - 2);
                var my = n.Y + HeaderH + 4 + Math.Min(bh / 2, RowH);
                foreach (var i in n.Inputs) l.Ins.Add((i, new Point(n.X, my)));
                foreach (var o in n.Outputs) l.Outs.Add((o, new Point(n.X + w, my)));
                return l;
            }
            var shownIns = VisibleInputs(n, out int hiddenCnt, out bool moreOpen);
            l.MoreCount = hiddenCnt; l.MoreOpen = moreOpen;
            int rows = Math.Max(shownIns.Count + (hiddenCnt > 0 ? 1 : 0), n.Outputs.Count);
            double wh = WidgetHeight(n);
            double h = HeaderH + Math.Max(1, rows) * RowH + 6 + wh;
            l.Bounds = new Rect(n.X, n.Y, w, h);
            l.Header = new Rect(n.X, n.Y, w, HeaderH);
            for (int i = 0; i < shownIns.Count; i++) l.Ins.Add((shownIns[i], new Point(n.X, n.Y + HeaderH + 3 + RowH * (i + 0.5))));
            for (int i = 0; i < n.Outputs.Count; i++) l.Outs.Add((n.Outputs[i], new Point(n.X + w, n.Y + HeaderH + 3 + RowH * (i + 0.5))));
            if (hiddenCnt > 0) l.MoreRow = new Rect(n.X + 4, n.Y + HeaderH + 3 + RowH * shownIns.Count, w * 0.55, RowH);
            if (wh > 0) l.Widget = new Rect(n.X + 8, n.Y + HeaderH + Math.Max(1, rows) * RowH + 4, w - 16, wh - 4);
            if (n is MultiHostNode mh)
            {
                // three host buttons along the bottom edge
                var tg = mh.HostToggles();
                double bw = (w - 16 - HostGap * (tg.Count - 1)) / tg.Count;
                l.Bounds = new Rect(n.X, n.Y, w, h + HostBarH);
                for (int i = 0; i < tg.Count; i++)
                    l.HostBtns.Add((tg[i].Prefix, tg[i].Name, tg[i].State, new Rect(n.X + 8 + i * (bw + HostGap), n.Y + h + 1, bw, HostBarH - 5)));
            }
            return l;
        }

        // ------------------------------------------------------------------ rendering

        public override void Render(DrawingContext ctx)
        {
            ctx.FillRectangle(EditorTheme.Background, new Rect(Bounds.Size));
            DrawGrid(ctx);
            if (ShowsSolving) DrawSolvingWatermark(ctx); else DrawAutoSolveWatermark(ctx);
            var layouts = Graph.Nodes.ToDictionary(n => n, LayoutOf);
            _frameLayouts = layouts;
            // only what is on screen (big graphs: most nodes and wires are outside while working zoomed in)
            var vis = new Rect(ToWorld(new Point(0, 0)), ToWorld(new Point(Bounds.Width, Bounds.Height))).Normalize().Inflate(20 / Math.Max(Zoom, 0.02));
            using (ctx.PushTransform(_view))
            {
                foreach (var g in Graph.Groups.ToList()) DrawGroup(ctx, g, layouts);
                foreach (var w in Graph.Wires.ToList())
                {
                    if (!layouts.TryGetValue(w.Source.Owner, out var ls) || !layouts.TryGetValue(w.Target.Owner, out var lt)) continue;
                    var a = ls.Bounds.TopRight; var b = lt.Bounds.TopLeft;
                    var wr = new Rect(a, b).Normalize().Inflate(new Thickness(Math.Abs(b.X - a.X) * 0.5 + 60, 0, Math.Abs(b.X - a.X) * 0.5 + 60, Math.Max(ls.Bounds.Height, lt.Bounds.Height)));
                    if (wr.Intersects(vis)) DrawWire(ctx, layouts, w.Source, w.Target);
                }
                DrawRemoteLinks(ctx, layouts);
                foreach (var l in layouts.Values) if (l.Bounds.Inflate(30).Intersects(vis)) DrawNode(ctx, l);
                if (_tags != null) DrawTags(ctx, layouts);
                if (_placeGhost != null && _placePos is Point gpos)
                {
                    _placeGhost.X = Math.Round(gpos.X); _placeGhost.Y = Math.Round(gpos.Y);
                    using (ctx.PushOpacity(0.65)) DrawNode(ctx, LayoutOf(_placeGhost));
                }
                if (_drag == Drag.Wire && _wireFrom != null)
                {
                    var from = PortPos(layouts, _wireFrom);
                    var c = WireCompat(HitPorts(_wireEnd));
                    IBrush wb = c == null ? EditorTheme.WireActive : c == Compatibility.Yes ? CompatYes : c == Compatibility.Maybe ? CompatMaybe : CompatNo;
                    var pen = new Pen(wb, 2, DashStyle.Dash);
                    if (_wireFrom is OutputPort) Bezier(ctx, pen, from, _wireEnd); else Bezier(ctx, pen, _wireEnd, from);
                }
                if (_pendingFrom != null && layouts.ContainsKey(_pendingFrom.Owner))
                {
                    var from = PortPos(layouts, _pendingFrom);
                    var pen = new Pen(EditorTheme.WireActive, 2, DashStyle.Dash);
                    if (_pendingFrom is OutputPort) Bezier(ctx, pen, from, _pendingEnd); else Bezier(ctx, pen, _pendingEnd, from);
                }
                if (_drag == Drag.Box)
                {
                    var r = new Rect(_boxStart, _wireEnd).Normalize();
                    ctx.DrawRectangle(EditorTheme.SelectionBox, new Pen(EditorTheme.WidgetFill, 1 / Zoom), r);
                }
                if (_drag == Drag.Move && (_guideV != null || _guideH != null))
                {
                    var gp = new Pen(SnapGuide, 1 / Zoom, new DashStyle(new double[] { 4, 3 }, 0));
                    if (_guideV is var (vx, vy0, vy1)) ctx.DrawLine(gp, new Point(vx, vy0), new Point(vx, vy1));
                    if (_guideH is var (hy0, hx0, hx1)) ctx.DrawLine(gp, new Point(hx0, hy0), new Point(hx1, hy0));
                }
            }
            var badge = DrawAutoSolveOff(ctx);
            if (Graph.Nodes.Count == 0)
                ctx.DrawText(Txt("Double click to add a node", 14, EditorTheme.TextDim), new Point(20, badge.Width <= 0 ? 20 : badge.Bottom + 12));
        }

        private Rect _autoSolveBadge;
        private bool ShowsAutoSolveOff => !AutoSolve && !SolveDisabled;

        /// <summary>Automatic solving off: a faint lock behind the nodes at the bottom right.</summary>
        private void DrawAutoSolveWatermark(DrawingContext ctx)
        {
            if (!ShowsAutoSolveOff) return;
            double ws = Math.Min(160, Math.Min(Bounds.Width, Bounds.Height) * 0.25);
            if (ws > 40)
                using (ctx.PushOpacity(0.08))
                    DrawLock(ctx, new Rect(Bounds.Width - ws - 30, Bounds.Height - ws * 1.2 - 30, ws, ws * 1.2), EditorTheme.Text);
        }

        private const int SpinSpokes = 12, SpinStepMs = 85;
        /// <summary>Delay before the loading watermark appears, so quick solutions do not flicker.</summary>
        private const double SolvingWatermarkDelayMs = 300;
        private bool ShowsSolving => IsSolving && (DateTime.UtcNow - SolveStarted).TotalMilliseconds >= SolvingWatermarkDelayMs;

        /// <summary>
        /// A solution is running (computing or sending parts to the host program): a faint turning spinner behind the
        /// nodes at the bottom right, where the lock is when automatic solving is off. The canvas stays usable.
        /// </summary>
        private void DrawSolvingWatermark(DrawingContext ctx)
        {
            double ws = Math.Min(160, Math.Min(Bounds.Width, Bounds.Height) * 0.25);
            if (ws <= 40) return;
            var c = new Point(Bounds.Width - ws / 2 - 30, Bounds.Height - ws * 0.6 - 30);
            using (ctx.PushOpacity(0.13))
                DrawSpinner(ctx, c, ws / 2, _spinStep, EditorTheme.Text);
        }

        /// <summary>Spokes around c; the spoke at <paramref name="step"/> is the brightest, the ones behind it fade out.</summary>
        private static void DrawSpinner(DrawingContext ctx, Point c, double radius, int step, IBrush b)
        {
            double inner = radius * 0.46, thick = Math.Max(2, radius * 0.16);
            for (int i = 0; i < SpinSpokes; i++)
            {
                int age = (step - i + SpinSpokes) % SpinSpokes;          // 0 = head
                double a = i * 2 * Math.PI / SpinSpokes - Math.PI / 2;
                var dir = new Vector(Math.Cos(a), Math.Sin(a));
                using (ctx.PushOpacity(1.0 - age * 0.8 / (SpinSpokes - 1)))
                    ctx.DrawLine(new Pen(b, thick, lineCap: PenLineCap.Round), c + dir * inner, c + dir * (radius - thick / 2));
            }
        }

        /// <summary>Automatic solving off: lock badge at the top left (click = switch on).</summary>
        private Rect DrawAutoSolveOff(DrawingContext ctx)
        {
            _autoSolveBadge = default;
            if (!ShowsAutoSolveOff) return default;
            var accent = EditorTheme.Warning;
            var t1 = Txt("Automatic solving off", 12.5, EditorTheme.Text, FontWeight.SemiBold);
            var t2 = Txt("F5 solve · click to switch on", 11, EditorTheme.TextDim);
            const double pad = 8, icon = 14;
            double w = pad + icon + 8 + Math.Max(t1.Width, t2.Width) + pad + 2, h = pad + t1.Height + 1 + t2.Height + pad - 2;
            var r = new Rect(12, 12, w, h);
            ctx.DrawRectangle(EditorTheme.Panel, new Pen(accent, 1.2), r, 6, 6);
            ctx.FillRectangle(accent, new Rect(r.X, r.Y + 5, 3, r.Height - 10));
            DrawLock(ctx, new Rect(r.X + pad + 1, r.Y + (h - icon * 1.2) / 2, icon, icon * 1.2), accent);
            double tx = r.X + pad + icon + 9;
            ctx.DrawText(t1, new Point(tx, r.Y + pad - 2));
            ctx.DrawText(t2, new Point(tx, r.Y + pad - 1 + t1.Height));
            _autoSolveBadge = r;
            return r;
        }

        /// <summary>Padlock in r (width : height about 1 : 1.2): shackle above, body below.</summary>
        private static void DrawLock(DrawingContext ctx, Rect r, IBrush b)
        {
            double w = r.Width, bodyH = r.Height * 0.58, bodyY = r.Bottom - bodyH;
            double sw = Math.Max(1.5, w * 0.13), sx = r.X + w * 0.22, sx2 = r.Right - w * 0.22, top = r.Y + sw / 2;
            var g = new StreamGeometry();
            using (var c = g.Open())
            {
                double rad = (sx2 - sx) / 2;
                c.BeginFigure(new Point(sx, bodyY + 1), false);
                c.LineTo(new Point(sx, top + rad));
                c.ArcTo(new Point(sx2, top + rad), new Size(rad, rad), 0, false, SweepDirection.Clockwise);
                c.LineTo(new Point(sx2, bodyY + 1));
                c.EndFigure(false);
            }
            ctx.DrawGeometry(null, new Pen(b, sw, lineCap: PenLineCap.Round), g);
            ctx.DrawRectangle(b, null, new Rect(r.X, bodyY, w, bodyH), w * 0.12, w * 0.12);
            // key hole
            var hole = EditorTheme.Background;
            double kx = r.X + w / 2, ky = bodyY + bodyH * 0.42, kr = Math.Max(1, w * 0.09);
            ctx.DrawEllipse(hole, null, new Point(kx, ky), kr, kr);
            ctx.FillRectangle(hole, new Rect(kx - kr * 0.45, ky, kr * 0.9, bodyH * 0.32));
        }

        private void DrawGrid(DrawingContext ctx)
        {
            double step = 20 * Zoom;
            if (step < 6) return;
            var origin = ToScreen(new Point(0, 0));
            var minor = new Pen(EditorTheme.GridMinor, 1);
            var major = new Pen(EditorTheme.GridMajor, 1);
            double x0 = origin.X % step, y0 = origin.Y % step;
            int ix = (int)Math.Floor((0 - origin.X) / step), iy = (int)Math.Floor((0 - origin.Y) / step);
            for (double x = x0; x < Bounds.Width; x += step, ix++) ctx.DrawLine(ix % 5 == 0 ? major : minor, new Point(x, 0), new Point(x, Bounds.Height));
            for (double y = y0; y < Bounds.Height; y += step, iy++) ctx.DrawLine(iy % 5 == 0 ? major : minor, new Point(0, y), new Point(Bounds.Width, y));
        }

        private static readonly IBrush RemoteLink = new SolidColorBrush(Color.FromArgb(0xE0, 0x4E, 0xC9, 0xB0));

        /// <summary>Sender/receiver pairs with the same name where one end is selected (they have no real wire).</summary>
        public List<(RemoteSenderNode Sender, RemoteReceiverNode Receiver)> RemoteLinks()
        {
            var res = new List<(RemoteSenderNode, RemoteReceiverNode)>();
            if (!Selection.Any(n => n is RemoteNodeBase)) return res;
            var receivers = Graph.Nodes.OfType<RemoteReceiverNode>().ToList();
            foreach (var s in Graph.Nodes.OfType<RemoteSenderNode>())
                foreach (var r in receivers)
                    if (RemoteNodeBase.Same(s.Key, r.Key) && (Selection.Contains(s) || Selection.Contains(r))) res.Add((s, r));
            return res;
        }

        /// <summary>Selected Remote Sender/Receiver: dashed lines to its partners.</summary>
        private void DrawRemoteLinks(DrawingContext ctx, Dictionary<Node, NodeLayout> layouts)
        {
            var links = RemoteLinks();
            if (links.Count == 0) return;
            var pen = new Pen(RemoteLink, 1.8, new DashStyle(new double[] { 3, 2.5 }, 0));
            foreach (var (s, r) in links)
            {
                if (!layouts.TryGetValue(s, out var ls) || !layouts.TryGetValue(r, out var lr)) continue;
                var a = s.Outputs.Count > 0 ? PortPos(layouts, s.Outputs[0]) : new Point(ls.Bounds.Right, ls.Bounds.Center.Y);
                var b = r.Inputs.Count > 0 ? PortPos(layouts, r.Inputs[0]) : new Point(lr.Bounds.Left, lr.Bounds.Center.Y);
                Bezier(ctx, pen, a, b);
            }
        }

        private static Point PortPos(Dictionary<Node, NodeLayout> layouts, Port p)
        {
            var l = layouts.TryGetValue(p.Owner, out var x) ? x : null;
            if (l == null) return default;
            if (p is InputPort ip) return l.Ins.First(i => i.Port == ip).Pos;
            return l.Outs.First(o => o.Port == p).Pos;
        }

        /// <summary>Wire leaves the output and enters the input at a right angle to the node edge: a short straight piece first, then the curve.</summary>
        private static void Bezier(DrawingContext ctx, Pen pen, Point a, Point b)
        {
            const double stub = 16;
            var a2 = new Point(a.X + stub, a.Y);
            var b2 = new Point(b.X - stub, b.Y);
            var dx = Math.Max(30, Math.Abs(b2.X - a2.X) * 0.5);
            var g = new StreamGeometry();
            using (var c = g.Open())
            {
                c.BeginFigure(a, false);
                c.LineTo(a2);
                c.CubicBezierTo(new Point(a2.X + dx, a2.Y), new Point(b2.X - dx, b2.Y), b2);
                c.LineTo(b);
                c.EndFigure(false);
            }
            ctx.DrawGeometry(null, pen, g);
        }

        private static readonly IBrush CompatYes = EditorTheme.B("#5CD67A"), CompatMaybe = EditorTheme.B("#F2C14E"), CompatNo = EditorTheme.B("#E05555");
        private static readonly Dictionary<IBrush, IBrush> _glow = new Dictionary<IBrush, IBrush>();
        private Node _wireOverNode;
        /// <summary>Position of a port dot in canvas coordinates (tests, tools).</summary>
        public Point PortScreenPosition(Port p)
        {
            var l = LayoutOf(p.Owner);
            var pos = p is InputPort ? l.Ins.First(x => x.Port == p).Pos : l.Outs.First(x => x.Port == p).Pos;
            return ToScreen(pos);
        }

        /// <summary>Centre of a node's header symbol / widget in canvas coordinates (tests, tools).</summary>
        public Point IconScreenCenter(Node n) => ToScreen(IconRect(LayoutOf(n)).Center);
        public Point WidgetScreenCenter(Node n) => ToScreen(LayoutOf(n).Widget.Center);
        /// <summary>Screen position of the mode button of a slider (tests).</summary>
        public Point SliderButtonScreenPosition(SliderNode s) => ToScreen(SliderButton(LayoutOf(s).Widget).Center);
        /// <summary>The canvas point lies on a node's header symbol (double click there cycles the size).</summary>
        public Node SymbolAt(Point screen)
        {
            var world = ToWorld(screen);
            var hit = HitNode(world);
            return hit != null && IconRect(hit).Inflate(2).Contains(world) ? hit.Node : null;
        }

        /// <summary>Node size Full -> Compact -> Symbol only -> Full (undoable).</summary>
        public void CycleSize(Node n)
        {
            Snapshot(); n.Collapse = (Math.Max(0, Math.Min(2, n.Collapse)) + 1) % 3; Changed(false);
        }

        /// <summary>The Value Picker dropdown is open.</summary>
        public bool PickerMenuOpen => _pickerMenu != null;

        /// <summary>Node under a dragged wire (null = none).</summary>
        public Node WireOverNode => _drag == Drag.Wire ? _wireOverNode : null;
        private List<Port> _wireUnder = new List<Port>();

        private static IBrush Glow(IBrush b)
        {
            if (_glow.TryGetValue(b, out var g)) return g;
            var c = ((ISolidColorBrush)b).Color;
            return _glow[b] = new SolidColorBrush(Color.FromArgb(0x55, c.R, c.G, c.B));
        }

        /// <summary>Look of a port of the node under a dragged wire (Brush null = same side, only dimmed).</summary>
        private (IBrush Brush, double Scale, double Opacity, bool Hot) WireStyle(Port p)
        {
            bool opposite = _wireFrom is OutputPort ? p is InputPort : p is OutputPort;
            if (!opposite) return (null, 1, 0.35, false);
            var c = _wireFrom is OutputPort ? PortCompatibility.Check(_wireFrom.DataType, p.DataType) : PortCompatibility.Check(p.DataType, _wireFrom.DataType);
            bool hot = _wireUnder.Contains(p);
            var b = c == Compatibility.Yes ? CompatYes : c == Compatibility.Maybe ? CompatMaybe : CompatNo;
            return (b, hot ? 1.8 : c == Compatibility.No ? 1 : 1.3, c == Compatibility.No && !hot ? 0.45 : 1, hot);
        }

        /// <summary>Best compatibility between the dragged wire and the ports under the mouse (null = none).</summary>
        private Compatibility? WireCompat(List<Port> under)
        {
            Compatibility? best = null;
            foreach (var f in _wireFromAll)
                foreach (var t in under)
                {
                    if ((t is InputPort) == (f is InputPort) || t.Owner == f.Owner) continue;
                    var c = f is OutputPort ? PortCompatibility.Check(f.DataType, t.DataType) : PortCompatibility.Check(t.DataType, f.DataType);
                    if (best == null || c < best) best = c;
                }
            return best;
        }

        private void DrawWire(DrawingContext ctx, Dictionary<Node, NodeLayout> layouts, OutputPort src, InputPort dst)
        {
            if (!layouts.ContainsKey(src.Owner) || !layouts.ContainsKey(dst.Owner)) return;
            var sel = Selection.Contains(src.Owner) || Selection.Contains(dst.Owner);
            if (dst.WireDisplay == WireDisplay.Hidden && !sel) return;     // hidden wires: only while one end is selected
            var many = src.Data != null && src.Data.BranchCount > 1;
            IBrush brush = sel ? EditorTheme.WireActive : EditorTheme.Wire;
            if (dst.WireDisplay == WireDisplay.Faint && !sel && brush is ISolidColorBrush sb)
                brush = new SolidColorBrush(sb.Color, 0.3);
            var pen = new Pen(brush, dst.WireDisplay == WireDisplay.Faint && !sel ? 1 : many ? 3 : 1.6, many ? new DashStyle(new double[] { 4, 2 }, 0) : null);
            Bezier(ctx, pen, PortPos(layouts, src), PortPos(layouts, dst));
        }

        private void DrawNode(DrawingContext ctx, NodeLayout scaled)
        {
            var n = scaled.Node;
            var k = NodeScale;
            using (ctx.PushTransform(Matrix.CreateTranslation(-n.X, -n.Y) * Matrix.CreateScale(k, k) * Matrix.CreateTranslation(n.X, n.Y)))
                DrawNodeLocal(ctx, scaled.Local);
        }

        private void DrawNodeLocal(DrawingContext ctx, NodeLayout l)
        {
            var n = l.Node;
            var state = n.State;
            bool selected = Selection.Contains(n);
            // selection = blue ring around the node; error / warning = red / amber border (both stay visible together)
            IBrush border = state == NodeState.Error ? EditorTheme.Error : state == NodeState.Warning ? EditorTheme.Warning : EditorTheme.NodeBorder;
            double bw = state is NodeState.Error or NodeState.Warning ? 2 : 1.2;
            if (Zoom < 0.5) bw = Math.Min(bw * 1.6 / Math.Max(Zoom, 0.1), 3);
            IBrush body = n.Enabled ? EditorTheme.NodeBody : EditorTheme.Disabled;
            var style = UiSettings.NodeStyle;
            double rad = style == "Flat" ? 2 : style == "Soft" ? 11 : style == "Outline" ? 7 : 7;     // corner radius of the design; halo and selection ring follow it
            if (n == _hoverNode && _drag == Drag.None)
            {
                // hover: a soft halo, a slightly lighter body and a stronger border (subtle; selection and state colours stay)
                var txt = EditorTheme.Text.Color;
                ctx.DrawRectangle(new SolidColorBrush(Color.FromArgb(EditorTheme.Light ? (byte)0x30 : (byte)0x26, txt.R, txt.G, txt.B)), null, l.Bounds.Inflate(2.5), rad + 2.5, rad + 2.5);
                if (body is ISolidColorBrush sb) body = new SolidColorBrush(EditorTheme.Mix(sb.Color, Colors.White, EditorTheme.Light ? 0.5 : 0.05));
                if (border == EditorTheme.NodeBorder) border = new SolidColorBrush(EditorTheme.Mix(EditorTheme.NodeBorder.Color, txt, 0.35));
            }
            var head = !n.Enabled ? EditorTheme.Disabled : string.IsNullOrEmpty(n.Color) ? EditorTheme.Header(n.Info?.Category) : EditorTheme.B(n.Color);
            IBrush headFill = head;
            bool plain = border == EditorTheme.NodeBorder;      // no selection / state colour
            if (style == "Flat" && plain) bw = 0;
            if (style == "Outline" && plain && head is ISolidColorBrush ohb) { border = head; bw = Math.Max(bw, 1.8); headFill = new SolidColorBrush(EditorTheme.Mix(((ISolidColorBrush)body).Color, ohb.Color, 0.28)); }
            else if (style == "Outline" && head is ISolidColorBrush ob2) headFill = new SolidColorBrush(EditorTheme.Mix(((ISolidColorBrush)body).Color, ob2.Color, 0.28));
            if (style == "Soft" && head is ISolidColorBrush sh) headFill = new SolidColorBrush(EditorTheme.Mix(((ISolidColorBrush)body).Color, sh.Color, EditorTheme.Light ? 0.45 : 0.55));
            if (style == "Soft" && plain) bw = 1;
            if (selected)
            {
                double rw = Zoom < 0.5 ? Math.Min(2.5 * 1.6 / Math.Max(Zoom, 0.1), 10) : 2.5;
                ctx.DrawRectangle(new SolidColorBrush(EditorTheme.Selected.Color, 0.22), new Pen(EditorTheme.Selected, rw), l.Bounds.Inflate(rw / 2 + 1.5), rad + rw / 2 + 1.5, rad + rw / 2 + 1.5);
            }
            if (style != "Flat" && Zoom >= 0.3 && l.Level == 0)
            {
                // soft drop shadow (two translucent rounded rects, cheap)
                byte a = EditorTheme.Light ? (byte)0x16 : (byte)0x30;
                ctx.DrawRectangle(new SolidColorBrush(Color.FromArgb(a, 0, 0, 0)), null, l.Bounds.Inflate(2).Translate(new Vector(0, 3)), rad + 2, rad + 2);
                ctx.DrawRectangle(new SolidColorBrush(Color.FromArgb(a, 0, 0, 0)), null, l.Bounds.Translate(new Vector(0, 2)), rad, rad);
            }
            ctx.DrawRectangle(body, bw > 0 ? new Pen(border, bw) : null, l.Bounds, rad, rad);
            // header: rounded top corners without a clip (clips are expensive per node)
            ctx.DrawRectangle(headFill, null, l.Header, rad, rad);
            if (l.Level == 0) ctx.FillRectangle(headFill, new Rect(l.Header.X, l.Header.Y + rad, l.Header.Width, l.Header.Height - rad));
            if (style == "Soft" && l.Level == 0) ctx.FillRectangle(head, new Rect(l.Header.X, l.Header.Bottom - 2.5, l.Header.Width, 2.5));
            if (style == "Outline" && l.Level == 0) ctx.FillRectangle(head, new Rect(l.Header.X + 1, l.Header.Bottom - 1, l.Header.Width - 2, 1.5));
            if (style == "Flat" && l.Level == 0) ctx.FillRectangle(head, new Rect(l.Header.X, l.Header.Y, l.Header.Width, l.Header.Height));
            if (Zoom * NodeScale < 0.08) return;    // far away: only the shape
            var headText = EditorTheme.TextOn(headFill);
            bool titles = Zoom >= 0.15, detail = Zoom >= DetailZoom;
            if ((titles || l.Level == 2) && style != "Flat")
            {
                // icon tile: a slightly lighter rounded square behind the header icon (reads as the category mark)
                var tile = new Rect(l.Header.X + (l.Level == 2 ? 7 : 5) - 2.5, l.Header.Y + (HeaderH - IconW) / 2 - 2.5, IconW + 5, IconW + 5);
                ctx.DrawRectangle(new SolidColorBrush(Colors.White, EditorTheme.Light ? 0.18 : 0.14), null, tile, 4, 4);
            }
            if (titles || l.Level == 2)
                NodeIcons.Draw(ctx, n.Info, headText, new Rect(l.Header.X + (l.Level == 2 ? 7 : 5), l.Header.Y + (HeaderH - IconW) / 2, IconW, IconW));
            if (!n.Preview && (titles || l.Level == 2)) DrawPreviewOff(ctx, headText, new Point(l.Header.Right - 10, l.Header.Y + HeaderH / 2));

            if (l.Level > 0)
            {
                if (l.Level == 1 && titles)
                {
                    var ct = Txt(CollapsedTitle(n), HeaderFont - 1, headText, FontWeight.SemiBold);
                    var at = new Point(l.Header.X + IconW + 9, l.Header.Y + (HeaderH - ct.Height) / 2);
                    if (at.X + ct.Width <= l.Header.Right - 6 - MarkW(n)) ctx.DrawText(ct, at);
                    else using (ctx.PushClip(l.Header.Deflate(new Thickness(IconW + 8, 0, 6 + MarkW(n), 0)))) ctx.DrawText(ct, at);
                }
                DrawMergedDot(ctx, l.Ins.Select(x => (Port)x.Port).ToList(), l.Ins.FirstOrDefault().Pos);
                DrawMergedDot(ctx, l.Outs.Select(x => (Port)x.Port).ToList(), l.Outs.FirstOrDefault().Pos);
                DrawMessage(ctx, n, l, detail);
                return;
            }
            if (titles)
            {
                var ht = Txt(n.DisplayName, HeaderFont, headText, FontWeight.SemiBold);
                var at = new Point(l.Header.X + IconW + 9, l.Header.Y + (HeaderH - ht.Height) / 2);
                if (at.X + ht.Width <= l.Header.Right - 4 - MarkW(n)) ctx.DrawText(ht, at);
                else using (ctx.PushClip(l.Header.Deflate(new Thickness(0, 0, 4 + MarkW(n), 0)))) ctx.DrawText(ht, at);
            }

            // while a wire is dragged over this node: which ports fit (green), may fit (yellow), do not fit (red, dimmed)
            bool wireOver = _drag == Drag.Wire && n == _wireOverNode && _wireFrom != null && _wireFrom.Owner != n;
            foreach (var (p, pos) in l.Ins)
            {
                IBrush fill = p.IsMissing ? EditorTheme.PortMissing : EditorTheme.PortIn;
                bool hp = p == _tipPort;
                var st = wireOver ? WireStyle(p) : default;
                if (wireOver) { hp = st.Hot; if (st.Brush != null) fill = st.Brush; }
                var pushed = wireOver ? ctx.PushOpacity(st.Opacity) : (DrawingContext.PushedState?)null;
                try
                {
                    double r = wireOver ? PortR * st.Scale : hp ? PortR + 1.5 : PortR;
                    if (wireOver && st.Brush != null) ctx.DrawEllipse(Glow(st.Brush), null, pos, r + (st.Hot ? 5 : 3), r + (st.Hot ? 5 : 3));
                    ctx.DrawEllipse(fill, TypePen(p), pos, r, r);
                    if (!detail || n is PanelNode) continue;
                    var label = p.DisplayName + (p.IsConnected || p.PersistentData == null || p.PersistentData.IsEmpty ? "" : " •");
                    var lb = wireOver && st.Brush != null ? st.Brush : hp ? EditorTheme.BodyText : p.Optional && !p.IsConnected ? EditorTheme.BodyTextDim : EditorTheme.BodyText;
                    var it = Txt(label, 11, lb, hp ? FontWeight.Bold : FontWeight.Normal);
                    DrawPortType(ctx, p, pos.X + 8, pos.Y, lb, hp);
                    ctx.DrawText(it, new Point(pos.X + 8 + TypeW, pos.Y - 7.5));
                    DrawModifiers(ctx, p.Modifier, pos.X + 8 + TypeW + it.Width + ModGap, pos.Y, ExprOf(p));
                }
                finally { pushed?.Dispose(); }
            }
            foreach (var (p, pos) in l.Outs)
            {
                IBrush fill = EditorTheme.PortOut;
                bool hp = p == _tipPort;
                var st = wireOver ? WireStyle(p) : default;
                if (wireOver) { hp = st.Hot; if (st.Brush != null) fill = st.Brush; }
                var pushed = wireOver ? ctx.PushOpacity(st.Opacity) : (DrawingContext.PushedState?)null;
                try
                {
                    double r = wireOver ? PortR * st.Scale : hp ? PortR + 1.5 : PortR;
                    if (wireOver && st.Brush != null) ctx.DrawEllipse(Glow(st.Brush), null, pos, r + (st.Hot ? 5 : 3), r + (st.Hot ? 5 : 3));
                    ctx.DrawEllipse(fill, TypePen(p), pos, r, r);
                    if (!detail || n is PanelNode) continue;
                    var ob = wireOver && st.Brush != null ? st.Brush : EditorTheme.BodyText;
                    var t = Txt(p.DisplayName, 11, ob, hp ? FontWeight.Bold : FontWeight.Normal);
                    DrawPortType(ctx, p, pos.X - 8 - PortTypeIcons.Size, pos.Y, ob, hp);
                    ctx.DrawText(t, new Point(pos.X - 8 - TypeW - t.Width, pos.Y - 7.5));
                    DrawModifiers(ctx, p.Modifier, pos.X - 8 - TypeW - t.Width - ModifiersW(p.Modifier, ExprOf(p)), pos.Y, ExprOf(p));
                }
                finally { pushed?.Dispose(); }
            }
            if (l.Widget.Width > 0)
            {
                if (detail) DrawWidget(ctx, n, l.Widget);
                else ctx.DrawRectangle(n is PanelNode ? EditorTheme.TextBoxBack : EditorTheme.WidgetBack, null, l.Widget, 3, 3);
                if (n is PanelNode && detail)
                {
                    // resize grip (drag to change the size of the box)
                    var br = l.Widget.BottomRight;
                    var tri = new StreamGeometry();
                    using (var g = tri.Open())
                    {
                        g.BeginFigure(new Point(br.X - 1, br.Y - 11), true);
                        g.LineTo(new Point(br.X - 1, br.Y - 1));
                        g.LineTo(new Point(br.X - 11, br.Y - 1));
                        g.EndFigure(true);
                    }
                    ctx.DrawGeometry(EditorTheme.BodyTextDim, null, tri);
                }
            }
            if (l.MoreCount > 0 && detail)
            {
                var mt = Txt((l.MoreOpen ? "▾ " : "▸ ") + l.MoreCount + (l.MoreCount == 1 ? " optional input" : " optional inputs"), 10.5, EditorTheme.BodyTextDim);
                ctx.DrawText(mt, new Point(l.MoreRow.X + 4, l.MoreRow.Y + (l.MoreRow.Height - mt.Height) / 2));
            }
            if (l.HostBtns.Count > 0 && (detail || titles)) DrawHostButtons(ctx, n, l, detail);
            DrawMessage(ctx, n, l, detail);
        }

        /// <summary>
        /// Host buttons of a multi-host node: on = filled in the category colour, off = outline, unavailable (no node for that host /
        /// host not active) = dimmed and without hover. Only an available button lights up under the mouse.
        /// </summary>
        private void DrawHostButtons(DrawingContext ctx, Node n, NodeLayout l, bool detail)
        {
            var accent = EditorTheme.Accent(n.Info?.Category);
            var style = UiSettings.NodeStyle;
            double rad = style == "Flat" ? 2 : l.HostBtns.Count > 0 ? l.HostBtns[0].R.Height / 2 : 8;     // pills (round ends) except in Flat
            var body = EditorTheme.NodeBody.Color;
            var txt = EditorTheme.BodyText is ISolidColorBrush tb ? tb.Color : Colors.Gray;
            foreach (var b in l.HostBtns)
            {
                bool hover = n == _hoverHostNode && b.Prefix == _hoverHostPrefix && b.State != MultiHostNode.ToggleState.Unavailable;
                IBrush fill; IBrush ink; Pen pen;
                switch (b.State)
                {
                    case MultiHostNode.ToggleState.On:
                        fill = new SolidColorBrush(EditorTheme.Mix(EditorTheme.Mix(body, accent, 0.85), Colors.White, hover ? 0.25 : 0));
                        ink = EditorTheme.TextOn(fill);
                        pen = new Pen(new SolidColorBrush(EditorTheme.Mix(accent, Colors.White, hover ? 0.6 : 0.2)), hover ? 1.6 : 1);
                        break;
                    case MultiHostNode.ToggleState.Off:
                        fill = new SolidColorBrush(EditorTheme.Mix(body, accent, hover ? 0.4 : 0.08));
                        ink = hover ? EditorTheme.BodyText : new SolidColorBrush(EditorTheme.Mix(txt, body, 0.35));
                        pen = new Pen(new SolidColorBrush(EditorTheme.Mix(body, accent, hover ? 0.95 : 0.45)), hover ? 1.6 : 1);
                        break;
                    default:
                        fill = new SolidColorBrush(EditorTheme.Mix(body, txt, 0.04));
                        ink = new SolidColorBrush(EditorTheme.Mix(txt, body, 0.65));
                        pen = new Pen(new SolidColorBrush(EditorTheme.Mix(body, txt, 0.12)), 1);
                        break;
                }
                ctx.DrawRectangle(fill, pen, b.R, rad, rad);
                if (!detail) continue;
                var t = Txt(b.Name, 10.5, ink, b.State == MultiHostNode.ToggleState.On ? FontWeight.SemiBold : FontWeight.Normal);
                ctx.DrawText(t, new Point(b.R.X + (b.R.Width - t.Width) / 2, b.R.Y + (b.R.Height - t.Height) / 2));
            }
        }

        /// <summary>"Preview off" mark: a small crossed-out eye.</summary>
        // ------------------------------------------------------------------ port type symbols

        /// <summary>Room of the type symbol between port dot and label.</summary>
        private const double TypeW = PortTypeIcons.Size + PortTypeIcons.Gap;

        /// <summary>Data type symbol of a port: label colour, a little dimmer unless highlighted (keeps the label the main text).</summary>
        /// <summary>Outline of a port dot: ring in the colour of its data type (generic: the background colour as before).</summary>
        private Pen TypePen(Port p)
        {
            if (Zoom < 0.3) return new Pen(EditorTheme.Background, 1);
            var c = PortTypeIcons.ColorOf(PortTypeIcons.KindOf(p.DataType));
            return c == null ? new Pen(EditorTheme.Background, 1) : new Pen(c, 1.6);
        }

        private void DrawPortType(DrawingContext ctx, Port p, double x, double cy, IBrush label, bool hot)
        {
            var kind = PortTypeIcons.KindOf(p.DataType);
            IBrush b = label;
            if (!hot && label is ISolidColorBrush sb) b = new SolidColorBrush(EditorTheme.Mix(sb.Color, EditorTheme.NodeBody.Color, 0.3));
            PortTypeIcons.Draw(ctx, kind, x, cy, b, (s, size, br) => Txt(s, size, br, FontWeight.SemiBold));
        }

        // ------------------------------------------------------------------ port modifier badges

        private const double ModBadge = 12, ModGap = 3;
        private static readonly PortModifier[] ModifierFlags = { PortModifier.Collapse, PortModifier.Separate, PortModifier.Compact, PortModifier.Reverse };

        /// <summary>Width of the modifier badges of a port (incl. the gap to the label), 0 without modifiers.</summary>
        public static double ModifiersW(PortModifier m, bool expression = false)
        {
            int c = ModifierFlags.Count(f => (m & f) != 0) + (expression ? 1 : 0);
            return c == 0 ? 0 : c * (ModBadge + ModGap);
        }

        private static bool ExprOf(Port p) => !string.IsNullOrEmpty(p is InputPort ip ? ip.Expression : p is OutputPort op ? op.Expression : null);

        private static PortModifier ModOf(Port p) => p is InputPort ip ? ip.Modifier : p is OutputPort op ? op.Modifier : PortModifier.None;

        /// <summary>Names of the active modifiers ("Collapse, Reverse"), empty without.</summary>
        public static string ModifierNames(PortModifier m) => string.Join(", ", ModifierFlags.Where(f => (m & f) != 0));

        /// <summary>
        /// One small badge per active modifier, left to right from <paramref name="x"/> (vertically centred on <paramref name="cy"/>):
        /// Collapse = three lines into one, Separate = one line into three, Compact = two arrows towards a bar, Reverse = two opposite arrows.
        /// </summary>
        private static void DrawModifiers(DrawingContext ctx, PortModifier m, double x, double cy, bool expression = false)
        {
            if (m == PortModifier.None && !expression) return;
            var pen = new Pen(Brushes.White, 1.3, lineCap: PenLineCap.Round);
            if (expression)
            {
                // expression badge: an "f"
                var box = new Rect(x, cy - ModBadge / 2, ModBadge, ModBadge);
                ctx.DrawRectangle(ModExpression, null, box, 3, 3);
                double ox = box.X + 2, oy = box.Y + 2;
                void Lf(double x0, double y0, double x1, double y1) => ctx.DrawLine(pen, new Point(ox + x0, oy + y0), new Point(ox + x1, oy + y1));
                Lf(6, 0.6, 4.4, 0.6); Lf(4.4, 0.6, 3.6, 1.8); Lf(3.6, 1.8, 3, 8); Lf(1.4, 3.4, 5.6, 3.4);
                x += ModBadge + ModGap;
            }
            foreach (var f in ModifierFlags)
            {
                if ((m & f) == 0) continue;
                var box = new Rect(x, cy - ModBadge / 2, ModBadge, ModBadge);
                ctx.DrawRectangle(ModifierBrush(f), null, box, 3, 3);
                double ox = box.X + 2, oy = box.Y + 2;     // 8 x 8 drawing area
                Point P(double px, double py) => new Point(ox + px, oy + py);
                void L(double x0, double y0, double x1, double y1) => ctx.DrawLine(pen, P(x0, y0), P(x1, y1));
                switch (f)
                {
                    case PortModifier.Collapse:
                        L(0, 0.5, 5, 4); L(0, 4, 5, 4); L(0, 7.5, 5, 4); L(5, 4, 8, 4);
                        break;
                    case PortModifier.Separate:
                        L(0, 4, 3, 4); L(3, 4, 8, 0.5); L(3, 4, 8, 4); L(3, 4, 8, 7.5);
                        break;
                    case PortModifier.Compact:
                        L(4, 0, 4, 8);
                        L(0, 4, 2.6, 4); L(1.4, 2.8, 2.6, 4); L(1.4, 5.2, 2.6, 4);
                        L(8, 4, 5.4, 4); L(6.6, 2.8, 5.4, 4); L(6.6, 5.2, 5.4, 4);
                        break;
                    case PortModifier.Reverse:
                        L(0.5, 2, 7.5, 2); L(5.8, 0.4, 7.5, 2); L(5.8, 3.6, 7.5, 2);
                        L(7.5, 6, 0.5, 6); L(2.2, 4.4, 0.5, 6); L(2.2, 7.6, 0.5, 6);
                        break;
                }
                x += ModBadge + ModGap;
            }
        }

        private static readonly IBrush ModCollapse = new SolidColorBrush(Color.Parse("#3D8BFD")), ModSeparate = new SolidColorBrush(Color.Parse("#8E6CEF")),
            ModCompact = new SolidColorBrush(Color.Parse("#1FA2A8")), ModReverse = new SolidColorBrush(Color.Parse("#E07B39")),
            ModExpression = new SolidColorBrush(Color.Parse("#3FA34D"));

        private static IBrush ModifierBrush(PortModifier f) =>
            f == PortModifier.Collapse ? ModCollapse : f == PortModifier.Separate ? ModSeparate : f == PortModifier.Compact ? ModCompact : ModReverse;

        private static void DrawPreviewOff(DrawingContext ctx, IBrush brush, Point c)
        {
            var pen = new Pen(brush, 1.2);
            var eye = new StreamGeometry();
            using (var g = eye.Open())
            {
                g.BeginFigure(new Point(c.X - 5.5, c.Y), false);
                g.QuadraticBezierTo(new Point(c.X, c.Y - 6), new Point(c.X + 5.5, c.Y));
                g.QuadraticBezierTo(new Point(c.X, c.Y + 6), new Point(c.X - 5.5, c.Y));
                g.EndFigure(true);
            }
            ctx.DrawGeometry(null, pen, eye);
            ctx.DrawEllipse(brush, null, c, 1.6, 1.6);
            ctx.DrawLine(pen, new Point(c.X - 5, c.Y + 5), new Point(c.X + 5, c.Y - 5));
        }

        private void DrawMessage(DrawingContext ctx, Node n, NodeLayout l, bool detail)
        {
            var msg = n.Messages.FirstOrDefault(m => m.Level == MessageLevel.Error) ?? n.Messages.FirstOrDefault(m => m.Level == MessageLevel.Warning);
            if (msg == null) return;
            bool err = msg.Level == MessageLevel.Error;
            var col = err ? EditorTheme.Error : EditorTheme.Warning;
            // badge in the header (always, also at low zoom): triangle with "!"; the full text only while hovered or selected (it overlapped neighbours)
            double cx = l.Header.Right - 10 - MarkW(n) - (n.Preview ? 0 : 6), cy = l.Header.Y + HeaderH / 2;
            if (Zoom >= 0.15 && l.Level < 2)
            {
                var tri = new StreamGeometry();
                using (var g = tri.Open()) { g.BeginFigure(new Point(cx, cy - 6), true); g.LineTo(new Point(cx + 6.5, cy + 5)); g.LineTo(new Point(cx - 6.5, cy + 5)); g.EndFigure(true); }
                ctx.DrawGeometry(col, new Pen(col, 1.5, lineJoin: PenLineJoin.Round), tri);
                // "!" as geometry (a text glyph sits off-centre depending on the font): stem + dot exactly on the triangle's axis
                var bang = new Pen(EditorTheme.Background, 1.6, lineCap: PenLineCap.Round);
                ctx.DrawLine(bang, new Point(cx, cy - 2.2), new Point(cx, cy + 0.6));
                ctx.DrawEllipse(EditorTheme.Background, null, new Point(cx, cy + 2.7), 0.9, 0.9);
            }
            if (!detail || !(Selection.Contains(n) || n == _hoverNode)) return;
            var t = Txt(msg.Text.Length > 80 ? msg.Text.Substring(0, 77) + "…" : msg.Text, 10, col);
            var r = new Rect(l.Bounds.X, l.Bounds.Bottom + 3, t.Width + 8, t.Height + 2);
            ctx.DrawRectangle(new SolidColorBrush(EditorTheme.Background.Color, 0.85), null, r, 3, 3);
            ctx.DrawText(t, new Point(r.X + 4, r.Y + 1));
        }

        /// <summary>Merged dot of a collapsed node: a ring when it stands for several ports.</summary>
        private void DrawMergedDot(DrawingContext ctx, List<Port> ports, Point pos)
        {
            if (ports.Count == 0) return;
            IBrush c = ports[0] is InputPort ? EditorTheme.PortIn : EditorTheme.PortOut;
            if (ports.Count == 1) ctx.DrawEllipse(c, new Pen(EditorTheme.Background, 1), pos, PortR, PortR);
            else ctx.DrawEllipse(EditorTheme.NodeBody, new Pen(c, 2.5), pos, PortR + 1, PortR + 1);
        }

        private void DrawWidget(DrawingContext ctx, Node n, Rect r)
        {
            ctx.DrawRectangle(n is PanelNode ? EditorTheme.TextBoxBack : EditorTheme.WidgetBack, null, r, 3, 3);
            switch (n)
            {
                case SliderNode s:
                {
                    var track = SliderTrack(r);
                    var shown = ShownValue(s);
                    var t = s.Max > s.Min ? (shown - s.Min) / (s.Max - s.Min) : 0;
                    ctx.DrawRectangle(EditorTheme.WidgetFill, null, new Rect(track.X, track.Y, track.Width * Math.Max(0, Math.Min(1, t)), track.Height), 3, 3);
                    var txt = Txt(SliderText(s, shown), 11, EditorTheme.Text);
                    ctx.DrawText(txt, new Point(track.Center.X - txt.Width / 2, r.Y + 3));
                    DrawSliderMode(ctx, s, SliderButton(r));
                    break;
                }
                case ToggleNode tg:
                    ctx.DrawRectangle(tg.Value ? EditorTheme.PortOut : EditorTheme.Disabled, null, new Rect(r.X, r.Y, r.Width, r.Height), 3, 3);
                    var tt = Txt(tg.Value ? "True" : "False", 11, EditorTheme.Text);
                    ctx.DrawText(tt, new Point(r.Center.X - tt.Width / 2, r.Y + 3));
                    break;
                case ButtonNode _:
                    ctx.DrawRectangle(EditorTheme.NodeBorder, null, r, 3, 3);
                    var bt = Txt("Press", 11, EditorTheme.Text);
                    ctx.DrawText(bt, new Point(r.Center.X - bt.Width / 2, r.Y + 3));
                    break;
                case ValuePickerNode vp:
                {
                    var i = vp.SelectedIndex;
                    var name = i >= 0 && i < vp.Items.Count ? vp.Items[i].Key : "(none)";
                    ctx.DrawText(Txt(name + "  ▾", 11, EditorTheme.Text), new Point(r.X + 6, r.Y + 3));
                    break;
                }
                case BooleanParamNode bp:
                {
                    var v = bp.Inputs[0].PersistentData?.AllData().FirstOrDefault() is bool b && b;
                    ctx.DrawRectangle(v ? EditorTheme.PortOut : EditorTheme.Disabled, null, r, 3, 3);
                    var bt2 = Txt(bp.Inputs[0].IsConnected ? "(wired)" : v ? "True" : "False", 11, EditorTheme.Text);
                    ctx.DrawText(bt2, new Point(r.Center.X - bt2.Width / 2, r.Y + 3));
                    break;
                }
                case ParamNode pn:
                {
                    var wired = pn.Inputs[0].IsConnected;
                    var txt = ParamText(pn);
                    var dim = wired || txt.Length == 0;
                    if (txt.Length == 0) txt = wired ? "(wired)" : "(no value – click to type)";
                    using (ctx.PushClip(r))
                        ctx.DrawText(BoxText(txt, r.Width - 8, r.Height - 4, dim ? EditorTheme.TextDim : EditorTheme.Text), new Point(r.X + 4, r.Y + 3));
                    break;
                }
                case PanelNode p:
                {
                    var text = p.Inputs.Count > 0 && p.Inputs[0].IsConnected ? p.DisplayText : p.Text;
                    using (ctx.PushClip(r))
                        ctx.DrawText(BoxText(text ?? "", r.Width - 8, Math.Max(16, r.Height - 3), EditorTheme.Text), new Point(r.X + 4, r.Y + 3));
                    break;
                }
            }
        }

        // ------------------------------------------------------------------ hit testing

        private NodeLayout HitNode(Point world) =>
            Graph.Nodes.Reverse().Select(LayoutOf).FirstOrDefault(l => l.Bounds.Inflate(1).Contains(world));

        private Port HitPort(Point world) => HitPorts(world).FirstOrDefault();

        /// <summary>Ports at a point: one port, or all ports of a merged dot of a collapsed node.</summary>
        /// <summary>Layouts of the last frame (reused for hit tests while dragging a wire).</summary>
        private Dictionary<Node, NodeLayout> _frameLayouts;

        private List<Port> HitPorts(Point world)
        {
            var tol = Math.Max(7, 9 / Zoom);
            var cached = _drag == Drag.Wire && _frameLayouts != null && _frameLayouts.Count == Graph.Nodes.Count ? _frameLayouts : null;
            foreach (var l in Graph.Nodes.Reverse().Select(n => cached != null && cached.TryGetValue(n, out var c) ? c : LayoutOf(n)))
            {
                var ins = l.Ins.Where(x => Dist(x.Pos, world) < tol).Select(x => (Port)x.Port).ToList();
                if (ins.Count > 0) return l.Level > 0 ? l.Ins.Select(x => (Port)x.Port).ToList() : new List<Port> { ins[0] };
                var outs = l.Outs.Where(x => Dist(x.Pos, world) < tol).Select(x => (Port)x.Port).ToList();
                if (outs.Count > 0) return l.Level > 0 ? l.Outs.Select(x => (Port)x.Port).ToList() : new List<Port> { outs[0] };
            }
            return new List<Port>();
        }

        private static double Dist(Point a, Point b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

        // ------------------------------------------------------------------ input

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (e.Source is TextBox || (e.Source as global::Avalonia.Visual)?.FindAncestorOfType<TextBox>() != null) return;
            CloseInlineEditor(true);
            Focus();
            var pt = e.GetCurrentPoint(this);
            var screen = pt.Position;
            var world = ToWorld(screen);
            _dragStartScreen = _lastScreen = screen;

            if (_placeInfo != null && !pt.Properties.IsMiddleButtonPressed)
            {
                if (pt.Properties.IsLeftButtonPressed) PlaceHere(world, (e.KeyModifiers & KeyModifiers.Shift) != 0);
                else { CancelPlace(); _swallowRelease = true; }
                e.Handled = true;
                return;
            }
            if (pt.Properties.IsMiddleButtonPressed) { _drag = Drag.Pan; e.Pointer.Capture(this); return; }
            if (pt.Properties.IsLeftButtonPressed && ShowsAutoSolveOff && _autoSolveBadge.Contains(screen))
            {
                SetAutoSolve(true);
                StatusMessage?.Invoke("Automatic solving on");
                e.Handled = true;
                return;
            }

            if (pt.Properties.IsRightButtonPressed)
            {
                _drag = Drag.Pan;     // right drag pans; a right click without moving opens the context menu (on release)
                e.Pointer.Capture(this);
                return;
            }

            if (!pt.Properties.IsLeftButtonPressed) return;

            var ports = HitPorts(world);
            var port = ports.FirstOrDefault();
            if (port != null)
            {
                _drag = Drag.Wire; _wireFrom = port; _wireFromAll = ports; _wireEnd = world;
                e.Pointer.Capture(this);
                return;
            }

            var hit = HitNode(world);
            var grpHit = hit == null ? HitGroupTitle(world) : null;
            if (grpHit != null)
            {
                if (e.ClickCount == 2) { RenameGroup(grpHit); return; }
                // drag the title = move the whole group
                SetSelection(MembersOf(grpHit).ToArray());
                _drag = Drag.Move;
                _movePrimary = null;      // a whole group: no snapping
                _moveStart = Selection.ToDictionary(x => x, x => new Point(x.X, x.Y));
                _movedSinceSnapshot = false;
                e.Pointer.Capture(this);
                return;
            }
            if (hit == null)
            {
                if (e.ClickCount == 2) { AddNodeRequested?.Invoke(world); return; }
                if ((e.KeyModifiers & KeyModifiers.Control) == 0) SetSelection();
                _drag = Drag.Box; _boxStart = _wireEnd = world;
                e.Pointer.Capture(this);
                return;
            }

            var n = hit.Node;
            if (n is PanelNode pnr && OnGrip(hit, world))
            {
                Snapshot();
                _drag = Drag.Resize; _resizeNode = pnr;
                e.Pointer.Capture(this);
                return;
            }
            if (n is MultiHostNode mhn && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && HostButtonAt(hit, world) is var hb && hb.Prefix != null)
            {
                if (hb.State != MultiHostNode.ToggleState.Unavailable) { Snapshot(); mhn.ToggleHost(hb.Prefix); Changed(false); }
                return;
            }
            if (hit.MoreCount > 0 && hit.MoreRow.Contains(world) && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                if (!_optionalOpen.Remove(n)) _optionalOpen.Add(n);
                Changed(false); InvalidateVisual();
                return;
            }
            if (hit.Widget.Width > 0 && hit.Widget.Contains(world) && WidgetPress(n, hit.Widget, world, e.ClickCount)) { e.Pointer.Capture(this); return; }

            if (e.ClickCount == 2 && HoverPort(world) is Port rp)
            {
                // double click on the name of an input/output: rename it
                EditTextRequested?.Invoke($"Name of {(rp is InputPort ? "input" : "output")} '{rp.Name}' (empty = original name)", rp.Label ?? "",
                    s => { Snapshot(); rp.Label = string.IsNullOrWhiteSpace(s) || s.Trim() == rp.Name ? null : s.Trim(); Changed(false); });
                return;
            }
            if (e.ClickCount == 2 && !hit.Header.Contains(world))
            {
                if (n is ScriptNodeBase sn) { EditScript(sn); return; }
                if (n is ComponentNode cn) { ComponentEditRequested?.Invoke(cn); return; }
                if (CanOpenAsScript(n)) { OpenAsScript(n); return; }
            }

            if (e.ClickCount == 2 && SymbolAt(screen) == n)
            {
                CycleSize(n);
                return;
            }
            if (e.ClickCount == 2 && hit.Header.Contains(world))
            {
                EditTextRequested?.Invoke("Name of the node", n.Label ?? "", s => { Snapshot(); n.Label = string.IsNullOrWhiteSpace(s) ? null : s.Trim(); Changed(false); });
                return;
            }

            if ((e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Shift)) != 0)
            {
                if (!Selection.Remove(n)) Selection.Add(n);
                SelectionChanged?.Invoke(this, EventArgs.Empty);
            }
            else if (!Selection.Contains(n)) SetSelection(n);
            _movePrimary = n;
            _drag = Drag.Move;
            _moveStart = Selection.ToDictionary(s => s, s => new Point(s.X, s.Y));
            _movedSinceSnapshot = false;
            e.Pointer.Capture(this);
            InvalidateVisual();
        }

        private bool WidgetPress(Node n, Rect r, Point world, int clicks)
        {
            switch (n)
            {
                case SliderNode s:
                    SliderPress(s, r, world, clicks);
                    return true;
                case ToggleNode t: Snapshot(); t.Value = !t.Value; Changed(); return true;
                case ButtonNode b: b.Press(); RequestSolve(); InvalidateVisual(); return true;
                case ValuePickerNode vp:
                {
                    // a second click on the open picker only closes it; otherwise open on release
                    var was = ClosePickerMenu();
                    // light dismiss may already have closed it on this very press
                    if (was == null && _pickerClosedNode == vp && (DateTime.UtcNow - _pickerClosedAt).TotalMilliseconds < 300) was = vp;
                    _pickerPending = was == vp ? null : vp;
                    return true;
                }
                case PanelNode p when clicks == 2 && !(p.Inputs.Count > 0 && p.Inputs[0].IsConnected):
                    OpenInlineEditor(r, p.Text, true, txt => { if (txt == p.Text) return; Snapshot(); p.Text = txt; Changed(); });
                    return true;
                case BooleanParamNode bp when !bp.Inputs[0].IsConnected:
                {
                    var v = bp.Inputs[0].PersistentData?.AllData().FirstOrDefault() is bool b && b;
                    Snapshot(); bp.Inputs[0].SetPersistentValue(!v); bp.Expire(); Changed();
                    return true;
                }
                case ParamNode pn when !(pn is DataParamNode) && !pn.Inputs[0].IsConnected:
                    OpenInlineEditor(r, ParamText(pn), true, txt => SetStoredValues(pn.Inputs[0], txt));
                    return true;
            }
            return false;
        }

        private void OpenPickerMenu(ValuePickerNode vp)
        {
            ClosePickerMenu();
            if (!Graph.Nodes.Contains(vp) || vp.Items.Count == 0) return;
            var menu = new ContextMenu { Tag = vp, PlacementTarget = this };
            for (int i = 0; i < vp.Items.Count; i++)
            {
                var idx = i;
                var mi = new MenuItem { Header = (vp.SelectedIndex == i ? "● " : "   ") + vp.Items[i].Key };
                mi.Click += (s, e) =>
                {
                    ClosePickerMenu();
                    if (!Graph.Nodes.Contains(vp) || idx >= vp.Items.Count) return;
                    Snapshot(); vp.SelectedIndex = idx; Changed();
                };
                menu.Items.Add(mi);
            }
            menu.Closed += (s, e) =>
            {
                _pickerClosedNode = vp; _pickerClosedAt = DateTime.UtcNow;
                if (_pickerMenu == menu) _pickerMenu = null;
            };
            _pickerMenu = menu;
            menu.Open(this);
        }

        private TopLevel _pickerTop;
        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            _pickerTop = TopLevel.GetTopLevel(this);
            // the dropdown is a light-dismiss popup: depending on the platform the wheel never reaches the canvas while it is open
            _pickerTop?.AddHandler(PointerWheelChangedEvent, PickerWheel, RoutingStrategies.Tunnel, true);
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            _pickerTop?.RemoveHandler(PointerWheelChangedEvent, PickerWheel);
            _pickerTop = null;
            ClosePickerMenu();
            base.OnDetachedFromVisualTree(e);
        }

        private void PickerWheel(object sender, PointerWheelEventArgs e)
        {
            if (_pickerMenu == null) return;
            // scrolling inside the dropdown itself is fine
            if ((e.Source as global::Avalonia.Visual)?.FindAncestorOfType<ContextMenu>(true) == _pickerMenu) return;
            ClosePickerMenu();
        }

        /// <summary>Closes the Value Picker dropdown if open; returns the node it belonged to.</summary>
        private ValuePickerNode ClosePickerMenu()
        {
            var m = _pickerMenu;
            if (m == null) return null;
            _pickerMenu = null;
            try { m.Close(); } catch (Exception ex) { Console.Error.WriteLine("Value picker: " + ex.Message); }
            return m.Tag as ValuePickerNode;
        }

        private void ApplySlider(SliderNode s, string txt)
        {
            Snapshot();
            var v = txt.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries).Select(x => double.TryParse(x.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : double.NaN).ToArray();
            if (v.Length >= 4 && !double.IsNaN(v[3])) s.Decimals = (int)v[3];
            if (v.Length >= 3 && !double.IsNaN(v[1]) && !double.IsNaN(v[2]) && v[2] > v[1]) { s.Min = v[1]; s.Max = v[2]; }
            if (v.Length >= 1 && !double.IsNaN(v[0])) s.Value = v[0];
            s.Expire();
            Changed();
        }

        // ------------------------------------------------------------------ slider: track, number and mode button

        /// <summary>Zoom from which the node widgets are drawn (and the slider mode button can be clicked).</summary>
        private const double DetailZoom = 0.3;

        private static Rect SliderButton(Rect widget) => new Rect(widget.Right - widget.Height, widget.Y, widget.Height, widget.Height);
        private static Rect SliderTrack(Rect widget) => new Rect(widget.X, widget.Y, Math.Max(1, widget.Width - widget.Height * 7 / 6), widget.Height);

        private static string SliderText(SliderNode s, double value) => value.ToString("F" + Math.Max(0, s.Decimals), CultureInfo.InvariantCulture);

        /// <summary>The number of the slider: double click edits it.</summary>
        private Rect SliderNumber(SliderNode s, Rect widget)
        {
            var track = SliderTrack(widget);
            var w = Math.Min(track.Width, Math.Max(32, Txt(SliderText(s, s.Value), 11, EditorTheme.Text).Width + 12) * NodeScale);
            return new Rect(track.Center.X - w / 2, track.Y, w, track.Height);
        }

        private double ShownValue(SliderNode s) => _drag == Drag.Slider && s == _sliderNode && s.ApplyOnRelease ? _sliderPending : s.Value;

        private static string SliderModeTip(SliderNode s) => s.ApplyOnRelease
            ? "Value is applied when the mouse button is released.\nClick: apply while dragging."
            : "Value is applied while dragging.\nClick: apply when the mouse button is released.";

        /// <summary>Mode button: lightning = apply while dragging, arrow up from a line (highlighted) = apply on release.</summary>
        private void DrawSliderMode(DrawingContext ctx, SliderNode s, Rect r)
        {
            var k = r.Height / 18;
            Point P(double x, double y) => new Point(r.X + x * k, r.Y + y * k);
            ctx.DrawRectangle(s.ApplyOnRelease ? EditorTheme.PortOut : EditorTheme.NodeBorder, null, r, 3, 3);
            var pen = new Pen(EditorTheme.Text, 1.6 * k, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
            if (s.ApplyOnRelease)
            {
                ctx.DrawLine(pen, P(9, 11), P(9, 3.5));
                ctx.DrawLine(pen, P(5.5, 7), P(9, 3.5));
                ctx.DrawLine(pen, P(12.5, 7), P(9, 3.5));
                ctx.DrawLine(pen, P(4.5, 14.5), P(13.5, 14.5));
                return;
            }
            var bolt = new StreamGeometry();
            using (var g = bolt.Open())
            {
                g.BeginFigure(P(10, 2.5), true);
                foreach (var p in new[] { P(4.5, 10), P(8.5, 10), P(7.5, 15.5), P(13.5, 7.5), P(9.5, 7.5) }) g.LineTo(p);
                g.EndFigure(true);
            }
            ctx.DrawGeometry(EditorTheme.Text, null, bolt);
        }

        private void SliderPress(SliderNode s, Rect r, Point world, int clicks)
        {
            if (Zoom >= DetailZoom && SliderButton(r).Contains(world))
            {
                Snapshot();
                s.ApplyOnRelease = !s.ApplyOnRelease;
                if (_hoverSliderButton == s) ToolTip.SetTip(this, SliderModeTip(s));
                Changed(false);
                return;
            }
            var onNumber = Zoom >= DetailZoom && SliderNumber(s, r).Contains(world);
            if (clicks == 2)
            {
                if (onNumber) OpenInlineEditor(SliderTrack(r), SliderText(s, s.Value), false, txt => ApplySliderNumber(s, txt));
                else
                    EditTextRequested?.Invoke("Slider: value; min; max; decimals",
                        string.Format(CultureInfo.InvariantCulture, "{0}; {1}; {2}; {3}", s.Value, s.Min, s.Max, s.Decimals), txt => ApplySlider(s, txt));
                return;
            }
            _drag = Drag.Slider; _sliderNode = s;
            _sliderPending = s.Value; _sliderSnapshot = false; _sliderArmed = onNumber;
            if (!onNumber) SetSlider(s, r, world);
        }

        private void SetSlider(SliderNode s, Rect r, Point world)
        {
            var track = SliderTrack(r);
            var t = Math.Max(0, Math.Min(1, (world.X - track.X) / track.Width));
            var v = s.Coerce(s.Min + t * (s.Max - s.Min));
            if (!s.ApplyOnRelease) { SetSliderValue(s, v); return; }
            _sliderPending = v;
            InvalidateVisual();
        }

        /// <summary>Sets the value of the dragged slider; one undo step per drag.</summary>
        private void SetSliderValue(SliderNode s, double v)
        {
            if (Math.Abs(v - s.Value) < 1e-12) return;
            if (!_sliderSnapshot) { Snapshot(); _sliderSnapshot = true; }
            s.Value = v;
            Changed();
        }

        private void EndSliderDrag()
        {
            if (_sliderNode != null && _sliderNode.ApplyOnRelease) SetSliderValue(_sliderNode, _sliderPending);
            _sliderNode = null;
            InvalidateVisual();
        }

        /// <summary>A number typed on the slider: a value outside Min/Max extends the range, more decimals are taken over.</summary>
        private void ApplySliderNumber(SliderNode s, string txt)
        {
            var q = QuickSlider.Parse(txt);
            if (q == null || q.IsRange) return;
            var decimals = Math.Max(s.Decimals, q.Decimals);
            if (Math.Abs(q.Value - s.Value) < 1e-12 && decimals == s.Decimals) return;
            Snapshot();
            s.Decimals = decimals;
            if (q.Value < s.Min) s.Min = q.Value;
            if (q.Value > s.Max) s.Max = q.Value;
            s.Value = q.Value;
            s.Expire();
            Changed();
        }

        protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
        {
            base.OnPointerCaptureLost(e);
            if (_drag != Drag.Slider) return;
            _drag = Drag.None;
            EndSliderDrag();
        }

        private void UpdateSliderHover(NodeLayout l, Point world)
        {
            var over = _drag == Drag.None && Zoom >= DetailZoom && l?.Node is SliderNode s && l.Widget.Width > 0 && SliderButton(l.Widget).Contains(world) ? s : null;
            if (over == _hoverSliderButton) return;
            _hoverSliderButton = over;
            ToolTip.SetTip(this, over == null ? null : SliderModeTip(over));
            Cursor = over != null ? new Cursor(StandardCursorType.Hand) : Cursor.Default;
        }

        /// <summary>True when <paramref name="world"/> is on the resize grip of a text box.</summary>
        private bool OnGrip(NodeLayout l, Point world) =>
            l != null && l.Node is PanelNode && l.Level == 0 && l.Widget.Width > 0 && Dist(world, l.Widget.BottomRight) < Math.Max(10, 10 / Zoom);

        private bool _gripCursor;
        private Port _tipPort;

        /// <summary>Port under the mouse: its dot, or its name row on an expanded node.</summary>
        private Port HoverPort(Point world)
        {
            var p = HitPort(world);
            if (p != null) return p;
            var l = HitNode(world);
            if (l == null || l.Level != 0 || l.Header.Contains(world) || (l.Widget.Width > 0 && l.Widget.Contains(world))) return null;
            double half = RowH * NodeScale / 2, mid = l.Bounds.Center.X;
            foreach (var (ip, pos) in l.Ins) if (Math.Abs(world.Y - pos.Y) < half && world.X < mid) return ip;
            foreach (var (op, pos) in l.Outs) if (Math.Abs(world.Y - pos.Y) < half && world.X >= mid) return op;
            return null;
        }

        /// <summary>Hint with the content of the port under the mouse.</summary>
        private void UpdatePortTip(Port p)
        {
            if (p == _tipPort) return;
            _tipPort = p;
            InvalidateVisual();     // highlight of the port
            _tipTimer?.Stop();
            ToolTip.SetIsOpen(this, false);
            ToolTip.SetTip(this, null);
            if (p == null) return;
            // after 0.5 s on the same port; the content is set right before opening (no empty box first)
            if (_tipTimer == null)
            {
                _tipTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                _tipTimer.Tick += (s, e) =>
                {
                    _tipTimer.Stop();
                    if (_tipPort == null || _drag != Drag.None) return;
                    string text;
                    try { text = PortTipText(_tipPort); }
                    catch (Exception ex) { text = _tipPort.DisplayName + "\n(" + ex.Message + ")"; }
                    ToolTip.SetTip(this, new TextBlock { Text = text, FontSize = 11, MaxWidth = 520, MaxHeight = 420, TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("monospace") });
                    ToolTip.SetPlacement(this, PlacementMode.Pointer);
                    ToolTip.SetVerticalOffset(this, 22);      // below the mouse, never under it
                    ToolTip.SetShowDelay(this, 0);
                    ToolTip.SetIsOpen(this, true);
                };
            }
            _tipTimer.Start();
        }

        private DispatcherTimer _tipTimer;
        /// <summary>Input/output under the mouse (null = none).</summary>
        public Port HoveredPort => _tipPort;

        public static string PortTipText(Port p)
        {
            var head = $"{p.DisplayName}" + (string.IsNullOrEmpty(p.Label) ? "" : $" [{p.Name}]") + $" ({PortTypeIcons.Name(PortTypeIcons.KindOf(p.DataType))}{(p.DataType == null || p.DataType == typeof(object) ? "" : ": " + p.DataType.Name)})" + (string.IsNullOrEmpty(p.Description) ? "" : " – " + p.Description)
                + (ModOf(p) != PortModifier.None ? "\nmodifiers: " + ModifierNames(ModOf(p)) : "")
                + (ExprOf(p) ? "\nexpression: " + (p is InputPort xi ? xi.Expression : ((OutputPort)p).Expression) : "");
            Parametrus.Core.Data.DataTree data;
            string note = "";
            if (p is InputPort ip)
            {
                data = ip.IsConnected || ip.PersistentData == null || ip.PersistentData.IsEmpty ? ip.CollectedData : ip.PersistentData;
                note = ip.IsConnected ? $"from {ip.Sources.Count} wire(s)" : ip.PersistentData != null && !ip.PersistentData.IsEmpty ? "stored value" : ip.DefaultValue != null ? "default" : "";
                if ((data == null || data.IsEmpty) && !ip.IsConnected && ip.DefaultValue != null) return head + "\ndefault: " + DisplayFormatter.Format(ip.DefaultValue);
            }
            else data = (p as OutputPort)?.Data;
            if (data == null || data.IsEmpty) return head + "\n(no data)";
            // short: a hint taller than the screen covers the mouse, which closes it again
            var lines = data.ToDisplayString(12, 4).Split('\n').Select(l => l.Length > 120 ? l.Substring(0, 120) + "…" : l).ToList();
            if (lines.Count > 24) lines = lines.Take(24).Append($"… (full data: Info panel or right click › Copy data as text)").ToList();
            var s = string.Join("\n", lines);
            return head + (note.Length > 0 ? "  [" + note + "]" : "") + "\n" + data.DataCount + " item(s) in " + data.BranchCount + " branch(es)\n" + s;
        }

        // ------------------------------------------------------------------ placing a node with the mouse

        private NodeInfo _placeInfo;
        private Node _placeGhost;
        private Point? _placePos;
        private Action<Node> _placeDone;
        private bool _swallowRelease;       // the right click that cancelled placing must not open the context menu

        /// <summary>True while a node hangs at the mouse pointer and waits for the placing click.</summary>
        public bool IsPlacing => _placeInfo != null;

        /// <summary>Raised when placing starts or ends (status text); argument = node name or null.</summary>
        public event Action<string> PlacingChanged;

        /// <summary>
        /// Placing mode: a preview of the node follows the mouse; a left click adds it there (Shift: keep placing),
        /// Esc or a right click cancels. <paramref name="created"/> runs on every node that was added.
        /// </summary>
        public void BeginPlace(NodeInfo info, Action<Node> created = null)
        {
            CancelPlace();
            try { _placeGhost = NodeRegistry.Create(info.Id); }
            catch (Exception ex) { Console.Error.WriteLine($"'{info.Name}' could not be created: {ex.InnerException?.Message ?? ex.Message}"); return; }
            if (_placeGhost is RemoteNodeBase) _placeGhost.Collapse = 1;
            created?.Invoke(_placeGhost);       // the preview shows the same quick-entry changes (labels, text)
            _placeInfo = info; _placeDone = created; _placePos = null;
            Cursor = new Cursor(StandardCursorType.Cross);
            Focus();
            PlacingChanged?.Invoke(info.Name);
            InvalidateVisual();
        }

        public void CancelPlace()
        {
            if (_placeInfo == null) return;
            _placeInfo = null; _placeGhost = null; _placePos = null; _placeDone = null;
            Cursor = Cursor.Default;
            PlacingChanged?.Invoke(null);
            InvalidateVisual();
        }

        private void PlaceHere(Point world, bool keep)
        {
            var info = _placeInfo; var done = _placeDone;
            var n = AddNode(info, world);
            if (n != null) { done?.Invoke(n); MarkChanged(); }
            if (!keep) CancelPlace();
            else { _placeGhost = NodeRegistry.Create(info.Id); if (_placeGhost is RemoteNodeBase) _placeGhost.Collapse = 1; done?.Invoke(_placeGhost); InvalidateVisual(); }
        }

        protected override void OnPointerExited(PointerEventArgs e)
        {
            base.OnPointerExited(e);
            if (_placePos != null) { _placePos = null; InvalidateVisual(); }
            UpdatePortTip(null);
            SetHoverNode(null);
            UpdateSliderHover(null, default);
            UpdateHostHover(null, default);
        }

        private static (string Prefix, string Name, MultiHostNode.ToggleState State, Rect R) HostButtonAt(NodeLayout l, Point world) =>
            l == null ? default : l.HostBtns.FirstOrDefault(b => b.R.Inflate(1).Contains(world));

        /// <summary>Host button under the mouse (highlighted unless unavailable) and its tooltip.</summary>
        private void UpdateHostHover(NodeLayout l, Point world)
        {
            var b = _drag == Drag.None ? HostButtonAt(l, world) : default;
            var node = b.Prefix == null ? null : l.Node;
            if (node == _hoverHostNode && b.Prefix == _hoverHostPrefix) return;
            _hoverHostNode = node; _hoverHostPrefix = b.Prefix;
            ToolTip.SetTip(this, node is MultiHostNode m ? m.HostToggles().First(t => t.Prefix == b.Prefix).Tip : null);
            Cursor = b.Prefix != null && b.State != MultiHostNode.ToggleState.Unavailable ? new Cursor(StandardCursorType.Hand) : Cursor.Default;
            InvalidateVisual();
        }

        private void SetHoverNode(Node n)
        {
            if (n == _hoverNode) return;
            _hoverNode = n;
            InvalidateVisual();
        }

        /// <summary>Node under the mouse (highlighted).</summary>
        public Node HoveredNode => _hoverNode;

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            var screen = e.GetPosition(this);
            var world = ToWorld(screen);
            if (_placeInfo != null) { _placePos = world; InvalidateVisual(); return; }
            UpdatePortTip(_drag == Drag.None ? HoverPort(world) : null);
            var hoverHit = _drag == Drag.None ? HitNode(world) : null;
            SetHoverNode(hoverHit?.Node);
            UpdateSliderHover(hoverHit, world);
            UpdateHostHover(hoverHit, world);
            var grip = _drag == Drag.Resize || (_drag == Drag.None && OnGrip(HitNode(world), world));
            if (grip != _gripCursor)
            {
                _gripCursor = grip;
                Cursor = grip ? new Cursor(StandardCursorType.BottomRightCorner) : Cursor.Default;
            }
            switch (_drag)
            {
                case Drag.Pan:
                    CloseInlineEditor(true);
                    ClosePickerMenu();
                    _view = _view * Matrix.CreateTranslation(screen.X - _lastScreen.X, screen.Y - _lastScreen.Y);
                    InvalidateVisual();
                    break;
                case Drag.Move:
                {
                    var d = (screen - _dragStartScreen) / Zoom;
                    if (!_movedSinceSnapshot && (Math.Abs(d.X) >= 1 || Math.Abs(d.Y) >= 1))
                    {
                        // snapshot of the positions before the move
                        var now = _moveStart.ToDictionary(kv => kv.Key, kv => new Point(kv.Key.X, kv.Key.Y));
                        foreach (var kv in _moveStart) { kv.Key.X = kv.Value.X; kv.Key.Y = kv.Value.Y; }
                        Snapshot();
                        foreach (var kv in now) { kv.Key.X = kv.Value.X; kv.Key.Y = kv.Value.Y; }
                        _movedSinceSnapshot = true;
                    }
                    var sd = Snap(new Vector(d.X, d.Y), (e.KeyModifiers & KeyModifiers.Alt) != 0);
                    d = new Point(sd.X, sd.Y);
                    foreach (var kv in _moveStart) { kv.Key.X = Math.Round(kv.Value.X + d.X); kv.Key.Y = Math.Round(kv.Value.Y + d.Y); }
                    if (d.X != 0 || d.Y != 0) IsDirty = true;
                    InvalidateVisual();
                    break;
                }
                case Drag.Wire:
                case Drag.Box:
                    _wireEnd = world;
                    if (_drag == Drag.Wire)
                    {
                        _wireOverNode = HitNode(world)?.Node;
                        var hot = HoverPort(world);
                        _wireUnder = hot != null ? new List<Port> { hot } : HitPorts(world);
                    }
                    InvalidateVisual();
                    break;
                case Drag.Slider:
                    if (_sliderArmed && Dist(screen, _dragStartScreen) <= 3) break;
                    _sliderArmed = false;
                    SetSlider(_sliderNode, LayoutOf(_sliderNode).Widget, world);
                    break;
                case Drag.Resize:
                {
                    var rl = LayoutOf(_resizeNode);
                    _resizeNode.BoxWidth = Math.Max(80, Math.Round((world.X - rl.Bounds.X) / NodeScale));
                    _resizeNode.BoxHeight = Math.Max(PanelMinH, Math.Round((world.Y - rl.Widget.Y) / NodeScale + 2));
                    IsDirty = true;
                    InvalidateVisual();
                    break;
                }
            }
            _lastScreen = screen;
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            var screen = e.GetPosition(this);
            var world = ToWorld(screen);
            var moved = Dist(screen, _dragStartScreen) > 3;
            var drag = _drag;
            _drag = Drag.None;
            e.Pointer.Capture(null);
            if (drag == Drag.Slider) EndSliderDrag();

            if (_swallowRelease) { _swallowRelease = false; return; }
            var picker = _pickerPending;
            _pickerPending = null;
            if (picker != null && e.InitialPressMouseButton == MouseButton.Left) { OpenPickerMenu(picker); return; }
            if (e.InitialPressMouseButton == MouseButton.Right && !moved) { ShowContextMenu(world); return; }

            switch (drag)
            {
                case Drag.Wire:
                {
                    var pairs = new List<(OutputPort o, InputPort i, Compatibility c)>();
                    var dropOn = HitPorts(world);
                    if (dropOn.Count == 0 && HoverPort(world) is Port lp) dropOn.Add(lp);     // dropped on the name of a port
                    _wireOverNode = null;
                    foreach (var f in _wireFromAll)
                        foreach (var t in dropOn)
                        {
                            if (t.Owner == f.Owner) continue;
                            if (f is OutputPort fo && t is InputPort ti) pairs.Add((fo, ti, PortCompatibility.Check(fo.DataType, ti.DataType)));
                            else if (f is InputPort fi && t is OutputPort to) pairs.Add((to, fi, PortCompatibility.Check(to.DataType, fi.DataType)));
                        }
                    var mods = e.KeyModifiers;
                    if (pairs.Count == 1 || (pairs.Count > 1 && pairs.Count(x => x.c == Compatibility.Yes) == 1))
                    {
                        var best = pairs.Count == 1 ? pairs[0] : pairs.First(x => x.c == Compatibility.Yes);
                        FinishWire(best.o, best.i, mods, best.c);
                    }
                    else if (pairs.Count > 1)
                    {
                        // merged dots: choose the ports
                        var menu = new ContextMenu();
                        foreach (var pr in pairs.OrderBy(x => x.c))
                        {
                            var pp = pr;
                            var mi = new MenuItem { Header = $"{pr.o.Owner.DisplayName}.{pr.o.Name}  →  {pr.i.Owner.DisplayName}.{pr.i.Name}" + (pr.c == Compatibility.No ? "  (incompatible)" : "") };
                            mi.Click += (s2, e2) => FinishWire(pp.o, pp.i, mods, pp.c);
                            menu.Items.Add(mi);
                        }
                        menu.Open(this);
                    }
                    else if (dropOn.Count == 0 && moved && HitNode(world) == null && _wireFrom != null)
                        ShowNodeSuggestions(_wireFrom, world);
                    _wireFrom = null;
                    _wireFromAll = new List<Port>();
                    InvalidateVisual();
                    break;
                }
                case Drag.Resize:
                    _resizeNode = null;
                    Changed(false);
                    break;
                case Drag.Box:
                {
                    var r = new Rect(_boxStart, world).Normalize();
                    if (r.Width > 2 || r.Height > 2)
                    {
                        foreach (var l in Graph.Nodes.Select(LayoutOf).Where(l => r.Intersects(l.Bounds))) Selection.Add(l.Node);
                        SelectionChanged?.Invoke(this, EventArgs.Empty);
                    }
                    InvalidateVisual();
                    break;
                }
            }
        }

        protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
        {
            base.OnPointerWheelChanged(e);
            CloseInlineEditor(true);
            ClosePickerMenu();     // the dropdown does not follow the view: zooming under it left it stale/stuck
            var p = e.GetPosition(this);
            var f = Math.Pow(UiSettings.ZoomStep, Math.Max(-3, Math.Min(3, e.Delta.Y)));     // per wheel notch (touchpads: smaller deltas, smoother)
            var z = Zoom * f;
            if (z < 0.02) f = 0.02 / Zoom; else if (z > 4) f = 4 / Zoom;
            if (Math.Abs(f - 1) < 1e-6) return;
            _view = _view * Matrix.CreateTranslation(-p.X, -p.Y) * Matrix.CreateScale(f, f) * Matrix.CreateTranslation(p.X, p.Y);
            InvalidateVisual();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            bool ctrl = (e.KeyModifiers & KeyModifiers.Control) != 0;
            if (e.Key == Key.Escape && _placeInfo != null) { CancelPlace(); e.Handled = true; }
            else if (e.Key == Key.Delete || e.Key == Key.Back) { DeleteSelection(); e.Handled = true; }
            else if (ctrl && e.Key == Key.A) { SetSelection(Graph.Nodes.ToArray()); e.Handled = true; }
            else if (ctrl && e.Key == Key.D) { Duplicate(); e.Handled = true; }
            else if (ctrl && e.Key == Key.Z && (e.KeyModifiers & KeyModifiers.Shift) != 0) { Redo(); e.Handled = true; }
            else if (ctrl && e.Key == Key.Z) { Undo(); e.Handled = true; }
            else if (ctrl && e.Key == Key.Y) { Redo(); e.Handled = true; }
            else if (ctrl && e.Key == Key.C) { Copy(); e.Handled = true; }
            else if (ctrl && e.Key == Key.V) { Paste(); e.Handled = true; }
            else if (e.Key == Key.F && !ctrl) { ZoomToFit(); e.Handled = true; }
            else if (ctrl && e.Key == Key.E) { SetEnabled(Selection.ToList(), Selection.Any(n => !n.Enabled)); e.Handled = true; }
            else if (ctrl && e.Key == Key.H) { SetPreview(Selection.ToList(), Selection.Any(n => !n.Preview)); e.Handled = true; }
            else if (e.Key == Key.F2 && Selection.Count == 1) { var n = Selection.First(); RenameNode(n); e.Handled = true; }
            else if ((e.KeyModifiers & KeyModifiers.Alt) != 0 && !ctrl)
            {
                bool shift = (e.KeyModifiers & KeyModifiers.Shift) != 0;
                AlignMode? mode = null;
                switch (e.Key)
                {
                    case Key.Left: mode = AlignMode.Left; break;
                    case Key.Right: mode = AlignMode.Right; break;
                    case Key.Up: mode = AlignMode.Top; break;
                    case Key.Down: mode = AlignMode.Bottom; break;
                    case Key.H: mode = shift ? AlignMode.DistributeH : AlignMode.CenterX; break;
                    case Key.V: mode = shift ? AlignMode.DistributeV : AlignMode.CenterY; break;
                }
                if (mode != null && Selection.Count >= 2) { AlignSelection(mode.Value); e.Handled = true; }
            }
        }

        // ------------------------------------------------------------------ align

        public enum AlignMode { Left, CenterX, Right, Top, CenterY, Bottom, DistributeV, DistributeH }

        /// <summary>Aligns or evenly distributes the selected nodes (at least 2; distributing needs 3). Uses the drawn node frames.</summary>
        public void AlignSelection(AlignMode mode)
        {
            var sel = Selection.ToList();
            if (sel.Count < 2) return;
            if ((mode == AlignMode.DistributeV || mode == AlignMode.DistributeH) && sel.Count < 3) return;
            Snapshot();
            var box = sel.ToDictionary(n => n, n => LayoutOf(n).Bounds);
            // frame position -> node position (the frame can start left of / above Node.X/Y)
            void SetX(Node n, double frameX) => n.X = Math.Round(frameX - (box[n].X - n.X));
            void SetY(Node n, double frameY) => n.Y = Math.Round(frameY - (box[n].Y - n.Y));
            double W(Node n) => box[n].Width;
            double H(Node n) => box[n].Height;
            switch (mode)
            {
                case AlignMode.Left: { var x = sel.Min(n => box[n].X); foreach (var n in sel) SetX(n, x); break; }
                case AlignMode.Right: { var x = sel.Max(n => box[n].Right); foreach (var n in sel) SetX(n, x - W(n)); break; }
                case AlignMode.CenterX: { var x = (sel.Min(n => box[n].X) + sel.Max(n => box[n].Right)) / 2; foreach (var n in sel) SetX(n, x - W(n) / 2); break; }
                case AlignMode.Top: { var y = sel.Min(n => box[n].Y); foreach (var n in sel) SetY(n, y); break; }
                case AlignMode.Bottom: { var y = sel.Max(n => box[n].Bottom); foreach (var n in sel) SetY(n, y - H(n)); break; }
                case AlignMode.CenterY: { var y = (sel.Min(n => box[n].Y) + sel.Max(n => box[n].Bottom)) / 2; foreach (var n in sel) SetY(n, y - H(n) / 2); break; }
                case AlignMode.DistributeV:
                {
                    var o = sel.OrderBy(n => box[n].Y).ToList();
                    double top = box[o[0]].Y, bottom = o.Max(n => box[n].Bottom);
                    double gap = Math.Max(10, (bottom - top - o.Sum(H)) / (o.Count - 1));   // overlapping nodes: spread them out
                    double y = top;
                    foreach (var n in o) { SetY(n, y); y += H(n) + gap; }
                    break;
                }
                case AlignMode.DistributeH:
                {
                    var o = sel.OrderBy(n => box[n].X).ToList();
                    double left = box[o[0]].X, right = o.Max(n => box[n].Right);
                    double gap = Math.Max(10, (right - left - o.Sum(W)) / (o.Count - 1));
                    double x = left;
                    foreach (var n in o) { SetX(n, x); x += W(n) + gap; }
                    break;
                }
            }
            Changed(false);
        }

        /// <summary>"Align" submenu (node context menu, Edit menu).</summary>
        public MenuItem AlignMenu()
        {
            int n = Selection.Count;
            var m = new MenuItem { Header = "Align", IsEnabled = n >= 2 };
            void A(string h, AlignMode mode, string gesture, bool needs3 = false)
            {
                var mi = new MenuItem { Header = h, IsEnabled = needs3 ? n >= 3 : n >= 2, InputGesture = KeyGesture.Parse(gesture) };
                mi.Click += (s, e) => AlignSelection(mode);
                m.Items.Add(mi);
            }
            A("Align left", AlignMode.Left, "Alt+Left");
            A("Align centre (horizontal)", AlignMode.CenterX, "Alt+H");
            A("Align right", AlignMode.Right, "Alt+Right");
            m.Items.Add(new Separator());
            A("Align top", AlignMode.Top, "Alt+Up");
            A("Align middle (vertical)", AlignMode.CenterY, "Alt+V");
            A("Align bottom", AlignMode.Bottom, "Alt+Down");
            m.Items.Add(new Separator());
            A("Distribute vertically (equal gaps)", AlignMode.DistributeV, "Alt+Shift+V", true);
            A("Distribute horizontally (equal gaps)", AlignMode.DistributeH, "Alt+Shift+H", true);
            return m;
        }

        // ------------------------------------------------------------------ commands

        public void SetSelection(params Node[] nodes)
        {
            Selection.Clear();
            foreach (var n in nodes) Selection.Add(n);
            SelectionChanged?.Invoke(this, EventArgs.Empty);
            InvalidateVisual();
        }

        public Node AddNode(NodeInfo info, Point world)
        {
            Node n;
            try { n = NodeRegistry.Create(info.Id); }
            catch (Exception ex) { Console.Error.WriteLine($"'{info.Name}' could not be created: {ex.InnerException?.Message ?? ex.Message}"); return null; }
            Snapshot();
            if (n is RemoteNodeBase) n.Collapse = 1;     // remote nodes are small by default
            Graph.Add(n, Math.Round(world.X), Math.Round(world.Y));
            NodeUsage.Count(info.Id);
            SetSelection(n);
            Changed();
            return n;
        }

        public void DeleteSelection()
        {
            if (Selection.Count == 0) return;
            Snapshot();
            foreach (var n in Selection.ToList()) Graph.Remove(n);
            SetSelection();
            Changed();
        }

        private string _clip;

        public void Copy()
        {
            if (Selection.Count == 0) return;
            _clip = GraphSerializer.Serialize(Graph, Selection);
            TopLevel.GetTopLevel(this)?.Clipboard?.SetTextAsync(_clip);
        }

        public void Paste()
        {
            if (_clip == null) return;
            Snapshot();
            var before = new HashSet<Node>(Graph.Nodes);
            GraphSerializer.Deserialize(_clip, Graph, newIds: true, offsetX: 30, offsetY: 30);
            SetSelection(Graph.Nodes.Where(n => !before.Contains(n)).ToArray());
            Changed();
        }

        public void Duplicate() { Copy(); Paste(); }

        // ------------------------------------------------------------------ scripts and custom nodes

        /// <summary>Request to open the editor of a custom node (handled by the main window).</summary>
        public event Action<ComponentNode> ComponentEditRequested;

        /// <summary>Opens the code editor; every Apply is one undo step.</summary>
        public ScriptEditorWindow EditScript(ScriptNodeBase node)
        {
            var win = new ScriptEditorWindow(node);
            bool snap = false;
            win.Applied += (code, ins, outs) =>
            {
                if (!snap) { Snapshot(); snap = true; }
                node.Blocked = false;   // the user just looked at / wrote the code
                node.SetScript(code, ins, outs);
                Changed();
            };
            if (TopLevel.GetTopLevel(this) is Window owner && owner.IsVisible) win.ShowDialog(owner); else win.Show();
            return win;
        }

        /// <summary>Replaces a Stair Tower Layout node by an equivalent, editable C# Script node (same ports, wires and values).</summary>
        public ScriptNode StairTowerToScript(Node layout) =>
            ReplaceByScript(layout, "StairTower", ScriptNode.ParseParams(ScriptNode.StairTowerInputs), ScriptNode.ParseParams(ScriptNode.StairTowerOutputs), "Stair Tower (script)");

        /// <summary>True when the node can be opened as editable C# script (Stair Tower Layout, nodes in <see cref="ScriptNode.NodeTemplates"/>).</summary>
        public static bool CanOpenAsScript(Node node) => node is Parametrus.Nodes.Standard.StairTowerLayoutNode || ScriptNode.TemplateFor(node) != null;

        /// <summary>Replaces a built-in node by an equivalent C# Script node with its code and opens the code editor.</summary>
        public ScriptNode OpenAsScript(Node node)
        {
            if (node is Parametrus.Nodes.Standard.StairTowerLayoutNode) return StairTowerToScript(node);
            var tpl = ScriptNode.TemplateFor(node);
            if (tpl == null) return null;
            return ReplaceByScript(node, tpl, ScriptNode.ParamsOf(node.Inputs), ScriptNode.ParamsOf(node.Outputs), node.DisplayName + " (script)");
        }

        private ScriptNode ReplaceByScript(Node old, string template, List<ScriptParam> ins, List<ScriptParam> outs, string label)
        {
            var g = Graph;
            Snapshot();
            var sc = new ScriptNode { Label = old.Label ?? label };
            sc.SetScript(ScriptNode.Template(template), ins, outs);
            for (int i = 0; i < old.Inputs.Count && i < sc.Inputs.Count; i++)
            {
                sc.Inputs[i].PersistentData = old.Inputs[i].PersistentData?.Duplicate();
                sc.Inputs[i].Label = old.Inputs[i].Label;
                sc.Inputs[i].WireDisplay = old.Inputs[i].WireDisplay;
            }
            for (int o = 0; o < old.Outputs.Count && o < sc.Outputs.Count; o++) sc.Outputs[o].Label = old.Outputs[o].Label;
            sc.Enabled = old.Enabled; sc.Preview = old.Preview; sc.PreviewColor = old.PreviewColor;
            var inW = g.Wires.Where(w => w.Target.Owner == old).Select(w => (w.Source, w.Target.Index)).ToList();
            var outW = g.Wires.Where(w => w.Source.Owner == old).Select(w => (w.Source.Index, w.Target)).ToList();
            var grp = g.GroupOf(old);
            g.Add(sc, old.X, old.Y);
            g.Remove(old, notify: false);
            foreach (var (src, i) in inW) if (i < sc.Inputs.Count) g.Connect(src, sc.Inputs[i]);
            foreach (var (o, dst) in outW) if (o < sc.Outputs.Count) g.Connect(sc.Outputs[o], dst);
            if (grp != null) { grp.Members.Add(sc.Id); if (!g.Groups.Contains(grp)) g.Groups.Add(grp); }
            SetSelection(sc);
            Changed();
            EditScript(sc);
            return sc;
        }

        /// <summary>Replaces a custom node by its content (wires reconnected through the component inputs/outputs).</summary>
        public void Unpack(ComponentNode cn)
        {
            Snapshot();
            var added = ComponentOps.Unpack(Graph, cn);
            SetSelection(added.ToArray());
            Changed();
        }

        // ------------------------------------------------------------------ groups (named, coloured frames; purely visual)

        public static readonly (string Name, string Hex)[] GroupColors =
        {
            ("Blue", "#5B8DEF"), ("Green", "#3FB68B"), ("Orange", "#E5793B"), ("Yellow", "#D9B23A"),
            ("Purple", "#B07CE8"), ("Red", "#D9534F"), ("Teal", "#33B5C9"), ("Gray", "#8C99A6"),
        };

        private const double GroupPad = 14;
        /// <summary>Group titles grow when zoomed out, so they stay readable.</summary>
        private double GroupScale => Zoom < 1 ? Math.Min(Math.Pow(1 / Math.Max(Zoom, 0.02), 0.75), 20) : 1;
        private double GroupTitleH => 22 * GroupScale;

        private IEnumerable<Node> MembersOf(NodeGroup g) => Graph.Nodes.Where(n => g.Members.Contains(n.Id));

        private Rect? GroupRect(NodeGroup g, IDictionary<Node, NodeLayout> layouts = null)
        {
            Rect? r = null;
            foreach (var n in MembersOf(g))
            {
                var b = layouts != null && layouts.TryGetValue(n, out var l) ? l.Bounds : LayoutOf(n).Bounds;
                r = r == null ? b : r.Value.Union(b);
            }
            if (r == null) return null;
            var v = r.Value;
            return new Rect(v.X - GroupPad, v.Y - GroupPad - GroupTitleH, v.Width + 2 * GroupPad, v.Height + 2 * GroupPad + GroupTitleH);
        }

        private static Color GroupColor(NodeGroup g) => EditorTheme.TryColor(g.Color, out var c) ? c : Color.Parse("#5B8DEF");

        private void DrawGroup(DrawingContext ctx, NodeGroup g, IDictionary<Node, NodeLayout> layouts)
        {
            var r = GroupRect(g, layouts);
            if (r == null) return;
            var c = GroupColor(g);
            ctx.DrawRectangle(new SolidColorBrush(Color.FromArgb(0x26, c.R, c.G, c.B)), new Pen(new SolidColorBrush(Color.FromArgb(0xB0, c.R, c.G, c.B)), 1.2), r.Value, 6, 6);
            var title = new Rect(r.Value.X, r.Value.Y, r.Value.Width, GroupTitleH);
            var bg = new SolidColorBrush(Color.FromArgb(0xD0, c.R, c.G, c.B));
            using (ctx.PushClip(new RoundedRect(title, 6, 6, 0, 0)))
            {
                ctx.FillRectangle(bg, title);
                ctx.DrawText(Txt(g.Name, 13 * GroupScale, EditorTheme.TextOn(new SolidColorBrush(c)), FontWeight.SemiBold), new Point(title.X + 8, title.Y + 3 * GroupScale));
            }
        }

        private NodeGroup HitGroupTitle(Point world)
        {
            for (int i = Graph.Groups.Count - 1; i >= 0; i--)
            {
                var r = GroupRect(Graph.Groups[i]);
                if (r != null && new Rect(r.Value.X, r.Value.Y, r.Value.Width, GroupTitleH).Contains(world)) return Graph.Groups[i];
            }
            return null;
        }

        /// <summary>Puts the selected nodes into a new group (asks for its name). A node belongs to one group.</summary>
        public void GroupSelection() => GroupSelection(null);

        /// <summary>Same, with the name given (no question).</summary>
        public void GroupSelection(string name)
        {
            var sel = Selection.ToList();
            if (sel.Count == 0) return;
            void Make(string name)
            {
                Snapshot();
                foreach (var g in Graph.Groups) foreach (var n in sel) g.Members.Remove(n.Id);
                Graph.Groups.RemoveAll(g => g.Members.Count == 0);
                var grp = new NodeGroup { Name = string.IsNullOrWhiteSpace(name) ? "Group" : name.Trim(), Color = GroupColors[Graph.Groups.Count % GroupColors.Length].Hex };
                foreach (var n in sel) grp.Members.Add(n.Id);
                Graph.Groups.Add(grp);
                Changed(false);
            }
            if (name != null || EditTextRequested == null) Make(name ?? "Group"); else EditTextRequested("Name of the group", "Group", Make);
        }

        private void RenameGroup(NodeGroup g) =>
            EditTextRequested?.Invoke("Name of the group", g.Name, s => { if (string.IsNullOrWhiteSpace(s)) return; Snapshot(); g.Name = s.Trim(); Changed(false); });

        private void FillGroupMenu(NodeGroup g, ContextMenu menu)
        {
            MenuItem Item(string header, Action a)
            {
                var mi = new MenuItem { Header = header };
                mi.Click += (s, e) => a();
                return mi;
            }
            menu.Items.Add(Item("Rename…", () => RenameGroup(g)));
            var colors = new MenuItem { Header = "Colour" };
            foreach (var (name, hex) in GroupColors)
            {
                var h = hex;
                var mi = Item((string.Equals(g.Color, hex, StringComparison.OrdinalIgnoreCase) ? "● " : "   ") + name, () => { Snapshot(); g.Color = h; Changed(false); });
                mi.Icon = new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(2), Background = EditorTheme.B(hex) };
                colors.Items.Add(mi);
            }
            colors.Items.Add(new Separator());
            colors.Items.Add(Item("Custom (#RRGGBB)…", () => EditTextRequested?.Invoke("Group colour (#RRGGBB)", g.Color, txt =>
            {
                if (!EditorTheme.TryColor(txt, out _)) return;
                Snapshot(); g.Color = txt.Trim(); Changed(false);
            })));
            menu.Items.Add(colors);
            menu.Items.Add(new Separator());
            menu.Items.Add(Item("Select nodes", () => SetSelection(MembersOf(g).ToArray())));
            var add = Item("Add selected nodes", () =>
            {
                Snapshot();
                foreach (var n in Selection) { foreach (var o in Graph.Groups) o.Members.Remove(n.Id); g.Members.Add(n.Id); }
                Graph.Groups.RemoveAll(x => x.Members.Count == 0);
                if (!Graph.Groups.Contains(g)) Graph.Groups.Add(g);
                Changed(false);
            });
            add.IsEnabled = Selection.Any(n => !g.Members.Contains(n.Id));
            menu.Items.Add(add);
            menu.Items.Add(Item("Ungroup", () => { Snapshot(); Graph.Groups.Remove(g); Changed(false); }));
        }

        // ------------------------------------------------------------------ node commands (all selected nodes)

        public void SetEnabled(IList<Node> nodes, bool enabled)
        {
            if (nodes.Count == 0) return;
            Snapshot();
            foreach (var n in nodes) { n.Enabled = enabled; n.Expire(); }
            Changed();
        }

        public void SetPreview(IList<Node> nodes, bool preview)
        {
            if (nodes.Count == 0) return;
            Snapshot();
            foreach (var n in nodes) n.Preview = preview;
            Changed(false);
            PreviewChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>Sets the 3D preview colour of nodes (null = automatic: category colour, custom nodes keep their content's colours).</summary>
        public void SetPreviewColor(IList<Node> nodes, string hex)
        {
            if (nodes.Count == 0) return;
            Snapshot();
            foreach (var n in nodes) n.PreviewColor = string.IsNullOrWhiteSpace(hex) ? null : hex.Trim();
            Changed(false);
            PreviewChanged?.Invoke(this, EventArgs.Empty);
        }

        private MenuItem PreviewColorMenu(Node node, IList<Node> targets, string many)
        {
            var root = new MenuItem { Header = "Preview colour" + many };
            var cur = node.PreviewColor;
            MenuItem Swatch(string header, string hex, Color c)
            {
                var mi = new MenuItem { Header = header };
                mi.Icon = new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(2), Background = new SolidColorBrush(c) };
                mi.Click += (s, e) => SetPreviewColor(targets, hex);
                return mi;
            }
            var auto = node is ComponentNode ? "Automatic – colours of the nodes inside" : "Automatic – category colour";
            root.Items.Add(Swatch((string.IsNullOrEmpty(cur) ? "● " : "   ") + auto, null, PreviewColors.Category(node.Info?.Category)));
            root.Items.Add(new Separator());
            foreach (var (name, hex) in GroupColors)
                root.Items.Add(Swatch((string.Equals(cur, hex, StringComparison.OrdinalIgnoreCase) ? "● " : "   ") + name, hex, Color.Parse(hex)));
            root.Items.Add(new Separator());
            var custom = new MenuItem { Header = (!string.IsNullOrEmpty(cur) && !GroupColors.Any(g => string.Equals(g.Hex, cur, StringComparison.OrdinalIgnoreCase)) ? "● " : "   ") + "Custom (#RRGGBB)…" };
            custom.Click += (s, e) => EditTextRequested?.Invoke("Preview colour (#RRGGBB, empty = automatic)", cur ?? "", txt =>
            {
                if (string.IsNullOrWhiteSpace(txt)) { SetPreviewColor(targets, null); return; }
                if (EditorTheme.TryColor(txt, out _)) SetPreviewColor(targets, txt);
            });
            root.Items.Add(custom);
            return root;
        }

        public void RenameNode(Node n) =>
            EditTextRequested?.Invoke("Name of the node (empty = default name)", n.Label ?? n.DisplayName, s =>
            {
                Snapshot();
                n.Label = string.IsNullOrWhiteSpace(s) || s.Trim() == n.Info?.Name ? null : s.Trim();
                foreach (var o in n.Outputs) foreach (var t in o.Targets.ToList()) if (t.Owner is RemoteSenderNode rs) RenameSender(rs);
                if (n is RemoteSenderNode self && !string.IsNullOrWhiteSpace(s)) { var old = self.Key; self.AutoKey = false; self.Key = s.Trim(); FollowSender(old, self.Key); }
                Changed(false);
            });

        /// <summary>The "Edit…" action of a node (slider settings, items, text, stored values, code, custom node); null when it has none.</summary>
        private Action EditAction(Node n)
        {
            switch (n)
            {
                case SliderNode s:
                    return () => EditTextRequested?.Invoke("Slider: value; min; max; decimals",
                        string.Format(CultureInfo.InvariantCulture, "{0}; {1}; {2}; {3}", s.Value, s.Min, s.Max, s.Decimals), txt => ApplySlider(s, txt));
                case ValuePickerNode vp when !vp.FixedItems:
                    return () => EditTextRequested?.Invoke("Value Picker: one item per line, Name=Value", vp.ItemsText, txt => { Snapshot(); vp.ItemsText = txt; vp.Expire(); Changed(); });
                case PanelNode p when !(p.Inputs.Count > 0 && p.Inputs[0].IsConnected):
                    return () => EditTextRequested?.Invoke("Text", p.Text, txt => { Snapshot(); p.Text = txt; Changed(); });
                case RemoteNodeBase rn:
                    return () => EditTextRequested?.Invoke("Name of the remote channel", rn.Key, txt =>
                    {
                        if (string.IsNullOrWhiteSpace(txt)) return;
                        Snapshot();
                        var old = rn.Key;
                        rn.AutoKey = false;
                        rn.Key = txt.Trim();
                        if (rn is RemoteSenderNode) FollowSender(old, rn.Key);
                        Changed();
                    });
                case ParamNode pn when !(pn is DataParamNode) && !pn.Inputs[0].IsConnected:
                    return () => EditTextRequested?.Invoke($"{pn.DisplayName}: stored values (one per line)", ParamText(pn), txt => SetStoredValues(pn.Inputs[0], txt));
                case ScriptNodeBase sn:
                    return () => EditScript(sn);
                case ComponentNode cn:
                    return () => ComponentEditRequested?.Invoke(cn);
            }
            return null;
        }

        /// <summary>Stores typed values (one per line) as the value of an input.</summary>
        public void SetStoredValues(InputPort ip, string txt)
        {
            var values = new List<object>();
            foreach (var raw in (txt ?? "").Replace("\r\n", "\n").Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length > 0) values.Add(ParseLiteral(line, ip.DataType));
            }
            Snapshot();
            ip.PersistentData = values.Count == 0 ? new DataTree() : DataTree.FromList(values);
            ip.Owner.Expire();
            Changed();
        }

        private static object ParseLiteral(string s, Type target)
        {
            if (target != typeof(object) && target != typeof(string) && ValueConverter.TryConvert(s, target, out var conv) && conv != null && IsStorable(conv))
                return conv;
            if (target == typeof(string)) return s;
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
            if (bool.TryParse(s, out var b)) return b;
            if (Parametrus.Core.Geometry.Point3.TryParse(s, out var p) && s.IndexOfAny(new[] { ',', ';' }) > 0) return p;
            return s;
        }

        private static bool IsStorable(object o) =>
            o is double || o is int || o is bool || o is string || o is Parametrus.Core.Geometry.Point3 || o is Parametrus.Core.Geometry.Vector3 || o is Parametrus.Core.Geometry.Interval
            || o is Parametrus.Core.Geometry.Plane3 || o is Parametrus.Core.Geometry.Line3 || o is DataPath || o.GetType().IsEnum;

        // ------------------------------------------------------------------ node suggestions

        /// <summary>Open node suggestion list (null = closed).</summary>
        public NodeSuggestView SuggestionsView => _suggestFlyout?.Content as NodeSuggestView;

        /// <summary>Wire dropped on empty canvas: list of fitting nodes (most used first) at the mouse.</summary>
        public NodeSuggestView ShowNodeSuggestions(Port from, Point world)
        {
            _suggestFlyout?.Hide();
            _pendingFrom = from;
            _pendingEnd = world;
            var view = new NodeSuggestView(from);
            var fly = new Flyout { Content = view, Placement = PlacementMode.Pointer, ShowMode = FlyoutShowMode.Standard };
            _suggestFlyout = fly;
            view.Chosen += sg => { fly.Hide(); AddSuggested(from, sg, world); };
            view.Cancelled += () => fly.Hide();
            fly.Closed += (s, e) =>
            {
                if (_suggestFlyout != fly) return;
                _suggestFlyout = null;
                _pendingFrom = null;
                InvalidateVisual();
                Focus();
            };
            InvalidateVisual();
            try
            {
                fly.ShowAt(this, true);
            }
            catch (Exception ex) { Console.Error.WriteLine("Node suggestions: " + ex.Message); _pendingFrom = null; _suggestFlyout = null; }
            return view;
        }

        /// <summary>Adds a suggested node so that its port sits at the drop point and connects it to <paramref name="from"/> (one undo step).</summary>
        public Node AddSuggested(Port from, NodeSuggestion sg, Point world)
        {
            _pendingFrom = null;
            if (from == null || sg == null || !Graph.Nodes.Contains(from.Owner)) { InvalidateVisual(); return null; }
            Node n;
            try { n = NodeRegistry.Create(sg.Info.Id); }
            catch (Exception ex) { StatusMessage?.Invoke($"'{sg.Info.Name}' could not be created: {ex.InnerException?.Message ?? ex.Message}"); return null; }
            Snapshot();
            if (n is RemoteNodeBase) n.Collapse = 1;
            Graph.Add(n, Math.Round(world.X), Math.Round(world.Y));
            NodeUsage.Count(sg.Info.Id);
            bool fromOut = from is OutputPort;
            Port target = fromOut ? (sg.PortIndex >= 0 && sg.PortIndex < n.Inputs.Count ? n.Inputs[sg.PortIndex] : null)
                                  : (sg.PortIndex >= 0 && sg.PortIndex < n.Outputs.Count ? n.Outputs[sg.PortIndex] : null);
            if (target != null)
            {
                // move the node so that the connected port is where the wire was dropped
                var l = LayoutOf(n);
                var pos = fromOut ? l.Ins.FirstOrDefault(x => x.Port == target).Pos : l.Outs.FirstOrDefault(x => x.Port == target).Pos;
                n.X = Math.Round(n.X + world.X - pos.X);
                n.Y = Math.Round(n.Y + world.Y - pos.Y);
                bool ok = fromOut ? Graph.Connect((OutputPort)from, (InputPort)target) : Graph.ConnectExclusive((OutputPort)target, (InputPort)from);
                if (ok && fromOut && target.Owner is RemoteSenderNode rs) { RenameSender(rs); if (rs.Collapse == 0) rs.Collapse = 1; }
                if (!ok) StatusMessage?.Invoke($"'{sg.Info.Name}' could not be connected.");
            }
            SetSelection(n);
            Changed();
            return n;
        }

        private void FinishWire(OutputPort o, InputPort i, KeyModifiers mods, Compatibility c)
        {
            Snapshot();
            bool was = i.IsConnected, ok;
            if ((mods & KeyModifiers.Control) != 0) ok = Graph.Disconnect(o, i);
            else if ((mods & KeyModifiers.Shift) != 0) ok = Graph.Connect(o, i);
            else ok = Graph.ConnectExclusive(o, i);
            if (!ok && (mods & KeyModifiers.Control) == 0 && i.Owner != o.Owner && Graph.IsDownstream(i.Owner, o.Owner))
                StatusMessage?.Invoke("This connection would create a cycle.");
            else if (ok && c == Compatibility.No) StatusMessage?.Invoke($"Warning: '{o.Name}' ({o.DataType.Name}) does not fit '{i.Name}' ({i.DataType.Name}).");
            if (ok && i.Owner is RemoteSenderNode rs)
            {
                RenameSender(rs);
                if (!was && rs.Collapse == 0) rs.Collapse = 1;
            }
            Changed();
        }

        /// <summary>Auto name of a sender; receivers that used the old auto name follow.</summary>
        private void RenameSender(RemoteSenderNode rs)
        {
            var old = rs.Key;
            if (rs.ApplyAutoKey()) FollowSender(old, rs.Key);
        }

        private void FollowSender(string oldKey, string newKey)
        {
            foreach (var r in Graph.Nodes.OfType<RemoteReceiverNode>().Where(r => RemoteNodeBase.Same(r.Key, oldKey))) r.Key = newKey;
        }

        /// <summary>Replaces the wires of an output by a Remote Sender next to it and one Remote Receiver in front of each target node.</summary>
        public void MakeRemoteConnection(OutputPort o)
        {
            if (o == null || o.Owner is RemoteNodeBase) return;
            Snapshot();
            var src = o.Owner;
            var srcL = LayoutOf(src);
            double sx = srcL.Bounds.Right + 40, sy = src.Y + o.Index * RowH;
            var sender = Graph.Nodes.OfType<RemoteSenderNode>().FirstOrDefault(n => n.Inputs[0].Sources.Contains(o));
            if (sender == null)
            {
                sender = new RemoteSenderNode { Collapse = 1 };
                Graph.Add(sender, Math.Round(sx), Math.Round(sy));
                Graph.Connect(o, sender.Inputs[0]);
                sender.ApplyAutoKey();
            }
            var created = new List<Node> { sender };
            var targets = o.Targets.Where(t => t.Owner != sender).ToList();
            foreach (var g in targets.GroupBy(t => t.Owner))
            {
                int k = 0;
                foreach (var t in g)
                {
                    var rec = new RemoteReceiverNode { Collapse = 1 };
                    Graph.Add(rec, Math.Round(t.Owner.X - 180), Math.Round(t.Owner.Y + HeaderH + t.Index * RowH + k++ * 4));
                    rec.Key = sender.Key;
                    Graph.Disconnect(o, t);
                    Graph.Connect(rec.Outputs[0], t);
                    created.Add(rec);
                }
            }
            if (targets.Count == 0)
            {
                var rec = new RemoteReceiverNode { Collapse = 1 };
                Graph.Add(rec, Math.Round(sx + 200), Math.Round(sy));
                rec.Key = sender.Key;
                created.Add(rec);
            }
            SetSelection(created.ToArray());
            Changed();
        }

        // ------------------------------------------------------------------ inline text editing (text boxes, Params values)

        private TextBox _inline;
        private Rect _inlineRect;

        protected override Size MeasureOverride(Size availableSize)
        {
            _inline?.Measure(_inlineRect.Size);
            return base.MeasureOverride(availableSize);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            _inline?.Arrange(_inlineRect);
            return finalSize;
        }
        private Action<string> _inlineCommit;

        private void OpenInlineEditor(Rect world, string text, bool multiline, Action<string> commit)
        {
            CloseInlineEditor(true);
            var tl = ToScreen(world.TopLeft);
            var box = new TextBox
            {
                Text = text ?? "", AcceptsReturn = multiline, TextWrapping = TextWrapping.Wrap,
                Width = Math.Max(60, world.Width * Zoom), Height = Math.Max(22, world.Height * Zoom), FontSize = Math.Max(9, 11 * Zoom * NodeScale),
                Padding = new Thickness(3, 1), MinHeight = 0,
            };
            ToolTip.SetTip(box, multiline ? "Ctrl+Enter or click outside = apply, Esc = cancel" : "Enter = apply, Esc = cancel");
            _inlineRect = new Rect(tl.X, tl.Y, box.Width, box.Height);
            box.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Escape) { CloseInlineEditor(false); e.Handled = true; }
                else if (e.Key == Key.Enter && (!multiline || (e.KeyModifiers & KeyModifiers.Control) != 0)) { CloseInlineEditor(true); e.Handled = true; }
            };
            box.LostFocus += (s, e) => { if (_inline == box) CloseInlineEditor(true); };
            _inline = box;
            _inlineCommit = commit;
            VisualChildren.Add(box);
            LogicalChildren.Add(box);
            InvalidateArrange();
            Dispatcher.UIThread.Post(() => { box.Focus(); if (multiline) box.CaretIndex = box.Text.Length; else box.SelectAll(); });
        }

        private void CloseInlineEditor(bool apply)
        {
            var box = _inline;
            if (box == null) return;
            var commit = _inlineCommit;
            _inline = null; _inlineCommit = null;
            VisualChildren.Remove(box);
            LogicalChildren.Remove(box);
            if (apply) commit?.Invoke((box.Text ?? "").Replace("\r\n", "\n"));
            Focus();
        }

        private void ShowContextMenu(Point world)
        {
            var menu = new ContextMenu();
            var port = HoverPort(world);
            var node = HitNode(world)?.Node;
            var grpHit = port == null && node == null ? HitGroupTitle(world) : null;
            MenuItem parent = null;     // submenu that Item/Check fill at the moment (null = the context menu itself)
            void Item(string header, Action a, bool enabled = true)
            {
                var mi = new MenuItem { Header = header, IsEnabled = enabled };
                mi.Click += (s, e) => a();
                if (parent != null) parent.Items.Add(mi); else menu.Items.Add(mi);
            }
            void Sub(string header, Action fill)
            {
                var m = new MenuItem { Header = header };
                var outer = parent;
                parent = m; fill(); parent = outer;
                if (m.Items.Count > 0) (outer != null ? outer.Items : menu.Items).Add(m);
            }
            void Check(string header, bool on, Action a) => Item((on ? "✓ " : "   ") + header, a);
            if (grpHit != null)
            {
                FillGroupMenu(grpHit, menu);
                menu.Open(this);
                return;
            }

            // data tree modifiers of a port: collapse or separate, plus compact and reverse (each switches on/off)
            void ModifierItems(PortModifier cur, Action<PortModifier> set)
            {
                var active = string.Join(", ", new[] { PortModifier.Collapse, PortModifier.Separate, PortModifier.Compact, PortModifier.Reverse }.Where(f => (cur & f) != 0));
                Sub(active.Length == 0 ? "Data tree" : $"✓ Data tree: {active}", () =>
                {
                    foreach (var (flag, text) in new[] { (PortModifier.Collapse, "Collapse – one list"), (PortModifier.Separate, "Separate – one branch per item"),
                                                         (PortModifier.Compact, "Compact paths"), (PortModifier.Reverse, "Reverse lists") })
                    {
                        var f = flag;
                        bool on = (cur & f) != 0;
                        Item((on ? "✓ " : "   ") + text, () =>
                        {
                            var m = on ? cur & ~f : cur | f;
                            if (!on && f == PortModifier.Collapse) m &= ~PortModifier.Separate;
                            if (!on && f == PortModifier.Separate) m &= ~PortModifier.Collapse;
                            set(m);
                        });
                    }
                    Item("   No modifier", () => set(PortModifier.None), cur != PortModifier.None);
                });
            }

            // expression applied to every item of a port (x = the item)
            void ExpressionItem(string cur, Action<string> set)
            {
                Item((string.IsNullOrEmpty(cur) ? "Expression…" : $"✓ Expression: {cur}…"), () => EditTextRequested?.Invoke(
                    "Expression for every item, x = the item (e.g. x - 1, x * 2, round(x)); empty = none", cur ?? "", s =>
                    {
                        var e = string.IsNullOrWhiteSpace(s) ? null : s.Trim();
                        if (e != null)
                            try { Parametrus.Core.Data.ExpressionEvaluator.Evaluate(e, new Dictionary<string, double> { ["x"] = 1 }); }
                            catch (Exception ex) { StatusMessage?.Invoke($"Expression not valid: {ex.Message}"); return; }
                        set(e);
                    }));
                if (!string.IsNullOrEmpty(cur)) Item("No expression", () => set(null));
            }

            if (port != null)
            {
                var pp = port;
                Item($"Rename '{pp.DisplayName}'…", () => EditTextRequested?.Invoke($"Name of {(pp is InputPort ? "input" : "output")} '{pp.Name}' (empty = original name)", pp.Label ?? "",
                    s => { Snapshot(); pp.Label = string.IsNullOrWhiteSpace(s) || s.Trim() == pp.Name ? null : s.Trim(); Changed(false); }));
            }
            if (port is InputPort ip)
            {
                Item($"Set value of '{ip.Name}'…", () => EditTextRequested?.Invoke($"{ip.Owner.DisplayName} › {ip.Name} (one value per line)",
                    ip.PersistentData == null ? "" : string.Join("\n", ip.PersistentData.AllData().Select(DisplayFormatter.Format)),
                    txt => SetStoredValues(ip, txt)));
                Sub("Value", () =>
                {
                    Item("Clear value", () => { Snapshot(); ip.PersistentData = new DataTree(); ip.Owner.Expire(); Changed(); }, ip.PersistentData != null && !ip.PersistentData.IsEmpty);
                    Item("Reset to default", () => { Snapshot(); ip.PersistentData = ip.DefaultValue != null ? DataTree.FromItem(ip.DefaultValue) : new DataTree(); ip.Owner.Expire(); Changed(); });
                    Item("Store current data as value", () => { Snapshot(); ip.PersistentData = ip.CollectedData?.Duplicate() ?? new DataTree(); ip.Owner.Expire(); Changed(); }, ip.IsConnected && ip.CollectedData != null && !ip.CollectedData.IsEmpty);
                });
                var wd = new MenuItem { Header = "Wires" };
                foreach (WireDisplay w in Enum.GetValues(typeof(WireDisplay)))
                {
                    var ww = w;
                    var mi = new MenuItem { Header = (ip.WireDisplay == w ? "● " : "   ") + w };
                    mi.Click += (s2, e2) => { Snapshot(); ip.WireDisplay = ww; Changed(false); };
                    wd.Items.Add(mi);
                }
                menu.Items.Add(wd);
                Item("Disconnect", () => { Snapshot(); Graph.DisconnectAll(ip); Changed(); }, ip.IsConnected);
                ModifierItems(ip.Modifier, m => { Snapshot(); ip.SetModifier(m); ip.Owner.Expire(); Changed(); });
                ExpressionItem(ip.Expression, e => { Snapshot(); ip.SetExpression(e); Changed(); });
            }
            else if (port is OutputPort op)
            {
                Item("Make remote connection", () => MakeRemoteConnection(op), !(op.Owner is RemoteNodeBase));
                Item("Copy data as text", () => TopLevel.GetTopLevel(this)?.Clipboard?.SetTextAsync(op.Data?.ToDisplayString(10000, 10000) ?? ""));
                Item("Disconnect all", () => { Snapshot(); Graph.DisconnectAll(op); Changed(); }, Graph.Wires.Any(w => w.Source == op));
                ModifierItems(op.Modifier, m => { Snapshot(); op.SetModifier(m); op.Owner.Expire(); Changed(); });
                ExpressionItem(op.Expression, e => { Snapshot(); op.SetExpression(e); Changed(); });
            }
            else if (node != null)
            {
                if (!Selection.Contains(node)) SetSelection(node);
                var targets = Selection.ToList();
                var many = targets.Count > 1 ? $" ({targets.Count} nodes)" : "";
                menu.Items.Add(new MenuItem { Header = $"{node.Info?.Name}  ({node.Info?.Id})", IsEnabled = false });
                menu.Items.Add(new Separator());
                Item("Rename…  (F2)", () => RenameNode(node));
                var edit = EditAction(node);
                if (edit != null) Item(node is ScriptNodeBase ? "Edit code…" : node is ComponentNode ? "Edit custom node…" : "Edit…", edit);
                if (node is ScriptNodeBase sn && sn.Blocked)
                    Item("Allow this script to run", () => { sn.Blocked = false; sn.Expire(); RequestSolve(); InvalidateVisual(); });
                menu.Items.Add(new Separator());
                Check("Enabled" + many + "  (Ctrl+E)", node.Enabled, () => SetEnabled(targets, !node.Enabled));
                Check("Preview" + many + "  (Ctrl+H)", node.Preview, () => SetPreview(targets, !node.Preview));
                if (node is PanelNode pn0) Check("Whole text as one item", pn0.Multiline, () => { Snapshot(); pn0.Multiline = !pn0.Multiline; pn0.Expire(); Changed(); });
                if (node is IVariableInputs vi)
                {
                    Item("Add input", () => { Snapshot(); node.AddVariableInput(); Changed(); }, node.Inputs.Count < vi.MaxInputs);
                    Item("Remove last input", () => { Snapshot(); node.RemoveVariableInput(node.Inputs.Count - 1); Changed(); }, node.Inputs.Count > vi.MinInputs);
                }
                Sub("Appearance", () =>
                {
                    parent.Items.Add(PreviewColorMenu(node, targets, many));
                    var size = new MenuItem { Header = "Size" + many };
                    foreach (var (lvl, name) in new[] { (0, "Full"), (1, "Compact – symbol and name"), (2, "Symbol only") })
                    {
                        var lv = lvl;
                        var mi = new MenuItem { Header = (node.Collapse == lv ? "● " : "   ") + name };
                        mi.Click += (s2, e2) => { Snapshot(); foreach (var t in targets) t.Collapse = lv; Changed(false); };
                        size.Items.Add(mi);
                    }
                    parent.Items.Add(size);
                });
                var lacing = new MenuItem { Header = "Matching" };
                foreach (Lacing la in Enum.GetValues(typeof(Lacing)))
                {
                    var ll = la;
                    var label = la == Lacing.RepeatLast ? "Repeat last item (default)" : la == Lacing.Truncate ? "Stop at shortest input" : "All combinations";
                    var mi = new MenuItem { Header = (node.Lacing == la ? "● " : "   ") + label };
                    mi.Click += (s2, e2) => { Snapshot(); foreach (var t in targets) { t.Lacing = ll; t.Expire(); } Changed(); };
                    lacing.Items.Add(mi);
                }
                menu.Items.Add(lacing);
                if (!(node is RemoteNodeBase) && node.Outputs.Count > 0)
                {
                    if (node.Outputs.Count == 1) Item("Make remote connection", () => MakeRemoteConnection(node.Outputs[0]));
                    else Sub("Make remote connection", () => { foreach (var o in node.Outputs) { var oo = o; Item(o.Name, () => MakeRemoteConnection(oo)); } });
                }
                menu.Items.Add(new Separator());
                Item("Duplicate", Duplicate);
                Item("Delete", DeleteSelection);
                menu.Items.Add(new Separator());
                menu.Items.Add(AlignMenu());
                Sub("Group", () =>
                {
                    Item("Group selection…  (Ctrl+G)", GroupSelection);
                    var grpOf = Graph.GroupOf(node);
                    if (grpOf != null) Item($"Remove from group '{grpOf.Name}'", () => { Snapshot(); grpOf.Members.Remove(node.Id); Graph.Groups.RemoveAll(x => x.Members.Count == 0); Changed(false); });
                });
                Sub("Custom node", () =>
                {
                    Item("Create from selection…  (Ctrl+Shift+G)", () => { if (TopLevel.GetTopLevel(this) is Window w) _ = ComponentEditing.CreateFromSelection(w, this); });
                    if (node is ComponentNode cn) Item("Unpack (replace by its content)", () => Unpack(cn));
                });
                if (CanOpenAsScript(node))
                    Item("Open as editable C# script…", () => OpenAsScript(node));
                if (node is INodeCommands nc)
                {
                    var cmds = nc.GetCommands().ToList();
                    if (cmds.Count > 0) menu.Items.Add(new Separator());
                    // commands of one host program ("Blender: …") share a submenu with its name
                    foreach (var byHost in cmds.GroupBy(c => Parametrus.Core.Hosting.Hosts.Active.FirstOrDefault(h => c.Name.StartsWith(h.Name + ": ", StringComparison.Ordinal))?.Name))
                    {
                        void Add(string header, NodeCommand cmd) => Item(header, () => { Snapshot(); cmd.Execute(); Changed(); });
                        if (byHost.Key == null) foreach (var c in byHost) Add(c.Name, c);
                        else Sub(byHost.Key, () => { foreach (var c in byHost) Add(c.Name.Substring(byHost.Key.Length + 2), c); });
                    }
                }
                menu.Items.Add(new Separator());
                Item("Recompute this node", () => { node.Expire(); SolveNow(); });
            }
            else
            {
                Item("Add node…", () => AddNodeRequested?.Invoke(world));
                Item("Zoom to fit", ZoomToFit);
                if (!SolveDisabled)
                {
                    menu.Items.Add(new Separator());
                    Check("Automatic solving", AutoSolve, () => { SetAutoSolve(!AutoSolve); StatusMessage?.Invoke($"Automatic solving {(AutoSolve ? "on" : "off")}"); });
                    if (!AutoSolve) Item("Solve now  (F5)", () => Recompute());
                }
            }
            menu.Open(this);
        }
    }
}
