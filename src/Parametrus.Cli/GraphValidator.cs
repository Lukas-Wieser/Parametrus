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
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Parametrus.Core.Data;
using Parametrus.Core.Graph;
using Parametrus.Core.Hosting;
using Parametrus.Core.Nodes;
using Parametrus.Core.Serialization;
using Parametrus.Scripting;

namespace Parametrus.Cli
{
    public enum IssueLevel { Error, Warning, Info }

    public sealed class Issue
    {
        public IssueLevel Level { get; set; }
        /// <summary>Location in the file, e.g. "nodes[3].inputs[1].data" or "components[0].graph.wires[2]".</summary>
        public string Where { get; set; }
        public string NodeId { get; set; }
        public string Message { get; set; }

        public override string ToString() => $"{Level.ToString().ToLowerInvariant(),-7} {Where}: {Message}";

        public JsonObject ToJson()
        {
            var o = new JsonObject { ["level"] = Level.ToString().ToLowerInvariant(), ["where"] = Where, ["message"] = Message };
            if (NodeId != null) o["node"] = NodeId;
            return o;
        }
    }

    public sealed class ValidationOptions
    {
        /// <summary>Target host program (tekla, freecad, blender) or null: nodes that do not exist there are reported.</summary>
        public string Host { get; set; }
        /// <summary>Compile C# / Python script nodes (no code is run).</summary>
        public bool CheckScripts { get; set; } = true;
        /// <summary>Solve the graph without a host program (host nodes are switched off) and report node errors.</summary>
        public bool Solve { get; set; }
    }

    public sealed class ValidationResult
    {
        public List<Issue> Issues { get; } = new List<Issue>();
        public int Errors => Issues.Count(i => i.Level == IssueLevel.Error);
        public int Warnings => Issues.Count(i => i.Level == IssueLevel.Warning);
        public bool Ok => Errors == 0;
        /// <summary>The loaded graph (null if the file could not be loaded).</summary>
        public NodeGraph Graph { get; internal set; }
        /// <summary>Node id in the file -> loaded node.</summary>
        public Dictionary<string, Node> NodesById { get; } = new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Checks a .prmtrs file much more strictly than loading it: the editor is lenient (unknown nodes become placeholders,
    /// broken wires are dropped), which hides mistakes in generated files. Everything that loading would silently change
    /// is reported here.
    /// </summary>
    public static class GraphValidator
    {
        private static readonly HashSet<string> RootKeys = new HashSet<string> { "format", "version", "meta", "nodes", "wires", "groups", "components" };
        private static readonly HashSet<string> NodeKeys = new HashSet<string>
        {
            "id", "type", "x", "y", "label", "enabled", "collapse", "preview", "color", "previewColor", "preset", "lacing", "inputCount", "inputs", "outputs", "state",
        };
        private static readonly HashSet<string> InputKeys = new HashSet<string> { "name", "label", "modifier", "expression", "wires", "data" };
        private static readonly HashSet<string> OutputKeys = new HashSet<string> { "name", "label", "modifier", "expression" };
        private static readonly HashSet<string> WireKeys = new HashSet<string> { "from", "output", "to", "input" };
        private static readonly HashSet<string> ComponentKeys = new HashSet<string> { "format", "id", "name", "category", "subcategory", "description", "keywords", "symbol", "revision", "kind", "graph" };
        private static readonly HashSet<string> BaseTags = new HashSet<string> { "num", "int", "bool", "str", "pt", "vec", "iv", "line", "pln" };
        private static readonly Regex Colour = new Regex("^#[0-9A-Fa-f]{6}$");

        public static ValidationResult Validate(string json, ValidationOptions options = null)
        {
            options = options ?? new ValidationOptions();
            NodeLibraries.RegisterAll();
            var res = new ValidationResult();
            JsonObject root;
            try
            {
                root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow }) as JsonObject;
            }
            catch (JsonException ex)
            {
                res.Issues.Add(new Issue { Level = IssueLevel.Error, Where = $"line {(ex.LineNumber ?? 0) + 1}", Message = "Invalid JSON: " + ex.Message });
                return res;
            }
            if (root == null)
            {
                res.Issues.Add(Err("$", "The file must be a JSON object."));
                return res;
            }
            var ctx = new Context(res, options);
            ctx.RegisterComponents(root, "");
            ctx.CheckGraph(root, "", res);
            return res;
        }

        private static Issue Err(string where, string msg, string node = null) => new Issue { Level = IssueLevel.Error, Where = where, Message = msg, NodeId = node };
        private static Issue Warn(string where, string msg, string node = null) => new Issue { Level = IssueLevel.Warning, Where = where, Message = msg, NodeId = node };
        private static Issue Info(string where, string msg, string node = null) => new Issue { Level = IssueLevel.Info, Where = where, Message = msg, NodeId = node };

        private sealed class Context
        {
            private readonly ValidationResult _res;
            private readonly ValidationOptions _opt;
            private readonly HashSet<string> _componentIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            public Context(ValidationResult res, ValidationOptions opt) { _res = res; _opt = opt; }

