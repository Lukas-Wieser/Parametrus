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
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Parametrus.Cli;
using Parametrus.Core.Graph;

namespace Parametrus.Agent
{
    public sealed class PatchResult
    {
        public JsonObject Document { get; set; }
        public List<string> Errors { get; } = new List<string>();
        /// <summary>Alias (as written in the patch) -> real node id, for nodes added by the patch.</summary>
        public Dictionary<string, string> Added { get; } = new Dictionary<string, string>();
        public int Applied { get; set; }
        public bool Ok => Errors.Count == 0;
    }

    /// <summary>
    /// Applies a list of small operations to a .prmtrs document (JSON). The patch is all-or-nothing: the first failing
    /// operation aborts it and the document stays as it was. Operations (field "op"):
    /// add_node, remove_node, set_node, set_input, set_state, connect, disconnect, add_group, set_group, remove_group, arrange.
    /// Nodes are referenced by id, by an alias given in an earlier add_node ("id": "a" - not a GUID), or by a unique label.
    /// </summary>
    public static class GraphPatch
    {
        /// <param name="sizes">Node sizes of a document (id -> width, height), for "arrange"; null = estimated.</param>
        public static PatchResult Apply(JsonObject document, JsonArray ops, Func<JsonObject, Dictionary<string, (double W, double H)>> sizes = null)
        {
            var res = new PatchResult { Document = (JsonObject)document.DeepClone() };
            var ctx = new Ctx(res, sizes);
            for (int i = 0; i < ops.Count; i++)
            {
                try
                {
                    if (!(ops[i] is JsonObject op)) throw new PatchException("operation must be an object");
                    ctx.Run(op);
                    res.Applied++;
                }
                catch (PatchException ex)
                {
                    res.Errors.Add($"ops[{i}]{(ops[i] is JsonObject o && o["op"] != null ? " (" + (string)o["op"] + ")" : "")}: {ex.Message}");
                    res.Document = document;
                    return res;
                }
            }
            return res;
        }

        private sealed class PatchException : Exception { public PatchException(string m) : base(m) { } }

        private sealed class Ctx
        {
            private readonly PatchResult _res;
            private readonly Dictionary<string, string> _alias = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            private ValidationResult _resolver;
            private JsonObject Root => _res.Document;

            private readonly Func<JsonObject, Dictionary<string, (double W, double H)>> _sizes;

            public Ctx(PatchResult res, Func<JsonObject, Dictionary<string, (double W, double H)>> sizes) { _res = res; _sizes = sizes; }

            public void Run(JsonObject op)
            {
                switch (Str(op, "op"))
                {
                    case "add_node": AddNode(op); break;
                    case "remove_node": RemoveNode(op); break;
                    case "set_node": SetNode(Node(op, "node"), op); break;
                    case "set_input": SetInput(op); break;
                    case "set_state": SetState(op); break;
                    case "connect": Connect(op, true); break;
                    case "disconnect": Connect(op, false); break;
                    case "add_group": AddGroup(op); break;
                    case "remove_group": RemoveGroup(op); break;
                    case "set_group": SetGroup(op); break;
                    case "arrange": Arrange(op); break;
                    case null: throw new PatchException("missing \"op\"");
                    default: throw new PatchException($"unknown op '{Str(op, "op")}' (add_node, remove_node, set_node, set_input, set_state, connect, disconnect, add_group, set_group, remove_group, arrange)");
                }
            }

            // ---------------- nodes

            private JsonArray Nodes()
            {
                if (!(Root["nodes"] is JsonArray a)) Root["nodes"] = a = new JsonArray();
                return a;
            }

            private JsonArray Wires()
            {
                if (!(Root["wires"] is JsonArray a)) Root["wires"] = a = new JsonArray();
                return a;
            }

            private void AddNode(JsonObject op)
            {
                var type = Str(op, "type") ?? throw new PatchException("add_node needs \"type\" (node id from the catalogue)");
                string alias = Str(op, "id"), id;
                if (alias != null && Guid.TryParse(alias, out _)) { id = alias; alias = null; }
                else id = Guid.NewGuid().ToString();
                if (Find(id) != null) throw new PatchException($"id {id} already exists");
                if (alias != null && (_alias.ContainsKey(alias) || Find(alias) != null)) throw new PatchException($"alias '{alias}' is already used");
                var maxX = Nodes().OfType<JsonObject>().Select(n => Num(n, "x")).DefaultIfEmpty(-280).Max();
                var node = new JsonObject { ["id"] = id, ["type"] = type, ["x"] = op["x"] != null ? Num(op, "x") : maxX + 280, ["y"] = op["y"] != null ? Num(op, "y") : 0 };
                Nodes().Add(node);
                if (alias != null) { _alias[alias] = id; _res.Added[alias] = id; }
                else _res.Added[id] = id;
                _resolver = null;
                SetNode(node, op);
                if (op["inputs"] is JsonObject ins)
                    foreach (var kv in ins) PutInput(node, kv.Key, kv.Value);
                if (op["state"] is JsonObject st)
                    foreach (var kv in st) PutState(node, kv.Key, kv.Value);
            }

