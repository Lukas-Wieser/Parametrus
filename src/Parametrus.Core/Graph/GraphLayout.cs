// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Linq;

namespace Parametrus.Core.Graph
{
    /// <summary>Rectangle of a node on the canvas (world units, as stored in x/y).</summary>
    public sealed class LayoutBox
    {
        public string Id;
        public double X, Y, W, H;
        /// <summary>Name of the group the node belongs to (null = none).</summary>
        public string Group;
        public double Right => X + W;
        public double Bottom => Y + H;
    }

    /// <summary>A wire between two boxes (indexes), with the indexes of the connected ports.</summary>
    public readonly struct LayoutEdge
    {
        public readonly int From, To, FromPort, ToPort;
        public LayoutEdge(int from, int to, int fromPort = 0, int toPort = 0) { From = from; To = to; FromPort = fromPort; ToPort = toPort; }
        public LayoutEdge Between(int from, int to) => new LayoutEdge(from, to, FromPort, ToPort);
    }

    /// <summary>
    /// Automatic arrangement of a node graph: columns from left to right along the wires, groups kept together as blocks, unrelated
    /// parts below each other. Also reports layout problems (overlaps, wires running backwards). Pure geometry, no UI.
    /// </summary>
    public static class GraphLayout
    {
        /// <summary>Space between a group frame and its members, and the height of its title bar (as the editor draws them).</summary>
        public const double GroupPad = 14, GroupTitle = 22;

        /// <summary>
        /// New positions (top left) for all boxes. <paramref name="edges"/> are (source, target) indexes into <paramref name="boxes"/>
        /// with the port indexes, which decide the order of nodes that feed the same node. Nodes without such an order keep their
        /// top-to-bottom order. Columns that would make the drawing much taller than <paramref name="aspect"/> (width / height) are
        /// spread over several columns. The top left corner of the arrangement stays where it was.
        /// </summary>
        public static Dictionary<string, (double X, double Y)> Arrange(IReadOnlyList<LayoutBox> boxes, IEnumerable<LayoutEdge> edges, double gapX = 70, double gapY = 24, double aspect = 1.7)
        {
            var result = new Dictionary<string, (double X, double Y)>(StringComparer.OrdinalIgnoreCase);
            if (boxes.Count == 0) return result;
            var wires = edges.Where(e => e.From != e.To).ToList();

            // one block per group, one per ungrouped node
            var blockOf = new int[boxes.Count];
            var blocks = new List<List<int>>();
            var byGroup = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < boxes.Count; i++)
            {
                var g = boxes[i].Group;
                if (g == null || !byGroup.TryGetValue(g, out var b))
                {
                    b = blocks.Count;
                    blocks.Add(new List<int>());
                    if (g != null) byGroup[g] = b;
                }
                blockOf[i] = b;
                blocks[b].Add(i);
            }

            var inner = new (double X, double Y)[boxes.Count];
            var size = new (double W, double H)[blocks.Count];
            for (int b = 0; b < blocks.Count; b++)
            {
                var members = blocks[b];
                var local = members.Select((m, k) => (m, k)).ToDictionary(t => t.m, t => t.k);
                var sub = wires.Where(e => blockOf[e.From] == b && blockOf[e.To] == b).Select(e => e.Between(local[e.From], local[e.To])).ToList();
                var pos = Components(members.Select(m => (boxes[m].W, boxes[m].H)).ToList(), members.Select(m => boxes[m].Y).ToList(), sub, gapX, gapY, aspect);
                bool grouped = boxes[members[0]].Group != null;
                double padX = grouped ? GroupPad : 0, padTop = grouped ? GroupPad + GroupTitle : 0, padBottom = grouped ? GroupPad : 0;
                double w = 0, h = 0;
                for (int k = 0; k < members.Count; k++)
                {
                    inner[members[k]] = (pos[k].X + padX, pos[k].Y + padTop);
                    w = Math.Max(w, pos[k].X + boxes[members[k]].W);
                    h = Math.Max(h, pos[k].Y + boxes[members[k]].H);
                }
                size[b] = (w + 2 * padX, h + padTop + padBottom);
            }

            var outer = wires.Where(e => blockOf[e.From] != blockOf[e.To]).Select(e => e.Between(blockOf[e.From], blockOf[e.To])).ToList();
            var at = Components(size.ToList(), blocks.Select(m => m.Min(i => boxes[i].Y)).ToList(), outer, gapX + 10, gapY + 16, aspect);