            private void Add(Issue i) => _res.Issues.Add(i);

            /// <summary>Embedded custom nodes are registered first (they can be used by the main graph and by each other).</summary>
            public void RegisterComponents(JsonObject root, string prefix)
            {
                if (root["components"] == null) return;
                if (!(root["components"] is JsonArray comps)) { Add(Err(prefix + "components", "'components' must be an array.")); return; }
                for (int c = 0; c < comps.Count; c++)
                {
                    var w = $"{prefix}components[{c}]";
                    if (!(comps[c] is JsonObject jc)) { Add(Err(w, "A component must be an object.")); continue; }
                    foreach (var k in jc.Select(kv => kv.Key).Where(k => !ComponentKeys.Contains(k))) Add(Warn(w, $"Unknown key '{k}' (ignored)."));
                    if (!(jc["id"] is JsonValue) || string.IsNullOrWhiteSpace(Str(jc["id"]))) { Add(Err(w, "Component without 'id' (e.g. \"custom.my-node.a1b2c3\").")); continue; }
                    if (!(jc["graph"] is JsonObject g)) { Add(Err(w, "Component without 'graph' object (a complete parametrus-graph).")); continue; }
                    if (Str(jc["kind"]) != null && Str(jc["kind"]) != "component" && Str(jc["kind"]) != "preset") Add(Err(w + ".kind", "'kind' must be \"component\" or \"preset\"."));
                    if (jc["revision"] != null && !IsInt(jc["revision"])) Add(Err(w + ".revision", "'revision' must be an integer."));
                    try
                    {
                        var def = ComponentDefinition.FromJson(jc);
                        ComponentLibrary.Register(def);
                        _componentIds.Add(def.Id);
                    }
                    catch (Exception ex) { Add(Err(w, "Component could not be read: " + ex.Message)); }
                    RegisterComponents(g, w + ".graph.");
                }
            }

