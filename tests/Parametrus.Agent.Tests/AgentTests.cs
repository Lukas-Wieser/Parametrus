// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Parametrus.Agent;
using Parametrus.Core.Serialization;
using Parametrus.Core.Nodes;
using Parametrus.Core.Graph;
using Parametrus.Mcp;
using Xunit;

namespace Parametrus.Agent.Tests
{
    public sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "parametrus-agent-" + Guid.NewGuid().ToString("N"));
        public TempDir() { Directory.CreateDirectory(Path); }
        public void Dispose() { try { Directory.Delete(Path, true); } catch (IOException) { } }
    }

    public class HistoryTests
    {
        [Fact]
        public void Snapshot_skips_identical_content_and_restore_keeps_the_old_state()
        {
            using (var d = new TempDir())
            {
                var f = Path.Combine(d.Path, "a.prmtrs");
                File.WriteAllText(f, "one");
                Assert.NotNull(GraphHistory.Snapshot(f, "save"));
                Assert.Null(GraphHistory.Snapshot(f, "save"));
                File.WriteAllText(f, "two");
                var first = GraphHistory.List(f)[0];
                GraphHistory.Snapshot(f, "save");
                Assert.Equal(2, GraphHistory.List(f).Count);
                GraphHistory.Restore(f, first.Id);
                Assert.Equal("one", File.ReadAllText(f));
                Assert.Contains(GraphHistory.List(f), e => e.Reason == "restore of " + first.Id);
                Assert.Contains(GraphHistory.List(f), e => e.Reason.StartsWith("before restore") && GraphHistory.ReadText(f, e.Id) == "two" || e.Reason == "save" && GraphHistory.ReadText(f, e.Id) == "two");
            }
        }

        [Fact]
        public void Retention_keeps_pinned_versions_and_the_newest()
        {
            using (var d = new TempDir())
            {
                var f = Path.Combine(d.Path, "a.prmtrs");
                for (int i = 0; i < 6; i++)
                {
                    File.WriteAllText(f, "v" + i);
                    GraphHistory.Snapshot(f, "save", keep: 3);
                    if (i == 0) GraphHistory.Pin(f, GraphHistory.List(f)[0].Id, true);
                    System.Threading.Thread.Sleep(3);
                }
                var list = GraphHistory.List(f);
                Assert.Equal(4, list.Count);               // 3 normal + 1 pinned
                Assert.Equal("v0", GraphHistory.ReadText(f, list[0].Id));
                Assert.Equal("v5", GraphHistory.ReadText(f, list[list.Count - 1].Id));
            }
        }

        [Fact]
        public void History_lives_next_to_the_file()
        {
            using (var d = new TempDir())
                Assert.Equal(Path.Combine(d.Path, "g.prmtrs-history"), GraphHistory.HistoryDir(Path.Combine(d.Path, "g.prmtrs")));
        }
    }

    public class ToolTests
    {
        private static JsonObject Obj(string json) => (JsonObject)JsonNode.Parse(json);

        private static JsonArray Ops(string json) => (JsonArray)JsonNode.Parse(json);

        private const string BuildOps = @"[
          {""op"":""add_node"",""id"":""s"",""type"":""core.input.slider"",""label"":""Span"",""x"":0,""y"":0,""state"":{""min"":""1000"",""max"":""20000"",""decimals"":""0"",""value"":""6000""}},
          {""op"":""add_node"",""id"":""f"",""type"":""std.math.formula"",""label"":""Depth"",""inputs"":{""Expression"":""x / 20""}},
          {""op"":""add_node"",""id"":""t"",""type"":""core.input.textbox"",""label"":""Result""},
          {""op"":""connect"",""from"":""s"",""output"":""Value"",""to"":""f"",""input"":""x""},
          {""op"":""connect"",""from"":""f"",""output"":0,""to"":""t"",""input"":""Input""}
        ]";

        private static AgentTools Tools(TempDir d, ApplyMode mode = ApplyMode.Propose, bool readOnly = false)
        {
            var o = new AgentOptions { Mode = mode, ReadOnly = readOnly };
            o.Roots.Add(d.Path);
            return new AgentTools(o);
        }

        [Fact]
        public void Build_a_graph_with_aliases_and_port_names_then_solve_it()
        {
            using (var d = new TempDir())
            {
                var t = Tools(d, ApplyMode.Direct);
                t.Call("graph_new", Obj(@"{""file"":""g.prmtrs""}"));
                var r = (JsonObject)t.Call("graph_patch", new JsonObject { ["file"] = "g.prmtrs", ["ops"] = Ops(BuildOps), ["apply"] = true, ["reason"] = "test" });
                Assert.True((bool)r["applied"], r.ToJsonString());
                Assert.Equal(0, (int)r["validation"]["errors"]);
                Assert.Equal(3, ((JsonObject)r["new_nodes"]).Count);

                var o = (JsonObject)t.Call("node_output", Obj(@"{""file"":""g.prmtrs"",""nodes"":[""Depth""]}"));
                Assert.True((bool)o["solved"]);
                Assert.Equal("300", (string)o["nodes"][0]["outputs"]["Result"]["values"][0]);

                var g = (JsonObject)t.Call("graph_get", Obj(@"{""file"":""g.prmtrs""}"));
                Assert.Equal(2, ((JsonArray)g["wires"]).Count);
                Assert.Contains("0:Value", (string)g["wires"][0]);
            }
        }

        [Fact]
        public void Propose_mode_needs_the_preview_token_and_snapshots_before_writing()
        {
            using (var d = new TempDir())
            {
                var t = Tools(d);
                t.Call("graph_new", Obj(@"{""file"":""g.prmtrs""}"));
                var ops = Ops(BuildOps);
                var ex = Assert.Throws<ToolException>(() => t.Call("graph_patch", new JsonObject { ["file"] = "g.prmtrs", ["ops"] = Ops(BuildOps), ["apply"] = true }));
                Assert.Contains("propose", ex.Message);

                var preview = (JsonObject)t.Call("graph_preview", new JsonObject { ["file"] = "g.prmtrs", ["ops"] = ops, ["reason"] = "build" });
                Assert.False((bool)preview["applied"]);
                Assert.Contains("+ node", (string)preview["diff"]["summary"]);
                Assert.DoesNotContain("Depth", File.ReadAllText(Path.Combine(d.Path, "g.prmtrs")));

                // the token only fits the same ops
                Assert.Throws<ToolException>(() => t.Call("graph_patch", new JsonObject { ["file"] = "g.prmtrs", ["ops"] = Ops(@"[{""op"":""add_node"",""type"":""core.input.textbox""}]"), ["apply"] = true, ["proposal"] = (string)preview["proposal"] }));

                var done = (JsonObject)t.Call("graph_patch", new JsonObject { ["file"] = "g.prmtrs", ["ops"] = Ops(BuildOps), ["proposal"] = (string)preview["proposal"], ["reason"] = "build" });
                Assert.True((bool)done["applied"]);
                Assert.Contains("Depth", File.ReadAllText(Path.Combine(d.Path, "g.prmtrs")));

                // undo: restore the state before the patch
                var undoTo = (string)done["undo_to"];
                Assert.NotNull(undoTo);
                var diff = (JsonObject)t.Call("history_diff", new JsonObject { ["file"] = "g.prmtrs", ["from"] = undoTo });
                Assert.Contains("+ node", (string)diff["summary"]);
                t.Call("history_restore", new JsonObject { ["file"] = "g.prmtrs", ["id"] = undoTo });
                Assert.DoesNotContain("Depth", File.ReadAllText(Path.Combine(d.Path, "g.prmtrs")));
            }
        }

        [Fact]
        public void A_failing_operation_changes_nothing_and_names_the_ports()
        {
            using (var d = new TempDir())
            {
                var t = Tools(d, ApplyMode.Direct);
                t.Call("graph_new", Obj(@"{""file"":""g.prmtrs""}"));
                var before = File.ReadAllText(Path.Combine(d.Path, "g.prmtrs"));
                var r = (JsonObject)t.Call("graph_patch", new JsonObject
                {
                    ["file"] = "g.prmtrs", ["apply"] = true,
                    ["ops"] = Ops(@"[{""op"":""add_node"",""id"":""a"",""type"":""std.math.add""},{""op"":""add_node"",""id"":""b"",""type"":""std.math.add""},{""op"":""connect"",""from"":""a"",""output"":""Result"",""to"":""b"",""input"":""Nope""}]"),
                });
                Assert.False((bool)r["ok"]);
                Assert.Contains("Ports:", (string)r["errors"][0]);
                Assert.Equal(before, File.ReadAllText(Path.Combine(d.Path, "g.prmtrs")));
            }
        }

        [Fact]
        public void Patch_that_adds_errors_is_not_written()
        {
            using (var d = new TempDir())
            {
                var t = Tools(d, ApplyMode.Direct);
                t.Call("graph_new", Obj(@"{""file"":""g.prmtrs""}"));
                Assert.Throws<ToolException>(() => t.Call("graph_patch", new JsonObject { ["file"] = "g.prmtrs", ["apply"] = true, ["ops"] = Ops(@"[{""op"":""add_node"",""type"":""std.math.nonexistent""}]") }));
            }
        }

        [Fact]
        public void Files_outside_the_allowed_folders_and_other_extensions_are_refused()
        {
            using (var d = new TempDir())
            {
                var t = Tools(d);
                Assert.Throws<ToolException>(() => t.Call("graph_get", Obj(@"{""file"":""../x.prmtrs""}")));
                Assert.Throws<ToolException>(() => t.Call("graph_get", Obj(@"{""file"":""x.json""}")));
                Assert.Throws<ToolException>(() => t.Call("graph_get", Obj(@"{""file"":""/etc/passwd""}")));
            }
        }

        [Fact]
        public void Read_only_hides_and_refuses_write_tools()
        {
            using (var d = new TempDir())
            {
                var t = Tools(d, readOnly: true);
                Assert.DoesNotContain(AgentToolDefinitions.All(t.Options), x => x.Writes);
                Assert.Throws<ToolException>(() => t.Call("graph_new", Obj(@"{""file"":""g.prmtrs""}")));
            }
        }

        [Fact]
        public void Script_graphs_are_not_solved_without_consent()
        {
            using (var d = new TempDir())
            {
                var src = Path.Combine(FindRoot(), "examples", "agents", "04-script-nodes.prmtrs");
                File.Copy(src, Path.Combine(d.Path, "s.prmtrs"));
                var t = Tools(d);
                var ex = Assert.Throws<ToolException>(() => t.Call("node_output", Obj(@"{""file"":""s.prmtrs""}")));
                Assert.Contains("--allow-scripts", ex.Message);
                var v = (JsonObject)t.Call("graph_validate", Obj(@"{""file"":""s.prmtrs""}"));
                Assert.True((bool)v["ok"]);
            }
        }

        [Fact]
        public void Solving_never_runs_host_nodes()
        {
            using (var d = new TempDir())
            {
                var t = Tools(d, ApplyMode.Direct);
                t.Call("graph_new", Obj(@"{""file"":""g.prmtrs""}"));
                t.Call("graph_patch", new JsonObject { ["file"] = "g.prmtrs", ["apply"] = true, ["ops"] = Ops(@"[
                  {""op"":""add_node"",""id"":""l"",""type"":""std.geo.line""},
                  {""op"":""add_node"",""id"":""b"",""type"":""tekla.model.beam"",""inputs"":{""Profile"":""HEA200""}},
                  {""op"":""connect"",""from"":""l"",""output"":0,""to"":""b"",""input"":0}]") });
                var o = (JsonObject)t.Call("node_output", Obj(@"{""file"":""g.prmtrs""}"));
                Assert.True((bool)o["solved"]);
                Assert.DoesNotContain(((JsonArray)o["nodes"]).OfType<JsonObject>(), n => (string)n["type"] == "tekla.model.beam");
                Assert.Contains("switched off", o["validation"].ToJsonString());
            }
        }

        /// <summary>A graph file whose only node is a custom node with one node of the given type inside.</summary>
        private static void WriteCustomNodeGraph(string file, string innerType)
        {
            Parametrus.Cli.NodeLibraries.RegisterAll();
            var inner = new NodeGraph();
            inner.Add(NodeRegistry.Create(innerType));
            var def = new ComponentDefinition { Id = "custom.probe.abc123", Name = "Probe", Graph = GraphSerializer.Serialize(inner) };
            var outer = new NodeGraph();
            outer.Add(new ComponentNode(def));
            File.WriteAllText(file, GraphSerializer.Serialize(outer));
        }

        [Fact]
        public void Solving_never_runs_host_nodes_inside_custom_nodes()
        {
            using (var d = new TempDir())
            {
                var file = Path.Combine(d.Path, "c.prmtrs");
                WriteCustomNodeGraph(file, "freecad.model.python");
                var res = Parametrus.Cli.GraphValidator.Validate(File.ReadAllText(file), new Parametrus.Cli.ValidationOptions { Solve = true });
                Parametrus.Cli.GraphValidator.SolveWithoutHost(res);
                var custom = res.Graph.Nodes.OfType<ComponentNode>().Single();
                Assert.False(Assert.Single(custom.InnerGraph.Nodes).Enabled);
            }
        }

        [Fact]
        public void Scripts_inside_custom_nodes_need_consent_too()
        {
            using (var d = new TempDir())
            {
                var t = Tools(d);
                WriteCustomNodeGraph(Path.Combine(d.Path, "c.prmtrs"), "script.csharp");
                var ex = Assert.ThrowsAny<Exception>(() => t.Call("node_output", Obj(@"{""file"":""c.prmtrs""}")));
                Assert.Contains("--allow-scripts", ex.Message);
            }
        }

        [Fact]
        public void Patches_that_write_script_code_carry_a_warning()
        {
            using (var d = new TempDir())
            {
                var t = Tools(d);
                t.Call("graph_new", Obj(@"{""file"":""g.prmtrs""}"));
                var r = (JsonObject)t.Call("graph_preview", new JsonObject { ["file"] = "g.prmtrs", ["ops"] = Ops(@"[{""op"":""add_node"",""type"":""script.csharp"",""state"":{""code"":""x = 1;""}}]") });
                Assert.True((bool)r["script_review_required"]);
                Assert.Contains("script code", (string)r["script_warning"]);
                var plain = (JsonObject)t.Call("graph_preview", new JsonObject { ["file"] = "g.prmtrs", ["ops"] = Ops(@"[{""op"":""add_node"",""type"":""core.input.textbox""}]") });
                Assert.Null(plain["script_warning"]);
            }
        }

        [Fact]
        public void Typed_values_and_branches_are_converted()
        {
            var tree = (JsonObject)GraphPatch.ToTree(JsonNode.Parse("[[1,2],[\"pt:0;0;0\"]]"));
            Assert.Equal("num", (string)tree["{0}"][0]["t"]);
            Assert.Equal("pt", (string)tree["{1}"][0]["t"]);
        }

        private static string FindRoot()
        {
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "Parametrus.sln"))) return d.FullName;
            throw new InvalidOperationException("Repository root not found.");
        }

        [Fact]
        public void Agents_md_is_embedded_for_docs_read()
        {
            using (var d = new TempDir())
            {
                var r = (JsonObject)Tools(d).Call("docs_read", new JsonObject());
                Assert.Contains("parametrus-graph", (string)r["text"]);
            }
        }
    }

    public class McpProtocolTests
    {
        [Fact]
        public void Initialize_list_and_call_work_over_json_rpc()
        {
            using (var d = new TempDir())
            {
                var o = new AgentOptions();
                o.Roots.Add(d.Path);
                var s = new McpServer(new AgentTools(o), TextReader.Null, TextWriter.Null, TextWriter.Null);
                var init = (JsonObject)s.Handle(@"{""jsonrpc"":""2.0"",""id"":1,""method"":""initialize"",""params"":{""protocolVersion"":""2024-11-05""}}");
                Assert.Equal("2024-11-05", (string)init["result"]["protocolVersion"]);
                var instr = (string)init["result"]["instructions"];
                Assert.Contains("You are working in Parametrus", instr);
                Assert.Contains("Apply mode: propose", instr);
                Assert.Contains(d.Path, instr);
                Assert.Null(s.Handle(@"{""jsonrpc"":""2.0"",""method"":""notifications/initialized""}"));
                var list = (JsonObject)s.Handle(@"{""jsonrpc"":""2.0"",""id"":2,""method"":""tools/list""}");
                var names = ((JsonArray)list["result"]["tools"]).Select(x => (string)x["name"]).ToList();
                Assert.Contains("graph_patch", names);
                // a client asks the user depending on these: previews are reading, only deleting model parts is destructive
                var hints = ((JsonArray)list["result"]["tools"]).ToDictionary(x => (string)x["name"], x => x["annotations"]);
                Assert.All(hints.Values, h => Assert.False(string.IsNullOrEmpty((string)h["title"])));
                Assert.Equal(new[] { "graph_new", "graph_patch", "history_restore", "model_delete", "model_patch" },
                    hints.Where(h => !(bool)h.Value["readOnlyHint"]).Select(h => h.Key).OrderBy(x => x, StringComparer.Ordinal));
                Assert.Equal(new[] { "model_delete" }, hints.Where(h => (bool)h.Value["destructiveHint"]).Select(h => h.Key));
                Assert.DoesNotContain(AgentToolDefinitions.All(new AgentOptions { ReadOnly = true }), t => t.Name.EndsWith("_preview") || t.Writes);
                Assert.Contains("catalog_search", names);
                var call = (JsonObject)s.Handle(@"{""jsonrpc"":""2.0"",""id"":3,""method"":""tools/call"",""params"":{""name"":""catalog_search"",""arguments"":{""query"":""formula""}}}");
                Assert.False((bool)call["result"]["isError"]);
                Assert.Contains("std.math.formula", (string)call["result"]["content"][0]["text"]);
                var bad = (JsonObject)s.Handle(@"{""jsonrpc"":""2.0"",""id"":4,""method"":""tools/call"",""params"":{""name"":""graph_get"",""arguments"":{""file"":""missing.prmtrs""}}}");
                Assert.True((bool)bad["result"]["isError"]);
                var unknown = (JsonObject)s.Handle(@"{""jsonrpc"":""2.0"",""id"":5,""method"":""nope""}");
                Assert.Equal(-32601, (int)unknown["error"]["code"]);
            }
        }
    }

    public class LiveTests
    {
        private sealed class FakeEditor : ILiveEditor
        {
            public string Text, File; public bool Enabled = true, Yolo; public string LastReason;
            public LiveState Info() => new LiveState { Enabled = Enabled, File = File, Yolo = Yolo };
            public string Get() => Text;
            public string Set(string text, string reason, string expectHash)
            {
                if (expectHash != Parametrus.Core.Mcp.LiveEditor.Hash(Text)) throw new ToolException("changed");
                Text = text; LastReason = reason; return "solved in the editor";
            }
            /// <summary>Every node 200 x 100.</summary>
            public JsonObject Layout(string text) => new JsonObject
            {
                ["sizes"] = new JsonObject((((JsonArray)JsonNode.Parse(text ?? Text)["nodes"])).Select(n =>
                    System.Collections.Generic.KeyValuePair.Create((string)n["id"], (JsonNode)new JsonArray(200.0, 100.0)))),
            };
            public string Drawn;
            public JsonObject Image(JsonObject request) { Drawn = (string)request["text"]; return new JsonObject { ["png"] = "AAAA", ["width"] = 10 }; }
            public JsonObject Asked;
            public JsonObject Model(JsonObject request) { Asked = request; return new JsonObject { ["total"] = 0 }; }
        }

        [Fact]
        public void Model_tools_go_to_the_editor_and_read_only_blocks_changes()
        {
            using (var d = new TempDir())
            {
                var live = new FakeEditor { Text = Empty };
                var opt = new AgentOptions { Live = live };
                opt.Roots.Add(d.Path);
                var t = new AgentTools(opt);
                t.Call("model_get", new JsonObject { ["scope"] = "all", ["host"] = "Tekla" });
                Assert.Equal("get", (string)live.Asked["action"]);
                Assert.Equal("Tekla", (string)live.Asked["host"]);
                t.Call("model_patch", new JsonObject { ["ops"] = new JsonArray(), ["action"] = "get" });
                Assert.Equal("patch", (string)live.Asked["action"]);          // an argument cannot change the action
                t.Call("model_preview", new JsonObject());
                Assert.Equal("preview", (string)live.Asked["action"]);
                t.Call("model_delete", new JsonObject());
                Assert.Equal("delete", (string)live.Asked["action"]);

                live.Asked = null;
                opt.ReadOnly = true;
                Assert.Throws<ToolException>(() => t.Call("model_patch", new JsonObject { ["ops"] = new JsonArray() }));
                Assert.Null(live.Asked);
                live.Enabled = false;
                Assert.Throws<ToolException>(() => t.Call("model_get", new JsonObject()));
                opt.Live = null;
                Assert.Throws<ToolException>(() => t.Call("model_get", new JsonObject()));
            }
        }

        private const string Empty = "{\"format\":\"parametrus-graph\",\"version\":1,\"nodes\":[],\"wires\":[]}";

        private static JsonObject Patch(bool apply, string token = null)
        {
            var o = JsonNode.Parse("{\"ops\":[{\"op\":\"add_node\",\"type\":\"std.math.add\",\"id\":\"a\",\"x\":0,\"y\":0}]}") as JsonObject;
            if (apply) o["apply"] = true;
            if (token != null) o["proposal"] = token;
            return o;
        }

        [Fact]
        public void Without_a_file_the_tools_work_on_the_project_open_in_the_editor()
        {
            using (var d = new TempDir())
            {
                var live = new FakeEditor { Text = Empty, File = Path.Combine(d.Path, "open.prmtrs") };
                var opt = new AgentOptions { Live = live, Mode = ApplyMode.Direct };
                opt.Roots.Add(d.Path);
                var t = new AgentTools(opt);
                Assert.Equal("running", (string)t.Call("editor_info", null)["editor"]);
                Assert.Equal(0, (int)t.Call("graph_get", new JsonObject())["node_count"]);
                var r = t.Call("graph_patch", Patch(true));
                Assert.True((bool)r["applied"]);
                Assert.True((bool)r["live"]);
                Assert.Equal("solved in the editor", (string)r["editor"]);
                Assert.Contains("std.math.add", live.Text);
                Assert.False(File.Exists(live.File));                       // the file on disk is not touched: the user saves
                Assert.Equal(1, (int)t.Call("graph_get", new JsonObject())["node_count"]);
                Assert.True(GraphHistory.List(live.File).Count >= 2);        // version before and after
            }
        }

        [Fact]
        public void Live_project_is_allowed_outside_the_folders_but_other_files_are_not()
        {
            using (var d = new TempDir())
            using (var other = new TempDir())
            {
                var live = new FakeEditor { Text = Empty, File = Path.Combine(other.Path, "open.prmtrs") };
                var opt = new AgentOptions { Live = live };
                opt.Roots.Add(d.Path);
                var t = new AgentTools(opt);
                Assert.Equal(0, (int)t.Call("graph_get", new JsonObject { ["file"] = live.File })["node_count"]);
                File.WriteAllText(Path.Combine(other.Path, "x.prmtrs"), Empty);
                Assert.Throws<ToolException>(() => t.Call("graph_get", new JsonObject { ["file"] = Path.Combine(other.Path, "x.prmtrs") }));
            }
        }

        private const string Pile =
            "{\"ops\":[{\"op\":\"add_node\",\"type\":\"std.math.add\",\"id\":\"a\",\"x\":0,\"y\":0},{\"op\":\"add_node\",\"type\":\"std.math.add\",\"id\":\"b\",\"x\":0,\"y\":0}," +
            "{\"op\":\"add_node\",\"type\":\"std.math.add\",\"id\":\"c\",\"x\":0,\"y\":0},{\"op\":\"add_node\",\"type\":\"std.math.add\",\"id\":\"d\",\"x\":0,\"y\":0}," +
            "{\"op\":\"connect\",\"from\":\"a\",\"output\":0,\"to\":\"b\",\"input\":0},{\"op\":\"connect\",\"from\":\"c\",\"output\":0,\"to\":\"b\",\"input\":1}," +
            "{\"op\":\"add_group\",\"name\":\"G\",\"members\":[\"a\",\"b\"]}]}";

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Arrange_removes_overlaps_and_keeps_wires_running_to_the_right(bool editor)
        {
            using (var d = new TempDir())
            {
                var live = editor ? new FakeEditor { Text = Empty, File = Path.Combine(d.Path, "p.prmtrs") } : null;
                var opt = new AgentOptions { Mode = ApplyMode.Direct, Live = live };
                opt.Roots.Add(d.Path);
                var t = new AgentTools(opt);
                var file = Path.Combine(d.Path, "p.prmtrs");
                File.WriteAllText(file, Empty);
                var patch = (JsonObject)JsonNode.Parse(Pile);
                patch["file"] = file;
                patch["apply"] = true;
                var piled = t.Call("graph_patch", patch);
                Assert.True((int)piled["layout"]["node_overlaps"] > 0);

                var r = t.Call("graph_patch", new JsonObject { ["file"] = file, ["apply"] = true, ["ops"] = new JsonArray(new JsonObject { ["op"] = "arrange" }) });
                Assert.Equal(0, (int)r["layout"]["node_overlaps"]);
                Assert.Equal(0, (int)r["layout"]["backward_wires"]);
                Assert.Equal(0, (int)r["layout"]["group_overlaps"]);
                var g = t.Call("graph_get", new JsonObject { ["file"] = file });
                Assert.All((JsonArray)g["nodes"], n => Assert.True((double)n["w"] > 0 && (double)n["h"] > 0));
                Assert.NotNull(g["groups"][0]["frame"]);
                Assert.StartsWith(editor ? "measured" : "estimated", (string)g["layout"]["sizes"]);
            }
        }

        [Fact]
        public void Picture_of_a_preview_is_sent_as_an_image()
        {
            using (var d = new TempDir())
            {
                var live = new FakeEditor { Text = Empty, File = null };
                var opt = new AgentOptions { Live = live };
                opt.Roots.Add(d.Path);
                var server = new McpServer(new AgentTools(opt), TextReader.Null, TextWriter.Null, TextWriter.Null);
                var preview = server.Handle(Call("graph_preview", Patch(false)));
                var token = (string)JsonNode.Parse((string)preview["result"]["content"][0]["text"])["proposal"];
                var r = server.Handle(Call("graph_image", new JsonObject { ["proposal"] = token }))["result"];
                Assert.Equal("image", (string)r["content"][1]["type"]);
                Assert.Equal("AAAA", (string)r["content"][1]["data"]);
                Assert.DoesNotContain("AAAA", (string)r["content"][0]["text"]);
                Assert.Contains("std.math.add", live.Drawn);                      // the previewed graph, not the open one
                Assert.Equal(Empty, live.Text);
            }
        }

        private static string Call(string tool, JsonObject args) =>
            new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = args } }.ToJsonString();

        [Fact]
        public void Yolo_mode_skips_the_proposal_only_for_the_open_project()
        {
            using (var d = new TempDir())
            {
                var live = new FakeEditor { Text = Empty, File = Path.Combine(d.Path, "open.prmtrs"), Yolo = true };
                var opt = new AgentOptions { Live = live };
                opt.Roots.Add(d.Path);
                var t = new AgentTools(opt);
                Assert.NotNull(t.Call("editor_info", null)["yolo"]);
                Assert.True((bool)t.Call("graph_patch", Patch(false))["applied"]);
                Assert.Contains("std.math.add", live.Text);

                var other = Path.Combine(d.Path, "other.prmtrs");
                File.WriteAllText(other, Empty);
                var patch = Patch(true);
                patch["file"] = other;
                Assert.Contains("propose", Assert.Throws<ToolException>(() => t.Call("graph_patch", patch)).Message);
                Assert.Equal(Empty, File.ReadAllText(other));

                live.Yolo = false;
                Assert.Null(t.Call("editor_info", null)["yolo"]);
                Assert.Throws<ToolException>(() => t.Call("graph_patch", Patch(true)));
            }
        }

        [Fact]
        public void Propose_mode_and_switched_off_live_access_are_respected()
        {
            using (var d = new TempDir())
            {
                var live = new FakeEditor { Text = Empty, File = null };   // never saved
                var opt = new AgentOptions { Live = live };
                opt.Roots.Add(d.Path);
                var t = new AgentTools(opt);
                Assert.Throws<ToolException>(() => t.Call("graph_patch", Patch(true)));        // needs a proposal first
                var token = (string)t.Call("graph_preview", Patch(false))["proposal"];
                Assert.Equal(Empty, live.Text);
                var r = t.Call("graph_patch", Patch(true, token));
                Assert.True((bool)r["applied"]);
                Assert.Contains("Ctrl+Z", (string)r["undo"]);
                live.Enabled = false;
                Assert.Throws<ToolException>(() => t.Call("graph_get", new JsonObject()));     // no file, no live access
            }
        }
    }
}