            double x0 = Math.Round(boxes.Min(b => b.X)), y0 = Math.Round(boxes.Min(b => b.Y));
            bool anyGroup = byGroup.Count > 0;
            for (int i = 0; i < boxes.Count; i++)
            {
                var p = at[blockOf[i]];
                result[boxes[i].Id] = (x0 + Math.Round(p.X + inner[i].X - (anyGroup ? GroupPad : 0)),
                                       y0 + Math.Round(p.Y + inner[i].Y - (anyGroup ? GroupPad + GroupTitle : 0)));
            }
            return result;
        }

        /// <summary>Lays out every connected part on its own, the parts below each other; single unwired boxes end up in one row at the bottom.</summary>
        private static (double X, double Y)[] Components(IReadOnlyList<(double W, double H)> size, IReadOnlyList<double> oldY, IReadOnlyList<LayoutEdge> edges, double gapX, double gapY, double aspect)
        {
            int n = size.Count;
            var parent = Enumerable.Range(0, n).ToArray();
            int Root(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
            foreach (var e in edges) parent[Root(e.From)] = Root(e.To);
            var comps = Enumerable.Range(0, n).GroupBy(Root).Select(g => g.ToList()).OrderBy(c => c.Count == 1).ThenBy(c => c[0]).ToList();

            var res = new (double X, double Y)[n];
            double y = 0, rowX = 0, rowH = 0;
            double maxW = 0;
            foreach (var c in comps)
            {
                if (c.Count == 1 && comps.Count > 1)
                {
                    var (w, h) = size[c[0]];
                    if (rowX > 0 && rowX + w > Math.Max(maxW, 900)) { y += rowH + gapY; rowX = 0; rowH = 0; }
                    res[c[0]] = (rowX, y);
                    rowX += w + gapX;
                    rowH = Math.Max(rowH, h);
                    continue;
                }
                var index = c.Select((m, k) => (m, k)).ToDictionary(t => t.m, t => t.k);
                var pos = Layered(c.Select(m => size[m]).ToList(), c.Select(m => oldY[m]).ToList(),
                    edges.Where(e => index.ContainsKey(e.From)).Select(e => e.Between(index[e.From], index[e.To])).ToList(), gapX, gapY, aspect);
                double bottom = 0;
                for (int k = 0; k < c.Count; k++)
                {
                    res[c[k]] = (pos[k].X, pos[k].Y + y);
                    bottom = Math.Max(bottom, pos[k].Y + size[c[k]].H);
                    maxW = Math.Max(maxW, pos[k].X + size[c[k]].W);
                }
                y += bottom + gapY * 3;
            }
            return res;
        }

        /// <summary>
        /// Columns along the wires. Tries several limits for the height of a column and keeps the layout that fits best into a
        /// view of the wanted shape (the one that stays largest when the whole drawing is shown).
        /// </summary>
        private static (double X, double Y)[] Layered(IReadOnlyList<(double W, double H)> size, IReadOnlyList<double> oldY, IReadOnlyList<LayoutEdge> edges,
            double gapX, double gapY, double aspect)
        {
            double Score((double X, double Y)[] p) => Math.Max(
                Enumerable.Range(0, p.Length).Max(i => p[i].X + size[i].W) / aspect,
                Enumerable.Range(0, p.Length).Max(i => p[i].Y + size[i].H));

            var best = Columns(size, oldY, edges, gapX, gapY, double.PositiveInfinity);
            double score = Score(best);
            double tallest = size.Max(s => s.H), all = size.Sum(s => s.H + gapY);
            for (double limit = Math.Max(tallest, 300); limit < all; limit *= 1.15)
            {
                var p = Columns(size, oldY, edges, gapX, gapY, limit);
                double s = Score(p);
                if (s < score * 0.97) { best = p; score = s; }     // splitting columns has to be worth it
            }
            return best;
        }

        private static (double X, double Y)[] Columns(IReadOnlyList<(double W, double H)> size, IReadOnlyList<double> oldY, IReadOnlyList<LayoutEdge> edges,
            double gapX, double gapY, double maxColumn)
        {
            int n = size.Count;
            var succ = Enumerable.Range(0, n).Select(_ => new List<int>()).ToArray();
            var pred = Enumerable.Range(0, n).Select(_ => new List<int>()).ToArray();
            foreach (var (a, b) in edges.Select(e => (e.From, e.To)).Distinct()) succ[a].Add(b);

            // depth first: drop edges that close a cycle, get a topological order
            var state = new int[n];
            var order = new List<int>();
            void Visit(int i)
            {
                state[i] = 1;
                foreach (var s in succ[i].ToList())
                {
                    if (state[s] == 1) succ[i].Remove(s);
                    else if (state[s] == 0) Visit(s);
                }
                state[i] = 2;
                order.Add(i);
            }
            var hasPred = new HashSet<int>(edges.Select(e => e.To));
            foreach (var i in Enumerable.Range(0, n).OrderBy(i => hasPred.Contains(i)).ThenBy(i => i)) if (state[i] == 0) Visit(i);
            order.Reverse();
            for (int i = 0; i < n; i++) foreach (var s in succ[i]) pred[s].Add(i);

            // column = longest path from a source; then every node moves right next to its first consumer (sliders sit where they are used)
            var rank = new int[n];
            foreach (var i in order) foreach (var s in succ[i]) rank[s] = Math.Max(rank[s], rank[i] + 1);
            foreach (var i in Enumerable.Reverse(order)) if (succ[i].Count > 0) rank[i] = Math.Max(rank[i], succ[i].Min(s => rank[s]) - 1);
            if (!double.IsPositiveInfinity(maxColumn)) rank = Limited(size, succ, pred, edges, rank, gapY, maxColumn);

            var layers = Enumerable.Range(0, rank.Max() + 1).Select(r => order.Where(i => rank[i] == r).OrderBy(i => oldY[i]).ThenBy(i => i).ToList()).ToArray();
            // position of the connected port inside the neighbour (0..1), so that nodes feeding one node follow its port order
            var portIn = edges.GroupBy(e => (e.From, e.To)).ToDictionary(g => g.Key, g => Math.Min(0.999, g.Min(e => e.ToPort) / 100.0));
            var portOut = edges.GroupBy(e => (e.From, e.To)).ToDictionary(g => g.Key, g => Math.Min(0.999, g.Min(e => e.FromPort) / 100.0));

            // fewer crossings: sort by the mean position of the neighbours, alternating directions
            var slot = new double[n];
            void Index(List<int> l) { for (int k = 0; k < l.Count; k++) slot[l[k]] = k; }
            foreach (var l in layers) Index(l);
            for (int it = 0; it < 6; it++)
            {
                bool down = it % 2 == 0;
                foreach (var l in down ? layers : Enumerable.Reverse(layers))
                {
                    var key = l.ToDictionary(i => i, i =>
                    {
                        var nb = down ? pred[i] : succ[i];
                        return nb.Count == 0 ? slot[i] : nb.Average(j => slot[j] + (down ? portOut[(j, i)] : portIn[(i, j)]));
                    });
                    var sorted = l.OrderBy(i => key[i]).ThenBy(i => slot[i]).ToList();
                    l.Clear();
                    l.AddRange(sorted);
                    Index(l);
                }
            }

            var x = new double[layers.Length];
            for (int r = 1; r < layers.Length; r++) x[r] = x[r - 1] + (layers[r - 1].Count == 0 ? 0 : layers[r - 1].Max(i => size[i].W)) + gapX;

            var y = new double[n];
            foreach (var l in layers) { double at = 0; foreach (var i in l) { y[i] = at; at += size[i].H + gapY; } }
            // pull every column towards its neighbours, keeping the order and the minimum gap
            for (int it = 0; it < 8; it++)
            {
                bool down = it % 2 == 0;
                foreach (var l in down ? layers : Enumerable.Reverse(layers))
                {
                    var want = l.Select(i =>
                    {
                        var nb = down ? pred[i] : succ[i];
                        if (nb.Count == 0) nb = down ? succ[i] : pred[i];
                        return nb.Count == 0 ? y[i] : nb.Average(j => y[j] + size[j].H / 2) - size[i].H / 2;
                    }).ToList();
                    double at = double.NegativeInfinity, shift = 0;
                    for (int k = 0; k < l.Count; k++)
                    {
                        y[l[k]] = Math.Max(want[k], at);
                        at = y[l[k]] + size[l[k]].H + gapY;
                        shift += want[k] - y[l[k]];
                    }
                    if (l.Count > 0) { shift /= l.Count; foreach (var i in l) y[i] += shift; }
                }
            }
            double top = y.Min();
            return Enumerable.Range(0, n).Select(i => (x[rank[i]], y[i] - top)).ToArray();
        }

        /// <summary>
        /// Columns of limited height, filled from the right: a node goes left of everything it feeds, into the first column from
        /// there that still has room. Nodes that feed the same node are taken one after the other (in port order).
        /// </summary>
        private static int[] Limited(IReadOnlyList<(double W, double H)> size, List<int>[] succ, List<int>[] pred, IReadOnlyList<LayoutEdge> edges,
            int[] natural, double gapY, double maxColumn)
        {
            int n = size.Count, last = natural.Max();
            var port = edges.GroupBy(e => (e.From, e.To)).ToDictionary(g => g.Key, g => g.Min(e => e.ToPort));
            var depth = new int[n];                              // columns counted from the right
            var height = new Dictionary<int, double>();
            var open = succ.Select(s => s.Count).ToArray();
            var placed = new int[n];                             // when a node was placed
            var ready = Enumerable.Range(0, n).Where(i => open[i] == 0).ToList();
            int count = 0;
            while (ready.Count > 0)
            {
                int Consumer(int i) => succ[i].Count == 0 ? -1 : succ[i].Min(s => placed[s]);
                int i0 = ready.OrderByDescending(i => natural[i]).ThenBy(Consumer)
                    .ThenBy(i => succ[i].Count == 0 ? 0 : port[(i, succ[i].OrderBy(s => placed[s]).First())]).ThenBy(i => i).First();
                ready.Remove(i0);
                int d = succ[i0].Count == 0 ? last - natural[i0] : succ[i0].Max(s => depth[s]) + 1;
                while (height.TryGetValue(d, out var h) && h + size[i0].H > maxColumn) d++;
                depth[i0] = d;
                height[d] = (height.TryGetValue(d, out var used) ? used : 0) + size[i0].H + gapY;
                placed[i0] = count++;
                foreach (var p in pred[i0]) if (--open[p] == 0) ready.Add(p);
            }
            // left to right again, without empty columns
            var columns = depth.Distinct().OrderByDescending(d => d).ToList();
            return depth.Select(d => columns.IndexOf(d)).ToArray();
        }

        /// <summary>Frame of a group around its members (null when it has none).</summary>
        public static LayoutBox GroupFrame(string name, IEnumerable<LayoutBox> members)
        {
            var m = members.ToList();
            if (m.Count == 0) return null;
            double x = m.Min(b => b.X) - GroupPad, y = m.Min(b => b.Y) - GroupPad - GroupTitle;
            return new LayoutBox { Id = name, X = x, Y = y, W = m.Max(b => b.Right) + GroupPad - x, H = m.Max(b => b.Bottom) + GroupPad - y };
        }

        public static bool Overlap(LayoutBox a, LayoutBox b) => a.X < b.Right - 1 && b.X < a.Right - 1 && a.Y < b.Bottom - 1 && b.Y < a.Bottom - 1;

        /// <summary>Pairs of boxes that cover each other.</summary>
        public static List<(LayoutBox A, LayoutBox B)> Overlaps(IReadOnlyList<LayoutBox> boxes)
        {
            var res = new List<(LayoutBox, LayoutBox)>();
            var sorted = boxes.OrderBy(b => b.X).ToList();
            for (int i = 0; i < sorted.Count; i++)
                for (int j = i + 1; j < sorted.Count && sorted[j].X < sorted[i].Right; j++)
                    if (Overlap(sorted[i], sorted[j])) res.Add((sorted[i], sorted[j]));
            return res;
        }
    }

