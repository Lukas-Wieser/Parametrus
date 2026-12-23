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
using System.Threading.Tasks;
using Parametrus.Core.Modeling;
using Xunit;

namespace Parametrus.Core.Tests
{
    public class ModelActionsTests
    {
        private sealed class FakeModel : IModelAccess
        {
            public string HostName { get; set; } = "Tekla";
            public bool HasClasses { get; set; } = true;
            public string Name = "C:/models/hall";
            public readonly Dictionary<string, ModelPart> Parts = new Dictionary<string, ModelPart>();
            public readonly List<string> Labels = new List<string>();
            public List<ModelOp> Written;

            public ModelPart Add(string id, string profile = "HEA200", string origin = null, string component = null, bool section = true) => Parts[id] = new ModelPart
            {
                Id = id, Type = "beam", Name = "BEAM", Profile = profile, Material = "S355JR", Class = "3", Origin = origin, Component = component,
                CanChangeSection = section, SectionNote = section ? null : "not made by Parametrus",
            };

            public string ModelName() => Name;
            public ModelList List(ModelQuery q)
            {
                var all = Parts.Values.Where(q.Matches).ToList();
                return new ModelList { Total = all.Count, Parts = all.Skip(q.Offset).Take(q.Limit).ToList() };
            }
            public IReadOnlyList<ModelPart> Get(IReadOnlyList<string> ids) => ids.Select(i => Parts.TryGetValue(i, out var p) ? p : null).ToList();
            public int Select(IReadOnlyList<string> ids) => ids.Count(Parts.ContainsKey);
            public ModelApplyResult Apply(IReadOnlyList<ModelOp> ops, string label)
            {
                Labels.Add(label);
                Written = ops.ToList();
                foreach (var op in ops.Where(o => o.Kind == ModelOpKind.Set && o.Profile != null))
                    foreach (var id in op.Ids) Parts[id].Profile = op.Profile;
                return new ModelApplyResult { Applied = ops.Count };
            }
        }

        private readonly FakeModel _model = new FakeModel();
        private readonly List<ModelConfirmation> _asked = new List<ModelConfirmation>();
        private readonly List<JsonObject> _log = new List<JsonObject>();
        private readonly List<string> _managed = new List<string>();
        private ModelChangeMode _mode = ModelChangeMode.Confirm;
        private Func<bool> _answer = () => true;
        private bool _busy;
        private readonly ModelActions _actions;

        public ModelActionsTests()
        {
            _model.Add("a"); _model.Add("b");
            _actions = new ModelActions
            {
                Hosts = () => new IModelAccess[] { _model }, Mode = () => _mode, Busy = () => _busy, ManagedByGraph = h => _managed,
                Confirm = c => { _asked.Add(c); return Task.FromResult(_answer()); }, Log = _log.Add,
            };
        }

        private JsonObject Run(string json) => _actions.Handle((JsonObject)JsonNode.Parse(json)).GetAwaiter().GetResult();
        private string Refused(string json) => Assert.Throws<ModelActionException>(() => Run(json)).Message;

        private const string SetA = "[{\"op\":\"set\",\"ids\":[\"a\"],\"profile\":\"HEA240\"}]";
        private static string Preview(string ops) => "{\"action\":\"patch\",\"ops\":" + ops + "}";
        private static string Write(string ops, string token) => "{\"action\":\"patch\",\"apply\":true,\"reason\":\"heavier\",\"proposal\":\"" + token + "\",\"ops\":" + ops + "}";
        private string Token(string ops) => (string)Run(Preview(ops))["proposal"];

        [Fact]
        public void Off_refuses_reading_too()
        {
            _mode = ModelChangeMode.Off;
            Assert.Contains("switched off", Refused("{\"action\":\"get\",\"scope\":\"all\"}"));
            Assert.Contains("switched off", Refused("{\"action\":\"select\",\"ids\":[\"a\"]}"));
            Assert.Contains("switched off", Refused(Preview(SetA)));
        }

