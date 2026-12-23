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
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Parametrus.Cli;
using Parametrus.Core.Data;
using Parametrus.Core.Graph;
using Parametrus.Core.Mcp;
using Parametrus.Core.Serialization;

namespace Parametrus.Agent
{
    /// <summary>How changes by an agent reach the file.</summary>
    public enum ApplyMode
    {
        /// <summary>A patch is only previewed (diff + validation) and gets a proposal token; writing needs that token.</summary>
        Propose,
        /// <summary>A patch with apply=true is written at once (a snapshot is taken first, so it can be undone).</summary>
        Direct,
    }

    public sealed class AgentOptions
    {
        /// <summary>Folders the tools may read and write (.prmtrs files only). Empty = current directory.</summary>
        public List<string> Roots { get; } = new List<string>();
        /// <summary>File used when a tool call gives no "file".</summary>
        public string DefaultFile { get; set; }
        public ApplyMode Mode { get; set; } = ApplyMode.Propose;
        /// <summary>Allow solving graphs that contain C#/Python script nodes (their code runs in this process).</summary>
        public bool AllowScripts { get; set; }
        /// <summary>No write tools at all.</summary>
        public bool ReadOnly { get; set; }
        /// <summary>Connection to the project open in the running editor (null = files only).</summary>
        public ILiveEditor Live { get; set; }
    }

    public sealed class ToolException : Exception { public ToolException(string m) : base(m) { } }

    /// <summary>The tools an agent uses on a Parametrus graph file. Every method takes and returns JSON; see <see cref="AgentToolDefinitions"/>.</summary>
    public sealed class AgentTools
    {
        private readonly AgentOptions _opt;
        private readonly Dictionary<string, (string fileHash, string opsHash)> _proposals = new Dictionary<string, (string, string)>();
        /// <summary>The graph as it would be after a previewed patch (for graph_image).</summary>
        private readonly Dictionary<string, (string file, string text)> _previews = new Dictionary<string, (string, string)>();

        public AgentTools(AgentOptions options = null)
        {
            _opt = options ?? new AgentOptions();
            if (_opt.Roots.Count == 0) _opt.Roots.Add(Directory.GetCurrentDirectory());
            NodeLibraries.RegisterAll();
        }

        public AgentOptions Options => _opt;

        public JsonNode Call(string tool, JsonObject args)
        {
            args = args ?? new JsonObject();
            _liveInfoLoaded = false; _liveInfo = null;
            switch (tool)
            {
                case "editor_info": return EditorInfo();
                case "catalog_search": return CatalogSearch(args);
                case "node_describe": return NodeDescribe(args);
                case "docs_read": return DocsRead(args);
                case "graph_get": return GraphGet(args);
                case "graph_image": return GraphImage(args);
                case "graph_validate": return GraphValidate(args);
                case "node_output": return NodeOutput(args);
                case "graph_preview": return GraphPatchTool(args, true);
                case "graph_patch": return GraphPatchTool(args, false);
                case "graph_new": return GraphNew(args);
                case "history_list": return HistoryList(args);
                case "history_diff": return HistoryDiff(args);
                case "history_restore": return HistoryRestore(args);
                case "model_get": return Model("get", args);
                case "model_select": return Model("select", args);
                case "model_preview": NoWrite(); return Model("preview", args);
                case "model_patch": NoWrite(); return Model("patch", args);
                case "model_delete": NoWrite(); return Model("delete", args);
                default: throw new ToolException($"Unknown tool '{tool}'.");
            }
        }

        // ---------------- catalogue and docs

        private JsonNode CatalogSearch(JsonObject a)
        {
            var text = Str(a, "query") ?? "";
            var host = Str(a, "host")?.ToLowerInvariant();
            int limit = Int(a, "limit", 30);
            var list = new JsonArray();
            int total = 0;
            foreach (var i in NodeCatalog.Nodes().Where(i => !i.Hidden && i.Matches(text)))
            {
                var h = NodeLibraries.HostOf(i);
                if (host != null && h != null && h != host) continue;
                Node n;
                try { n = NodeRegistry.Create(i.Id); } catch (Exception) { continue; }
                total++;
                if (list.Count >= limit) continue;
                list.Add(new JsonObject
                {
                    ["id"] = i.Id, ["name"] = i.Name, ["host"] = h,
                    ["inputs"] = new JsonArray(n.Inputs.Select(p => (JsonNode)(p.Name + (p.IsRequired ? "*" : "") + ":" + NodeCatalog.TypeName(p.DataType))).ToArray()),
                    ["outputs"] = new JsonArray(n.Outputs.Select(p => (JsonNode)(p.Name + ":" + NodeCatalog.TypeName(p.DataType))).ToArray()),
                });
            }
            return new JsonObject { ["total"] = total, ["shown"] = list.Count, ["nodes"] = list, ["note"] = "* = required input. Use node_describe for defaults, enum values and state keys." };
        }