            public void CheckGraph(JsonObject root, string prefix, ValidationResult top)
            {
                bool fatal = false;
                foreach (var k in root.Select(kv => kv.Key).Where(k => !RootKeys.Contains(k))) Add(Warn(prefix + k, $"Unknown key '{k}' (ignored)."));
                if (Str(root["format"]) == Parametrus.Core.Compat.LegacyNames.GraphFormat) Add(Warn(prefix + "format", $"Old format name \"{Parametrus.Core.Compat.LegacyNames.GraphFormat}\" is still read; new files use \"{GraphSerializer.Format}\"."));
                else if (Str(root["format"]) != GraphSerializer.Format) { Add(Err(prefix + "format", $"'format' must be \"{GraphSerializer.Format}\".")); fatal = true; }
                if (root["version"] != null && (!IsInt(root["version"]) || (int)root["version"] != GraphSerializer.Version)) Add(Warn(prefix + "version", $"'version' should be {GraphSerializer.Version}."));
                if (root["meta"] != null)
                {
                    if (!(root["meta"] is JsonObject meta)) { Add(Err(prefix + "meta", "'meta' must be an object with text values.")); fatal = true; }
                    else foreach (var kv in meta.Where(kv => !(kv.Value is JsonValue v && v.TryGetValue<string>(out _))))
                        { Add(Err($"{prefix}meta.{kv.Key}", "Meta values must be text.")); fatal = true; }
                }
                var nodes = root["nodes"] as JsonArray;
                if (root["nodes"] != null && nodes == null) { Add(Err(prefix + "nodes", "'nodes' must be an array.")); fatal = true; }
                if (nodes == null || nodes.Count == 0) Add(Warn(prefix + "nodes", "The graph has no nodes."));
                nodes = nodes ?? new JsonArray();
                var wires = root["wires"] as JsonArray;
                if (root["wires"] != null && wires == null) { Add(Err(prefix + "wires", "'wires' must be an array.")); fatal = true; }
                wires = wires ?? new JsonArray();

                // ---- structure of the nodes (things that make loading fail or that loading would silently change)
                var ids = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                var types = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int k = 0; k < nodes.Count; k++)
                {
                    var w = $"{prefix}nodes[{k}]";
                    if (!(nodes[k] is JsonObject jn)) { Add(Err(w, "A node must be an object.")); fatal = true; continue; }
                    var id = Str(jn["id"]);
                    var label = Str(jn["label"]);
                    var type = Str(jn["type"]);
                    w = Where(prefix, k, label, type);
                    if (id == null || !Guid.TryParse(id, out _)) { Add(Err(w, $"'id' must be a GUID string, e.g. \"00000000-0000-0000-0000-{k + 1:x12}\".")); fatal = true; }
                    else if (ids.ContainsKey(id)) { Add(Err(w, $"Duplicate node id {id} (also nodes[{ids[id]}]).", id)); fatal = true; }
                    else ids[id] = k;
                    if (!IsNumber(jn["x"]) || !IsNumber(jn["y"])) { Add(Err(w, "'x' and 'y' (canvas position, numbers) are required.", id)); fatal = true; }
                    foreach (var key in jn.Select(kv => kv.Key).Where(x => !NodeKeys.Contains(x))) Add(Warn(w, $"Unknown key '{key}' (ignored).", id));
                    foreach (var key in new[] { "label", "color", "previewColor", "preset", "lacing" })
                        if (jn[key] != null && Str(jn[key]) == null) { Add(Err($"{w}.{key}", $"'{key}' must be text.", id)); fatal = true; }
                    foreach (var key in new[] { "enabled", "preview" })
                        if (jn[key] != null && !IsBool(jn[key])) { Add(Err($"{w}.{key}", $"'{key}' must be true or false.", id)); fatal = true; }
                    foreach (var key in new[] { "collapse", "inputCount" })
                        if (jn[key] != null && !IsInt(jn[key])) { Add(Err($"{w}.{key}", $"'{key}' must be an integer.", id)); fatal = true; }
                    foreach (var key in new[] { "color", "previewColor" })
                        if (Str(jn[key]) is string col && !Colour.IsMatch(col)) Add(Warn($"{w}.{key}", $"'{key}' should be \"#RRGGBB\".", id));
                    if (Str(jn["lacing"]) is string lac && !Enum.TryParse<Lacing>(lac, out _))
                        Add(Warn($"{w}.lacing", $"Unknown lacing '{lac}' (ignored). Use RepeatLast, Truncate or AllCombinations.", id));
                    if (jn["state"] != null)
                    {
                        if (!(jn["state"] is JsonObject st)) { Add(Err($"{w}.state", "'state' must be an object with text values.", id)); fatal = true; }
                        else foreach (var kv in st.Where(kv => !(kv.Value is JsonValue v && v.TryGetValue<string>(out _))))
                            { Add(Err($"{w}.state.{kv.Key}", $"State values must be text (JSON string), e.g. \"{kv.Value?.ToJsonString().Trim('"')}\" instead of {kv.Value?.ToJsonString() ?? "null"}.", id)); fatal = true; }
                    }
                    CheckPortsJson(jn, w, id, ref fatal);

                    if (type == null) { Add(Err(w, "'type' (node id from the catalogue) is required.", id)); fatal = true; continue; }
                    var resolved = type;
                    if (GraphSerializer.RenamedIds.TryGetValue(type, out var renamed)) { Add(Warn(w + ".type", $"'{type}' is an old id: use '{renamed}'.", id)); resolved = renamed; }
                    var hostResolved = HostNodes.Resolve(resolved);
                    if (NodeRegistry.Find(hostResolved) == null && !_componentIds.Contains(resolved))
                    {
                        var hint = Suggest(type);
                        Add(Err(w + ".type", $"Unknown node type '{type}'.{(hint.Length > 0 ? " Did you mean: " + string.Join(", ", hint) + "?" : "")} (The editor would keep it as an inactive placeholder.)", id));
                        continue;
                    }
                    if (id != null) types[id] = hostResolved;
                    CheckHost(resolved, w, id);
                }

                // ---- wires (structure)
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int k = 0; k < wires.Count; k++)
                {
                    var w = $"{prefix}wires[{k}]";
                    if (!(wires[k] is JsonObject jw)) { Add(Err(w, "A wire must be an object {\"from\", \"output\", \"to\", \"input\"}.")); fatal = true; continue; }
                    foreach (var key in jw.Select(kv => kv.Key).Where(x => !WireKeys.Contains(x))) Add(Warn(w, $"Unknown key '{key}' (ignored)."));
                    var from = Str(jw["from"]); var to = Str(jw["to"]);
                    if (from == null || to == null) { Add(Err(w, "'from' and 'to' (node ids) are required.")); fatal = true; continue; }
                    if (!IsInt(jw["output"]) || !IsInt(jw["input"]))
                    {
                        Add(Err(w, "'output' and 'input' must be port indices (integers, 0 = first port). Port names are not allowed here."));
                        fatal = true; continue;
                    }
                    if (!ids.ContainsKey(from)) Add(Err(w, $"'from' {from}: no node with this id."));
                    if (!ids.ContainsKey(to)) Add(Err(w, $"'to' {to}: no node with this id."));
                    if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase)) Add(Err(w, "A wire cannot connect a node to itself."));
                    if (!seen.Add($"{from}|{(int)jw["output"]}|{to}|{(int)jw["input"]}")) Add(Warn(w, "Duplicate wire (ignored)."));
                }

                // ---- groups
                if (root["groups"] is JsonArray groups)
                    for (int k = 0; k < groups.Count; k++)
                    {
                        var w = $"{prefix}groups[{k}]";
                        if (!(groups[k] is JsonObject jg) || !(jg["members"] is JsonArray members)) { Add(Err(w, "A group needs 'members' (array of node ids).")); continue; }
                        if (jg["name"] != null && Str(jg["name"]) == null) Add(Err(w + ".name", "'name' must be text."));
                        foreach (var m in members) if (Str(m) is string mid && !ids.ContainsKey(mid)) Add(Warn(w, $"Member {mid}: no node with this id (dropped)."));
                    }
                else if (root["groups"] != null) Add(Err(prefix + "groups", "'groups' must be an array."));