        [Fact]
        public void Preview_writes_nothing_and_apply_needs_its_token()
        {
            var preview = Run(Preview(SetA));
            Assert.False((bool)preview["applied"]);
            Assert.Contains("HEA200 → HEA240", (string)preview["changes"][0]);
            Assert.Null(_model.Written);
            Assert.Contains("First call model_patch without apply", Refused(Write(SetA, "nope")));
            Assert.Contains("First call model_patch without apply", Refused(Write(SetA.Replace("240", "260"), (string)preview["proposal"])));   // other ops
            Assert.Empty(_asked);

            var done = Run(Write(SetA, (string)preview["proposal"]));
            Assert.True((bool)done["applied"]);
            Assert.True((bool)done["confirmed_by_user"]);
            Assert.Equal("HEA240", _model.Parts["a"].Profile);
            Assert.Equal("Parametrus agent: heavier", _model.Labels.Single());
            Assert.Equal("heavier", _asked.Single().Reason);
            Assert.Equal("HEA200", (string)_log.Single()["before"][0]["profile"]);
            Assert.Contains("First call", Refused(Write(SetA, (string)preview["proposal"])));       // a token works once
        }

        [Fact]
        public void Discard_writes_nothing()
        {
            _answer = () => false;
            Assert.Contains("did not confirm", Refused(Write(SetA, Token(SetA))));
            Assert.Null(_model.Written);
            Assert.Empty(_log);
        }

        [Fact]
        public void A_line_break_in_a_name_cannot_fake_a_line_of_the_confirmation()
        {
            const string ops = "[{\"op\":\"set\",\"ids\":[\"a\"],\"name\":\"X\\nnothing else\"}]";
            Run(Write(ops, Token(ops)));
            Assert.DoesNotContain('\n', _asked.Single().Lines.Single());
        }

        [Fact]
        public void Part_or_model_changed_since_the_preview_is_refused()
        {
            var t = Token(SetA);
            _model.Parts["a"].Material = "S235JR";
            Assert.Contains("changed since the preview", Refused(Write(SetA, t)));
            t = Token(SetA);
            _model.Name = "C:/models/other";
            Assert.Contains("Another model is open", Refused(Write(SetA, t)));
            // changed while the question was open
            t = Token(SetA);
            _answer = () => { _model.Parts["a"].Name = "X"; return true; };
            Assert.Contains("changed since the preview", Refused(Write(SetA, t)));
            Assert.Null(_model.Written);
        }

        [Fact]
        public void Parts_of_a_graph_are_locked()
        {
            _managed.Add("A");                      // ids do not depend on upper/lower case
            _model.Add("m", origin: "node");
            _managed.Add("comp"); _model.Add("c", component: "comp");
            foreach (var id in new[] { "a", "m", "c" })
                Assert.Contains("Made by a graph", Refused(Preview("[{\"op\":\"delete\",\"ids\":[\"" + id + "\"]}]")));
            var parts = ((JsonArray)Run("{\"action\":\"get\",\"scope\":\"all\"}")["parts"]).ToDictionary(p => (string)p["id"], p => p["from_graph"] != null);
            Assert.True(parts["a"] && parts["m"] && parts["c"]);
            Assert.False(parts["b"]);
        }

        [Fact]
        public void Direct_mode_still_asks_for_deleting_and_large_changes()
        {
            _mode = ModelChangeMode.Direct;
            Run(Write(SetA, Token(SetA)));
            Assert.Empty(_asked);
            const string delete = "[{\"op\":\"delete\",\"ids\":[\"b\"]}]";
            Run(Write(delete, Token(delete)));
            Assert.Equal(1, _asked.Single().Deletes);
            string Set(int n) => "[{\"op\":\"set\",\"name\":\"X\",\"ids\":[" + string.Join(",", Enumerable.Range(0, n).Select(i => { _model.Add("p" + i); return "\"p" + i + "\""; })) + "]}]";
            var twenty = Set(20);
            Run(Write(twenty, Token(twenty)));
            Assert.Single(_asked);
            var more = Set(21);
            Run(Write(more, Token(more)));
            Assert.Equal(2, _asked.Count);
            Assert.Contains("at most 100", Refused(Preview(Set(101))));
        }

