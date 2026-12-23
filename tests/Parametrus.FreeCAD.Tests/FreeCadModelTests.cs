// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Parametrus.Core.Data;
using Parametrus.Core.Geometry;
using Parametrus.Core.Graph;
using Parametrus.Core.Modeling;
using Parametrus.FreeCAD;
using Xunit;
using Xunit.Abstractions;

namespace Parametrus.FreeCAD.Tests
{
    /// <summary>Direct model access (model.* commands) against a real FreeCAD.</summary>
    [Collection("FreeCAD")]
    public class FreeCadModelTests
    {
        private static readonly IModelAccess Model = new FreeCadHost().Model;
        private readonly FreeCadFixture _fc;
        private readonly ITestOutputHelper _out;

        public FreeCadModelTests(FreeCadFixture fc, ITestOutputHelper output)
        {
            _fc = fc; _out = output;
            if (_fc.Skip == null) FreeCadContext.Call("doc.new", new JsonObject { ["name"] = "Model" });
        }

        private bool Available()
        {
            if (_fc.Skip == null) return true;
            _out.WriteLine("SKIPPED: " + _fc.Skip);
            return false;
        }

        private static JsonNode Python(string code) => FreeCadContext.Call("python", new JsonObject { ["code"] = code });

        private static ModelOp Set(string id, string profile = null, string material = null, string name = null) =>
            new ModelOp { Kind = ModelOpKind.Set, Ids = { id }, Profile = profile, Material = material, Name = name };

        private static ModelOp Beam(double y, string profile = "HEA200") => new ModelOp
            { Kind = ModelOpKind.CreateBeam, Start = new[] { 0, y, 0.0 }, End = new[] { 6000, y, 0.0 }, Profile = profile, Material = "S355JR" };

        private static ModelPart Get(string id) => Model.Get(new[] { id })[0];
        private static string Create(ModelOp op)
        {
            var r = Model.Apply(new[] { op }, "test");
            Assert.True(r.Error == null, r.Error);
            return r.Created.Single();
        }

        private static FcBeamNode GraphBeam(NodeGraph g, double y, string profile)
        {
            var b = g.Add(new FcBeamNode());
            void In(string name, object v) => b.Inputs.First(i => i.Name == name).PersistentData = DataTree.FromItem(v);
            In("Start", new Point3(0, y, 0)); In("End", new Point3(6000, y, 0)); In("Profile", profile);
            g.Solve();
            return b;
        }

        [Fact]
        public void Parts_are_created_changed_undone_and_deleted()
        {
            if (!Available()) return;
            var id = Create(Beam(0));
            var p = Get(id);
            Assert.Equal("beam", p.Type);
            Assert.Equal("HEA200", p.Profile);
            Assert.Equal("S355JR", p.Material);
            Assert.True(p.CanChangeSection, p.SectionNote);
            Assert.Null(p.Origin);
            Assert.Equal(6000, p.End[0], 3);
            Assert.Equal(190, p.Box[5] - p.Box[2], 1);

            var r = Model.Apply(new[] { Set(id, "HEB300", "S235JR") }, "test change");
            Assert.True(r.Error == null, r.Error);
            p = Get(id);                                            // same id
            Assert.Equal("HEB300", p.Profile);
            Assert.Equal("S235JR", p.Material);
            Assert.StartsWith("Beam HEB300", p.Name);                // automatic name follows
            Assert.Equal(300, p.Box[5] - p.Box[2], 1);
            Assert.Equal("test change", (string)Python("result = doc.UndoNames[0]"));

            Python("doc.undo()\ndoc.recompute()");
            p = Get(id);
            Assert.Equal("HEA200", p.Profile);
            Assert.Equal(190, p.Box[5] - p.Box[2], 1);

            Assert.Null(Model.Apply(new[] { new ModelOp { Kind = ModelOpKind.Delete, Ids = { id } } }, "test").Error);
            Assert.Null(Get(id));
            Python("doc.undo()\ndoc.recompute()");
            Assert.Equal("HEA200", Get(id).Profile);
        }