        private JsonNode NodeDescribe(JsonObject a)
        {
            var id = Str(a, "id") ?? throw new ToolException("\"id\" is required.");
            var info = NodeRegistry.Find(id) ?? NodeRegistry.Find(Parametrus.Core.Hosting.HostNodes.Resolve(id));
            if (info == null && Parametrus.Core.Serialization.GraphSerializer.RenamedIds.TryGetValue(id, out var renamed)) info = NodeRegistry.Find(renamed);
            if (info == null)
            {
                var sugg = NodeCatalog.Nodes().Where(i => !i.Hidden && i.Matches(id.Split('.').Last())).Take(5).Select(i => i.Id);
                throw new ToolException($"Unknown node id '{id}'. Similar: {string.Join(", ", sugg)}. Use catalog_search.");
            }
            return NodeCatalog.Describe(info);
        }

        private JsonNode DocsRead(JsonObject a)
        {
            var topic = (Str(a, "topic") ?? "agents").ToLowerInvariant();
            var name = topic == "agents" ? "AGENTS.md" : throw new ToolException("Topics: agents (file format, data model, workflow).");
            var asm = typeof(AgentTools).Assembly;
            using (var s = asm.GetManifestResourceStream(name))
            {
                if (s == null) throw new ToolException($"{name} is not part of this build.");
                using (var r = new StreamReader(s, Encoding.UTF8)) return new JsonObject { ["topic"] = topic, ["text"] = r.ReadToEnd() };
            }
        }

        // ---------------- reading a graph

