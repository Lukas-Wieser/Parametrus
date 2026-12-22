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

namespace Parametrus.Agent
{
    /// <summary>Difference between two versions of a .prmtrs document (nodes, stored values, state, wires, groups).</summary>
    public static class GraphDiff
    {
        public static JsonObject Compare(JsonObject before, JsonObject after, int maxLines = 200)
        {
            var a = Nodes(before);
            var b = Nodes(after);
            var lines = new List<string>();
            var added = new JsonArray();
            var removed = new JsonArray();
            var changed = new JsonArray();
            var moved = new List<string>();

            foreach (var kv in b.Where(kv => !a.ContainsKey(kv.Key)))
            {
                added.Add(Describe(kv.Value));
                lines.Add("+ node " + Name(kv.Value));
            }
            foreach (var kv in a.Where(kv => !b.ContainsKey(kv.Key)))
            {
                removed.Add(Describe(kv.Value));
                lines.Add("- node " + Name(kv.Value));
            }
            foreach (var kv in b.Where(kv => a.ContainsKey(kv.Key)))
            {
                var changes = NodeChanges(a[kv.Key], kv.Value);
                if (changes.Count == 0) continue;
                if (changes.All(c => c.StartsWith("x: ") || c.StartsWith("y: "))) { moved.Add(Name(kv.Value)); continue; }
                var o = Describe(kv.Value);
                o["changes"] = new JsonArray(changes.Select(c => (JsonNode)c).ToArray());
                changed.Add(o);
                foreach (var c in changes) lines.Add($"~ {Name(kv.Value)}: {c}");
            }

            if (moved.Count > 0) lines.Add(moved.Count <= 5 ? "~ moved: " + string.Join(", ", moved) : $"~ moved {moved.Count} nodes");

            var wa = Wires(before, a);
            var wb = Wires(after, b);
            var wiresAdded = wb.Where(w => !wa.Contains(w)).OrderBy(w => w).ToList();
            var wiresRemoved = wa.Where(w => !wb.Contains(w)).OrderBy(w => w).ToList();
            lines.AddRange(wiresAdded.Select(w => "+ wire " + w));
            lines.AddRange(wiresRemoved.Select(w => "- wire " + w));

            var ga = Groups(before);
            var gb = Groups(after);
            foreach (var g in gb.Where(g => !ga.ContainsKey(g.Key) || ga[g.Key] != g.Value)) lines.Add((ga.ContainsKey(g.Key) ? "~ group " : "+ group ") + g.Key);
            foreach (var g in ga.Where(g => !gb.ContainsKey(g.Key))) lines.Add("- group " + g.Key);
            var ca = Comps(before);
            var cb = Comps(after);
            foreach (var c in cb.Where(c => !ca.ContainsKey(c.Key) || ca[c.Key] != c.Value)) lines.Add((ca.ContainsKey(c.Key) ? "~ component " : "+ component ") + c.Key);
            foreach (var c in ca.Where(c => !cb.ContainsKey(c.Key))) lines.Add("- component " + c.Key);

            var result = new JsonObject
            {
                ["identical"] = lines.Count == 0,
                ["nodes_added"] = added, ["nodes_removed"] = removed, ["nodes_changed"] = changed, ["nodes_moved"] = moved.Count,
                ["wires_added"] = new JsonArray(wiresAdded.Select(w => (JsonNode)w).ToArray()),
                ["wires_removed"] = new JsonArray(wiresRemoved.Select(w => (JsonNode)w).ToArray()),
                ["summary"] = lines.Count == 0 ? "no changes" : string.Join("\n", lines.Take(maxLines)) + (lines.Count > maxLines ? $"\n... {lines.Count - maxLines} more" : ""),
            };
            return result;
        }

        private static Dictionary<string, JsonObject> Nodes(JsonObject root)
        {
            var d = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
            if (root["nodes"] is JsonArray arr)
                foreach (var n in arr.OfType<JsonObject>())
                    if (n["id"] is JsonValue v && v.TryGetValue<string>(out var id)) d[id] = n;
            return d;
        }

        private static string Name(JsonObject n)
        {
            var label = n["label"] is JsonValue lv && lv.TryGetValue<string>(out var l) && l != "" ? $"'{l}' " : "";
            return $"{label}{(string)n["type"]} [{Short((string)n["id"])}]";
        }