    /// <summary>
    /// Approximate node sizes for use without a running editor (the editor measures them exactly). Mirrors the layout of the editor
    /// canvas with an average character width and the default UI sizes.
    /// </summary>
    public static class NodeSizeEstimator
    {
        private const double Scale = 1.15, HeaderH = 22, RowH = 18, MinW = 130;

        public static (double W, double H) Estimate(Node n)
        {
            double title = (n.DisplayName ?? "").Length * 6.8;
            if (n.Collapse > 0)
                return ((n.Collapse >= 2 ? 30 : Math.Min(170, title) + 36) * Scale, HeaderH * Scale);
            double w = Math.Max(MinW, title + 44);
            if (n is Parametrus.Core.Nodes.PanelNode p)
                return (Math.Max(w, p.BoxWidth + 16) * Scale, (HeaderH + Math.Max(28, p.BoxHeight) + 6) * Scale);
            double inW = n.Inputs.Count == 0 ? 0 : n.Inputs.Max(x => (x.DisplayName ?? "").Length * 5.8) + 18;
            double outW = n.Outputs.Count == 0 ? 0 : n.Outputs.Max(x => (x.DisplayName ?? "").Length * 5.8) + 18;
            w = Math.Max(w, inW + outW + 40);
            int optional = n.Inputs.Count(x => !x.IsRequired && !x.IsConnected && (x.PersistentData == null || x.PersistentData.IsEmpty));
            int ins = optional >= 3 ? n.Inputs.Count - optional + 1 : n.Inputs.Count;
            double h = HeaderH + Math.Max(1, Math.Max(ins, n.Outputs.Count)) * RowH + 6;
            var id = n.Info?.Id ?? "";
            if (id.StartsWith("core.input.", StringComparison.Ordinal)) h += 26;
            if (n is Parametrus.Core.Hosting.MultiHostNode) h += 24;
            return (w * Scale, h * Scale);
        }
    }
}