                if (fatal) { Add(Info(prefix.Length == 0 ? "$" : prefix.TrimEnd('.'), "Not loaded because of the errors above; fix them and validate again for the remaining checks.")); return; }

                // ---- load as the editor does and check the result
                LoadResult load;
                try { load = GraphSerializer.Deserialize(root.ToJsonString()); }
                catch (Exception ex) { Add(Err(prefix.Length == 0 ? "$" : prefix.TrimEnd('.'), "Loading failed: " + ex.Message)); return; }
                var graph = load.Graph;
                // wire problems are reported below with their position in the file
                foreach (var wtext in load.Warnings.Where(x => !x.StartsWith("Wire ", StringComparison.Ordinal))) Add(Warn(prefix.Length == 0 ? "load" : prefix + "load", wtext));

                var byId = new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in ids) { var n = graph.Find(Guid.Parse(kv.Key)); if (n != null) byId[kv.Key] = n; }
                if (ReferenceEquals(top, _res) && prefix.Length == 0) { _res.Graph = graph; foreach (var kv in byId) _res.NodesById[kv.Key] = kv.Value; }

                var inputMaps = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);
                for (int k = 0; k < nodes.Count; k++)
                {
                    var jn = (JsonObject)nodes[k];
                    var id = Str(jn["id"]);
                    if (!byId.TryGetValue(id, out var node) || node is MissingNode) continue;
                    var w = Where(prefix, k, Str(jn["label"]), Str(jn["type"]));
                    inputMaps[id] = CheckNode(jn, node, w, id);
                }

                // ---- wires (ports and connections)
                foreach (var (jw, k) in wires.Select((x, i) => ((JsonObject)x, i)))
                {
                    var w = $"{prefix}wires[{k}]";
                    var from = Str(jw["from"]); var to = Str(jw["to"]);
                    if (!byId.TryGetValue(from, out var src) || !byId.TryGetValue(to, out var dst)) continue;
                    if (src is MissingNode || dst is MissingNode || src == dst) continue;
                    int o = (int)jw["output"], i = (int)jw["input"];
                    if (o < 0 || o >= src.Outputs.Count)
                    {
                        Add(Err(w, $"Output {o} does not exist on '{src.DisplayName}' ({src.Info.Id}); outputs: {PortList(src.Outputs)}.", from));
                        continue;
                    }
                    var map = inputMaps.TryGetValue(to, out var im) ? im : null;
                    int ti = map != null && i < map.Length ? map[i] : i;
                    if (ti < 0 || ti >= dst.Inputs.Count)
                    {
                        Add(Err(w, $"Input {i} does not exist on '{dst.DisplayName}' ({dst.Info.Id}); inputs: {PortList(dst.Inputs)}.", to));
                        continue;
                    }
                    var sp = src.Outputs[o]; var tp = dst.Inputs[ti];
                    if (!tp.Sources.Contains(sp))
                    {
                        Add(Err(w, $"'{src.DisplayName}'.{sp.Name} -> '{dst.DisplayName}'.{tp.Name} was not connected (it would create a cycle).", to));
                        continue;
                    }
                    if (PortCompatibility.Check(sp.DataType, tp.DataType) == Compatibility.No)
                        Add(Warn(w, $"'{src.DisplayName}'.{sp.Name} ({NodeCatalog.TypeName(sp.DataType)}) -> '{dst.DisplayName}'.{tp.Name} ({NodeCatalog.TypeName(tp.DataType)}): the types do not fit.", to));
                }

                // ---- after wiring: inputs that can never get data, script code
                for (int k = 0; k < nodes.Count; k++)
                {
                    var jn = (JsonObject)nodes[k];
                    var id = Str(jn["id"]);
                    if (!byId.TryGetValue(id, out var node) || node is MissingNode) continue;
                    var w = Where(prefix, k, Str(jn["label"]), Str(jn["type"]));
                    foreach (var p in node.Inputs.Where(p => p.IsMissing))
                        Add(Warn(w, $"Required input '{p.Name}' has no wire and no value: the node will not run.", id));
                    if (_opt.CheckScripts && node is ScriptNodeBase script) CheckScript(script, w, id);
                    if (node is ComponentInputNode || node is ComponentOutputNode)
                        if (string.IsNullOrWhiteSpace(node.Label)) Add(Warn(w, "Component inputs/outputs need a 'label' (it is the port name of the custom node).", id));
                }

                // ---- cycles through remote sender/receiver names
                try { graph.TopologicalOrder(); }
                catch (InvalidOperationException ex) { Add(Err(prefix.Length == 0 ? "$" : prefix.TrimEnd('.'), ex.Message)); }