            private void RemoveNode(JsonObject op)
            {
                var node = Node(op, "node");
                var id = (string)node["id"];
                Nodes().Remove(node);
                var wires = Wires();
                foreach (var w in wires.OfType<JsonObject>().Where(w => Eq((string)w["from"], id) || Eq((string)w["to"], id)).ToList()) wires.Remove(w);
                if (Root["groups"] is JsonArray groups)
                    foreach (var g in groups.OfType<JsonObject>())
                        if (g["members"] is JsonArray m)
                            foreach (var x in m.Where(x => Eq((string)x, id)).ToList()) m.Remove(x);
                _resolver = null;
            }

            private void SetNode(JsonObject node, JsonObject op)
            {
                foreach (var key in new[] { "label", "color", "previewColor" })
                    if (op.ContainsKey(key)) Put(node, key, op[key]);
                foreach (var key in new[] { "x", "y" })
                    if (op.ContainsKey(key)) node[key] = Num(op, key);
                foreach (var key in new[] { "enabled", "preview" })
                    if (op.ContainsKey(key)) node[key] = Bool(op, key);
                if (op.ContainsKey("collapse")) node["collapse"] = (int)Num(op, "collapse");
                if (op.ContainsKey("lacing")) node["lacing"] = Str(op, "lacing");
                if (op.ContainsKey("inputCount")) { node["inputCount"] = (int)Num(op, "inputCount"); _resolver = null; }
            }

            private static void Put(JsonObject node, string key, JsonNode value)
            {
                if (value == null) node.Remove(key);
                else node[key] = value.DeepClone();
            }

            // ---------------- inputs and state

            private void SetInput(JsonObject op)
            {
                var node = Node(op, "node");
                var name = Str(op, "input") ?? throw new PatchException("set_input needs \"input\" (port name)");
                if (op.ContainsKey("value")) PutInput(node, name, op["value"]);
                foreach (var key in new[] { "modifier", "expression", "label", "wires" })
                    if (op.ContainsKey(key)) PutInputField(node, name, key, op[key]);
            }

            private void PutInput(JsonObject node, string name, JsonNode value)
            {
                var port = InputEntry(node, name);
                if (value == null) port.Remove("data");
                else port["data"] = ToTree(value, name);
                Cleanup(node, port);
            }

            private void PutInputField(JsonObject node, string name, string key, JsonNode value)
            {
                var port = InputEntry(node, name);
                if (value == null || (value is JsonValue v && v.TryGetValue<string>(out var s) && s == "")) port.Remove(key);
                else port[key] = value.DeepClone();
                Cleanup(node, port);
            }

            private static JsonObject InputEntry(JsonObject node, string name)
            {
                if (!(node["inputs"] is JsonArray arr)) node["inputs"] = arr = new JsonArray();
                var e = arr.OfType<JsonObject>().FirstOrDefault(p => (string)p["name"] == name);
                if (e == null) arr.Add(e = new JsonObject { ["name"] = name });
                return e;
            }

            private static void Cleanup(JsonObject node, JsonObject port)
            {
                if (port.Count == 1 && node["inputs"] is JsonArray arr) arr.Remove(port);
            }

            private void SetState(JsonObject op)
            {
                var node = Node(op, "node");
                var key = Str(op, "key") ?? throw new PatchException("set_state needs \"key\"");
                PutState(node, key, op["value"]);
            }

            private void PutState(JsonObject node, string key, JsonNode value)
            {
                if (!(node["state"] is JsonObject st)) node["state"] = st = new JsonObject();
                if (value == null) st.Remove(key);
                else st[key] = value is JsonValue v && v.TryGetValue<string>(out var s) ? s : (value is JsonValue ? value.ToJsonString().Trim('"') : value.ToJsonString());
                if (st.Count == 0) node.Remove("state");
                if (key == "inputs" || key == "outputs" || key == "code") _resolver = null;
                _resolver = null;
            }

            // ---------------- wires