        private JsonNode GraphGet(JsonObject a)
        {
            var file = Resolve(a);
            var doc = Parse(ReadText(file), file);
            var res = GraphValidator.Validate(doc.ToJsonString(), new ValidationOptions { CheckScripts = false });
            var nodes = (doc["nodes"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
            var wanted = (a["nodes"] as JsonArray)?.Select(x => (string)x).ToList();
            bool full = string.Equals(Str(a, "detail"), "full", StringComparison.OrdinalIgnoreCase);
            int offset = Int(a, "offset", 0), max = Int(a, "max_nodes", 120);
            var sel = wanted != null ? nodes.Where(n => wanted.Contains((string)n["id"], StringComparer.OrdinalIgnoreCase) || wanted.Contains((string)n["label"], StringComparer.OrdinalIgnoreCase)).ToList() : nodes;
            var page = wanted != null ? sel : sel.Skip(offset).Take(max).ToList();
            var text = doc.ToJsonString();
            var measured = Measure(file, text, out bool exact);
            var boxes = LayoutInfo.Boxes(doc, res, measured);
            var boxById = boxes.GroupBy(b => b.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var outNodes = new JsonArray();
            foreach (var n in page)
            {
                var id = (string)n["id"];
                var o = new JsonObject { ["id"] = id, ["type"] = (string)n["type"], ["label"] = (string)n["label"], ["x"] = n["x"]?.DeepClone(), ["y"] = n["y"]?.DeepClone() };
                if (id != null && boxById.TryGetValue(id, out var box)) { o["w"] = Math.Round(box.W); o["h"] = Math.Round(box.H); }
                if (full) { var c = (JsonObject)n.DeepClone(); c.Remove("id"); c.Remove("type"); c.Remove("label"); c.Remove("x"); c.Remove("y"); foreach (var kv in c.ToList()) o[kv.Key] = kv.Value?.DeepClone(); }
                else
                {
                    if (n["inputs"] is JsonArray ins)
                    {
                        var set = new JsonObject();
                        foreach (var p in ins.OfType<JsonObject>())
                        {
                            var d = Brief(p);
                            if (d != null) set[(string)p["name"]] = d;
                        }
                        if (set.Count > 0) o["inputs_set"] = set;
                    }
                    if (n["state"] is JsonObject st && st.Count > 0) o["state"] = BriefState(st);
                    foreach (var k in new[] { "enabled", "preview", "lacing", "inputCount" }) if (n[k] != null) o[k] = n[k].DeepClone();
                }
                if (res.NodesById.TryGetValue(id, out var node))
                {
                    o["ports_in"] = new JsonArray(node.Inputs.Select(p => (JsonNode)$"{p.Index} {p.Name}").ToArray());
                    o["ports_out"] = new JsonArray(node.Outputs.Select(p => (JsonNode)$"{p.Index} {p.Name}").ToArray());
                }
                outNodes.Add(o);
            }
            var ids = new HashSet<string>(page.Select(n => (string)n["id"]), StringComparer.OrdinalIgnoreCase);
            var byId = nodes.Where(n => n["id"] != null).GroupBy(n => (string)n["id"], StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            string Port(string nid, int? idx, bool input)
            {
                if (res.NodesById.TryGetValue(nid ?? "", out var node) && idx.HasValue)
                {
                    var ports = input ? node.Inputs.Cast<Port>() : node.Outputs.Cast<Port>();
                    var p = ports.FirstOrDefault(x => x.Index == idx.Value);
                    if (p != null) return $"{idx}:{p.Name}";
                }
                return idx?.ToString() ?? "?";
            }
            var wires = new JsonArray();
            foreach (var w in (doc["wires"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                string f = (string)w["from"], t = (string)w["to"];
                if (wanted != null && !ids.Contains(f ?? "") && !ids.Contains(t ?? "")) continue;
                if (wanted == null && !(ids.Contains(f ?? "") || ids.Contains(t ?? ""))) continue;
                wires.Add($"{f}[{Port(f, (int?)w["output"], false)}] -> {t}[{Port(t, (int?)w["input"], true)}]");
            }
            var r = new JsonObject
            {
                ["file"] = file,
                ["meta"] = doc["meta"]?.DeepClone(),
                ["node_count"] = nodes.Count, ["wire_count"] = (doc["wires"] as JsonArray)?.Count ?? 0,
                ["nodes_shown"] = outNodes.Count, ["offset"] = wanted != null ? 0 : offset,
                ["nodes"] = outNodes, ["wires"] = wires,
                ["groups"] = new JsonArray((doc["groups"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Select(g => (JsonNode)new JsonObject { ["name"] = (string)g["name"], ["color"] = (string)g["color"], ["frame"] = LayoutInfo.Frame(g, boxById), ["members"] = g["members"]?.DeepClone() }).ToArray()),
                ["layout"] = LayoutInfo.Report(doc, res, boxes, exact),
                ["components"] = new JsonArray((doc["components"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Select(c => (JsonNode)new JsonObject { ["id"] = (string)c["id"], ["name"] = (string)c["name"] }).ToArray()),
                ["issues"] = res.Errors + res.Warnings,
            };
            if (wanted == null && offset + max < nodes.Count) r["next_offset"] = offset + max;
            return r;
        }

        private static JsonNode Brief(JsonObject port)
        {
            var parts = new List<string>();
            if (port["data"] is JsonObject d)
            {
                var items = d.SelectMany(kv => (kv.Value as JsonArray ?? new JsonArray()).Select(x => x is JsonObject io ? ((string)io["t"] + ":" + (string)io["v"]) : "null")).ToList();
                var paths = d.Count;
                parts.Add(items.Count <= 6 ? string.Join(", ", items) : string.Join(", ", items.Take(6)) + $", ... ({items.Count} items)");
                if (paths > 1) parts.Add($"{paths} branches");
            }
            foreach (var k in new[] { "modifier", "expression", "label", "wires" }) if (port[k] != null) parts.Add($"{k}={port[k].ToJsonString().Trim('"')}");
            return parts.Count == 0 ? null : (JsonNode)string.Join("; ", parts);
        }

        private static JsonObject BriefState(JsonObject st)
        {
            var o = new JsonObject();
            foreach (var kv in st)
            {
                var s = (string)kv.Value ?? "";
                o[kv.Key] = s.Length > 300 ? s.Substring(0, 300) + $"... ({s.Length} chars; graph_get detail=full for all)" : s;
            }
            return o;
        }

        private JsonNode GraphValidate(JsonObject a)
        {
            var file = Resolve(a);
            var text = ReadText(file);
            var opt = new ValidationOptions { Host = Str(a, "host")?.ToLowerInvariant(), Solve = Bool(a, "solve", false), CheckScripts = Bool(a, "check_scripts", true) };
            if (opt.Host != null && !NodeLibraries.Hosts.Contains(opt.Host)) throw new ToolException("host must be tekla, freecad, blender or detailcraft.");
            var res = GraphValidator.Validate(text, opt);
            if (opt.Solve && res.Ok)
            {
                RequireScriptConsent(res.Graph);
                GraphValidator.SolveWithoutHost(res);
            }
            return ValidationJson(res, file);
        }

        private static JsonObject ValidationJson(ValidationResult res, string file) => new JsonObject
        {
            ["file"] = file, ["ok"] = res.Errors == 0, ["errors"] = res.Errors, ["warnings"] = res.Warnings,
            ["issues"] = new JsonArray(res.Issues.Select(i => (JsonNode)i.ToJson()).ToArray()),
        };

        private JsonNode NodeOutput(JsonObject a)
        {
            var file = Resolve(a);
            var res = GraphValidator.Validate(ReadText(file), new ValidationOptions { Solve = true });
            if (!res.Ok) return new JsonObject { ["solved"] = false, ["note"] = "The graph has errors; fix them first.", ["validation"] = ValidationJson(res, file) };
            RequireScriptConsent(res.Graph);
            GraphValidator.SolveWithoutHost(res);
            var wanted = (a["nodes"] as JsonArray)?.Select(x => (string)x).ToList();
            int maxItems = Int(a, "max_items", 8);
            var ids = res.NodesById.ToDictionary(kv => kv.Value, kv => kv.Key);
            var arr = new JsonArray();
            foreach (var n in res.NodesById.Values.Distinct().OrderBy(n => n.X).ThenBy(n => n.Y))
            {
                if (n.Outputs.Count == 0 || !n.Enabled) continue;
                var id = ids[n];
                if (wanted != null && !wanted.Contains(id, StringComparer.OrdinalIgnoreCase) && !wanted.Contains(n.DisplayName, StringComparer.OrdinalIgnoreCase)) continue;
                var o = new JsonObject();
                foreach (var p in n.Outputs) o[p.Name] = Summary(p.Data, maxItems);
                var node = new JsonObject { ["id"] = id, ["name"] = n.DisplayName, ["type"] = n.Info.Id, ["outputs"] = o };
                var msgs = n.Messages.Where(m => m.Level != MessageLevel.Remark).Select(m => (JsonNode)$"{m.Level}: {m.Text}").ToArray();
                if (msgs.Length > 0) node["messages"] = new JsonArray(msgs);
                arr.Add(node);
            }
            return new JsonObject
            {
                ["solved"] = true, ["note"] = "Host nodes (Tekla/FreeCAD/Blender) are switched off in this check; nodes after them have no data.",
                ["nodes"] = arr, ["validation"] = ValidationJson(res, file),
            };
        }

        private static JsonObject Summary(DataTree t, int maxItems)
        {
            if (t == null || t.IsEmpty) return new JsonObject { ["count"] = 0 };
            var items = t.AllData().ToList();
            return new JsonObject
            {
                ["count"] = items.Count, ["branches"] = t.BranchCount,
                ["paths"] = string.Join(" ", t.Paths.Take(5).Select(p => p.ToString())) + (t.BranchCount > 5 ? " ..." : ""),
                ["values"] = new JsonArray(items.Take(maxItems).Select(x => (JsonNode)(x == null ? "null" : DisplayFormatter.Format(x))).ToArray()),
            };
        }

        private void RequireScriptConsent(NodeGraph g)
        {
            if (_opt.AllowScripts || g == null) return;
            var scripts = GraphValidator.AllNodes(g).Where(n => n.Info != null && n.Info.Id.StartsWith("script.")).ToList();
            if (scripts.Count > 0)
                throw new ToolException($"The graph has {scripts.Count} script node(s). Solving runs their C#/Python code inside this server, so it is off by default. " +
                                        "The user can allow it by starting the server with --allow-scripts. graph_validate without solve still compiles and checks the code.");
        }

        // ---------------- changing a graph

        private JsonNode GraphNew(JsonObject a)
        {
            NoWrite();
            var file = Resolve(a, mustExist: false);
            if (IsLive(file) || File.Exists(file)) throw new ToolException($"{file} exists already.");
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            var doc = new JsonObject
            {
                ["format"] = "parametrus-graph", ["version"] = 1,
                ["meta"] = new JsonObject { ["description"] = Str(a, "description") ?? "" },
                ["nodes"] = new JsonArray(), ["wires"] = new JsonArray(),
            };
            File.WriteAllText(file, Json.Compact(doc) + "\n", new UTF8Encoding(false));
            GraphHistory.Snapshot(file, "agent: new graph");
            return new JsonObject { ["file"] = file, ["created"] = true };
        }

        private JsonNode GraphPatchTool(JsonObject a, bool preview)
        {
            NoWrite();
            var file = Resolve(a);
            var ops = a["ops"] as JsonArray ?? throw new ToolException("\"ops\" (list of operations) is required.");
            if (ops.Count == 0) throw new ToolException("\"ops\" is empty.");
            // in YOLO mode the user has allowed everything for the project open in the editor
            bool propose = _opt.Mode == ApplyMode.Propose && !(IsLive(file) && LiveInfo().Yolo);
            // "apply" is not in the schema any more: graph_patch writes, except without the token it needs in propose mode
            var apply = !preview && Bool(a, "apply", !propose || Str(a, "proposal") != null);
            var reason = Str(a, "reason");
            var text = ReadText(file);
            var doc = Parse(text, file);
            var patch = GraphPatch.Apply(doc, ops, d => Measure(file, d.ToJsonString(), out _));
            var fileHash = Sha(text);
            var opsHash = Sha(ops.ToJsonString());
            var result = new JsonObject { ["file"] = file, ["applied"] = false };

            if (!patch.Ok)
            {
                result["ok"] = false;
                result["errors"] = new JsonArray(patch.Errors.Select(e => (JsonNode)e).ToArray());
                result["note"] = "Nothing was changed (a patch is all-or-nothing). Fix the operation and send the whole patch again.";
                return result;
            }

            var after = patch.Document;
            var res = GraphValidator.Validate(after.ToJsonString(), new ValidationOptions { Solve = false });
            var before = GraphValidator.Validate(text, new ValidationOptions());
            result["ok"] = true;
            result["diff"] = GraphDiff.Compare(doc, after);
            var afterText = after.ToJsonString();
            var afterRes = GraphValidator.Validate(afterText, new ValidationOptions { CheckScripts = false });
            var afterSizes = Measure(file, afterText, out bool exactSizes);
            result["layout"] = LayoutInfo.Report(after, afterRes, LayoutInfo.Boxes(after, afterRes, afterSizes), exactSizes);
            result["validation"] = ValidationJson(res, file);
            result["new_nodes"] = new JsonObject(patch.Added.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode)kv.Value)));
            var scripts = ScriptChanges(doc, after);
            if (scripts.Count > 0)
            {
                result["script_warning"] = "WARNING: this patch adds or changes script code (" + string.Join(", ", scripts) +
                    "). Scripts run with the user's rights inside Parametrus. Show the code to the user and let them review it before it is run.";
                result["script_review_required"] = true;
            }
            if (res.Errors > before.Errors) result["warning"] = "The patch adds validation errors (see validation). Fix them before applying.";

            if (!apply)
            {
                var token = opsHash.Substring(0, 12);
                _proposals[token] = (fileHash, opsHash);
                _previews[token] = (file, Json.Compact(after));
                result["proposal"] = token;
                result["next"] = propose
                    ? "Preview only. Show the diff to the user; to write it, call graph_patch with the same ops and proposal=\"" + token + "\"."
                    : "Preview only. To write it, call graph_patch with the same ops.";
                return result;
            }

            if (propose)
            {
                var token = Str(a, "proposal");
                if (token == null || !_proposals.TryGetValue(token, out var p) || p.opsHash != opsHash)
                    throw new ToolException("Apply mode is 'propose': first call graph_preview to get a diff and a proposal token, then graph_patch with proposal=<token> and the same ops.");
                if (p.fileHash != fileHash)
                    throw new ToolException("The file changed since the proposal was made. Call graph_preview again to get a fresh proposal.");
            }
            if (res.Errors > before.Errors && !Bool(a, "allow_errors", false))
                throw new ToolException("The patch adds validation errors; refusing to write. Fix it, or pass allow_errors=true if this is intended.");

            var newText = Json.Compact(after) + "\n";
            var snapReason = "agent: " + (reason ?? $"{patch.Applied} operation(s)");
            string undoTo, versionId;
            if (IsLive(file))
            {
                bool saved = file != UntitledToken;
                if (saved) GraphHistory.SnapshotText(file, text, "agent: before " + (reason ?? "patch"));
                undoTo = saved ? GraphHistory.List(file).LastOrDefault()?.Id : null;
                var note = _opt.Live.Set(newText, reason ?? "agent", LiveEditor.Hash(text));
                versionId = saved ? GraphHistory.SnapshotText(file, newText, snapReason)?.Id : null;
                result["live"] = true;
                if (note != null) result["editor"] = note;
            }
            else
            {
                GraphHistory.Snapshot(file, "agent: before " + (reason ?? "patch"));
                undoTo = GraphHistory.List(file).LastOrDefault()?.Id; // the state before this patch (an older identical snapshot counts)
                File.WriteAllText(file, newText, new UTF8Encoding(false));
                versionId = GraphHistory.Snapshot(file, snapReason)?.Id;
            }
            result["applied"] = true;
            result["version"] = versionId;
            result["undo_to"] = undoTo;
            result["undo"] = undoTo == null
                ? "The user can take this change back with Undo (Ctrl+Z) in the editor."
                : "history_restore with id=undo_to takes this change back (history_diff shows what differs); in the editor Undo (Ctrl+Z) does the same.";
            _proposals.Remove(opsHash.Substring(0, 12));
            return result;
        }

        /// <summary>Script nodes (C#/Python) that are new or whose code changed in <paramref name="after"/>.</summary>
        private static List<string> ScriptChanges(JsonObject before, JsonObject after)
        {
            string Code(JsonObject n) => n["state"] is JsonObject st ? (string)st["code"] : null;
            var old = (before["nodes"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Where(n => n["id"] != null).GroupBy(n => (string)n["id"], StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var list = new List<string>();
            foreach (var n in (after["nodes"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                var type = (string)n["type"];
                if (type == null || !type.StartsWith("script.", StringComparison.OrdinalIgnoreCase)) continue;
                var id = (string)n["id"];
                if (id == null || !old.TryGetValue(id, out var o) || Code(o) != Code(n)) list.Add(((string)n["label"] ?? type) + " [" + type + "]");
            }
            return list;
        }

        // ---------------- layout and picture

        /// <summary>Node sizes from the running editor (null: none can measure; then they are estimated).</summary>
        private Dictionary<string, (double W, double H)> Measure(string file, string text, out bool exact)
        {
            exact = false;
            if (_opt.Live == null || LiveInfo() == null) return null;
            JsonObject r;
            try { r = _opt.Live.Layout(text); }
            catch (Exception ex) when (!(ex is ToolException)) { return null; }
            if (!(r?["sizes"] is JsonObject s)) return null;
            exact = true;
            return s.Where(kv => kv.Value is JsonArray a && a.Count == 2)
                    .ToDictionary(kv => kv.Key, kv => ((double)kv.Value[0], (double)kv.Value[1]), StringComparer.OrdinalIgnoreCase);
        }

        private JsonNode GraphImage(JsonObject a)
        {
            var proposal = Str(a, "proposal");
            string file, text;
            if (proposal != null)
            {
                if (!_previews.TryGetValue(proposal, out var p)) throw new ToolException("Unknown proposal; preview the patch with graph_patch again.");
                (file, text) = p;
            }
            else
            {
                file = Resolve(a);
                text = IsLive(file) ? null : File.ReadAllText(file);   // null: the editor draws what it shows, with its solved values
            }
            if (_opt.Live == null || LiveInfo() == null)
                throw new ToolException("A picture needs a running Parametrus editor with live access (AI agent > Connect AI agent). Without it use graph_get: x, y, w, h and 'layout' describe the arrangement.");

            var req = new JsonObject { ["numbers"] = Bool(a, "numbers", true), ["max_width"] = Int(a, "max_width", 1600) };
            if (text != null) req["text"] = text;
            var doc = Parse(text ?? _opt.Live.Get(), file);
            var wanted = (a["nodes"] as JsonArray)?.Select(x => (string)x).ToList();
            if (Str(a, "group") is string group)
            {
                var g = (doc["groups"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(x => string.Equals((string)x["name"], group, StringComparison.OrdinalIgnoreCase))
                        ?? throw new ToolException($"No group '{group}'.");
                wanted = (g["members"] as JsonArray ?? new JsonArray()).Select(x => (string)x).ToList();
            }
            if (wanted != null)
            {
                var ids = (doc["nodes"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
                    .Where(n => wanted.Contains((string)n["id"], StringComparer.OrdinalIgnoreCase) || wanted.Contains((string)n["label"], StringComparer.OrdinalIgnoreCase))
                    .Select(n => (JsonNode)(string)n["id"]).ToArray();
                if (ids.Length == 0) throw new ToolException("None of these nodes exist.");
                req["nodes"] = new JsonArray(ids);
            }
            var r = _opt.Live.Image(req);
            var result = new JsonObject { ["file"] = file };
            if (proposal != null) result["shows"] = "preview of proposal " + proposal + " (not applied)";
            foreach (var kv in r.ToList()) result[kv.Key == "png" ? ImageKey : kv.Key] = kv.Value?.DeepClone();
            return result;
        }

        /// <summary>Result property holding a base64 PNG; the protocol layer sends it as a picture, not as text.</summary>
        public const string ImageKey = "_image_png";

        // ---------------- history

        private JsonNode HistoryList(JsonObject a)
        {
            var file = Resolve(a);
            var list = GraphHistory.List(file);
            return new JsonObject
            {
                ["file"] = file, ["folder"] = GraphHistory.HistoryDir(file),
                ["versions"] = new JsonArray(list.Reverse().Take(Int(a, "limit", 30)).Select(e => (JsonNode)new JsonObject
                    { ["id"] = e.Id, ["time"] = e.Time.ToString("o"), ["reason"] = e.Reason, ["pinned"] = e.Pinned, ["bytes"] = e.Size }).ToArray()),
                ["count"] = list.Count,
            };
        }

        private JsonNode HistoryDiff(JsonObject a)
        {
            var file = Resolve(a);
            JsonObject Get(string id) => id == null || id == "current" ? Parse(ReadText(file), file) : Parse(GraphHistory.ReadText(file, id), id);
            var from = Str(a, "from");
            if (from == null) throw new ToolException("\"from\" (version id from history_list) is required; \"to\" defaults to the current file.");
            var d = GraphDiff.Compare(Get(from), Get(Str(a, "to")));
            d["from"] = from;
            d["to"] = Str(a, "to") ?? "current";
            return d;
        }

        private JsonNode HistoryRestore(JsonObject a)
        {
            NoWrite();
            var file = Resolve(a);
            var id = Str(a, "id") ?? throw new ToolException("\"id\" (version id from history_list) is required.");
            if (IsLive(file))
            {
                if (file == UntitledToken) throw new ToolException("The open graph was never saved, so it has no versions.");
                var old = GraphHistory.ReadText(file, id);
                var cur = ReadText(file);
                GraphHistory.SnapshotText(file, cur, "before restore of " + id);
                var note = _opt.Live.Set(old, "restore of " + id, LiveEditor.Hash(cur));
                var ev = GraphHistory.SnapshotText(file, old, "restore of " + id);
                return new JsonObject { ["file"] = file, ["live"] = true, ["restored"] = id, ["new_version"] = ev?.Id, ["editor"] = note, ["note"] = "The open graph in the editor was replaced (Undo works there). The state before was kept as its own version." };
            }
            var e = GraphHistory.Restore(file, id);
            return new JsonObject { ["file"] = file, ["restored"] = id, ["new_version"] = e?.Id, ["note"] = "The state before the restore was kept as its own version." };
        }

        // ---------------- helpers

        private void NoWrite()
        {
            if (_opt.ReadOnly) throw new ToolException("The server runs read-only (--read-only); this tool changes files.");
        }

        /// <summary>Name of the open graph when it was never saved (no path).</summary>
        public const string UntitledToken = "live:untitled";
        private LiveState _liveInfo;
        private bool _liveInfoLoaded;

        /// <summary>The project open in the editor, when live access is possible and allowed (else null).</summary>
        private LiveState LiveInfo()
        {
            if (_opt.Live == null) return null;
            if (!_liveInfoLoaded)
            {
                _liveInfoLoaded = true;
                try { _liveInfo = _opt.Live.Info(); } catch (Exception ex) when (!(ex is ToolException)) { _liveInfo = null; }
            }
            return _liveInfo != null && _liveInfo.Enabled ? _liveInfo : null;
        }

        private static bool SamePath(string a, string b) =>
            string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

        /// <summary>The file is the project open in the editor: reading and writing go through the editor.</summary>
        private bool IsLive(string file)
        {
            var li = LiveInfo();
            if (li == null) return false;
            return file == UntitledToken ? li.File == null : li.File != null && SamePath(file, li.File);
        }

        private string ReadText(string file) => IsLive(file) ? _opt.Live.Get() : File.ReadAllText(file);

        /// <summary>The direct model tools only pass the request on: the editor owns the host connection and all rules.</summary>
        private JsonNode Model(string action, JsonObject a)
        {
            if (_opt.Live == null) throw new ToolException("Direct model tools need the running Parametrus editor; this server was started with --no-live.");
            if (LiveInfo() == null) throw new ToolException("No Parametrus editor with live access is running (editor_info says why). Start the editor and connect it to Tekla Structures, FreeCAD or Blender.");
            var request = (JsonObject)a.DeepClone();
            request["action"] = action;
            return _opt.Live.Model(request);
        }

        private JsonNode EditorInfo()
        {
            var o = new JsonObject();
            if (_opt.Live == null) { o["editor"] = "not available"; return o; }
            LiveState li = null;
            try { li = _opt.Live.Info(); } catch (Exception ex) when (!(ex is ToolException)) { }
            if (li == null) { o["editor"] = "not running"; o["note"] = "No Parametrus editor was found. Work on .prmtrs files in the allowed folders."; return o; }
            o["editor"] = "running";
            o["live_access"] = li.Enabled;
            if (!li.Enabled) { o["note"] = "The user switched live access off (AI agent > Connect AI agent in the editor). Work on files."; return o; }
            o["file"] = li.File ?? UntitledToken;
            o["saved"] = li.File != null;
            o["unsaved_changes"] = li.Dirty;
            o["solving"] = li.Solving;
            if (li.Yolo) o["yolo"] = "The user switched on YOLO mode for this project and the model open with it: write without asking in the chat or waiting for a yes. Still say what you changed.";
            o["note"] = "Tools without \"file\" (or file=\"live\") work on this open project; changes appear in the editor and can be undone there. The editor decides itself whether to solve afterwards.";
            return o;
        }

        private string Resolve(JsonObject a, bool mustExist = true)
        {
            var f = Str(a, "file");
            var li = LiveInfo();
            bool wantsLive = string.Equals(f, "live", StringComparison.OrdinalIgnoreCase);
            if (li != null && (wantsLive || (f == null && _opt.DefaultFile == null))) return li.File ?? UntitledToken;
            if (wantsLive) throw new ToolException("No editor with live access is running (editor_info says why). Give the path of a .prmtrs file.");
            f = f ?? _opt.DefaultFile ?? throw new ToolException("\"file\" (path of a .prmtrs file) is required.");
            var full = Path.GetFullPath(f, _opt.Roots[0]);
            // the project open in the editor is shared on purpose (live access is a setting of the editor), also outside the folders
            if (li?.File != null && SamePath(full, li.File)) return full;
            if (!Parametrus.Core.Compat.LegacyNames.IsGraphFile(full)) throw new ToolException("Only .prmtrs files (and old .nodus files) can be used.");
            var cmp = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            bool inside = _opt.Roots.Any(r =>
            {
                var root = Path.GetFullPath(r).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                return full.StartsWith(root, cmp);
            });
            if (!inside) throw new ToolException($"{full} is outside the allowed folders ({string.Join("; ", _opt.Roots)}). The user can allow more folders (AI agent > Connect AI agent, or --root).");
            if (mustExist && !File.Exists(full)) throw new ToolException($"{full} does not exist (graph_new creates a file).");
            return full;
        }

        private static JsonObject Parse(string text, string what)
        {
            try { return JsonNode.Parse(text) as JsonObject ?? throw new ToolException($"{what}: not a JSON object."); }
            catch (System.Text.Json.JsonException ex) { throw new ToolException($"{what}: invalid JSON - {ex.Message}"); }
        }

        private static string Sha(string s)
        {
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(s))).Replace("-", "").ToLowerInvariant();
        }

        private static string Str(JsonObject o, string k) => o[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        private static bool Bool(JsonObject o, string k, bool d) => o[k] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : d;
        private static int Int(JsonObject o, string k, int d) => o[k] is JsonValue v && v.TryGetValue<int>(out var i) ? i : d;
    }
}
