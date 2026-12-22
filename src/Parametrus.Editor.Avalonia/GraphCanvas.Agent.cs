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
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Parametrus.Core.Graph;
using Parametrus.Core.Serialization;

namespace Parametrus.Editor.Avalonia
{
    /// <summary>
    /// What an AI agent sees of the canvas: the sizes of the nodes and a picture of the graph. Both work on an extra canvas that is
    /// never shown, so the user's view, selection and graph stay untouched; nothing is solved.
    /// </summary>
    public sealed partial class GraphCanvas
    {
        /// <summary>Number tags drawn on the nodes of an agent picture.</summary>
        private Dictionary<Node, int> _tags;

        /// <summary>A hidden canvas on the open graph (<paramref name="text"/> null) or on the graph in <paramref name="text"/>.</summary>
        private GraphCanvas Offscreen(string text)
        {
            var c = new GraphCanvas { SolveDisabled = true };
            c.Graph = text == null ? Graph : GraphSerializer.Deserialize(text).Graph;
            foreach (var n in c.Graph.Nodes)
                if (_optionalOpen.Any(o => o.Id == n.Id)) c._optionalOpen.Add(n);
            return c;
        }

        /// <summary>Size of every node as drawn (world units, the same as node positions).</summary>
        public JsonObject AgentLayout(string text)
        {
            var c = Offscreen(text);
            var sizes = new JsonObject();
            foreach (var n in c.Graph.Nodes)
            {
                var b = c.LayoutOf(n).Bounds;
                sizes[n.Id.ToString()] = new JsonArray(Math.Round(b.Width, 1), Math.Round(b.Height, 1));
            }
            return new JsonObject { ["sizes"] = sizes };
        }

        /// <summary>
        /// PNG of the graph or of the nodes in request["nodes"]. Request: text?, nodes?, numbers (default true), max_width (1600).
        /// </summary>
        public JsonObject AgentImage(JsonObject request)
        {
            var c = Offscreen((string)request["text"]);
            var wanted = (request["nodes"] as JsonArray)?.Select(x => Guid.TryParse((string)x, out var g) ? g : Guid.Empty).ToHashSet();
            var nodes = c.Graph.Nodes.Where(n => wanted == null || wanted.Contains(n.Id)).ToList();
            if (nodes.Count == 0) return new JsonObject { ["error"] = "The graph is empty.", ["png"] = null };

            var r = nodes.Select(n => c.LayoutOf(n).Bounds).Aggregate((a, b) => a.Union(b)).Inflate(30);
            // group titles of completely shown groups belong to the picture
            r = new Rect(r.X, r.Y - GroupPad - 26, r.Width, r.Height + GroupPad + 26);
            int max = Math.Max(400, Math.Min(2400, request["max_width"]?.GetValue<int>() ?? 1600));
            double z = Math.Max(0.02, Math.Min(1.5, Math.Min(max / r.Width, max / r.Height)));
            var size = new PixelSize(Math.Max(200, (int)Math.Ceiling(r.Width * z)), Math.Max(150, (int)Math.Ceiling(r.Height * z)));

            var legend = new JsonArray();
            if (request["numbers"]?.GetValue<bool>() != false)
            {
                c._tags = new Dictionary<Node, int>();
                foreach (var n in nodes.OrderBy(n => n.X).ThenBy(n => n.Y))
                {
                    int k = c._tags.Count + 1;
                    c._tags[n] = k;
                    legend.Add($"{k} = {n.DisplayName} [{n.Id}]");
                }
            }
            c.Measure(new Size(size.Width, size.Height));
            c.Arrange(new Rect(0, 0, size.Width, size.Height));
            c._view = Matrix.CreateTranslation(-r.X, -r.Y) * Matrix.CreateScale(z, z) *
                      Matrix.CreateTranslation((size.Width - r.Width * z) / 2, (size.Height - r.Height * z) / 2);
            using (var bmp = new RenderTargetBitmap(size, new Vector(96, 96)))
            using (var ms = new MemoryStream())
            {
                bmp.Render(c);
                bmp.Save(ms);
                return new JsonObject
                {
                    ["png"] = Convert.ToBase64String(ms.ToArray()), ["width"] = size.Width, ["height"] = size.Height,
                    ["scale"] = Math.Round(z, 3), ["legend"] = legend,
                };
            }
        }

        private void DrawTags(DrawingContext ctx, Dictionary<Node, NodeLayout> layouts)
        {
            // at least 11 px on the picture, however small the graph is drawn
            double size = Math.Max(11, 11 / Math.Max(Zoom, 0.02) * 0.9);
            var back = new SolidColorBrush(Color.FromRgb(0xFF, 0xD5, 0x4F));
            foreach (var t in _tags)
            {
                if (!layouts.TryGetValue(t.Key, out var l)) continue;
                var text = Txt(t.Value.ToString(), size, Brushes.Black, FontWeight.Bold);
                var box = new Rect(l.Bounds.X - 4, l.Bounds.Y - text.Height * 0.7, text.Width + 6, text.Height);
                ctx.DrawRectangle(back, null, box, 3, 3);
                ctx.DrawText(text, new Point(box.X + 3, box.Y));
            }
        }
    }
}