        [Fact]
        public void Changing_one_of_two_equal_beams_leaves_the_other_alone()
        {
            if (!Available()) return;
            var a = Create(Beam(0));
            var b = Create(Beam(1000));                              // same shared master
            Assert.Null(Model.Apply(new[] { Set(a, "IPE300", name: "Main") }, "test").Error);
            Assert.Equal("IPE300", Get(a).Profile);
            Assert.Equal("Main", Get(a).Name);
            Assert.Equal("HEA200", Get(b).Profile);
            Assert.Null(Model.Apply(new[] { Set(a, "IPE400") }, "test").Error);
            Assert.Equal("Main", Get(a).Name);                       // a given name stays
            Assert.Equal(2, Model.List(new ModelQuery()).Total);     // no masters, sections or materials
            Assert.Equal(1, Model.List(new ModelQuery { Profile = "ipe*" }).Total);
        }

        [Fact]
        public void An_error_takes_the_whole_step_back()
        {
            if (!Available()) return;
            var a = Create(Beam(0));
            var r = Model.Apply(new[] { Set(a, "IPE300"), Beam(500), Set(a, "NOPROFILE") }, "test");
            Assert.NotNull(r.Error);
            Assert.True(r.RolledBack);
            Assert.Equal("HEA200", Get(a).Profile);
            Assert.Equal(1, Model.List(new ModelQuery()).Total);
            Assert.Equal(190, Get(a).Box[5] - Get(a).Box[2], 1);
            Create(Beam(500));                                       // and the document still works
            Assert.Equal(2, Model.List(new ModelQuery()).Total);
        }

        [Fact]
        public void Plate_and_attributes()
        {
            if (!Available()) return;
            var id = Create(new ModelOp
            {
                Kind = ModelOpKind.CreatePlate, Thickness = 15, Material = "S355JR", Name = "End plate",
                Outline = new List<double[]> { new[] { 0.0, 0, 0 }, new[] { 300.0, 0, 0 }, new[] { 300.0, 200, 0 }, new[] { 0.0, 200, 0 } },
            });
            var p = Get(id);
            Assert.Equal("plate", p.Type);
            Assert.Equal("End plate", p.Name);
            Assert.True(p.CanChangeSection, p.SectionNote);
            Assert.Equal(4, p.Outline.Count);
            Assert.Null(Model.Apply(new[] { Set(id, "PL20") }, "test").Error);
            Assert.Equal(20, Get(id).Box[5] - Get(id).Box[2], 2);

            var prop = new ModelOp { Kind = ModelOpKind.SetProperty, Ids = { id }, Property = "Phase", Value = "2" };
            Assert.Null(Model.Apply(new[] { prop }, "test").Error);
            Assert.Equal("2", Get(id).Properties["Phase"]);
            prop.Property = "Height";                                // FreeCAD's own property
            Assert.True(Model.Apply(new[] { prop }, "test").RolledBack);
        }

        [Fact]
        public void Moved_and_foreign_parts_keep_their_section()
        {
            if (!Available()) return;
            var a = Create(Beam(0));
            Python($"doc.getObject('{a}').Placement.Base.z += 250\ndoc.recompute()");
            Assert.Contains("moved or edited", Get(a).SectionNote);
            Python("o = doc.addObject('Part::Box', 'Box')\ndoc.recompute()");
            Assert.False(Get("Box").CanChangeSection);
            Assert.True(Model.Apply(new[] { Set("Box", "HEA200") }, "test").RolledBack);
            Assert.Null(Model.Apply(new[] { Set("Box", name: "Foundation") }, "test").Error);
            Assert.Equal("Foundation", Get("Box").Name);
        }

        [Fact]
        public void Parts_of_a_graph_are_marked_until_the_node_releases_them()
        {
            if (!Available()) return;
            var g = new NodeGraph();
            var b = GraphBeam(g, 0, "HEA200");
            var id = Model.List(new ModelQuery()).Parts.Single().Id;
            Assert.NotNull(Get(id).Origin);
            b.ReleaseObjects();
            Assert.Null(Get(id).Origin);
            Assert.True(Get(id).CanChangeSection, Get(id).SectionNote);
            Assert.Null(Model.Apply(new[] { Set(id, "IPE300") }, "test").Error);

            // another node that remembers the same name (saved graph) does not take the released or an agent's part
            foreach (var part in new[] { id, Create(Beam(2000, "HEB200")) })
            {
                var before = Get(part).Profile;
                var g2 = new NodeGraph();
                var other = g2.Add(new FcBeamNode());
                other.ReadState(new Dictionary<string, string> { ["objects"] = "Model#" + part });
                other.DeleteCreatedObjects();
                Assert.Equal(before, Get(part).Profile);
            }
        }
    }
}
