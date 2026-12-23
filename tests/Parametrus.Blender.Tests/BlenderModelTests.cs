// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Parametrus.Blender;
using Parametrus.Core.Data;
using Parametrus.Core.Geometry;
using Parametrus.Core.Graph;
using Parametrus.Core.Modeling;
using Xunit;
using Xunit.Abstractions;

namespace Parametrus.Blender.Tests
{
    /// <summary>Direct model access (model.* commands) against a real Blender.</summary>
    [Collection("Blender")]
    public class BlenderModelTests
    {
        private static readonly IModelAccess Model = new BlenderHost().Model;
        private readonly BlenderFixture _bl;
        private readonly ITestOutputHelper _out;

        public BlenderModelTests(BlenderFixture bl, ITestOutputHelper output)
        {
            _bl = bl; _out = output;
            if (_bl.Skip == null) BlenderContext.Connection.Call("doc.empty");
        }

        private bool Available()
        {
            if (_bl.Skip == null) return true;
            _out.WriteLine("SKIPPED: " + _bl.Skip);
            return false;
        }

        private static JsonNode Python(string code) => BlenderContext.Connection.Call("python", new JsonObject { ["code"] = code });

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

        [Fact]
        public void Parts_are_created_changed_and_deleted()
        {
            if (!Available()) return;
            var a = Create(Beam(0));
            var b = Create(Beam(1000));                              // shares its mesh with a
            var p = Get(a);
            Assert.Equal("beam", p.Type);
            Assert.Equal("HEA200", p.Profile);
            Assert.Equal("S355JR", p.Material);
            Assert.True(p.CanChangeSection, p.SectionNote);
            Assert.Null(p.Origin);
            Assert.Equal(190, p.Box[5] - p.Box[2], 1);

            var r = Model.Apply(new[] { Set(a, "HEB300", "S235JR") }, "test");
            Assert.True(r.Error == null, r.Error);
            var id = r.Renamed[a];                                   // the automatic name is the id and follows the profile
            Assert.StartsWith("Beam HEB300", id);
            p = Get(id);
            Assert.Equal("HEB300", p.Profile);
            Assert.Equal("S235JR", p.Material);
            Assert.Equal(300, p.Box[5] - p.Box[2], 1);
            Assert.Equal("HEA200", Get(b).Profile);
            Assert.Equal("S355JR", Get(b).Material);
            Assert.Equal(190, Get(b).Box[5] - Get(b).Box[2], 1);

            // name and profile in one call: later operations still find the part by its old id
            r = Model.Apply(new[] { Set(id, name: "Main"), Set(id, "IPE300") }, "test");
            Assert.True(r.Error == null, r.Error);
            Assert.Equal("Main", r.Renamed[id]);
            Assert.Equal("IPE300", Get("Main").Profile);
            Assert.Equal(1, Model.List(new ModelQuery { Name = "ma*" }).Total);
            Assert.Equal(1, Model.Select(new[] { "Main" }));
            Assert.Equal("Main", Model.List(new ModelQuery { SelectedOnly = true }).Parts.Single().Id);

            Assert.Null(Model.Apply(new[] { new ModelOp { Kind = ModelOpKind.Delete, Ids = { "Main" } } }, "test").Error);
            Assert.Null(Get("Main"));
            Assert.Equal(1, Model.List(new ModelQuery()).Total);
        }

        [Fact]
        public void Plate_attributes_and_refusals()
        {
            if (!Available()) return;
            var id = Create(new ModelOp
            {
                Kind = ModelOpKind.CreatePlate, Thickness = 15, Material = "S355JR", Name = "End plate",
                Outline = new List<double[]> { new[] { 0.0, 0, 0 }, new[] { 300.0, 0, 0 }, new[] { 300.0, 200, 0 }, new[] { 0.0, 200, 0 } },
            });
            Assert.Equal("End plate", id);
            Assert.True(Get(id).CanChangeSection, Get(id).SectionNote);
            Assert.Null(Model.Apply(new[] { Set(id, "PL20") }, "test").Error);
            Assert.Equal(20, Get(id).Box[5] - Get(id).Box[2], 2);
            var prop = new ModelOp { Kind = ModelOpKind.SetProperty, Ids = { id }, Property = "phase", Value = "2" };
            Assert.Null(Model.Apply(new[] { prop }, "test").Error);
            Assert.Equal("2", Get(id).Properties["phase"]);
            Assert.Single(Get(id).Properties);                       // no internal properties
            prop.Property = "location";
            Assert.NotNull(Model.Apply(new[] { prop }, "test").Error);

            var a = Create(Beam(0));
            Assert.Contains("already named", Model.Apply(new[] { Set(a, name: id) }, "test").Error);
            Python($"bpy.data.objects['{a}'].location.z += 0.25");
            Assert.Contains("moved or edited", Get(a).SectionNote);
        }

        [Fact]
        public void Parts_of_a_graph_are_marked_until_the_node_releases_them()
        {
            if (!Available()) return;
            var g = new NodeGraph();
            var b = g.Add(new BlBeamNode());
            void In(string name, object v) => b.Inputs.First(i => i.Name == name).PersistentData = DataTree.FromItem(v);
            In("Start", new Point3(0, 0, 0)); In("End", new Point3(6000, 0, 0)); In("Profile", "HEA200");
            g.Solve();
            var id = Model.List(new ModelQuery()).Parts.Single().Id;
            Assert.NotNull(Get(id).Origin);
            b.ReleaseObjects();
            Assert.Null(Get(id).Origin);

            var other = new NodeGraph().Add(new BlBeamNode());       // remembers the name, but the part is not its own
            other.ReadState(new Dictionary<string, string> { ["objects"] = "Scene#" + id });
            other.DeleteCreatedObjects();
            Assert.NotNull(Get(id));
        }
    }
}