        [Fact]
        public void Busy_editor_refuses()
        {
            _busy = true;
            Assert.Contains("solving", Refused(Preview(SetA)));
            Assert.Contains("solving", Refused("{\"action\":\"get\"}"));
        }

        [Theory]
        [InlineData("[{\"op\":\"set\",\"ids\":[\"a\"]}]", "needs profile")]
        [InlineData("[{\"op\":\"set\",\"ids\":[\"zz\"],\"name\":\"X\"}]", "Not found")]
        [InlineData("[{\"op\":\"set\",\"ids\":[\"a\"],\"profil\":\"HEA240\"}]", "does not take profil")]
        [InlineData("[{\"op\":\"move\",\"ids\":[\"a\"]}]", "\"op\" is set")]
        [InlineData("[{\"op\":\"create_beam\",\"start\":[0,0,0],\"end\":[0,0,0],\"profile\":\"HEA200\"}]", "same point")]
        [InlineData("[{\"op\":\"create_beam\",\"start\":[0,0],\"end\":[0,0,1],\"profile\":\"HEA200\"}]", "\"start\"")]
        [InlineData("[{\"op\":\"create_plate\",\"outline\":[[0,0,0],[1,0,0]],\"thickness\":10}]", "three points")]
        [InlineData("[{\"op\":\"create_plate\",\"outline\":[[0,0,0],[1,0,0],[1,1,0]],\"thickness\":0}]", "positive")]
        [InlineData("[{\"op\":\"set_property\",\"ids\":[\"a\"],\"name\":\"PRMTRS_GRAPH\",\"value\":\"\"}]", "used by Parametrus")]
        [InlineData("[{\"op\":\"delete\",\"ids\":[\"a\"]},{\"op\":\"set\",\"ids\":[\"a\"],\"name\":\"X\"}]", "both changed and deleted")]
        [InlineData("[{\"op\":\"set\",\"ids\":[\"fix\"],\"profile\":\"HEA240\"}]", "not made by Parametrus")]
        public void Wrong_operations_are_explained(string ops, string text)
        {
            _model.Add("fix", section: false);
            Assert.Contains(text, Refused(Preview(ops)));
        }

        [Fact]
        public void Class_only_where_the_host_has_it()
        {
            const string ops = "[{\"op\":\"set\",\"ids\":[\"a\"],\"class\":\"7\"}]";
            Assert.Contains("class 3 → 7", (string)Run(Preview(ops))["changes"][0]);
            _model.HasClasses = false; _model.HostName = "FreeCAD";
            Assert.Contains("no class", Refused(Preview(ops)));
        }

        [Fact]
        public void Several_hosts_need_a_name()
        {
            var other = new FakeModel { HostName = "FreeCAD" };
            _actions.Hosts = () => new IModelAccess[] { _model, other };
            Assert.Contains("give \"host\"", Refused("{\"action\":\"get\"}"));
            Assert.Equal("FreeCAD", (string)Run("{\"action\":\"get\",\"host\":\"freecad\"}")["host"]);
            Assert.Contains("not connected", Refused("{\"action\":\"get\",\"host\":\"Blender\"}"));
            _actions.Hosts = () => new IModelAccess[0];
            Assert.Contains("No program", Refused("{\"action\":\"get\"}"));
        }

        [Fact]
        public void Get_filters_pages_and_reports_missing_ids()
        {
            _model.Add("i", "IPE300");
            var r = Run("{\"action\":\"get\",\"scope\":\"all\",\"profile\":\"hea*\",\"limit\":1}");
            Assert.Equal(2, (int)r["total"]);
            Assert.Single((JsonArray)r["parts"]);
            r = Run("{\"action\":\"get\",\"ids\":[\"i\",\"zz\"]}");
            Assert.Equal("zz", (string)r["missing"][0]);
            Assert.Equal("IPE300", (string)r["parts"][0]["profile"]);
        }
    }
}