                // ---- embedded components: their own graphs
                if (root["components"] is JsonArray comps)
                    for (int c = 0; c < comps.Count; c++)
                        if (comps[c] is JsonObject jc && jc["graph"] is JsonObject g)
                        {
                            CheckGraph(g, $"{prefix}components[{c}].graph.", top);
                            if (Str(jc["kind"]) != "preset" && !(g["nodes"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Any(n => Str(n["type"]) == "core.component.output"))
                                Add(Warn($"{prefix}components[{c}]", "The component has no 'core.component.output' node, so it has no outputs."));
                        }
            }

            private void CheckPortsJson(JsonObject jn, string w, string id, ref bool fatal)
            {
                if (jn["inputs"] != null)
                {
                    if (!(jn["inputs"] is JsonArray ins)) { Add(Err(w + ".inputs", "'inputs' must be an array.", id)); fatal = true; }
                    else for (int i = 0; i < ins.Count; i++)
                    {
                        var wi = $"{w}.inputs[{i}]";
                        if (!(ins[i] is JsonObject ji)) { Add(Err(wi, "An input must be an object {\"name\": ...}.", id)); fatal = true; continue; }
                        foreach (var key in ji.Select(kv => kv.Key).Where(x => !InputKeys.Contains(x))) Add(Warn(wi, $"Unknown key '{key}' (ignored).", id));
                        foreach (var key in new[] { "name", "label", "modifier", "expression", "wires" })
                            if (ji[key] != null && Str(ji[key]) == null) { Add(Err($"{wi}.{key}", $"'{key}' must be text.", id)); fatal = true; }
                        if (Str(ji["modifier"]) is string mod && !ValidModifier(mod)) Add(Warn($"{wi}.modifier", $"Unknown modifier '{mod}' (ignored). Use Collapse, Separate, Compact, Reverse or a combination like \"Collapse, Reverse\".", id));
                        if (Str(ji["wires"]) is string wd && !Enum.TryParse<WireDisplay>(wd, true, out _)) Add(Warn($"{wi}.wires", $"Unknown wire display '{wd}' (ignored). Use normal, faint or hidden.", id));
                        if (Str(ji["expression"]) is string ex) CheckExpression(ex, $"{wi}.expression", id);
                        if (ji["data"] != null) CheckData(ji["data"], $"{wi}.data", id, ref fatal);
                    }
                }
                if (jn["outputs"] != null)
                {
                    if (!(jn["outputs"] is JsonArray outs)) { Add(Err(w + ".outputs", "'outputs' must be an array.", id)); fatal = true; }
                    else for (int i = 0; i < outs.Count; i++)
                    {
                        var wo = $"{w}.outputs[{i}]";
                        if (!(outs[i] is JsonObject jo)) { Add(Err(wo, "An output must be an object {\"name\": ...}.", id)); fatal = true; continue; }
                        foreach (var key in jo.Select(kv => kv.Key).Where(x => !OutputKeys.Contains(x))) Add(Warn(wo, $"Unknown key '{key}' (ignored).", id));
                        foreach (var key in new[] { "name", "label", "modifier", "expression" })
                            if (jo[key] != null && Str(jo[key]) == null) { Add(Err($"{wo}.{key}", $"'{key}' must be text.", id)); fatal = true; }
                        if (Str(jo["modifier"]) is string mod && !ValidModifier(mod)) Add(Warn($"{wo}.modifier", $"Unknown modifier '{mod}' (ignored).", id));
                        if (Str(jo["expression"]) is string ex) CheckExpression(ex, $"{wo}.expression", id);
                    }
                }
            }

            private void CheckExpression(string expression, string w, string id)
            {
                try { ExpressionEvaluator.Evaluate(expression, new Dictionary<string, double> { ["x"] = 1 }); }
                catch (Exception ex) { Add(Warn(w, $"Expression '{expression}' (variable x) does not evaluate for x = 1: {ex.Message}", id)); }
            }

            private void CheckData(JsonNode data, string w, string id, ref bool fatal)
            {
                if (!(data is JsonObject tree)) { Add(Err(w, "'data' must be an object: path -> array of values, e.g. {\"{0}\": [{\"t\": \"num\", \"v\": \"5\"}]}.", id)); fatal = true; return; }
                foreach (var kv in tree)
                {
                    var wp = $"{w}.{kv.Key}";
                    if (!DataPath.TryParse(kv.Key, out _)) { Add(Err(wp, $"Invalid path '{kv.Key}': use \"{{0}}\" or \"{{0;1}}\".", id)); fatal = true; }
                    if (!(kv.Value is JsonArray items)) { Add(Err(wp, "A branch must be an array of values.", id)); fatal = true; continue; }
                    for (int i = 0; i < items.Count; i++)
                    {
                        var item = items[i];
                        var wv = $"{wp}[{i}]";
                        if (item == null) continue;     // null item (empty value) is allowed
                        if (item is JsonValue bare)
                        {
                            Add(Warn(wv, $"Bare value {bare.ToJsonString()}: write it typed, e.g. {{\"t\": \"num\", \"v\": \"5\"}} or {{\"t\": \"str\", \"v\": \"HEB300\"}}.", id));
                            continue;
                        }
                        if (!(item is JsonObject jv)) { Add(Err(wv, "A value must be {\"t\": tag, \"v\": text}.", id)); fatal = true; continue; }
                        var tag = Str(jv["t"]); var v = Str(jv["v"]);
                        if (tag == null || v == null) { Add(Err(wv, "A value needs 't' (tag) and 'v' (value as text), e.g. {\"t\": \"num\", \"v\": \"2.5\"}.", id)); fatal = true; continue; }
                        if (!BaseTags.Contains(tag) && !HostTags.Contains(tag)) { Add(Err(wv, $"Unknown value tag '{tag}'. Use one of: {string.Join(", ", BaseTags)}.", id)); fatal = true; continue; }
                        bool valid = !NumericTags.TryGetValue(tag, out var count) || v.Split(';').Length == count && v.Split(';').All(x => PlainNumber.IsMatch(x.Trim()));
                        if (valid && tag == "int") valid = long.TryParse(v.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out _);
                        if (valid && tag == "bool") valid = v == "1" || v == "0";
                        if (valid) try { ValueSerializer.Read(jv); } catch (Exception) { valid = false; }
                        if (!valid) { Add(Err(wv, $"'{v}' is not a valid '{tag}' value ({TagHelp(tag)}).", id)); fatal = true; }
                    }
                }
            }

            /// <summary>Tags whose value is a list of numbers separated by ';' (and how many).</summary>
            private static readonly Dictionary<string, int> NumericTags = new Dictionary<string, int> { ["num"] = 1, ["int"] = 1, ["pt"] = 3, ["vec"] = 3, ["iv"] = 2, ["line"] = 6, ["pln"] = 9 };
            /// <summary>Plain number with '.' decimals (no thousands separators: "2,5" would be read as 25).</summary>
            private static readonly Regex PlainNumber = new Regex(@"^[-+]?(\d+\.?\d*|\.\d+)([eE][-+]?\d+)?$|^(NaN|Infinity|-Infinity)$");

            private static readonly HashSet<string> HostTags = new HashSet<string> { "tsguid", "fcobj", "blobj" };

            private static string TagHelp(string tag)
            {
                switch (tag)
                {
                    case "num": return "number with '.' as decimal separator, no thousands separator";
                    case "int": return "integer";
                    case "bool": return "\"1\" or \"0\"";
                    case "pt": case "vec": return "\"x;y;z\" with '.' decimals";
                    case "iv": return "\"min;max\"";
                    case "line": return "\"x1;y1;z1;x2;y2;z2\"";
                    case "pln": return "\"ox;oy;oz;xx;xy;xz;yx;yy;yz\"";
                    default: return "see AGENTS.md";
                }
            }

            /// <summary>Checks one loaded node against what the file says. Returns the input map (saved index -> port index) or null.</summary>
            private int[] CheckNode(JsonObject jn, Node node, string w, string id)
            {
                // variable inputs
                if (node is IVariableInputs vi && jn["inputCount"] != null)
                {
                    int want = (int)jn["inputCount"];
                    if (want < vi.MinInputs || want > vi.MaxInputs) Add(Err(w + ".inputCount", $"inputCount {want} is outside {vi.MinInputs}..{vi.MaxInputs}; loaded with {node.Inputs.Count}.", id));
                }
                else if (!(node is IVariableInputs) && jn["inputCount"] != null) Add(Warn(w + ".inputCount", "This node has a fixed number of inputs: 'inputCount' is ignored.", id));
                if (Str(jn["collapse"]) == null && jn["collapse"] != null && ((int)jn["collapse"] < 0 || (int)jn["collapse"] > 2)) Add(Warn(w + ".collapse", "'collapse' is 0 (full), 1 (compact) or 2 (symbol).", id));

                // inputs: matched by name like the loader does
                int[] map = null;
                if (jn["inputs"] is JsonArray ins)
                {
                    var names = ins.Select(j => Str((j as JsonObject)?["name"])).ToList();
                    if (names.Count > 0 && names.Any(n => n == null))
                        Add(Info(w + ".inputs", "Inputs without 'name' are matched by position. Give every input its name, so mistakes can be found.", id));
                    else if (names.Count > 0)
                    {
                        map = GraphSerializer.MapInputs(ins, node);
                        if (map == null && names.Distinct(StringComparer.Ordinal).Count() != names.Count)
                            Add(Warn(w + ".inputs", "Duplicate input names: inputs are matched by position.", id));
                    }
                    if (ins.Count > node.Inputs.Count && map == null)
                        Add(Err(w + ".inputs", $"{ins.Count} inputs given, the node has {node.Inputs.Count}: {PortList(node.Inputs)}.", id));
                    for (int k = 0; k < ins.Count; k++)
                    {
                        var name = names[k];
                        int i = map != null ? map[k] : k;
                        if (i < 0 || i >= node.Inputs.Count)
                        {
                            if (map != null) Add(Err($"{w}.inputs[{k}]", $"Input '{name}' does not exist (dropped). Inputs: {PortList(node.Inputs)}.", id));
                            continue;
                        }
                        var port = node.Inputs[i];
                        if (name != null && name != port.Name)
                            Add(Warn($"{w}.inputs[{k}]", $"Input '{name}' does not exist; its value goes to input {i} '{port.Name}' (by position). Inputs: {PortList(node.Inputs)}.", id));
                        if ((ins[k] as JsonObject)?["data"] is JsonObject)
                            foreach (var item in port.PersistentData.AllData())
                                if (!ValueConverter.TryConvert(item, port.DataType, out _))
                                {
                                    Add(Warn($"{w}.inputs[{k}].data", $"Value {ValueConverter.Describe(item)} cannot be used as {NodeCatalog.TypeName(port.DataType)} for input '{port.Name}'.", id));
                                    break;
                                }
                    }
                }

                if (jn["outputs"] is JsonArray outs)
                {
                    for (int k = 0; k < outs.Count; k++)
                    {
                        var name = Str((outs[k] as JsonObject)?["name"]);
                        if (k >= node.Outputs.Count) Add(Warn($"{w}.outputs[{k}]", $"The node has only {node.Outputs.Count} outputs (ignored).", id));
                        else if (name != null && name != node.Outputs[k].Name) Add(Warn($"{w}.outputs[{k}]", $"Output {k} is '{node.Outputs[k].Name}', not '{name}' (outputs are matched by position).", id));
                    }
                }

                // state: keys the node does not write again were ignored
                if (jn["state"] is JsonObject st && !(node is ComponentNode) && !(node is MultiHostNode))
                {
                    var now = new Dictionary<string, string>();
                    try { node.WriteState(now); } catch { return map; }
                    foreach (var kv in st)
                    {
                        if (!now.TryGetValue(kv.Key, out var v))
                            Add(Warn($"{w}.state.{kv.Key}", $"State key '{kv.Key}' is not used by {node.Info.Id}{(now.Count > 0 ? " (keys: " + string.Join(", ", now.Keys) + ")" : " (it has no state)")}.", id));
                        else if (!SameState(Str(kv.Value), v))
                            Add(Info($"{w}.state.{kv.Key}", $"'{Str(kv.Value)}' was loaded as '{v}'.", id));
                    }
                }
                return map;
            }

            private static bool SameState(string given, string loaded)
            {
                given = (given ?? "").Replace("\r\n", "\n"); loaded = (loaded ?? "").Replace("\r\n", "\n");
                if (given == loaded) return true;
                if (double.TryParse(given, NumberStyles.Float, CultureInfo.InvariantCulture, out var a) && double.TryParse(loaded, NumberStyles.Float, CultureInfo.InvariantCulture, out var b)) return a == b;
                try { return JsonNode.DeepEquals(JsonNode.Parse(given), JsonNode.Parse(loaded)); } catch { return false; }
            }

            private void CheckScript(ScriptNodeBase script, string w, string id)
            {
                foreach (var p in script.InputDefs.Concat(script.OutputDefs))
                {
                    var why = script.ValidateName(p.Name);
                    if (why != null) Add(Err(w + ".state", $"Script port '{p.Name}': {why}", id));
                    if (script.ReservedNames.Contains(p.Name)) Add(Err(w + ".state", $"Script port '{p.Name}': reserved name.", id));
                    if (ScriptCompiler.ResolveType(p.Type) == null) Add(Err(w + ".state", $"Script port '{p.Name}': unknown type '{p.Type}' (use {string.Join(", ", ScriptCompiler.TypeAliases)}).", id));
                }
                CompileResult r;
                try { r = script.Check(script.Code, script.InputDefs, script.OutputDefs); }
                catch (Exception ex) { Add(Warn(w + ".state.code", $"{script.Language} code could not be checked: {ex.Message}", id)); return; }
                foreach (var d in r.Diagnostics.Where(d => d.IsError))
                    Add(Err(w + ".state.code", d.Line > 0 ? $"{script.Language} line {d.Line}, column {d.Column}: {d.Message}" : $"{script.Language}: {d.Message}", id));
                if (!r.Ok && !r.Diagnostics.Any(d => d.IsError))
                    foreach (var e in r.Errors) Add(Err(w + ".state.code", $"{script.Language}: {e}", id));
            }

            private void CheckHost(string type, string w, string id)
            {
                if (_opt.Host == null) return;
                var info = NodeRegistry.Find(type);
                var host = NodeLibraries.HostOf(info);
                if (host == null || host == _opt.Host) return;
                var there = HostNodes.Equivalents(type).FirstOrDefault(e => NodeLibraries.HostOf(NodeRegistry.Find(e)) == _opt.Host);
                if (there == null) Add(Warn(w + ".type", $"'{type}' is a {host} node without a {_opt.Host} counterpart: in {_opt.Host} it stays an inactive placeholder.", id));
                else Add(Info(w + ".type", $"'{type}' loads as '{there}' in {_opt.Host}.", id));
            }

            private static string[] Suggest(string type)
            {
                var all = NodeRegistry.All.Where(i => !i.Hidden && i.Library != "Components").ToList();
                var last = (type ?? "").Split('.').Last().ToLowerInvariant();
                return all.Select(i => (i.Id, d: Math.Min(Distance(i.Id.ToLowerInvariant(), type.ToLowerInvariant()),
                                                         Distance(i.Id.Split('.').Last().ToLowerInvariant(), last) + (i.Id.Split('.')[0] == type.Split('.')[0] ? 0 : 2))))
                    .Where(x => x.d <= Math.Max(2, last.Length / 3))
                    .OrderBy(x => x.d).ThenBy(x => x.Id, StringComparer.Ordinal).Take(3).Select(x => x.Id).ToArray();
            }

            private static int Distance(string a, string b)
            {
                var d = new int[a.Length + 1, b.Length + 1];
                for (int i = 0; i <= a.Length; i++) d[i, 0] = i;
                for (int j = 0; j <= b.Length; j++) d[0, j] = j;
                for (int i = 1; i <= a.Length; i++)
                    for (int j = 1; j <= b.Length; j++)
                        d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                return d[a.Length, b.Length];
            }
        }