            private void Connect(JsonObject op, bool add)
            {
                var from = Node(op, "from");
                var to = Node(op, "to");
                int output = PortIndex(from, op["output"], false);
                int input = PortIndex(to, op["input"], true);
                var fid = (string)from["id"];
                var tid = (string)to["id"];
                var wires = Wires();
                var existing = wires.OfType<JsonObject>().FirstOrDefault(w => Eq((string)w["from"], fid) && Eq((string)w["to"], tid) && (int?)w["output"] == output && (int?)w["input"] == input);
                if (add)
                {
                    if (existing != null) return;
                    if (Eq(fid, tid)) throw new PatchException("a node cannot be connected to itself");
                    wires.Add(new JsonObject { ["from"] = fid, ["output"] = output, ["to"] = tid, ["input"] = input });
                }
                else
                {
                    if (existing == null) throw new PatchException("no such wire");
                    wires.Remove(existing);
                }
            }

            private int PortIndex(JsonObject node, JsonNode port, bool input)
            {
                if (port == null) throw new PatchException(input ? "missing \"input\" (port name or index)" : "missing \"output\" (port name or index)");
                if (port is JsonValue v && v.TryGetValue<int>(out var i)) return i;
                var name = (string)port;
                var res = Resolver();
                if (!res.NodesById.TryGetValue((string)node["id"], out var n)) throw new PatchException($"port names of node '{(string)node["type"]}' cannot be resolved (unknown node type?); use the port index");
                var ports = input ? n.Inputs.Cast<Port>() : n.Outputs.Cast<Port>();
                var hit = ports.Where(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
                if (hit.Count != 1)
                    throw new PatchException($"{(hit.Count == 0 ? "no" : "ambiguous")} {(input ? "input" : "output")} '{name}' on '{(string)node["type"]}'. Ports: {string.Join(", ", ports.Select(p => $"{p.Index} {p.Name}"))}");
                return hit[0].Index;
            }

            private ValidationResult Resolver()
            {
                if (_resolver == null)
                    _resolver = GraphValidator.Validate(Root.ToJsonString(), new ValidationOptions { CheckScripts = false });
                return _resolver;
            }

            // ---------------- groups

            private void AddGroup(JsonObject op)
            {
                var name = Str(op, "name") ?? throw new PatchException("add_group needs \"name\"");
                var members = new JsonArray();
                foreach (var m in op["members"] as JsonArray ?? throw new PatchException("add_group needs \"members\" (list of nodes)"))
                    members.Add((string)Node(new JsonObject { ["n"] = m?.DeepClone() }, "n")["id"]);
                var g = new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["name"] = name, ["color"] = Str(op, "color") ?? "#5B8DEF", ["members"] = members };
                if (!(Root["groups"] is JsonArray groups)) Root["groups"] = groups = new JsonArray();
                groups.Add(g);
            }

            private void RemoveGroup(JsonObject op)
            {
                var name = Str(op, "name") ?? Str(op, "id") ?? throw new PatchException("remove_group needs \"name\"");
                var groups = Root["groups"] as JsonArray;
                var g = groups?.OfType<JsonObject>().FirstOrDefault(x => Eq((string)x["name"], name) || Eq((string)x["id"], name));
                if (g == null) throw new PatchException($"no group '{name}'");
                groups.Remove(g);
            }

            private void SetGroup(JsonObject op)
            {
                var g = Group(Str(op, "name") ?? Str(op, "id") ?? throw new PatchException("set_group needs \"name\""));
                if (Str(op, "new_name") is string renamed) g["name"] = renamed;
                if (Str(op, "color") is string color) g["color"] = color;
                if (op["members"] is JsonArray m)
                    g["members"] = new JsonArray(m.Select(x => (JsonNode)(string)Node(new JsonObject { ["n"] = x?.DeepClone() }, "n")["id"]).ToArray());
            }

