// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Parametrus.Cli;
using Parametrus.Core.Graph;
using Parametrus.Core.Nodes;

namespace Parametrus.Agent
{
    /// <summary>Geometry of a .prmtrs document: node boxes, group frames, wires as edges and the layout problems.</summary>
    internal static class LayoutInfo
    {
        private const int MaxListed = 15;

        /// <summary>One box per node in document order; sizes from the editor where given, else estimated.</summary>
        public static List<LayoutBox> Boxes(JsonObject doc, ValidationResult res, Dictionary<string, (double W, double H)> sizes)
        {
            var group = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var g in (doc["groups"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                foreach (var m in g["members"] as JsonArray ?? new JsonArray())
                {
                    var id = (string)m;
                    if (id != null && !group.ContainsKey(id)) group[id] = (string)g["id"] ?? (string)g["name"];
                }
            var list = new List<LayoutBox>();
            foreach (var n in (doc["nodes"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                var id = (string)n["id"];
                if (id == null) continue;
                (double W, double H) s = (170, 80);
                if (sizes != null && sizes.TryGetValue(id, out var exact)) s = exact;
                else if (res.NodesById.TryGetValue(id, out var node)) s = NodeSizeEstimator.Estimate(node);
                list.Add(new LayoutBox { Id = id, X = Number(n["x"]), Y = Number(n["y"]), W = s.W, H = s.H, Group = group.TryGetValue(id, out var gr) ? gr : null });
            }
            return list;
        }

        private static double Number(JsonNode v) => v is JsonValue j && (j.TryGetValue<double>(out var d) || (d = j.TryGetValue<int>(out var i) ? i : 0) != 0) ? d : 0;

        /// <summary>Wires (and sender -> receiver links by name) between the given boxes, as index pairs.</summary>
        public static List<LayoutEdge> Edges(JsonObject doc, ValidationResult res, IReadOnlyList<LayoutBox> boxes)
        {
            var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < boxes.Count; i++) index[boxes[i].Id] = i;
            var edges = new List<LayoutEdge>();
            foreach (var w in (doc["wires"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                if (index.TryGetValue((string)w["from"] ?? "", out var f) && index.TryGetValue((string)w["to"] ?? "", out var t))
                    edges.Add(new LayoutEdge(f, t, (int)Number(w["output"]), (int)Number(w["input"])));
            var remote = res.NodesById.Where(kv => index.ContainsKey(kv.Key)).ToList();
            foreach (var s in remote.Where(kv => kv.Value is RemoteSenderNode))
                foreach (var r in remote.Where(kv => kv.Value is RemoteReceiverNode))
                    if (RemoteNodeBase.Same(((RemoteNodeBase)s.Value).Key, ((RemoteNodeBase)r.Value).Key))
                        edges.Add(new LayoutEdge(index[s.Key], index[r.Key]));
            return edges;
        }

        public static JsonObject Frame(JsonObject group, IDictionary<string, LayoutBox> boxes)
        {
            var f = GraphLayout.GroupFrame((string)group["name"], (group["members"] as JsonArray ?? new JsonArray())
                .Select(m => boxes.TryGetValue((string)m ?? "", out var b) ? b : null).Where(b => b != null));
            return f == null ? null : new JsonObject { ["x"] = Math.Round(f.X), ["y"] = Math.Round(f.Y), ["w"] = Math.Round(f.W), ["h"] = Math.Round(f.H) };
        }

        /// <summary>Size of the drawing and what makes it hard to read.</summary>
        public static JsonObject Report(JsonObject doc, ValidationResult res, List<LayoutBox> boxes, bool exactSizes)
        {
            var o = new JsonObject { ["sizes"] = exactSizes ? "measured by the editor" : "estimated (no editor running)" };
            if (boxes.Count == 0) return o;
            o["bounds"] = new JsonObject
            {
                ["x"] = Math.Round(boxes.Min(b => b.X)), ["y"] = Math.Round(boxes.Min(b => b.Y)),
                ["w"] = Math.Round(boxes.Max(b => b.Right) - boxes.Min(b => b.X)), ["h"] = Math.Round(boxes.Max(b => b.Bottom) - boxes.Min(b => b.Y)),
            };
            var names = (doc["nodes"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Where(n => n["id"] != null)
                .GroupBy(n => (string)n["id"], StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => (string)g.First()["label"] ?? (string)g.First()["type"], StringComparer.OrdinalIgnoreCase);
            string Name(string id) => names.TryGetValue(id, out var n) ? $"{n} [{(id.Length > 8 ? id.Substring(id.Length - 8) : id)}]" : id;

            void Add(string key, List<string> list)
            {
                o[key] = list.Count;
                if (list.Count > 0) o[key + "_list"] = new JsonArray(list.Take(MaxListed).Select(x => (JsonNode)x).ToArray());
            }

            Add("node_overlaps", GraphLayout.Overlaps(boxes).Select(p => Name(p.A.Id) + " / " + Name(p.B.Id)).ToList());
            Add("backward_wires", Edges(doc, res, boxes).Where(e => boxes[e.To].X < boxes[e.From].Right)
                .Select(e => Name(boxes[e.From].Id) + " -> " + Name(boxes[e.To].Id)).ToList());

            var frames = boxes.Where(b => b.Group != null).GroupBy(b => b.Group)
                .Select(g => GraphLayout.GroupFrame(g.Key, g)).ToList();
            var groupNames = (doc["groups"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
                .GroupBy(g => (string)g["id"] ?? (string)g["name"] ?? "").ToDictionary(g => g.Key, g => (string)g.First()["name"]);
            string Group(string key) => "group " + (groupNames.TryGetValue(key, out var n) ? n : key);
            var groupProblems = GraphLayout.Overlaps(frames).Select(p => Group(p.A.Id) + " / " + Group(p.B.Id)).ToList();
            foreach (var f in frames)
                groupProblems.AddRange(boxes.Where(b => b.Group == null && GraphLayout.Overlap(f, b)).Select(b => Group(f.Id) + " covers " + Name(b.Id)));
            Add("group_overlaps", groupProblems);
            return o;
        }
    }
}