        // ---------------- solve without host

        /// <summary>
        /// Solves the loaded graph without a host program: host nodes (Tekla, FreeCAD, Blender) are switched off, so nothing is
        /// created anywhere. Errors and warnings of the other nodes are reported (nodes after a host node are skipped).
        /// </summary>
        public static void SolveWithoutHost(ValidationResult res)
        {
            var g = res.Graph;
            if (g == null) return;
            var off = new HashSet<Node>(AllNodes(g).Where(n => n is MissingNode || n is MultiHostNode || n is Parametrus.Core.Hosting.IHostBakeNode || NodeLibraries.HostOf(n.Info) != null));
            foreach (var n in off) n.Enabled = false;
            // nodes downstream of a switched off node get no data: their messages are not meaningful
            var after = new HashSet<Node>();
            var queue = new Queue<Node>(off);
            while (queue.Count > 0)
                foreach (var t in queue.Dequeue().Outputs.SelectMany(o => o.Targets).Select(p => p.Owner))
                    if (after.Add(t)) queue.Enqueue(t);
            try { g.Solve(); }
            catch (Exception ex) { res.Issues.Add(Err("solve", ex.Message)); return; }
            var where = res.NodesById.ToDictionary(kv => kv.Value, kv => kv.Key);
            foreach (var n in g.Nodes.Where(n => !off.Contains(n) && !after.Contains(n)))
                foreach (var m in n.Messages.Where(m => m.Level != MessageLevel.Remark))
                    res.Issues.Add(new Issue
                    {
                        Level = m.Level == MessageLevel.Error ? IssueLevel.Error : IssueLevel.Warning,
                        Where = $"solve '{n.DisplayName}' ({n.Info.Id})", NodeId = where.TryGetValue(n, out var id) ? id : null, Message = m.Text,
                    });
            if (off.Count > 0)
                res.Issues.Add(Info("solve", $"{off.Count} host node(s) switched off{(after.Count > 0 ? $", {after.Count} node(s) after them not checked" : "")}."));
        }

