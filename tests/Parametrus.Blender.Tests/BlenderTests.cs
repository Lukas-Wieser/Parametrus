// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Parametrus.Blender;
using Parametrus.Bridge;
using Parametrus.Core.Data;
using Parametrus.Core.Geometry;
using Parametrus.Core.Graph;
using Parametrus.Core.Hosting;
using Parametrus.Core.Serialization;
using Xunit;
using Xunit.Abstractions;

namespace Parametrus.Blender.Tests
{
    /// <summary>Starts Blender in background mode with the bridge once for all tests.</summary>
    public sealed class BlenderFixture : IDisposable
    {
        public Process Proc { get; }
        public string Skip { get; }
        public string Log => Path.Combine(Path.GetTempPath(), "parametrus-blender-test.log");

        public BlenderFixture()
        {
            NodeRegistry.Register(typeof(Node).Assembly);
            NodeRegistry.Register(typeof(Parametrus.Nodes.Standard.AddNode).Assembly);
            NodeRegistry.Register(typeof(BlenderLibrary).Assembly);
            NodeRegistry.Register(typeof(Parametrus.FreeCAD.FreeCadLibrary).Assembly);

            var exe = new[] { Environment.GetEnvironmentVariable("PARAMETRUS_BLENDER_EXE"), "/usr/bin/blender" }
                .FirstOrDefault(p => !string.IsNullOrEmpty(p) && File.Exists(p));
            if (exe == null) { Skip = "Blender not found (set PARAMETRUS_BLENDER_EXE)"; return; }

            var port = FreePort();
            var addonParent = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "blender"));
            var script = Path.Combine(Path.GetTempPath(), $"parametrus-blender-serve-{port}.py");
            File.WriteAllText(script, $"import sys\nsys.path.insert(0, r'{addonParent}')\nimport parametrus_bridge.bridge as b\nb.Server({port}, gui=False).serve_forever()\n");
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in new[] { "-b", "--factory-startup", "--python", script }) psi.ArgumentList.Add(a);
            Proc = Process.Start(psi);
            var log = new StreamWriter(Log) { AutoFlush = true };
            Proc.OutputDataReceived += (s, e) => { if (e.Data != null) lock (log) log.WriteLine(e.Data); };
            Proc.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (log) log.WriteLine(e.Data); };
            Proc.BeginOutputReadLine(); Proc.BeginErrorReadLine();

            BlenderContext.Connection.Client = new BridgeClient("127.0.0.1", port, "Blender");
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < TimeSpan.FromSeconds(60))
            {
                if (BlenderContext.Connection.Client.TryPing(out _, out _)) return;
                if (Proc.HasExited) break;
                System.Threading.Thread.Sleep(300);
            }
            Skip = "Blender bridge did not start, see " + Log;
        }

        private static int FreePort()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            var p = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return p;
        }

        public void Dispose()
        {
            try { BlenderContext.Connection.Client.Close(); } catch { }
            try { if (Proc != null && !Proc.HasExited) Proc.Kill(); } catch { }
        }
    }

    [CollectionDefinition("Blender")]
    public sealed class BlenderCollection : ICollectionFixture<BlenderFixture> { }

    [Collection("Blender")]
    public class BlenderIntegrationTests
    {
        private readonly BlenderFixture _bl;
        private readonly ITestOutputHelper _out;

        public BlenderIntegrationTests(BlenderFixture bl, ITestOutputHelper output)
        {
            _bl = bl; _out = output;
            if (_bl.Skip == null) Call("doc.new");
        }

        private static JsonNode Call(string cmd, JsonObject a = null) => BlenderContext.Connection.Call(cmd, a);

        private bool Available()
        {
            if (_bl.Skip == null) return true;
            _out.WriteLine("SKIPPED: " + _bl.Skip);
            return false;
        }

        private static void Set(Node n, string input, object value) =>
            n.Inputs.First(i => i.Name == input).PersistentData = value is System.Collections.IEnumerable e && !(value is string)
                ? DataTree.FromList(e.Cast<object>()) : DataTree.FromItem(value);

        private static JsonObject Details(BlObject o) => (JsonObject)((JsonArray)Call("details", new JsonObject { ["names"] = new JsonArray(o.Name) }))[0];
        private static double[] BBox(BlObject o) => ((JsonArray)Details(o)["bbox"]).Select(v => v.GetValue<double>()).ToArray();
        private static int Count(string type) => ((JsonArray)Call("list", new JsonObject { ["type"] = type })).Count;
        private static object GetProp(BlObject o, string p) => (string)((JsonObject)Call("props.get", new JsonObject { ["name"] = o.Name, ["props"] = new JsonArray(p) }))[p];
        private static string Errors(Node n) => string.Join(" | ", n.Messages.Select(m => m.ToString()));

        [Fact]
        public void ShowLines_CreatesOneObjectPerColour_AndReplacesThem()
        {
            if (!Available()) return;
            var g = new NodeGraph();
            var n = g.Add(new BlLinesNode());
            var lines = new[]
            {
                new Polyline3(new[] { new Point3(0, 0, 0), new Point3(1000, 0, 0), new Point3(2000, 0, 100) }),
                new Polyline3(new[] { new Point3(0, 500, 0), new Point3(2000, 500, 0) }),
                new Polyline3(new[] { new Point3(0, 1000, 0), new Point3(2000, 1000, 0) }),
            };
            Set(n, "Polylines", lines);
            Set(n, "Colours", new[] { "#FF0000", "#00FF00", "#FF0000" });
            g.Solve();
            Assert.Equal(2, (int)n.Outputs[0].Data.FirstItem);                      // red and green
            int Curves() => ((JsonArray)Call("python", new JsonObject { ["code"] = "result = [o.name for o in bpy.data.collections['Parametrus Results'].objects]" })).Count;
            Assert.Equal(2, Curves());
            n.Expire();
            g.Solve();                                                              // same node again: replaced, not added
            Assert.Equal(2, Curves());
            Set(n, "Run", false);
            n.Expire();
            g.Solve();
            Assert.Equal(0, Curves());
        }

        private static int ResultObjects() => ((JsonArray)Call("python", new JsonObject { ["code"] =
            "c = bpy.data.collections.get('Parametrus Results')\nresult = [o.name for o in c.objects] if c else []" })).Count;

        [Fact]
        public void ShowArrowsAndSupports_AreSwitchable()
        {
            if (!Available()) return;
            var g = new NodeGraph();
            var a = g.Add(new BlArrowsNode());
            Set(a, "Points", new[] { new Point3(0, 0, 0), new Point3(1000, 0, 0), new Point3(2000, 0, 0) });
            Set(a, "Vectors", new[] { new Vector3(0, 0, 10), new Vector3(0, 0, 5), new Vector3(0, 0, 0) });   // zero force: no arrow
            var s = g.Add(new BlSupportsNode());
            Set(s, "Points", new[] { new Point3(0, 0, 0), new Point3(2000, 0, 0), new Point3(4000, 0, 0), new Point3(6000, 0, 0) });
            Set(s, "Types", new[] { "Fixed", "Pinned", "Roller", "Spring" });
            g.Solve();
            Assert.Equal(2, (int)a.Outputs[0].Data.FirstItem);
            Assert.Equal(4, (int)s.Outputs[0].Data.FirstItem);
            Assert.Equal(6, ResultObjects());
            // the longest arrow is 1000 mm long and ends at its point (tip at point): from z = -1000 to 0
            var zr = ((JsonArray)Call("python", new JsonObject { ["code"] =
                "o = [o for o in bpy.data.collections['Parametrus Results'].objects if o.name.startswith('Arrows 0')][0]\n" +
                "zs=[(o.matrix_world @ v.co).z for v in o.data.vertices]\nresult=[min(zs)/SCALE, max(zs)/SCALE]" })).Select(v => v.GetValue<double>()).ToArray();
            Assert.Equal(-1000, zr[0], 0); Assert.Equal(0, zr[1], 0);
            Set(a, "Run", false); a.Expire();
            g.Solve();
            Assert.Equal(4, ResultObjects());                    // arrows off, supports remain
            Set(s, "Run", false); s.Expire();
            g.Solve();
            Assert.Equal(0, ResultObjects());
        }

        [Fact]
        public void ShowDiagrams_FillsBetweenBaseAndCurve_WithLabels_AndIsSwitchable()
        {
            if (!Available()) return;
            var g = new NodeGraph();
            var n = g.Add(new BlDiagramsNode());
            // a triangle-like diagram: zero at the ends (degenerate quads become triangles), 500 mm down in the middle
            var axis = new Polyline3(new[] { new Point3(0, 0, 3000), new Point3(2000, 0, 3000), new Point3(4000, 0, 3000) });
            var curve = new Polyline3(new[] { new Point3(0, 0, 3000), new Point3(2000, 0, 2500), new Point3(4000, 0, 3000) });
            Set(n, "Base", new[] { axis });
            Set(n, "Curves", new[] { curve });
            Set(n, "Colours", new[] { "#C03030" });
            Set(n, "Label Points", new[] { new Point3(2000, 0, 2400) });
            Set(n, "Labels", new[] { "-12.5 kNm" });
            g.Solve();
            Assert.Equal(2, (int)n.Outputs[0].Data.FirstItem);      // filled area and outline
            Assert.Equal(3, ResultObjects());                       // plus the label
            var info = ((JsonArray)Call("python", new JsonObject { ["code"] =
                "c = bpy.data.collections['Parametrus Results']\n" +
                "m = [o for o in c.objects if o.type == 'MESH'][0]\n" +
                "zs = [v.co.z for v in m.data.vertices]\n" +
                "t = [o for o in c.objects if o.type == 'FONT'][0]\n" +
                "result = [len(m.data.polygons), min(zs)/SCALE, max(zs)/SCALE, t.data.body]" }));
            Assert.Equal(2, info[0].GetValue<double>());
            Assert.Equal(2500, info[1].GetValue<double>(), 0);
            Assert.Equal(3000, info[2].GetValue<double>(), 0);
            Assert.Equal("-12.5 kNm", info[3].GetValue<string>());
            Set(n, "Run", false); n.Expire();
            g.Solve();
            Assert.Equal(0, ResultObjects());
        }

        [Fact]
        public void ShowMembers_SweepsTheRealProfileAlongTheCentreLine()
        {
            if (!Available()) return;
            var g = new NodeGraph();
            var n = g.Add(new BlMembersNode());
            // IPE200 bent in the middle by 100 mm: strong axis (height 200) vertical, width 100 along Y
            var axis = new Polyline3(new[] { new Point3(0, 0, 0), new Point3(1500, 0, -100), new Point3(3000, 0, 0) });
            Set(n, "Axes", new[] { axis });
            Set(n, "Profiles", new[] { "IPE200" });
            Set(n, "Width Directions", new[] { new Vector3(0, 1, 0) });
            Set(n, "Colours", new[] { "#FF8000" });
            g.Solve();
            Assert.Equal(1, (int)n.Outputs[0].Data.FirstItem);
            var bb = ((JsonArray)Call("python", new JsonObject { ["code"] =
                "o = [o for o in bpy.data.collections['Parametrus Results'].objects][0]\n" +
                "import mathutils\nxs=[v.co for v in o.data.vertices]\n" +
                "result=[min(v.x for v in xs)/SCALE, max(v.x for v in xs)/SCALE, min(v.y for v in xs)/SCALE, max(v.y for v in xs)/SCALE, min(v.z for v in xs)/SCALE, max(v.z for v in xs)/SCALE]" }))
                .Select(v => v.GetValue<double>()).ToArray();
            Assert.InRange(bb[1] - bb[0], 3000, 3020);     // length (the end sections are tilted by the slope of the centre line)
            Assert.Equal(100, bb[3] - bb[2], 0);           // flange width along Y
            Assert.InRange(bb[5] - bb[4], 299, 306);       // 200 section height + 100 sag (+ tilt of the end sections)
            Set(n, "Run", false);
            n.Expire();
            g.Solve();
            Assert.Empty(((JsonArray)Call("python", new JsonObject { ["code"] = "result=[o.name for o in bpy.data.collections['Parametrus Results'].objects]" })));
        }

        [Fact]
        public void BeamIsCreatedThenUpdatedInPlace()
        {
            if (!Available()) return;
            var g = new NodeGraph();
            var b = g.Add(new BlBeamNode());
            Set(b, "Start", new Point3(0, 0, 0));
            Set(b, "End", new Point3(6000, 0, 0));
            Set(b, "Profile", "HEA200");
            g.Solve();
            var o = (BlObject)b.Outputs[0].Data.FirstItem;
            Assert.True(o != null, Errors(b));
            Assert.Equal("Beam", o.Kind);
            var bb = BBox(o);                       // bridge answers in mm (Blender itself works in metres)
            Assert.Equal(6000, bb[3] - bb[0], 1);
            Assert.Equal(200, bb[4] - bb[1], 1);
            Assert.Equal(190, bb[5] - bb[2], 1);
            var d = Details(o);
            Assert.Equal("HEA200", (string)d["profile"]);
            Assert.Equal("S355JR", (string)d["material"]);
            // HEA200: area 53.8 cm² (with root radii); without radii (b*h - (b-tw)*(h-2tf)) = 200*190 - 193.5*170 = 5105 mm²
            Assert.Equal(5105.0 * 6000, d["volume"].GetValue<double>(), tolerance: 500.0);

            Set(b, "End", new Point3(0, 4000, 0));
            Set(b, "Profile", "IPE300");
            b.Expire();
            g.Solve();
            var o2 = (BlObject)b.Outputs[0].Data.FirstItem;
            Assert.Equal(1, Count("Beam"));
            Assert.Equal("Beam IPE300", o2.Name);   // automatic name follows the profile
            bb = BBox(o2);
            Assert.Equal(4000, bb[4] - bb[1], 1);
            Assert.Equal(150, bb[3] - bb[0], 1);
            Assert.Equal(300, bb[5] - bb[2], 1);
        }

        [Theory]
        [InlineData("UPN200", "UPN200", 75, 200, 3229.5)]
        [InlineData("UPE200", "UPE200", 80, 200, 2828.0)]
        [InlineData("L100x10", "L100X100X10", 100, 100, 1900.0)]
        [InlineData("L100x65x8", "L100X65X8", 65, 100, 1256.0)]
        [InlineData("CFRHS100x5", "CFRHS100X100X5", 100, 100, 1829.6)]
        [InlineData("HFRHS200x100x8", "HFRHS200X100X8", 100, 200, 4468.9)]
        [InlineData("CHS114.3x5", "CHS114.3X5", 114.3, 114.3, 1712.0)]
        [InlineData("C200x70x20x2", "C200X70X20X2", 70, 200, 744.0)]
        [InlineData("Z200x70x20x2", "Z200X70X20X2", 138, 200, 744.0)]
        [InlineData("KU200x80x3", "KU200X80X3", 80, 200, 1062.0)]
        [InlineData("KL80x60x4", "KL80X60X4", 60, 80, 544.0)]
        [InlineData("CFU200x80x3", "CFU200X80X3", 80, 200, 1062.0)]
        [InlineData("CFC60*40*15*3", "CFC60X40X15X3", 40, 60, 474.0)]
        [InlineData("KC60*40*15*3", "CFC60X40X15X3", 40, 60, 474.0)]
        [InlineData("CFS180*60*20*2", "CFS180X60X20X2", 60, 180, 672.5)]
        [InlineData("CFO140*120*4", "CFO140X120X4", 180, 140, 1808.0)]
        [InlineData("CFL80x60x4", "CFL80X60X4", 60, 80, 544.0)]
        public void SectionTableProfilesAreBuilt(string profile, string tableName, double width, double height, double area)
        {
            if (!Available()) return;
            var g = new NodeGraph();
            var b = g.Add(new BlBeamNode());
            Set(b, "Start", new Point3(0, 0, 0));
            Set(b, "End", new Point3(2000, 0, 0));
            Set(b, "Profile", profile);
            g.Solve();
            var o = (BlObject)b.Outputs[0].Data.FirstItem;
            Assert.True(o != null, Errors(b));
            var bb = BBox(o);
            Assert.Equal(width, bb[4] - bb[1], tolerance: width * 0.01);
            Assert.Equal(height, bb[5] - bb[2], tolerance: height * 0.01);
            var d = Details(o);
            Assert.Equal(tableName, (string)d["profile"]);
            Assert.Equal(area * 2000, d["volume"].GetValue<double>(), tolerance: area * 2000 * 0.01);
        }

        [Fact]
        public void IterationsCreateSeveralObjectsAndStaleOnesAreDeleted()
        {
            if (!Available()) return;
            var g = new NodeGraph();
            var c = g.Add(new BlColumnNode());
            Set(c, "Base", new object[] { new Point3(0, 0, 0), new Point3(5000, 0, 0), new Point3(10000, 0, 0) });
            Set(c, "Height", 3500.0);
            Set(c, "Profile", "RHS200x100x8");
            g.Solve();
            Assert.Equal(3, Count("Column"));
            var bb = BBox((BlObject)c.Outputs[0].Data.AllData().Last());
            Assert.Equal(3500, bb[5] - bb[2], 1);
            Assert.Equal(10000, (bb[0] + bb[3]) / 2, 1);

            Set(c, "Base", new object[] { new Point3(0, 0, 0), new Point3(5000, 0, 0) });
            c.Expire();
            g.Solve();
            Assert.Equal(2, Count("Column"));

            Set(c, "Run", false);
            Set(c, "Base", new object[] { new Point3(0, 0, 0) });
            c.Expire();
            g.Solve();
            Assert.Equal(2, Count("Column"));

            g.Remove(c);
            Assert.Equal(0, Count("Column"));
        }

        [Fact]
        public void RememberedNameOfAnotherNodesObjectIsNotTaken()
        {
            // a saved graph remembers object names of another session; in a new document the host gives these names
            // to objects of other nodes: they must be neither moved nor deleted
            if (!Available()) return;
            var g = new NodeGraph();
            var c = g.Add(new BlColumnNode());
            Set(c, "Base", new object[] { new Point3(0, 0, 0), new Point3(5000, 0, 0) });
            Set(c, "Height", 3000.0);
            g.Solve();
            Assert.Equal(2, Count("Column"));
            var cols = c.Outputs[0].Data.AllData().Cast<BlObject>().Select(o => o.Name).ToList();

            var b = g.Add(new BlBeamNode());
            b.ReadState(new Dictionary<string, string> { ["objects"] = string.Join(";", cols) });
            Set(b, "Start", new Point3(0, 0, 5000)); Set(b, "End", new Point3(6000, 0, 5000));
            g.Solve();
            Assert.True(b.Outputs[0].Data.FirstItem != null, Errors(b));
            Assert.DoesNotContain(((BlObject)b.Outputs[0].Data.FirstItem).Name, cols);
            Assert.Equal(2, Count("Column"));
            Assert.Equal(1, Count("Beam"));

            // the stale second name is not deleted either
            g.Remove(b);
            Assert.Equal(2, Count("Column"));
            Assert.Equal(0, Count("Beam"));
            g.Remove(c);
        }

        [Fact]
        public void WithoutConnectionTheGraphSolvesAndShowsThePreview()
        {
            var conn = BlenderContext.Connection;
            var port = conn.Client.Port;
            var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            l.Start();
            var unused = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            conn.Client = new Parametrus.Bridge.BridgeClient("127.0.0.1", unused, "Blender") { ConnectTimeoutMs = 200 };
            try
            {
                var g = new NodeGraph();
                var c = g.Add(new BlColumnNode());
                Set(c, "Base", new object[] { new Point3(0, 0, 0), new Point3(5000, 0, 0), new Point3(10000, 0, 0) });
                Set(c, "Height", 3000.0);
                var objs = g.Add(new BlObjectsNode());
                var set = g.Add(new BlSetPropertyNode());
                g.Connect(c.Outputs[0], set.Inputs[0]);
                Set(set, "Name", "parametrus_x"); Set(set, "Run", true); Set(set, "Value", 1.0);
                g.Solve();
                foreach (var n in new Node[] { c, objs, set })
                {
                    Assert.DoesNotContain(n.Messages, m => m.Level == MessageLevel.Error);
                    Assert.NotEqual(NodeState.Error, n.State);
                }
                Assert.Contains(c.Messages, m => m.Level == MessageLevel.Warning && m.Text.Contains("preview only"));
                Assert.Equal(3, ((Parametrus.Core.Nodes.IPreviewSource)c).PreviewGeometry.Count());
            }
            finally { conn.Client = new Parametrus.Bridge.BridgeClient("127.0.0.1", port, "Blender"); }
        }

        [Fact]
        public void RememberedNamesInAnotherOrderDoNotMergeTwoParts()
        {
            // saved names of another session: the object created for the first item may get the name the file remembers
            // for the second item; the second item must not take (and move) it
            if (!Available()) return;
            var g = new NodeGraph();
            var b = g.Add(new BlBeamNode());
            b.ReadState(new Dictionary<string, string> { ["objects"] = "Scene#Beam HEA300.001;Scene#Beam HEA300;Scene#Beam HEA300.002" });
            Set(b, "Start", new object[] { new Point3(0, 0, 0), new Point3(0, 3000, 0) });
            Set(b, "End", new object[] { new Point3(5000, 0, 0), new Point3(5000, 3000, 0) });
            Set(b, "Profile", "HEA300");
            g.Solve();
            var keys = b.Outputs[0].Data.AllData().Cast<BlObject>().Select(o => o.Name).ToList();
            Assert.Equal(2, keys.Distinct().Count());
            Assert.Equal(2, Count("Beam"));
            // the third remembered name is stale; whatever it names now is not deleted when it is in use
            g.Solve(); b.Expire(); g.Solve();
            Assert.Equal(2, b.Outputs[0].Data.AllData().Cast<BlObject>().Select(o => o.Name).Distinct().Count());
            Assert.Equal(2, Count("Beam"));
            g.Remove(b);
        }

        [Fact]
        public void PlateBoxAndBooleanCut()
        {
            if (!Available()) return;
            var g = new NodeGraph();
            var p = g.Add(new BlPlateNode());
            Set(p, "Outline", new object[] { new Point3(0, 0, 0), new Point3(1000, 0, 0), new Point3(1000, 500, 0), new Point3(0, 500, 0) });
            Set(p, "Profile", "PL20"); Set(p, "Position Depth", "FRONT");
            Set(p, "Class", "4");
            var box = g.Add(new BlBoxNode());
            Set(box, "Plane", new Plane3(new Point3(100, 100, -10), Vector3.XAxis, Vector3.YAxis));
            Set(box, "X", 100.0); Set(box, "Y", 100.0); Set(box, "Z", 100.0);
            var cut = g.Add(new BlBooleanNode());
            Assert.True(g.Connect(p.Outputs[0], cut.Inputs[0]));
            Assert.True(g.Connect(box.Outputs[0], cut.Inputs[1]));
            g.Solve();
            var plate = (BlObject)p.Outputs[0].Data.FirstItem;
            Assert.True(plate != null, Errors(p));
            Assert.Equal(1000.0 * 500 * 20, Details(plate)["volume"].GetValue<double>(), tolerance: 50.0);
            var res = (BlObject)cut.Outputs[0].Data.FirstItem;
            Assert.True(res != null, Errors(cut));
            Assert.Equal(1000.0 * 500 * 20 - 100 * 100 * 20, Details(res)["volume"].GetValue<double>(), tolerance: 50.0);
        }

        [Fact]
        public void QueryNodesReadAndWrite()
        {
            if (!Available()) return;
            var g = new NodeGraph();
            var b = g.Add(new BlBeamNode());
            Set(b, "Start", new Point3(0, 0, 0)); Set(b, "End", new Point3(3000, 0, 0)); Set(b, "Name", "B1");
            var objs = g.Add(new BlObjectsNode());
            Set(objs, "Type", "Beam");
            var info = g.Add(new BlObjectInfoNode());
            g.Connect(objs.Outputs[0], info.Inputs[0]);
            var set = g.Add(new BlSetPropertyNode());
            g.Connect(b.Outputs[0], set.Inputs[0]);
            Set(set, "Name", "phase"); Set(set, "Value", "Montage 1"); Set(set, "Run", true);
            var get = g.Add(new BlGetPropertyNode());
            g.Connect(set.Outputs[0], get.Inputs[0]);
            Set(get, "Name", "phase");
            var loc = g.Add(new BlGetPropertyNode());
            g.Connect(b.Outputs[0], loc.Inputs[0]);
            Set(loc, "Name", "location");
            var py = g.Add(new BlPythonNode());
            Set(py, "Code", "result = [o.name for o in scene.objects if o.get('nodus_kind') == x]");
            Set(py, "x", "Beam");
            g.Solve();
            objs.Expire(); g.Solve();
            Assert.Equal("B1", info.Outputs[1].Data.FirstItem);
            Assert.Equal("Beam", info.Outputs[3].Data.FirstItem);
            Assert.Equal(3000, ((Point3)info.Outputs[6].Data.FirstItem).X, 1);
            Assert.Equal("Montage 1", get.Outputs[0].Data.FirstItem);
            Assert.Equal(new Point3(0, 0, 0), (Point3)loc.Outputs[0].Data.FirstItem);
            Assert.Equal(new object[] { "B1" }, py.Outputs[0].Data.AllData().ToArray());

            var doc = g.Add(new BlSceneNode());
            g.Solve();
            Assert.Equal(true, doc.Outputs[0].Data.FirstItem);
            Assert.StartsWith("Blender ", (string)doc.Outputs[4].Data.FirstItem);
        }

        [Fact]
        public void SavedGraphKeepsTrackOfItsObjectsAndFileSaves()
        {
            if (!Available()) return;
            var g = new NodeGraph();
            var b = g.Add(new BlBeamNode());
            Set(b, "Start", new Point3(0, 0, 0)); Set(b, "End", new Point3(2000, 0, 0)); Set(b, "Name", "Keep");
            g.Solve();
            var g2 = GraphSerializer.Deserialize(GraphSerializer.Serialize(g)).Graph;
            var b2 = g2.Nodes.OfType<BlBeamNode>().Single();
            Set(b2, "End", new Point3(2500, 0, 0));
            g2.Solve();
            Assert.Equal("Keep", ((BlObject)b2.Outputs[0].Data.FirstItem).Name);
            Assert.Equal(1, Count("Beam"));

            var file = Path.Combine(Path.GetTempPath(), "parametrus-test-" + Guid.NewGuid().ToString("N") + ".blend");
            var save = g2.Add(new BlSaveNode());
            Set(save, "File", file); Set(save, "Run", true);
            g2.Solve();
            Assert.True(File.Exists(file), Errors(save));
            File.Delete(file);
        }

        // ------------------------------------------------------------------ same file, same parts in every host

        [Fact]
        public void OldSetPropertyFileKeepsValuesAndWires()
        {
            // FreeCAD file from before Set Property had Tekla's ports: Object, Property, Value, Create, Run
            var g = new NodeGraph();
            var txt = g.Add(new Parametrus.Core.Nodes.TextParamNode());
            var tog = g.Add(new Parametrus.Core.Nodes.DataParamNode());
            var sp = g.Add(new BlSetPropertyNode());
            g.Connect(txt.Outputs[0], sp.Inputs[1]); g.Connect(txt.Outputs[0], sp.Inputs[2]); g.Connect(tog.Outputs[0], sp.Inputs[3]);
            Set(sp, "Run", true);
            var root = JsonNode.Parse(GraphSerializer.Serialize(g)).AsObject();
            var js = root["nodes"].AsArray().Single(n => (string)n["type"] == "blender.object.setprop").AsObject();
            js["type"] = "freecad.model.setprop";
            var ins = js["inputs"].AsArray();
            ins[1]["name"] = "Property";
            ins.Insert(3, new JsonObject { ["name"] = "Create", ["data"] = ins[3]["data"].DeepClone() });
            foreach (var w in root["wires"].AsArray()) if ((int)w["input"] == 3) w["input"] = 4;
            Host.Current = new BlenderHost();
            var res = GraphSerializer.Deserialize(root.ToJsonString());
            var node = res.Graph.Nodes.Single(n => n.Info.Id == "multi.tekla.model.setuda");   // since multi-host there is one node for all hosts
            Assert.Equal(new[] { "Object", "Name", "Value", "Run" }, node.Inputs.Select(i => i.Name));
            Assert.Equal(new[] { "Name", "Run", "Value" }, res.Graph.Wires.Where(w => w.Target.Owner == node).Select(w => w.Target.Name).OrderBy(x => x));
            Assert.Equal(true, node.Inputs[3].PersistentData.AllData().Single());
        }

        /// <summary>Graph saved with Tekla node ids (as Parametrus writes it), loaded here.</summary>
        private static NodeGraph AsTeklaFile(NodeGraph g)
        {
            var json = GraphSerializer.Serialize(g)
                .Replace("\"blender.struct.beam\"", "\"tekla.model.beam\"").Replace("\"blender.struct.column\"", "\"tekla.model.column\"")
                .Replace("\"blender.struct.polybeam\"", "\"tekla.model.polybeam\"").Replace("\"blender.struct.plate\"", "\"tekla.model.contourplate\"");
            Assert.Contains("tekla.model.", json);
            Host.Current = new BlenderHost();
            var res = GraphSerializer.Deserialize(json);
            Assert.Empty(res.Warnings);
            return res.Graph;
        }

        [Theory]
        [InlineData("TOP", "MIDDLE", "MIDDLE", 0, 0, 0, -150, -145, 150, 145)]
        [InlineData("TOP", "LEFT", "BEHIND", 0, 0, 0, 0, -290, 300, 0)]
        [InlineData("TOP", "RIGHT", "FRONT", 0, 0, 0, -300, 0, 0, 290)]
        [InlineData("FRONT", "MIDDLE", "MIDDLE", 0, 0, 0, -145, -150, 145, 150)]
        [InlineData("TOP", "MIDDLE", "MIDDLE", 100, 0, 50, -50, -95, 250, 195)]
        [InlineData("TOP", "MIDDLE", "MIDDLE", 0, 90, 0, -145, -150, 145, 150)]
        public void TeklaFileBeamPositionGivesTheSamePart(string rotation, string plane, string depth, double planeOff, double rotOff, double depthOff,
            double ymin, double zmin, double ymax, double zmax)
        {
            if (!Available()) return;
            var g = new NodeGraph();
            var b = g.Add(new BlBeamNode());
            Set(b, "Start", new Point3(0, 0, 0)); Set(b, "End", new Point3(6000, 0, 0)); Set(b, "Profile", "HEA300");
            Set(b, "Rotation", rotation); Set(b, "Position Plane", plane); Set(b, "Position Depth", depth);
            Set(b, "Plane Offset", planeOff); Set(b, "Rotation Offset", rotOff); Set(b, "Depth Offset", depthOff);
            var t = AsTeklaFile(g);
            t.Solve();
            var beam = t.Nodes.Single();
            Assert.IsType<BlBeamNode>(beam);
            var o = (BlObject)beam.Outputs[0].Data.FirstItem;
            Assert.True(o != null, Errors(beam));
            var bb = BBox(o);
            Assert.Equal(0, bb[0], 1); Assert.Equal(6000, bb[3], 1);
            Assert.Equal(ymin, bb[1], 1); Assert.Equal(ymax, bb[4], 1);
            Assert.Equal(zmin, bb[2], 1); Assert.Equal(zmax, bb[5], 1);
            Assert.Equal("3", (string)GetProp(o, "Class"));
        }

        [Theory]
        [InlineData("TOP", 1, -1)]       // as Tekla: section seen from the start point, web of a U on the left (+Y), flanges open to the right
        [InlineData("BELOW", -1, 1)]
        public void ChannelWebLiesOnTheSameSideAsInTekla(string rotation, int webSide, int openSide)
        {
            if (!Available()) return;
            var g = new NodeGraph();
            var b = g.Add(new BlBeamNode());
            Set(b, "Start", new Point3(0, 0, 0)); Set(b, "End", new Point3(3000, 0, 0)); Set(b, "Profile", "UPE200"); Set(b, "Rotation", rotation);
            var py = g.Add(new BlPythonNode());
            g.Connect(b.Outputs[0], py.Inputs[1]);
            // y of the vertices of the flange tips (|z| = 100 - tf = 89) and of the web outer face corners (|z| = 100)
            Set(py, "Code", "import bpy\no = bpy.data.objects[x] if isinstance(x, str) else None\n" +
                            "o = o or [ob for ob in scene.objects if ob.get('nodus_kind') == 'Beam'][-1]\n" +
                            "vs = [o.matrix_world @ v.co for v in o.data.vertices]\n" +
                            "result = [round(sum(v.y for v in vs if abs(abs(v.z) * 1000 - 89) < 0.5 and abs(v.y * 1000) > 39) * 1000, 1)]");
            g.Solve();
            var o = (BlObject)b.Outputs[0].Data.FirstItem;
            Assert.True(o != null, Errors(b));
            var tipsY = Convert.ToDouble(py.Outputs[0].Data.FirstItem);
            Assert.Equal(openSide, Math.Sign(tipsY));
            Assert.Equal(-openSide, webSide);
        }

        [Fact]
        public void TeklaFileColumnPolyBeamAndPlateGiveTheSameParts()
        {
            if (!Available()) return;
            var g = new NodeGraph();
            var c = g.Add(new BlColumnNode());
            Set(c, "Base", new Point3(1000, 2000, 0)); Set(c, "Height", 3000.0); Set(c, "Profile", "UPE200"); Set(c, "Name", "COLUMN");
            var pb = g.Add(new BlPolyBeamNode());
            Set(pb, "Points", new object[] { new Point3(0, 0, 0), new Point3(4000, 0, 0), new Point3(4000, 3000, 0) });
            Set(pb, "Profile", "R200x100");
            var p = g.Add(new BlPlateNode());
            Set(p, "Outline", new object[] { new Point3(0, 0, 0), new Point3(1000, 0, 0), new Point3(1000, 500, 0), new Point3(0, 500, 0) });
            Set(p, "Chamfer", new object[] { 50.0 });
            Set(p, "Profile", "PL20");
            var t = AsTeklaFile(g);
            t.Solve();
            var nodes = t.Nodes.ToList();
            var col = (BlObject)nodes[0].Outputs[0].Data.FirstItem;
            var poly = (BlObject)nodes[1].Outputs[0].Data.FirstItem;
            var plate = (BlObject)nodes[2].Outputs[0].Data.FirstItem;
            Assert.True(col != null && poly != null && plate != null, Errors(nodes[0]) + Errors(nodes[1]) + Errors(nodes[2]));

            // column: UPE200 (b 80, h 200), Rotation TOP -> section top (+y) towards -X, web on the left of the section (-x) towards -Y
            var bb = BBox(col);
            Assert.Equal(new[] { 900.0, 1960, 0, 1100, 2040, 3000 }, bb.Select(v => Math.Round(v, 1)).ToArray());
            // poly beam: mitred corner, volume = section area x centre line length
            bb = BBox(poly);
            Assert.Equal(new[] { 0.0, -100, -50, 4100, 3000, 50 }, bb.Select(v => Math.Round(v, 1)).ToArray());
            Assert.Equal(200.0 * 100 * 7000, Details(poly)["volume"].GetValue<double>(), 200.0 * 100 * 7000 * 1e-5);
            // plate: 4 chamfers 50 x 50, centred on the outline (Position Depth MIDDLE)
            bb = BBox(plate);
            Assert.Equal(new[] { 0.0, 0, -10, 1000, 500, 10 }, bb.Select(v => Math.Round(v, 1)).ToArray());
            Assert.Equal((1000.0 * 500 - 4 * 0.5 * 50 * 50) * 20, Details(plate)["volume"].GetValue<double>(), 100.0);
        }

        [Fact]
        public void StairTowerFileCreatesEveryPartAndKeepsThemWhenSolvedAgain()
        {
            // the saved file remembers object names of another session (e.g. "Unnamed#Member008"): in a new document
            // every part must still be created once and survive further solutions
            if (!Available()) return;
            Host.Current = new BlenderHost();
            var file = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "examples", "stair-tower-exc2.prmtrs"));
            var g = GraphSerializer.Deserialize(File.ReadAllText(file)).Graph;
            var bakes = g.Nodes.OfType<Parametrus.Core.Nodes.IPreviewSource>().Cast<Node>().ToList();
            Assert.NotEmpty(bakes);
            void Check(string when)
            {
                var keys = new List<string>();
                foreach (var n in bakes)
                {
                    Assert.True(!n.Messages.Any(m => m.Level == MessageLevel.Error), when + " " + n.DisplayName + ": " + Errors(n));
                    var objs = n.Outputs[0].Data.AllData().Cast<BlObject>().ToList();
                    Assert.True(objs.Count == ((Parametrus.Core.Nodes.IPreviewSource)n).PreviewGeometry.Count(), when + " " + n.DisplayName + ": " + objs.Count + " objects");
                    keys.AddRange(objs.Select(o => o.Name));
                }
                Assert.True(keys.Distinct().Count() == keys.Count, when + ": two parts share one object");
                var exists = (JsonArray)Call("exists", new JsonObject { ["names"] = new JsonArray(keys.Select(k => (JsonNode)k).ToArray()) });
                var missing = keys.Where((k, i) => exists[i]?.GetValue<bool>() != true).ToList();
                Assert.True(missing.Count == 0, when + ": missing " + string.Join(", ", missing));
            }
            g.Nodes.OfType<Parametrus.Core.Nodes.ToggleNode>().Single().Value = true;     // "In CAD erzeugen"
            g.Solve();
            Check("first solution");
            g.ExpireAll(); g.Solve();
            Check("second solution");
            var slider = g.Nodes.First(n => n.Info.Id == "core.input.slider");
            slider.Expire(); g.Solve();
            Check("after slider");
            foreach (var n in bakes.ToList()) g.Remove(n);
        }

        [Fact]
        public void TeklaCheckFileGivesTheExpectedParts()
        {
            if (!Available()) return;
            Host.Current = new BlenderHost();
            var file = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "examples", "host-compat-check.prmtrs"));
            var res = GraphSerializer.Deserialize(File.ReadAllText(file));
            Assert.Empty(res.Warnings);
            var g = res.Graph;
            g.Solve();
            var expected = new[]
            {
                new double[] { 0, -150, -145, 6000, 150, 145 }, new double[] { 0, 2000, -290, 6000, 2300, 0 },
                new double[] { 0, 3700, 0, 6000, 4000, 290 }, new double[] { 0, 5855, -150, 6000, 6145, 150 },
                new double[] { 0, 7950, -95, 6000, 8250, 195 }, new double[] { 0, 9855, -150, 6000, 10145, 150 },
                new double[] { 900, 13960, 0, 1100, 14040, 3000 }, new double[] { 0, 15850, -145, 4150, 19000, 145 },
                new double[] { 0, 21000, -10, 1000, 21500, 10 },
            };
            var parts = g.Nodes.Where(n => n.Inputs.Any(i => i.Name == "Profile")).ToList();
            Assert.Equal(expected.Length, parts.Count);
            for (int i = 0; i < parts.Count; i++)
            {
                var o = (BlObject)parts[i].Outputs[0].Data.FirstItem;
                Assert.True(o != null, parts[i].DisplayName + ": " + Errors(parts[i]));
                Assert.Equal(expected[i], BBox(o).Select(v => Math.Round(v, 1)).ToArray());
            }
        }

        [Fact]
        public void BadProfileIsReportedOnTheNode()
        {
            if (!Available()) return;
            var g = new NodeGraph();
            var b = g.Add(new BlBeamNode());
            Set(b, "Start", new Point3(0, 0, 0)); Set(b, "End", new Point3(1000, 0, 0)); Set(b, "Profile", "XYZ999");
            g.Solve();
            Assert.True(b.Messages.Any(m => m.Level == MessageLevel.Error && m.Text.Contains("Unknown profile")), Errors(b));
        }
    }

    [Collection("Blender")]
    public class BlenderOfflineTests
    {
        [Fact]
        public void TeklaPartValuesConvertToBridgeValuesAndBack()
        {
            new BlenderLibrary().Initialize();
            var a = new Parametrus.Tekla.PartAttributes { Name = "N", Profile = "UPE200", Material = "S355J2", Class = "3", Phase = 2 };
            a.UserAttributes.Add("A=1");
            Assert.True(ValueConverter.TryConvert<Parametrus.Bridge.BridgePartAttributes>(a, out var ba));
            Assert.Equal("UPE200", ba.Profile); Assert.Equal(2, ba.Phase); Assert.Equal("A=1", Assert.Single(ba.UserAttributes));
            var p = new Parametrus.Tekla.PartPositionValue { Plane = Parametrus.Tekla.Pl.RIGHT, Rotation = Parametrus.Tekla.Ro.BELOW, Depth = Parametrus.Tekla.De.BEHIND, PlaneOffset = 5, DepthOffset = 7 };
            Assert.True(ValueConverter.TryConvert<Parametrus.Bridge.BridgePartPositionValue>(p, out var bp));
            Assert.Equal(Parametrus.Core.Hosting.PartPlane.RIGHT, bp.Plane);
            Assert.Equal(Parametrus.Core.Hosting.PartRotation.BELOW, bp.Rotation);
            Assert.Equal(Parametrus.Core.Hosting.PartDepth.BEHIND, bp.Depth);
            Assert.Equal(5, bp.PlaneOffset); Assert.Equal(7, bp.DepthOffset);
            Assert.True(ValueConverter.TryConvert<Parametrus.Tekla.PartPositionValue>(bp, out var back));
            Assert.Equal(Parametrus.Tekla.Ro.BELOW, back.Rotation);
            Assert.False(ValueConverter.TryConvert<Parametrus.Bridge.BridgePartAttributes>(p, out _));
        }

        [Fact]
        public void HostAdapterClassifiesWriters()
        {
            var h = new BlenderHost();
            Assert.True(h.IsModelWriter(new BlBeamNode()));
            Assert.True(h.IsModelWriter(new BlDeleteNode()));
            Assert.False(h.IncludeInRunAll(new BlDeleteNode()));
            Assert.False(h.IsModelWriter(new BlObjectsNode()));
            Assert.False(h.IsModelWriter(new Parametrus.FreeCAD.FcBeamNode()));   // other host's nodes
        }

        [Fact]
        public void HostNodesHaveTheSamePortsInEveryHost()
        {
            // FreeCAD and Blender always; Tekla when Parametrus.Tekla.dll is built (net48, loaded for its port definitions only)
            var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
            var tekla = Directory.Exists(Path.Combine(root, "src", "Parametrus.Tekla", "bin"))
                ? Directory.GetFiles(Path.Combine(root, "src", "Parametrus.Tekla", "bin"), "Parametrus.Tekla.dll", SearchOption.AllDirectories).FirstOrDefault() : null;
            var nuget = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
            if (tekla != null && Directory.Exists(nuget))
            {
                var deps = Directory.GetFiles(nuget, "Tekla.*.dll", SearchOption.AllDirectories);
                AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
                {
                    var f = deps.FirstOrDefault(d => Path.GetFileNameWithoutExtension(d) == new System.Reflection.AssemblyName(e.Name).Name);
                    return f == null ? null : System.Reflection.Assembly.LoadFrom(f);
                };
                try { NodeRegistry.Register(System.Reflection.Assembly.LoadFrom(tekla)); } catch { tekla = null; }
            }
            NodeRegistry.Register(typeof(Parametrus.FreeCAD.FcBeamNode).Assembly);
            // groups without a Blender node (e.g. bolts of AET4FreeCAD) compare FreeCAD with Tekla
            foreach (var id in HostNodes.AllGroups.Select(g => g.FirstOrDefault(e => e.StartsWith("blender.")) ?? g.First(e => e.StartsWith("freecad."))))
            {
                var others = HostNodes.Equivalents(id).Where(e => e != id && NodeRegistry.Find(e) != null).ToList();
                if (id.StartsWith("blender.")) Assert.Contains(others, e => e.StartsWith("freecad."));
                if (tekla != null) Assert.Contains(others, e => e.StartsWith("tekla."));
                var mine = NodeRegistry.Create(id);
                foreach (var o in others.Select(NodeRegistry.Create))
                {
                    string Sig(Node n) => string.Join(" | ", n.Inputs.Select(i => $"{i.Name}={i.DefaultValue}{(i.Optional ? "?" : "")}")) + " -> " + string.Join(",", n.Outputs.Select(x => x.Name));
                    Assert.Equal(Sig(o), Sig(mine));
                    if (o is Parametrus.Core.Nodes.ValuePickerNode vo && mine is Parametrus.Core.Nodes.ValuePickerNode vm)
                        Assert.Equal(string.Join(";", vo.Items), string.Join(";", vm.Items));
                }
            }
            Assert.True(true, tekla == null ? "Tekla nodes not built: compared FreeCAD and Blender only" : "compared with " + tekla);
        }

        [Fact]
        public void InstalledAddonIsUpdatedFromTheEmbeddedCopy()
        {
            var dir = Path.Combine(Path.GetTempPath(), "parametrus-addon-" + Guid.NewGuid().ToString("N"), "parametrus_bridge");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "bridge.py"), "VERSION = \"0.1.0\"");
            var updated = Parametrus.Bridge.HostProgram.UpdateInstalled(typeof(BlenderInstaller).Assembly, "parametrus_bridge/", new[] { dir });
            Assert.Single(updated);
            Assert.Contains("VERSION = \"" + Parametrus.Bridge.BridgeConnection.RequiredBridgeVersion + "\"", File.ReadAllText(Path.Combine(dir, "bridge.py")));
            Assert.True(File.Exists(Path.Combine(dir, "profiles.py")));
            Assert.Empty(Parametrus.Bridge.HostProgram.UpdateInstalled(typeof(BlenderInstaller).Assembly, "parametrus_bridge/", new[] { dir }));
        }

        [Fact]
        public void MissingAddonIsInstalledAtStart()
        {
            var root = Path.Combine(Path.GetTempPath(), "parametrus-addon-" + Guid.NewGuid().ToString("N"));
            var fresh = Path.Combine(root, "4.2", "scripts", "addons", "parametrus_bridge");
            var old = Path.Combine(root, "4.1", "scripts", "addons", "parametrus_bridge");
            Directory.CreateDirectory(old);
            File.WriteAllText(Path.Combine(old, "bridge.py"), "VERSION = \"0.1.0\"");
            var installed = Parametrus.Bridge.HostProgram.EnsureInstalled(typeof(BlenderInstaller).Assembly, "parametrus_bridge/", new[] { fresh, old }, "bridge.py");
            Assert.Equal(new[] { fresh }, installed);                         // only the new folder counts as installed
            Assert.True(File.Exists(Path.Combine(fresh, "profiles.py")));
            Assert.Contains("VERSION = \"" + Parametrus.Bridge.BridgeConnection.RequiredBridgeVersion + "\"", File.ReadAllText(Path.Combine(old, "bridge.py")));
            Assert.Empty(Parametrus.Bridge.HostProgram.EnsureInstalled(typeof(BlenderInstaller).Assembly, "parametrus_bridge/", new[] { fresh, old }, "bridge.py"));
            Directory.Delete(root, true);
        }

        [Fact]
        public void BlenderAndFreeCadNodesShareTheirPorts()
        {
            // same logic class: a graph built for one host can be ported by swapping node ids
            var pairs = new (Node bl, Node fc)[]
            {
                (new BlBeamNode(), new Parametrus.FreeCAD.FcBeamNode()), (new BlPlateNode(), new Parametrus.FreeCAD.FcPlateNode()),
                (new BlBooleanNode(), new Parametrus.FreeCAD.FcBooleanNode()), (new BlObjectInfoNode(), new Parametrus.FreeCAD.FcObjectInfoNode()),
            };
            foreach (var (bl, fc) in pairs)
            {
                Assert.Equal(fc.Inputs.Select(i => i.Name), bl.Inputs.Select(i => i.Name));
                Assert.Equal(fc.Outputs.Select(i => i.Name), bl.Outputs.Select(i => i.Name));
            }
        }

        [Fact]
        public void BridgeAddonIsEmbeddedAndInstallable()
        {
            var dir = Path.Combine(Path.GetTempPath(), "parametrus-addons-" + Guid.NewGuid().ToString("N"));
            BlenderInstaller.InstallTo(dir);
            var files = Directory.GetFiles(Path.Combine(dir, "parametrus_bridge")).Select(Path.GetFileName).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            Assert.Equal(new[] { "__init__.py", "bridge.py", "ifc.py", "model.py", "profiles.py" }, files);
            Directory.Delete(dir, true);
        }

        [Fact]
        public void ObjectReferencesConvert()
        {
            Assert.True(ValueConverter.TryConvert("Cube", typeof(BlObject), out var o));
            Assert.Equal("Cube", ((BlObject)o).Name);
        }
    }
}

namespace Parametrus.Tekla
{
    // stand-ins with the shape of the Tekla values (Parametrus.Tekla is net48 and not referenced by the tests)
    public enum Pl { MIDDLE, LEFT, RIGHT }
    public enum Ro { FRONT, TOP, BACK, BELOW }
    public enum De { MIDDLE, FRONT, BEHIND }
    public sealed class PartAttributes { public string Name, Profile, Material, Finish, Class; public int Phase; public System.Collections.Generic.List<string> UserAttributes = new System.Collections.Generic.List<string>(); }
    public sealed class PartPositionValue { public Pl Plane; public Ro Rotation = Ro.TOP; public De Depth; public double PlaneOffset, RotationOffset, DepthOffset; }
}