        private static string Short(string id) => id != null && id.Length > 8 && Guid.TryParse(id, out _) ? id.Substring(0, 8) : id;

        private static JsonObject Describe(JsonObject n) => new JsonObject { ["id"] = (string)n["id"], ["type"] = (string)n["type"], ["label"] = (string)n["label"] };

        private static List<string> NodeChanges(JsonObject a, JsonObject b)
        {
            var res = new List<string>();
            foreach (var key in a.Select(kv => kv.Key).Concat(b.Select(kv => kv.Key)).Distinct().Where(k => k != "id" && k != "inputs" && k != "outputs" && k != "state"))
                if (Canon(a[key]) != Canon(b[key])) res.Add($"{key}: {Brief(a[key])} -> {Brief(b[key])}");
            Ports(a["inputs"], b["inputs"], "input", res);
            Ports(a["outputs"], b["outputs"], "output", res);
            var sa = a["state"] as JsonObject;
            var sb = b["state"] as JsonObject;
            foreach (var key in (sa?.Select(kv => kv.Key) ?? Enumerable.Empty<string>()).Concat(sb?.Select(kv => kv.Key) ?? Enumerable.Empty<string>()).Distinct())
                if (Canon(sa?[key]) != Canon(sb?[key])) res.Add($"state.{key}: {Brief(sa?[key])} -> {Brief(sb?[key])}");
            return res;
        }

        private static void Ports(JsonNode a, JsonNode b, string kind, List<string> res)
        {
            var pa = (a as JsonArray)?.OfType<JsonObject>().Where(p => p["name"] != null).GroupBy(p => (string)p["name"]).ToDictionary(g => g.Key, g => g.First()) ?? new Dictionary<string, JsonObject>();
            var pb = (b as JsonArray)?.OfType<JsonObject>().Where(p => p["name"] != null).GroupBy(p => (string)p["name"]).ToDictionary(g => g.Key, g => g.First()) ?? new Dictionary<string, JsonObject>();
            foreach (var name in pa.Keys.Concat(pb.Keys).Distinct())
            {
                pa.TryGetValue(name, out var x);
                pb.TryGetValue(name, out var y);
                if (Canon(x) != Canon(y)) res.Add($"{kind} '{name}': {Brief(x)} -> {Brief(y)}");
            }
        }

        private static string Canon(JsonNode n) => n?.ToJsonString() ?? "";

        private static string Brief(JsonNode n)
        {
            if (n == null) return "(none)";
            var s = n is JsonObject o && o.Count == 1 && o["name"] == null ? n.ToJsonString() : n.ToJsonString();
            if (n is JsonObject po && po["name"] != null)
            {
                var copy = (JsonObject)po.DeepClone();
                copy.Remove("name");
                s = copy.ToJsonString();
            }
            s = s.Replace("\"t\":", "").Replace(",\"v\":", " ").Replace("{\"{0}\":", "").Replace("\"", "");
            return s.Length > 120 ? s.Substring(0, 117) + "..." : s;
        }

        private static HashSet<string> Wires(JsonObject root, Dictionary<string, JsonObject> nodes)
        {
            var set = new HashSet<string>();
            if (root["wires"] is JsonArray arr)
                foreach (var w in arr.OfType<JsonObject>())
                {
                    var from = (string)w["from"];
                    var to = (string)w["to"];
                    string N(string id) => id != null && nodes.TryGetValue(id, out var n) ? Name(n) : (id ?? "?");
                    set.Add($"{N(from)}.out{(int?)w["output"]} -> {N(to)}.in{(int?)w["input"]}");
                }
            return set;
        }

        private static Dictionary<string, string> Groups(JsonObject root) =>
            (root["groups"] as JsonArray)?.OfType<JsonObject>().GroupBy(g => (string)g["name"] ?? (string)g["id"] ?? "?").ToDictionary(g => g.Key, g => Canon(g.First())) ?? new Dictionary<string, string>();

        private static Dictionary<string, string> Comps(JsonObject root) =>
            (root["components"] as JsonArray)?.OfType<JsonObject>().GroupBy(g => (string)g["id"] ?? "?").ToDictionary(g => g.Key, g => Canon(g.First())) ?? new Dictionary<string, string>();
    }
}