        /// <summary>The nodes of a graph, also those inside its custom nodes.</summary>
        public static IEnumerable<Node> AllNodes(NodeGraph g) =>
            g.Nodes.SelectMany(n => n is ComponentNode c && c.InnerGraph != null ? new Node[] { n }.Concat(AllNodes(c.InnerGraph)) : new[] { n });

        // ---------------- helpers

        private static string Where(string prefix, int k, string label, string type) =>
            $"{prefix}nodes[{k}]" + (type != null || label != null ? $" ({(label != null ? "'" + label + "' " : "")}{type})".Replace(" )", ")") : "");

        private static string PortList(IEnumerable<Port> ports)
        {
            var l = ports.Select(p => $"{p.Index} {p.Name}").ToList();
            return l.Count == 0 ? "none" : string.Join(", ", l);
        }

        private static bool ValidModifier(string m) =>
            Enum.TryParse<PortModifier>(m.Replace("Flatten", "Collapse").Replace("Graft", "Separate").Replace("Simplify", "Compact"), out var v)
            && m.Split(',').All(p => Enum.IsDefined(typeof(PortModifier), p.Trim()) || p.Trim() == "Flatten" || p.Trim() == "Graft" || p.Trim() == "Simplify") && v >= 0;

        private static string Str(JsonNode n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        private static bool IsBool(JsonNode n) => n is JsonValue v && v.TryGetValue<bool>(out _);
        private static bool IsNumber(JsonNode n) => n is JsonValue v && v.TryGetValue<double>(out _);
        private static bool IsInt(JsonNode n) => n is JsonValue v && v.TryGetValue<int>(out _);
    }
}