            private JsonObject Group(string name) =>
                (Root["groups"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(x => Eq((string)x["name"], name) || Eq((string)x["id"], name))
                ?? throw new PatchException($"no group '{name}'");

            // ---------------- layout

            /// <summary>Automatic arrangement of the whole graph, of one group or of the listed nodes.</summary>
            private void Arrange(JsonObject op)
            {
                var res = Resolver();
                var all = Nodes().OfType<JsonObject>().Where(n => n["id"] != null).ToList();
                var chosen = all;
                if (Str(op, "group") is string group)
                {
                    var members = new HashSet<string>((Group(group)["members"] as JsonArray ?? new JsonArray()).Select(x => (string)x), StringComparer.OrdinalIgnoreCase);
                    chosen = all.Where(n => members.Contains((string)n["id"])).ToList();
                }
                else if (op["nodes"] is JsonArray list)
                {
                    var ids = new HashSet<string>(list.Select(x => (string)Node(new JsonObject { ["n"] = x?.DeepClone() }, "n")["id"]), StringComparer.OrdinalIgnoreCase);
                    chosen = all.Where(n => ids.Contains((string)n["id"])).ToList();
                }
                if (chosen.Count == 0) throw new PatchException("arrange: no nodes");

                var boxes = LayoutInfo.Boxes(Root, res, _sizes?.Invoke(Root));
                var ordered = chosen.Select(n => boxes.First(b => Eq(b.Id, (string)n["id"]))).ToList();
                var positions = GraphLayout.Arrange(ordered, LayoutInfo.Edges(Root, res, ordered),
                    op["gap_x"] != null ? Num(op, "gap_x") : 70, op["gap_y"] != null ? Num(op, "gap_y") : 24,
                    op["aspect"] != null ? Math.Max(0.3, Math.Min(6, Num(op, "aspect"))) : 1.7);
                foreach (var n in chosen)
                    if (positions.TryGetValue((string)n["id"], out var p)) { n["x"] = p.X; n["y"] = p.Y; }
                _resolver = null;
            }

            // ---------------- lookup

            private JsonObject Find(string id) => Nodes().OfType<JsonObject>().FirstOrDefault(n => Eq((string)n["id"], id));

            private JsonObject Node(JsonObject op, string field)
            {
                var r = Str(op, field) ?? throw new PatchException($"missing \"{field}\" (node id, alias or label)");
                if (_alias.TryGetValue(r, out var real)) r = real;
                var n = Find(r);
                if (n != null) return n;
                var byLabel = Nodes().OfType<JsonObject>().Where(x => Eq((string)x["label"], r)).ToList();
                if (byLabel.Count == 1) return byLabel[0];
                if (byLabel.Count > 1) throw new PatchException($"label '{r}' is ambiguous ({byLabel.Count} nodes); use the id");
                throw new PatchException($"unknown node '{r}'");
            }

            private static bool Eq(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        // ---------------- value conversion

        private static readonly Regex Typed = new Regex("^(pt|vec|iv|line|pln|num|int|bool):(.*)$", RegexOptions.Singleline);

        /// <summary>Agent-friendly value -> data tree: 5, "text", true, [1,2,3], [[1,2],[3]] (branches), "pt:0;0;0", {"t":"pt","v":"0;0;0"}, or a raw tree {"{0}":[...]}.</summary>
        public static JsonNode ToTree(JsonNode value, string port = null)
        {
            if (value is JsonObject o)
            {
                if (o["t"] != null && o["v"] != null) return new JsonObject { ["{0}"] = new JsonArray(Item(value)) };
                if (o.All(kv => kv.Key.StartsWith("{") && kv.Value is JsonArray)) return o.DeepClone();
                throw new PatchException($"input '{port}': value object must be {{\"t\":..,\"v\":..}} or a data tree {{\"{{0}}\":[...]}}");
            }
            if (value is JsonArray a)
            {
                if (a.Count > 0 && a.All(x => x is JsonArray))
                {
                    var tree = new JsonObject();
                    for (int i = 0; i < a.Count; i++) tree["{" + i + "}"] = new JsonArray(((JsonArray)a[i]).Select(Item).ToArray());
                    return tree;
                }
                return new JsonObject { ["{0}"] = new JsonArray(a.Select(Item).ToArray()) };
            }
            return new JsonObject { ["{0}"] = new JsonArray(Item(value)) };
        }

        private static JsonNode Item(JsonNode v)
        {
            if (v == null) return null;
            if (v is JsonObject o) return o.DeepClone();
            if (v is JsonArray) throw new PatchException("nested lists: use [[..],[..]] for branches only");
            var jv = (JsonValue)v;
            if (jv.TryGetValue<bool>(out var b)) return Tv("bool", b ? "1" : "0");
            if (jv.TryGetValue<string>(out var s))
            {
                var m = Typed.Match(s);
                return m.Success ? Tv(m.Groups[1].Value, m.Groups[2].Value) : Tv("str", s);
            }
            if (jv.TryGetValue<double>(out var d)) return Tv("num", d.ToString("R", CultureInfo.InvariantCulture));
            throw new PatchException("unsupported value " + v.ToJsonString());
        }

        private static JsonObject Tv(string t, string v) => new JsonObject { ["t"] = t, ["v"] = v };

        private static string Str(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : (o[key] != null && !(o[key] is JsonObject) && !(o[key] is JsonArray) ? o[key].ToJsonString().Trim('"') : null);

        private static double Num(JsonObject o, string key)
        {
            if (o[key] is JsonValue v && v.TryGetValue<double>(out var d)) return d;
            throw new PatchException($"\"{key}\" must be a number");
        }

        private static bool Bool(JsonObject o, string key)
        {
            if (o[key] is JsonValue v && v.TryGetValue<bool>(out var b)) return b;
            throw new PatchException($"\"{key}\" must be true or false");
        }
    }
}
