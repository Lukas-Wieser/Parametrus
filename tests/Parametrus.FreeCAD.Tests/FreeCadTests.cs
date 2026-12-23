// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Parametrus.Core.Data;
using Parametrus.Core.Geometry;
using Parametrus.Core.Graph;
using Parametrus.Core.Hosting;
using Parametrus.Core.Serialization;
using Parametrus.FreeCAD;
using Xunit;
using Xunit.Abstractions;

namespace Parametrus.FreeCAD.Tests
{
    /// <summary>Starts freecadcmd with the bridge once for all tests (console mode, own port, new document per test).</summary>
    public sealed class FreeCadFixture : IDisposable
    {
        public Process Proc { get; }
        public string Exe { get; }
        public string Skip { get; }
        public string Log => Path.Combine(Path.GetTempPath(), "parametrus-freecad-test.log");

        public FreeCadFixture()
        {
            NodeRegistry.Register(typeof(Node).Assembly);
            NodeRegistry.Register(typeof(Parametrus.Nodes.Standard.AddNode).Assembly);
            NodeRegistry.Register(typeof(FreeCadLibrary).Assembly);

            Exe = new[] { Environment.GetEnvironmentVariable("PARAMETRUS_FREECADCMD"), "/opt/fc/squashfs-root/usr/bin/freecadcmd", "/usr/bin/freecadcmd", "/usr/bin/FreeCADCmd" }
                .FirstOrDefault(p => !string.IsNullOrEmpty(p) && File.Exists(p));
            if (Exe == null) { Skip = "freecadcmd not found (set PARAMETRUS_FREECADCMD)"; return; }

            var port = FreePort();
            var bridgeDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "freecad", "ParametrusBridge"));
            var script = Path.Combine(Path.GetTempPath(), $"parametrus-serve-{port}.py");
            File.WriteAllText(script, $"import sys\nsys.path.insert(0, r'{bridgeDir}')\nimport parametrus_bridge\nparametrus_bridge.Server({port}, gui=False).serve_forever()\n");
            var psi = new ProcessStartInfo(Exe, script) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            Proc = Process.Start(psi);
            var log = new StreamWriter(Log) { AutoFlush = true };
            Proc.OutputDataReceived += (s, e) => { if (e.Data != null) lock (log) log.WriteLine(e.Data); };
            Proc.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (log) log.WriteLine(e.Data); };
            Proc.BeginOutputReadLine(); Proc.BeginErrorReadLine();

            FreeCadContext.Client = new Parametrus.Bridge.BridgeClient("127.0.0.1", port);
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < TimeSpan.FromSeconds(60))
            {
                if (FreeCadContext.Client.TryPing(out _, out _)) return;
                if (Proc.HasExited) break;
                System.Threading.Thread.Sleep(300);
            }
            Skip = "FreeCAD bridge did not start, see " + Log;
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
            try { FreeCadContext.Client.Close(); } catch { }
            try { if (Proc != null && !Proc.HasExited) Proc.Kill(); } catch { }
        }
    }

    [CollectionDefinition("FreeCAD")]
    public sealed class FreeCadCollection : ICollectionFixture<FreeCadFixture> { }

    [Collection("FreeCAD")]
    public class FreeCadIntegrationTests
    {
        private readonly FreeCadFixture _fc;
        private readonly ITestOutputHelper _out;

        public FreeCadIntegrationTests(FreeCadFixture fc, ITestOutputHelper output)
        {
            _fc = fc; _out = output;
            if (_fc.Skip == null) FreeCadContext.Call("doc.new", new JsonObject { ["name"] = "Test" });
        }

        private bool Available()
        {
            if (_fc.Skip == null) return true;
            _out.WriteLine("SKIPPED: " + _fc.Skip);
            return false;
        }

        private static void Set(Node n, string input, object value) =>
            n.Inputs.First(i => i.Name == input).PersistentData = value is System.Collections.IEnumerable e && !(value is string)
                ? DataTree.FromList(e.Cast<object>()) : DataTree.FromItem(value);

        private static JsonObject Details(FcObject o) => (JsonObject)((JsonArray)FreeCadContext.Call("details", new JsonObject { ["names"] = new JsonArray(o.Key) }))[0];
        private static double[] BBox(FcObject o) => ((JsonArray)Details(o)["bbox"]).Select(v => v.GetValue<double>()).ToArray();
        private static int Count(string type) => ((JsonArray)FreeCadContext.Call("list", new JsonObject { ["type"] = type })).Count;
        private static object GetProp(FcObject o, string p) => (string)((JsonObject)FreeCadContext.Call("props.get", new JsonObject { ["name"] = o.Key, ["props"] = new JsonArray(p) }))[p];
        private static string Errors(Node n) => string.Join(" | ", n.Messages.Select(m => m.ToString()));

        [Fact]
        public void BeamIsCreatedThenUpdatedInPlace()
        {
            if (!Available()) return;
            var g = new NodeGraph();
            var b = g.Add(new FcBeamNode());
            Set(b, "Start", new Point3(0, 0, 0));
            Set(b, "End", new Point3(6000, 0, 0));
            Set(b, "Profile", "HEA200");
            g.Solve();
            var o = (FcObject)b.Outputs[0].Data.FirstItem;
            Assert.True(o != null, Errors(b));
            Assert.Equal("Beam", o.IfcType);
            var bb = BBox(o);
            Assert.Equal(6000, bb[3] - bb[0], 3);
            Assert.Equal(200, bb[4] - bb[1], 3);   // HEA200: width 200 horizontal
            Assert.Equal(190, bb[5] - bb[2], 3);   // height 190 vertical (web upright)
            Assert.Equal("HEA200", (string)Details(o)["profile"]);
            Assert.Equal("S355JR", (string)Details(o)["material"]);

            Set(b, "End", new Point3(0, 4000, 0));
            Set(b, "Profile", "IPE300");
            b.Expire();
            g.Solve();
            var o2 = (FcObject)b.Outputs[0].Data.FirstItem;
            Assert.Equal(o.Name, o2.Name);                 // same FreeCAD object
            Assert.Equal(1, Count("Beam"));
            bb = BBox(o2);
            Assert.Equal(4000, bb[4] - bb[1], 3);
            Assert.Equal(150, bb[3] - bb[0], 3);           // IPE300 width 150, now along X
            Assert.Equal(300, bb[5] - bb[2], 3);
        }

        [Fact]
        public void IfcExportCarriesTypeMaterialPropertySetsAndQuantities()
        {
            if (!Available()) return;
            var g = new NodeGraph();
            var c = g.Add(new FcColumnNode());
            Set(c, "Base", new List<Point3> { new Point3(0, 0, 0), new Point3(3000, 0, 0) });   // two equal columns: shared
            Set(c, "Height", 3000.0);
            Set(c, "Profile", "CHS168.3x8");
            Set(c, "Material", "S235JR");
            Set(c, "Name", "COLUMN");
            var b = g.Add(new FcBeamNode());
            Set(b, "Start", new Point3(0, 0, 3000)); Set(b, "End", new Point3(3000, 0, 3000)); Set(b, "Profile", "IPE300");
            g.Solve();
            Assert.True(c.Outputs[0].Data.DataCount == 2, Errors(c));
            var path = Path.Combine(Path.GetTempPath(), "parametrus-ifc-" + Guid.NewGuid().ToString("N") + ".ifc");
            var r = (JsonObject)FreeCadContext.Call("ifc.export", new JsonObject { ["path"] = path });
            Assert.Equal(3, r["objects"].GetValue<int>());      // no hidden shared masters
            const string code = @"
import ifcopenshell, ifcopenshell.util.element as ue
f = ifcopenshell.open(path)
result = []
for e in f.by_type('IfcElement'):
    ps = ue.get_psets(e)
    m = ue.get_material(e)
    result.append({'type': e.is_a(), 'name': e.Name, 'geo': bool(e.Representation), 'mat': getattr(m, 'Name', None),
                   'weight': ps.get('Qto_ColumnBaseQuantities', ps.get('Qto_BeamBaseQuantities', {})).get('NetWeight'),
                   'ref': ps.get('Pset_ColumnCommon', ps.get('Pset_BeamCommon', {})).get('Reference'),
                   'length': ps.get('Parametrus Quantity', {}).get('Length')})
";
            var res = (JsonArray)FreeCadContext.Call("python", new JsonObject { ["code"] = code, ["vars"] = new JsonObject { ["path"] = path } });
            var cols = res.Where(x => (string)x["type"] == "IfcColumn").ToList();
            Assert.Equal(2, cols.Count);
            foreach (var x in cols)
            {
                Assert.True((bool)x["geo"], "shared column without geometry");
                Assert.Equal("COLUMN", (string)x["name"]);
                Assert.Equal("S235JR", (string)x["mat"]);
                Assert.Equal("CHS168.3X8", (string)x["ref"]);
                Assert.Equal(3.0, x["length"].GetValue<double>(), 3);
                Assert.Equal(31.6 * 3, x["weight"].GetValue<double>(), 0);   // 31.6 kg/m (EN 10210-2)
            }
            var beam = res.Single(x => (string)x["type"] == "IfcBeam");
            Assert.Equal(42.2 * 3, beam["weight"].GetValue<double>(), 0);    // IPE300 42.2 kg/m
            File.Delete(path);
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
            var b = g.Add(new FcBeamNode());
            Set(b, "Start", new Point3(0, 0, 0));
            Set(b, "End", new Point3(2000, 0, 0));
            Set(b, "Profile", profile);
            g.Solve();
            var o = (FcObject)b.Outputs[0].Data.FirstItem;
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
            var c = g.Add(new FcColumnNode());
            Set(c, "Base", new object[] { new Point3(0, 0, 0), new Point3(5000, 0, 0), new Point3(10000, 0, 0) });
            Set(c, "Height", 3500.0);
            g.Solve();
            Assert.Equal(3, c.Outputs[0].Data.AllData().Count());
            Assert.Equal(3, Count("Column"));
            var bb = BBox((FcObject)c.Outputs[0].Data.AllData().Last());
            Assert.Equal(3500, bb[5] - bb[2], 3);
            Assert.Equal(10000, (bb[0] + bb[3]) / 2, 3);

            Set(c, "Base", new object[] { new Point3(0, 0, 0), new Point3(5000, 0, 0) });
            c.Expire();
            g.Solve();
            Assert.Equal(2, Count("Column"));

            // Run off: objects stay untouched
            Set(c, "Run", false);
            Set(c, "Base", new object[] { new Point3(0, 0, 0) });
            c.Expire();
            g.Solve();
            Assert.Equal(2, Count("Column"));

            // node deleted from the graph: its objects go too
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
            var c = g.Add(new FcColumnNode());
            Set(c, "Base", new object[] { new Point3(0, 0, 0), new Point3(5000, 0, 0) });
            Set(c, "Height", 3000.0);
            g.Solve();
            Assert.Equal(2, Count("Column"));
            var cols = c.Outputs[0].Data.AllData().Cast<FcObject>().Select(o => o.Key).ToList();

            var b = g.Add(new FcBeamNode());
            b.ReadState(new Dictionary<string, string> { ["objects"] = string.Join(";", cols) });
            Set(b, "Start", new Point3(0, 0, 5000)); Set(b, "End", new Point3(6000, 0, 5000));
            g.Solve();
            Assert.True(b.Outputs[0].Data.FirstItem != null, Errors(b));
            Assert.DoesNotContain(((FcObject)b.Outputs[0].Data.FirstItem).Key, cols);
            Assert.Equal(2, Count("Column"));
            Assert.Equal(1, Count("Beam"));

            // the stale second name is not deleted either
            g.Remove(b);
            Assert.Equal(2, Count("Column"));
            Assert.Equal(0, Count("Beam"));
            g.Remove(c);
        }

        [Fact]
        public void RememberedNamesInAnotherOrderDoNotMergeTwoParts()
        {
            if (!Available()) return;
            var d = (string)FreeCadContext.Call("doc.new", new JsonObject())?["name"] ?? (string)FreeCadContext.Call("doc.info")?["name"];
            var g = new NodeGraph();
            var b = g.Add(new FcBeamNode());
            b.ReadState(new Dictionary<string, string> { ["objects"] = $"{d}#Member001;{d}#Member;{d}#Member002" });
            Set(b, "Start", new object[] { new Point3(0, 0, 0), new Point3(0, 3000, 0) });
            Set(b, "End", new object[] { new Point3(5000, 0, 0), new Point3(5000, 3000, 0) });
            g.Solve();
            Assert.Equal(2, b.Outputs[0].Data.AllData().Cast<FcObject>().Select(o => o.Key).Distinct().Count());
            b.Expire(); g.Solve();
            var keys = b.Outputs[0].Data.AllData().Cast<FcObject>().Select(o => o.Key).ToList();
            Assert.Equal(2, keys.Distinct().Count());
            var exists = (JsonArray)FreeCadContext.Call("exists", new JsonObject { ["names"] = new JsonArray(keys.Select(k => (JsonNode)k).ToArray()) });
            Assert.All(exists, e => Assert.True(e.GetValue<bool>()));
            g.Remove(b);
        }

        [Fact]
        public void BoltGroupIsSimplifiedByDefaultAndSwitches()
        {
            if (!Available()) return;
            if (!(bool)((JsonObject)FreeCadContext.Call("aet.info"))["ok"]) { _out.WriteLine("SKIPPED: AET4FreeCAD/Fasteners not installed"); return; }
            var docName = (string)FreeCadContext.Call("doc.new", new JsonObject())?["name"] ?? (string)FreeCadContext.Call("doc.info")?["name"];
            FreeCadContext.Call("python", new JsonObject { ["code"] =
                "for n, z in (('PlateA', 0), ('PlateB', -10)):\n    o = doc.addObject('Part::Box', n)\n    o.Length = o.Width = 200\n    o.Height = 10\n    o.Placement.Base = App.Vector(0, 0, z)\ndoc.recompute()\nresult = 1" });
            var g = new NodeGraph();
            var b = g.Add(new FcBoltGroupNode());
            Set(b, "Part", new FcObject(docName, "PlateA"));
            Set(b, "Point", new Point3(100, 100, 10));
            Set(b, "Spacing X", "100");
            string Display() => string.Join(",", ((JsonArray)FreeCadContext.Call("python", new JsonObject { ["code"] =
                "import FstGarnitur as G, FstSimple\nps = [o for o in doc.Objects if o.TypeId == 'App::Part' and G.dataOf(o) is not None]\n" +
                "result = ['%s:%s' % (G.dataOf(p).Simplified, all(FstSimple.isSimple(i) for i in G.dataOf(p).Items if i is not None)) for p in ps]" }))
                .Select(x => (string)x));
            g.Solve();
            Assert.Equal(2, b.Outputs.First(o => o.Name == "Count").Data.FirstItem);
            Assert.Equal("True:True", Display());               // default: simplified
            Set(b, "Simplified", false); b.Expire(); g.Solve();
            Assert.Equal("False:False", Display());             // same bolt group, detailed Fasteners parts
            Set(b, "Simplified", true); b.Expire(); g.Solve();
            Assert.Equal("True:True", Display());
            g.Remove(b);
        }

        [Fact]
        public void SharedBeamGetsItsOwnPartWhenBoltsDrillIt()
        {
            if (!Available()) return;
            if (!(bool)((JsonObject)FreeCadContext.Call("aet.info"))["ok"]) { _out.WriteLine("SKIPPED: AET4FreeCAD/Fasteners not installed"); return; }
            var docName = (string)FreeCadContext.Call("doc.new", new JsonObject())?["name"] ?? (string)FreeCadContext.Call("doc.info")?["name"];
            var g = new NodeGraph();
            var beams = g.Add(new FcBeamNode { Share = true });
            Set(beams, "Start", new object[] { new Point3(0, 0, 0), new Point3(0, 2000, 0), new Point3(0, 4000, 0) });
            Set(beams, "End", new object[] { new Point3(1000, 0, 0), new Point3(1000, 2000, 0), new Point3(1000, 4000, 0) });
            Set(beams, "Profile", "HEA200");
            g.Solve();
            var b0 = (FcObject)beams.Outputs[0].Data.AllData().First();
            var top = BBox(b0)[5];
            FreeCadContext.Call("python", new JsonObject { ["code"] =
                $"o = doc.addObject('Part::Box', 'Plate')\no.Length = 200\no.Width = 200\no.Height = 10\no.Placement.Base = App.Vector(400, -100, {top.ToString(CultureInfo.InvariantCulture)})\ndoc.recompute()\nresult = 1" });
            var bolts = g.Add(new FcBoltGroupNode());
            Set(bolts, "Part", new FcObject(docName, "Plate"));
            Set(bolts, "Point", new Point3(500, 0, top + 10));
            Set(bolts, "Spacing Y", "120");
            g.Solve();
            Assert.True(bolts.Messages.All(m => !m.Text.Contains("shared part")), Errors(bolts));
            string Kinds() => string.Join(",", ((JsonArray)FreeCadContext.Call("python", new JsonObject { ["code"] =
                "result = sorted('%s:%s' % (o.TypeId, len(getattr(o, 'Subtractions', []) or [])) for o in doc.Objects if 'ParametrusOwner' in o.PropertiesList and o.TypeId in ('App::Link', 'Part::FeaturePython') and 'NodusShareKey' not in o.PropertiesList)" }))
                .Select(x => (string)x));
            Assert.Equal("App::Link:0,App::Link:0,Part::FeaturePython:1", Kinds());   // drilled beam is a part of its own, with holes
            Assert.True((double)bolts.Outputs.First(o => o.Name == "Grip").Data.FirstItem > 15, Errors(bolts));   // plate + flange
            // next solutions: the beam node finds its unshared beam again (no new objects), it stays unshared
            beams.Expire(); g.Solve();
            beams.Expire(); g.Solve();
            Assert.Equal("App::Link:0,App::Link:0,Part::FeaturePython:1", Kinds());
            Assert.NotEqual(b0.Name, ((FcObject)beams.Outputs[0].Data.AllData().First()).Name);
            // bolt group changed by hand (AET panel): the holes in the beam follow
            string HoleY() => string.Join(",", ((JsonArray)FreeCadContext.Call("python", new JsonObject { ["code"] =
                "b = [o for o in doc.Objects if o.TypeId == 'Part::FeaturePython' and 'ParametrusUnshared' in o.PropertiesList][0]\n" +
                $"sec = b.Shape.slice(App.Vector(0, 0, 1), {(top - 3).ToString(CultureInfo.InvariantCulture)})\n" +
                "result = sorted(set(round(e.Curve.Center.y) for w in sec for e in w.Edges if hasattr(e.Curve, 'Radius')))" })).Select(x => x.ToString()));
            Assert.Equal("-60,60", HoleY());
            FreeCadContext.Call("python", new JsonObject { ["code"] =
                "import FstGarnitur as G, parametrus_aet\np = [o for o in doc.Objects if o.TypeId == 'App::Part' and G.dataOf(o) is not None][0]\n" +
                "busy = parametrus_aet.bridge_busy[0]\nparametrus_aet.bridge_busy[0] = 0        # as if typed in AET's panel, not a bridge command\n" +
                "G.dataOf(p).PatternY = '160'\nG.rebuild(p)\nparametrus_aet.bridge_busy[0] = busy\nresult = parametrus_aet.refresh_manual(doc.Name)" });
            Assert.Equal("-80,80", HoleY());
            g.Remove(bolts); g.Remove(beams);
        }

        [Fact]
        public void UnsharedBeamGoesWithItsItemAndTakesProperties()
        {
            // a shared beam drilled by bolts became a part of its own; the beam node still knows the link's name:
            // Set Property reaches the new part, and with fewer items the part is deleted (it stayed in the model)
            if (!Available()) return;
            if (!(bool)((JsonObject)FreeCadContext.Call("aet.info"))["ok"]) { _out.WriteLine("SKIPPED: AET4FreeCAD/Fasteners not installed"); return; }
            var docName = (string)FreeCadContext.Call("doc.new", new JsonObject())?["name"] ?? (string)FreeCadContext.Call("doc.info")?["name"];
            var g = new NodeGraph();
            var beams = g.Add(new FcBeamNode { Share = true });
            Set(beams, "Start", new object[] { new Point3(0, 0, 0), new Point3(0, 2000, 0), new Point3(0, 4000, 0) });
            Set(beams, "End", new object[] { new Point3(1000, 0, 0), new Point3(1000, 2000, 0), new Point3(1000, 4000, 0) });
            Set(beams, "Profile", "HEA200");
            g.Solve();
            var top = BBox((FcObject)beams.Outputs[0].Data.AllData().First())[5];
            FreeCadContext.Call("python", new JsonObject { ["code"] =
                $"o = doc.addObject('Part::Box', 'Plate')\no.Length = 200\no.Width = 200\no.Height = 10\no.Placement.Base = App.Vector(400, 3900, {top.ToString(CultureInfo.InvariantCulture)})\ndoc.recompute()\nresult = 1" });
            var bolts = g.Add(new FcBoltGroupNode());
            Set(bolts, "Part", new FcObject(docName, "Plate"));
            Set(bolts, "Point", new Point3(500, 4000, top + 10));
            g.Solve();
            int Parts() => (int)FreeCadContext.Call("python", new JsonObject { ["code"] =
                "result = len([o for o in doc.Objects if 'ParametrusOwner' in o.PropertiesList and o.TypeId in ('App::Link', 'Part::FeaturePython') and 'NodusShareKey' not in o.PropertiesList])" });
            Assert.Equal(3, Parts());
            var last = (FcObject)beams.Outputs[0].Data.AllData().Last();     // name of the link the bolts replaced
            var r = (JsonObject)FreeCadContext.Call("props.set", new JsonObject { ["doc"] = docName, ["name"] = last.Name, ["prop"] = "Label", ["value"] = "Drilled" });
            Assert.NotEqual(last.Name, (string)r["name"]);
            Set(beams, "Start", new object[] { new Point3(0, 0, 0), new Point3(0, 2000, 0) });
            Set(beams, "End", new object[] { new Point3(1000, 0, 0), new Point3(1000, 2000, 0) });
            g.Remove(bolts);
            beams.Expire(); g.Solve();
            Assert.Equal(2, Parts());
            g.Remove(beams);
        }

        [Fact]
        public void AetDrillsBimPartsItselfAndParametrusHolesOfOlderBridgesGo()
        {
            if (!Available()) return;
            if (!(bool)((JsonObject)FreeCadContext.Call("aet.info"))["ok"]) { _out.WriteLine("SKIPPED: AET4FreeCAD/Fasteners not installed"); return; }
            if (!(bool)FreeCadContext.Call("python", new JsonObject { ["code"] = "import FstHole\nresult = bool(getattr(FstHole, 'BIM_HOLES', False))" }))
            { _out.WriteLine("SKIPPED: AET drills no BIM parts (before 0.6.2)"); return; }
            var docName = (string)FreeCadContext.Call("doc.new", new JsonObject())?["name"] ?? (string)FreeCadContext.Call("doc.info")?["name"];
            var g = new NodeGraph();
            var beams = g.Add(new FcBeamNode { Share = false });
            Set(beams, "Start", new Point3(0, 0, 0));
            Set(beams, "End", new Point3(1000, 0, 0));
            Set(beams, "Profile", "HEA200");
            g.Solve();
            var beam = (FcObject)beams.Outputs[0].Data.AllData().First();
            var top = BBox(beam)[5];
            FreeCadContext.Call("python", new JsonObject { ["code"] =
                $"o = doc.addObject('Part::Box', 'Plate')\no.Length = 200\no.Width = 200\no.Height = 10\no.Placement.Base = App.Vector(400, -100, {top.ToString(CultureInfo.InvariantCulture)})\ndoc.recompute()\nresult = 1" });
            var bolts = g.Add(new FcBoltGroupNode());
            Set(bolts, "Part", new FcObject(docName, "Plate"));
            Set(bolts, "Point", new Point3(500, 0, top + 10));
            Set(bolts, "Spacing Y", "120");
            void Old(bool old) => FreeCadContext.Call("python", new JsonObject { ["code"] = $"import FstHole\nFstHole.BIM_HOLES = {(old ? "False" : "True")}\nresult = 1" });
            string Subs() => string.Join(",", ((JsonArray)FreeCadContext.Call("python", new JsonObject { ["code"] =
                $"import FstHole\ndoc.recompute()\nresult = sorted('AET' if FstHole.isBim(s) else s.Name.rstrip('0123456789') for s in doc.getObject('{beam.Name}').Subtractions)" })).Select(x => (string)x));
            string HoleY() => string.Join(",", ((JsonArray)FreeCadContext.Call("python", new JsonObject { ["code"] =
                $"sec = doc.getObject('{beam.Name}').Shape.slice(App.Vector(0, 0, 1), {(top - 3).ToString(CultureInfo.InvariantCulture)})\n" +
                "result = sorted(set(round(e.Curve.Center.y) for w in sec for e in w.Edges if hasattr(e.Curve, 'Radius')))" })).Select(x => x.ToString()));
            string Leftovers() => string.Join(",", ((JsonArray)FreeCadContext.Call("python", new JsonObject { ["code"] =
                "result = sorted(o.Name.rstrip('0123456789') for o in doc.Objects if o.Name.startswith(('BoltHoles', 'PartHoles')))" })).Select(x => (string)x));
            try
            {
                Old(true);                       // bridge before AET drilled BIM parts: own hole solids
                g.Solve();
                Assert.Equal("AET,PartHoles", Subs());
                Old(false);
                bolts.Expire(); g.Solve();       // next solution: AET's holes only
                Assert.Equal("AET", Subs());
                Assert.Equal("", Leftovers());
                Assert.Equal("-60,60", HoleY());
                Assert.True(Errors(bolts) == "", Errors(bolts));
                // file of an older bridge, bolt group changed by hand in AET: the Parametrus holes go with AET's rebuild
                Old(true); bolts.Expire(); g.Solve(); Old(false);
                Assert.Equal("AET,PartHoles", Subs());
                FreeCadContext.Call("python", new JsonObject { ["code"] =
                    "import FstGarnitur as G, FstHole, parametrus_aet\np = [o for o in doc.Objects if o.TypeId == 'App::Part' and G.dataOf(o) is not None][0]\n" +
                    "FstHole.removeAll(p)\nG.dataOf(p).HoleBims = []\n" +          // as saved by AET 0.6.1
                    "busy = parametrus_aet.bridge_busy[0]\nparametrus_aet.bridge_busy[0] = 0\n" +
                    "G.dataOf(p).PatternY = '160'\nG.rebuild(p)\nparametrus_aet.bridge_busy[0] = busy\nresult = parametrus_aet.refresh_manual(doc.Name)" });
                Assert.Equal("AET", Subs());
                Assert.Equal("", Leftovers());
                Assert.Equal("-80,80", HoleY());
            }
            finally { Old(false); }
            g.Remove(bolts); g.Remove(beams);
        }

        [Fact]
        public void CutPlaneCutsSharedPostToItsFootPlate()
        {
            if (!Available()) return;
            FreeCadContext.Call("doc.new", new JsonObject());
            var g = new NodeGraph();
            var cols = g.Add(new FcColumnNode { Share = true });
            Set(cols, "Base", new object[] { new Point3(0, 0, 0), new Point3(500, 0, 0) });
            Set(cols, "Height", 1000.0);
            Set(cols, "Profile", "CHS48.3*3.2");
            var cut = g.Add(new FcCutPlaneNode());
            g.Connect(cols.Outputs[0], cut.Inputs[0]);
            // sloped plane through the first post's base (35°), normal down: removes the part below
            double a = 35 * Math.PI / 180;
            Set(cut, "Plane", new object[] { new Plane3(new Point3(0, 0, 30), new Vector3(0, 1, 0), new Vector3(Math.Cos(a), 0, Math.Sin(a))),
                                             new Plane3(new Point3(500, 0, -1), new Vector3(0, 1, 0), new Vector3(1, 0, 0)) });   // 2nd: removes nothing
            g.Solve();
            Assert.True(cut.Messages.All(m => m.Level != MessageLevel.Error), Errors(cut));
            string State() => string.Join(",", ((JsonArray)FreeCadContext.Call("python", new JsonObject { ["code"] =
                "doc.recompute()\nresult = sorted('%s:%d:%.0f' % (o.TypeId, len(getattr(o, 'Subtractions', []) or []), o.Shape.BoundBox.ZMin) for o in doc.Objects if 'ParametrusOwner' in o.PropertiesList and o.TypeId in ('App::Link', 'Part::FeaturePython') and 'NodusShareKey' not in o.PropertiesList)" }))
                .Select(x => (string)x));
            var first = State();
            Assert.Equal("Part::FeaturePython:1:0,Part::FeaturePython:1:13", first);   // own parts; cut post: lowest point 30 - 24.15*tan35
            cols.Expire(); g.Solve();
            cols.Expire(); g.Solve();
            Assert.Equal(first, State());                                    // stays cut, no new objects
            g.Remove(cut); g.Remove(cols);
        }

        [Fact]
        public void OneMaterialPerGradeIsReused()
        {
            if (!Available()) return;
            FreeCadContext.Call("doc.new", new JsonObject());
            // another object already carries the label: FreeCAD renames a new material's label, it must still be found again
            FreeCadContext.Call("python", new JsonObject { ["code"] = "o = doc.addObject('App::FeaturePython', 'Other')\no.Label = 'S355J0'\nresult = 1" });
            var g = new NodeGraph();
            var b = g.Add(new FcBeamNode());
            Set(b, "Start", new object[] { new Point3(0, 0, 0), new Point3(0, 3000, 0), new Point3(0, 6000, 0) });
            Set(b, "End", new object[] { new Point3(5000, 0, 0), new Point3(5000, 3000, 0), new Point3(4000, 6000, 0) });
            Set(b, "Material", new object[] { "S355J0", "S355J0", "S235JR" });
            g.Solve();
            b.Expire(); g.Solve();
            var b2 = g.Add(new FcBeamNode());
            Set(b2, "Start", new Point3(0, 9000, 0)); Set(b2, "End", new Point3(5000, 9000, 0)); Set(b2, "Material", "S355J0");
            g.Solve();
            Assert.True(b.Outputs[0].Data.AllData().Count() == 3, Errors(b));
            var mats = (JsonArray)FreeCadContext.Call("python", new JsonObject { ["code"] =
                "result = sorted(o.NodusMaterial for o in doc.Objects if 'NodusMaterial' in o.PropertiesList)" });
            Assert.Equal(new[] { "S235JR", "S355J0" }, mats.Select(m => (string)m).ToArray());
            g.Remove(b); g.Remove(b2);
        }

        [Fact]
        public void PartsAreGroupedPerNodeInTheModelTree()
        {
            if (!Available()) return;
            FreeCadContext.Call("doc.new", new JsonObject());
            var g = new NodeGraph();
            var b = g.Add(new FcBeamNode());
            b.Label = "Podesttraeger";
            Set(b, "Start", new object[] { new Point3(0, 0, 0), new Point3(0, 3000, 0) });
            Set(b, "End", new object[] { new Point3(5000, 0, 0), new Point3(5000, 3000, 0) });
            var c = g.Add(new FcColumnNode());
            c.Label = "Stuetzen";
            Set(c, "Base", new Point3(0, 0, 0)); Set(c, "Height", 3000.0);
            g.Solve();
            b.Expire(); g.Solve();
            const string tree = "result = sorted('%s/%s:%d' % (o.getParentGroup().Label if o.getParentGroup() else '-', o.Label, len(o.Group)) " +
                                "for o in doc.Objects if 'NodusGroupOwner' in o.PropertiesList)";
            string Tree() => string.Join(", ", ((JsonArray)FreeCadContext.Call("python", new JsonObject { ["code"] = tree })).Select(x => (string)x));
            Assert.Equal("-/Parametrus:2, Parametrus/Podesttraeger:2, Parametrus/Stuetzen:1", Tree());
            g.Remove(b);
            FreeCadContext.Call("doc.recompute");
            Assert.Equal("-/Parametrus:1, Parametrus/Stuetzen:1", Tree());
            g.Remove(c);
            FreeCadContext.Call("doc.recompute");
            Assert.Equal("", Tree());
        }

        [Fact]
        public void PlateBoxAndBooleanCut()
        {
            if (!Available()) return;
            var g = new NodeGraph();
            var p = g.Add(new FcPlateNode());
            Set(p, "Outline", new object[] { new Point3(0, 0, 0), new Point3(1000, 0, 0), new Point3(1000, 500, 0), new Point3(0, 500, 0) });
            Set(p, "Profile", "PL20"); Set(p, "Position Depth", "FRONT");
            var box = g.Add(new FcBoxNode());
            Set(box, "Plane", new Plane3(new Point3(100, 100, -10), Vector3.XAxis, Vector3.YAxis));
            Set(box, "X", 100.0); Set(box, "Y", 100.0); Set(box, "Z", 100.0);
            var cut = g.Add(new FcBooleanNode());
            Assert.True(g.Connect(p.Outputs[0], cut.Inputs[0]));
            Assert.True(g.Connect(box.Outputs[0], cut.Inputs[1]));
            g.Solve();
            var plate = (FcObject)p.Outputs[0].Data.FirstItem;
            Assert.True(plate != null, Errors(p));
            Assert.Equal(1000.0 * 500 * 20, Details(plate)["volume"].GetValue<double>(), 0);
            var res = (FcObject)cut.Outputs[0].Data.FirstItem;
            Assert.True(res != null, Errors(cut));
            FreeCadContext.Call("doc.recompute");
            Assert.Equal(1000.0 * 500 * 20 - 100 * 100 * 20, Details(res)["volume"].GetValue<double>(), 0);
        }

        [Fact]
        public void QueryNodesReadAndWrite()
        {
            if (!Available()) return;
            var g = new NodeGraph();
            var b = g.Add(new FcBeamNode());
            Set(b, "Start", new Point3(0, 0, 0)); Set(b, "End", new Point3(3000, 0, 0)); Set(b, "Name", "B1");
            var objs = g.Add(new FcObjectsNode());
            Set(objs, "Type", "Beam");
            var info = g.Add(new FcObjectInfoNode());
            g.Connect(objs.Outputs[0], info.Inputs[0]);
            var set = g.Add(new FcSetPropertyNode());
            g.Connect(b.Outputs[0], set.Inputs[0]);
            Set(set, "Name", "Phase"); Set(set, "Value", "Montage 1"); Set(set, "Run", true);
            var get = g.Add(new FcGetPropertyNode());
            g.Connect(set.Outputs[0], get.Inputs[0]);
            Set(get, "Name", "Phase");
            var py = g.Add(new FcPythonNode());
            Set(py, "Code", "result = [o.Label for o in doc.Objects if getattr(o.getLinkedObject(True), 'IfcType', '') == x and 'NodusShareKey' not in o.PropertiesList]");
            Set(py, "x", "Beam");
            g.Solve();
            Assert.True(b.Outputs[0].Data.FirstItem != null, Errors(b));
            // Objects runs before or after the beam depending on order: re-solve to read the final state
            objs.Expire(); g.Solve();
            Assert.Equal("B1", info.Outputs[1].Data.FirstItem);
            Assert.Equal("Beam", info.Outputs[3].Data.FirstItem);
            Assert.Equal(new Point3(3000, 50, 0).X, ((Point3)info.Outputs[6].Data.FirstItem).X, 3);
            Assert.Equal("Montage 1", get.Outputs[0].Data.FirstItem);
            Assert.Equal(new object[] { "B1" }, py.Outputs[0].Data.AllData().ToArray());

            var doc = g.Add(new FcDocumentNode());
            g.Solve();
            Assert.Equal(true, doc.Outputs[0].Data.FirstItem);
            Assert.StartsWith("FreeCAD ", (string)doc.Outputs[4].Data.FirstItem);
        }

        [Fact]
        public void MissingPropertyIsCreatedWithTheTypeOfTheValue()
        {
            if (!Available()) return;
            var g = new NodeGraph();
            var b = g.Add(new FcBeamNode());
            Set(b, "Start", new Point3(0, 0, 0)); Set(b, "End", new Point3(3000, 0, 0)); Set(b, "Name", "STUETZE");
            var set = g.Add(new FcSetPropertyNode());
            g.Connect(b.Outputs[0], set.Inputs[0]);
            Set(set, "Name", "USER_FIELD_1"); Set(set, "Value", 12.5); Set(set, "Run", true);
            var flag = g.Add(new FcSetPropertyNode());
            g.Connect(set.Outputs[0], flag.Inputs[0]);
            Set(flag, "Name", "PARAMETRUS_OK"); Set(flag, "Value", true); Set(flag, "Run", true);
            var get = g.Add(new FcGetPropertyNode());
            g.Connect(flag.Outputs[0], get.Inputs[0]);
            Set(get, "Name", "USER_FIELD_1"); Set(get, "Kind", Parametrus.Core.Hosting.PropertyKind.Number);
            var py = g.Add(new FcPythonNode());
            Set(py, "Code", "o = [o for o in doc.Objects if o.Label == x][0]\nresult = [o.getTypeIdOfProperty('USER_FIELD_1'), o.getTypeIdOfProperty('PARAMETRUS_OK'), o.getGroupOfProperty('USER_FIELD_1')]");
            Set(py, "x", "STUETZE");
            g.Solve();
            py.Expire(); g.Solve();     // the Python node has no wire to the beam: read again once it exists
            Assert.True(flag.Outputs[0].Data.FirstItem != null, Errors(set) + Errors(flag));
            Assert.Equal(12.5, Convert.ToDouble(get.Outputs[0].Data.FirstItem), 6);
            Assert.Equal(new object[] { "App::PropertyFloat", "App::PropertyBool", "Parametrus" }, py.Outputs[0].Data.AllData().ToArray());
        }

        [Fact]
        public void SavedGraphKeepsTrackOfItsObjects()
        {
            if (!Available()) return;
            var g = new NodeGraph();
            var b = g.Add(new FcBeamNode());
            Set(b, "Start", new Point3(0, 0, 0)); Set(b, "End", new Point3(2000, 0, 0));
            g.Solve();
            var name = ((FcObject)b.Outputs[0].Data.FirstItem).Name;
            var json = GraphSerializer.Serialize(g);

            var g2 = GraphSerializer.Deserialize(json).Graph;
            var b2 = g2.Nodes.OfType<FcBeamNode>().Single();
            Set(b2, "End", new Point3(2500, 0, 0));
            g2.Solve();
            Assert.Equal(name, ((FcObject)b2.Outputs[0].Data.FirstItem).Name);
            Assert.Equal(1, Count("Beam"));

            // FcObject values survive in persistent data
            var info = g2.Add(new FcObjectInfoNode());
            info.Inputs[0].PersistentData = DataTree.FromItem(b2.Outputs[0].Data.FirstItem);
            var g3 = GraphSerializer.Deserialize(GraphSerializer.Serialize(g2)).Graph;
            var info3 = g3.Nodes.OfType<FcObjectInfoNode>().Single();
            Assert.IsType<FcObject>(info3.Inputs[0].PersistentData.FirstItem);
        }

        // ------------------------------------------------------------------ same file, same parts in every host

        /// <summary>Graph saved with Tekla node ids (as Parametrus writes it), loaded here.</summary>
        private static NodeGraph AsTeklaFile(NodeGraph g)
        {
            var json = GraphSerializer.Serialize(g)
                .Replace("\"freecad.bim.beam\"", "\"tekla.model.beam\"").Replace("\"freecad.bim.column\"", "\"tekla.model.column\"")
                .Replace("\"freecad.bim.polybeam\"", "\"tekla.model.polybeam\"").Replace("\"freecad.bim.plate\"", "\"tekla.model.contourplate\"");
            Assert.Contains("tekla.model.", json);
            Host.Current = new FreeCadHost();
            var res = GraphSerializer.Deserialize(json);
            Assert.Empty(res.Warnings);
            return res.Graph;
        }

        /// <summary>Beam From Line with Part Attributes / Position Settings as the .gh import writes it (Tekla ids, bare enum strings).</summary>
        [Fact]
        public void ImportedTeklaBeamFromLineGivesThePart()
        {
            if (!Available()) return;
            const string json = @"{""format"":""parametrus-graph"",""version"":1,""nodes"":[
 {""id"":""00000000-0000-0000-0000-00000000000a"",""type"":""tekla.part.attributes"",""x"":0,""y"":0,""inputs"":[{""data"":{""{0}"":[{""t"":""str"",""v"":""Riegel""}]}},{""data"":{""{0}"":[{""t"":""str"",""v"":""HEA300""}]}},{""data"":{""{0}"":[{""t"":""str"",""v"":""S420GD""}]}},{},{""data"":{""{0}"":[{""t"":""str"",""v"":""2""}]}},{},{""data"":{""{0}"":[{""t"":""str"",""v"":""EXC=2""}]}}]},
 {""id"":""00000000-0000-0000-0000-00000000000b"",""type"":""tekla.part.positionsettings"",""x"":0,""y"":200,""inputs"":[{""data"":{""{0}"":[""LEFT""]}},{},{},{},{""data"":{""{0}"":[""BEHIND""]}},{}]},
 {""id"":""00000000-0000-0000-0000-00000000000c"",""type"":""tekla.model.beamfromline"",""x"":300,""y"":0,""inputs"":[{""data"":{""{0}"":[{""t"":""line"",""v"":""0;0;0;6000;0;0""}]}}]}],
 ""wires"":[{""from"":""00000000-0000-0000-0000-00000000000a"",""output"":0,""to"":""00000000-0000-0000-0000-00000000000c"",""input"":2},{""from"":""00000000-0000-0000-0000-00000000000b"",""output"":0,""to"":""00000000-0000-0000-0000-00000000000c"",""input"":3}]}";
            Host.Current = new FreeCadHost();
            var res = GraphSerializer.Deserialize(json);
            Assert.Empty(res.Warnings);
            var g = res.Graph;
            g.Solve();
            var beam = g.Nodes.Single(n => n.Info.Id == "freecad.bim.beamfromline");
            var o = (FcObject)beam.Outputs[0].Data.FirstItem;
            Assert.True(o != null, Errors(beam));
            var bb = BBox(o);
            // same as Beam with Position Plane LEFT, Position Depth BEHIND (see TeklaFileBeamPositionGivesTheSamePart)
            Assert.Equal(0, bb[0], 1); Assert.Equal(6000, bb[3], 1);
            Assert.Equal(0, bb[1], 1); Assert.Equal(300, bb[4], 1);
            Assert.Equal(-290, bb[2], 1); Assert.Equal(0, bb[5], 1);
            Assert.Equal("2", (string)GetProp(o, "Class"));
            Assert.Equal("Riegel", (string)GetProp(o, "PartName"));
            Assert.Equal("2", (string)GetProp(o, "EXC"));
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
            var b = g.Add(new FcBeamNode());
            Set(b, "Start", new Point3(0, 0, 0)); Set(b, "End", new Point3(6000, 0, 0)); Set(b, "Profile", "HEA300");
            Set(b, "Rotation", rotation); Set(b, "Position Plane", plane); Set(b, "Position Depth", depth);
            Set(b, "Plane Offset", planeOff); Set(b, "Rotation Offset", rotOff); Set(b, "Depth Offset", depthOff);
            var t = AsTeklaFile(g);
            t.Solve();
            var beam = t.Nodes.Single();
            Assert.IsType<FcBeamNode>(beam);
            var o = (FcObject)beam.Outputs[0].Data.FirstItem;
            Assert.True(o != null, Errors(beam));
            var bb = BBox(o);
            Assert.Equal(0, bb[0], 1); Assert.Equal(6000, bb[3], 1);
            Assert.Equal(ymin, bb[1], 1); Assert.Equal(ymax, bb[4], 1);
            Assert.Equal(zmin, bb[2], 1); Assert.Equal(zmax, bb[5], 1);
            Assert.Equal("3", (string)GetProp(o, "Class"));
        }

        [Fact]
        public void TeklaFileColumnPolyBeamAndPlateGiveTheSameParts()
        {
            if (!Available()) return;
            var g = new NodeGraph();
            var c = g.Add(new FcColumnNode());
            Set(c, "Base", new Point3(1000, 2000, 0)); Set(c, "Height", 3000.0); Set(c, "Profile", "UPE200"); Set(c, "Name", "COLUMN");
            var pb = g.Add(new FcPolyBeamNode());
            Set(pb, "Points", new object[] { new Point3(0, 0, 0), new Point3(4000, 0, 0), new Point3(4000, 3000, 0) });
            Set(pb, "Profile", "R200x100");
            var p = g.Add(new FcPlateNode());
            Set(p, "Outline", new object[] { new Point3(0, 0, 0), new Point3(1000, 0, 0), new Point3(1000, 500, 0), new Point3(0, 500, 0) });
            Set(p, "Chamfer", new object[] { 50.0 });
            Set(p, "Profile", "PL20");
            var t = AsTeklaFile(g);
            t.Solve();
            var nodes = t.Nodes.ToList();
            var col = (FcObject)nodes[0].Outputs[0].Data.FirstItem;
            var poly = (FcObject)nodes[1].Outputs[0].Data.FirstItem;
            var plate = (FcObject)nodes[2].Outputs[0].Data.FirstItem;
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
        public void SolutionRecomputesTheDocumentOnceAtTheEnd()
        {
            // a recompute after every bake node made FreeCAD rebuild (and in the GUI redraw) the model many times per solution
            if (!Available()) return;
            Host.Current = new FreeCadHost();
            FreeCadContext.Call("python", new JsonObject { ["code"] =
                "import FreeCAD, builtins\n" +
                "class _ParametrusCount:\n" +
                "    n = 0\n" +
                "    def slotRecomputedDocument(self, d):\n" +
                "        _ParametrusCount.n += 1\n" +
                "if not hasattr(builtins, '_parametrus_count'):\n" +
                "    builtins._parametrus_count = _ParametrusCount()\n" +
                "    FreeCAD.addDocumentObserver(builtins._parametrus_count)\n" });
            int Recomputes() => (int)((JsonArray)FreeCadContext.Call("python", new JsonObject { ["code"] = "import builtins\nresult = [type(builtins._parametrus_count).n]" }))[0].GetValue<long>();

            var g = new NodeGraph();
            var beams = Enumerable.Range(0, 4).Select(i =>
            {
                var b = g.Add(new FcBeamNode());
                Set(b, "Start", new Point3(0, i * 1000, 0));
                Set(b, "End", new[] { new Point3(5000, i * 1000, 0), new Point3(6000, i * 1000, 0) });
                Set(b, "Profile", "HEA200");
                return b;
            }).ToList();
            var before = Recomputes();
            g.Solve();
            Assert.All(beams, b => Assert.True(b.Outputs[0].Data.AllData().Count() == 2, Errors(b)));
            Assert.Equal(1, Recomputes() - before);

            // the parts are up to date after the solution (nothing left touched)
            var touched = (JsonArray)FreeCadContext.Call("python", new JsonObject { ["code"] = "result = [o.Name for o in doc.Objects if 'Touched' in o.State]" });
            Assert.Empty(touched);
            var bb = BBox((FcObject)beams[3].Outputs[0].Data.AllData().Last());
            Assert.Equal(6000, bb[3] - bb[0], 3);
        }

        [Fact]
        public void ArchAreasOfParametrusPartsAreOnlyComputedWhenWanted()
        {
            // FreeCAD's area properties cost ~40 ms per part and recompute; Parametrus parts skip them (preference ArchAreas)
            if (!Available()) return;
            var g = new NodeGraph();
            var b = g.Add(new FcBeamNode { Share = false });
            Set(b, "Start", new Point3(0, 0, 0));
            Set(b, "End", new Point3(3000, 0, 0));
            Set(b, "Profile", "HEA200");
            g.Solve();
            var o = (FcObject)b.Outputs[0].Data.FirstItem;
            Assert.True(o != null, Errors(b));
            double Area(bool wanted) => FreeCadContext.Call("python", new JsonObject { ["code"] =
                "p = App.ParamGet('User parameter:BaseApp/Preferences/Mod/ParametrusBridge')\n" +
                $"p.SetBool('ArchAreas', {(wanted ? "True" : "False")})\n" +
                $"o = doc.getObject('{o.Name}')\n" +
                "o.touch(); doc.recompute()\n" +
                "result = o.VerticalArea.Value\n" +
                "p.RemBool('ArchAreas')" }).GetValue<double>();
            Assert.Equal(0, Area(false));
            Assert.True(Area(true) > 0);
        }

        [Fact]
        public void RoundPolyBeamSurvivesFreeCadAreaError()
        {
            // FreeCAD 26.3 raises ValueError "Null shape" while fusing the projected horizontal faces of some round
            // poly beams (handrails): the bridge guards that step, the component must stay valid with areas 0
            if (!Available()) return;
            FreeCadContext.Call("doc.new", new JsonObject());
            var g = new NodeGraph();
            var pb = g.Add(new FcPolyBeamNode());
            Set(pb, "Points", new object[] { new Point3(0, 0, 0), new Point3(0, 0, 200), new Point3(850, 0, 200), new Point3(850, 0, 0) });
            Set(pb, "Chamfer Radius", 80.0);
            Set(pb, "Profile", "CHS48.3X3.2");
            g.Solve();
            Assert.True(pb.Outputs[0].Data.FirstItem is FcObject, Errors(pb));
            const string code = @"
import importlib
o = [x for x in doc.Objects if 'NodusProfile' in x.PropertiesList and x.NodusProfile == 'CHS48.3X3.2' and hasattr(x, 'HorizontalArea')][0]
def boom(faces):
    raise ValueError('Null shape')
mods = [importlib.import_module(n) for n in ('ArchComponent', 'BIM.ArchComponent')]
old = [getattr(m, '_make_projected_horizontal_area_face', None) for m in mods]
for m in mods:
    m._make_projected_horizontal_area_face = boom
try:
    o.touch()
    doc.recompute()
    result = {'invalid': 'Invalid' in o.State, 'faces': len(o.Shape.Faces), 'area': o.HorizontalArea.Value}
finally:
    for m, f in zip(mods, old):
        if f is None:
            delattr(m, '_make_projected_horizontal_area_face')
        else:
            m._make_projected_horizontal_area_face = f
";
            var res = (JsonObject)FreeCadContext.Call("python", new JsonObject { ["code"] = code });
            Assert.False((bool)res["invalid"], res.ToJsonString());
            Assert.True((int)res["faces"] <= 20, "few smooth faces expected (true circles and torus bends)");
        }

        [Fact]
        public void StairTowerFileCreatesEveryPartAndKeepsThemWhenSolvedAgain()
        {
            // the saved file remembers object names of another session (e.g. "Unnamed#Member008"): in a new document
            // every part must still be created once and survive further solutions
            if (!Available()) return;
            Host.Current = new FreeCadHost();
            FreeCadContext.Call("doc.new", new JsonObject { ["name"] = "Unnamed" });   // the document name the file's saved keys use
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
                    var objs = n.Outputs[0].Data.AllData().Cast<FcObject>().ToList();
                    Assert.True(objs.Count == ((Parametrus.Core.Nodes.IPreviewSource)n).PreviewGeometry.Count(), when + " " + n.DisplayName + ": " + objs.Count + " objects");
                    keys.AddRange(objs.Select(o => o.Key));
                }
                Assert.True(keys.Distinct().Count() == keys.Count, when + ": two parts share one object");
                var exists = (JsonArray)FreeCadContext.Call("exists", new JsonObject { ["names"] = new JsonArray(keys.Select(k => (JsonNode)k).ToArray()) });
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
            Host.Current = new FreeCadHost();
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
                var o = (FcObject)parts[i].Outputs[0].Data.FirstItem;
                Assert.True(o != null, parts[i].DisplayName + ": " + Errors(parts[i]));
                Assert.Equal(expected[i], BBox(o).Select(v => Math.Round(v, 1)).ToArray());
            }
        }

        [Fact]
        public void BadProfileIsReportedOnTheNode()
        {
            if (!Available()) return;
            var g = new NodeGraph();
            var b = g.Add(new FcBeamNode());
            Set(b, "Start", new Point3(0, 0, 0)); Set(b, "End", new Point3(1000, 0, 0)); Set(b, "Profile", "XYZ999");
            g.Solve();
            Assert.True(b.Messages.Any(m => m.Level == MessageLevel.Error && m.Text.Contains("Unknown profile")), Errors(b));
        }
    }

    [Collection("FreeCAD")]   // changes the shared client: not in parallel with the integration tests
    public class OfflineTests
    {
        public OfflineTests()
        {
            NodeRegistry.Register(typeof(Node).Assembly);
            NodeRegistry.Register(typeof(FreeCadLibrary).Assembly);
        }

        [Fact]
        public void SectionTableIsTheSameForFreeCadAndBlender()
        {
            var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
            var fc = File.ReadAllText(Path.Combine(root, "freecad", "ParametrusBridge", "parametrus_profiles.py"));
            var bl = File.ReadAllText(Path.Combine(root, "blender", "parametrus_bridge", "profiles.py"));
            Assert.True(fc == bl, "freecad/ParametrusBridge/parametrus_profiles.py and blender/parametrus_bridge/profiles.py differ: copy the changed one over the other");
            var fi = File.ReadAllText(Path.Combine(root, "freecad", "ParametrusBridge", "parametrus_ifc.py"));
            var bi = File.ReadAllText(Path.Combine(root, "blender", "parametrus_bridge", "ifc.py"));
            Assert.True(fi == bi, "freecad/ParametrusBridge/parametrus_ifc.py and blender/parametrus_bridge/ifc.py differ: copy the changed one over the other");
        }

        [Fact]
        public void HostAdapterClassifiesWriters()
        {
            var h = new FreeCadHost();
            Assert.True(h.IsModelWriter(new FcBeamNode()));
            Assert.True(h.IncludeInRunAll(new FcBeamNode()));
            Assert.True(h.IsModelWriter(new FcDeleteNode()));
            Assert.False(h.IncludeInRunAll(new FcDeleteNode()));
            Assert.False(h.IsModelWriter(new FcObjectsNode()));
            Assert.False(new NoHostAdapter().IsModelWriter(new FcBeamNode()));
        }

        [Fact]
        public void BridgeAddonIsEmbeddedAndInstallable()
        {
            var dir = Path.Combine(Path.GetTempPath(), "parametrus-mod-" + Guid.NewGuid().ToString("N"));
            BridgeInstaller.InstallTo(dir);
            var files = Directory.GetFiles(Path.Combine(dir, "ParametrusBridge")).Select(Path.GetFileName).OrderBy(x => x).ToArray();
            Assert.Equal(new[] { "Init.py", "InitGui.py", "parametrus_aet.py", "parametrus_bridge.py", "parametrus_bridge_gui.py", "parametrus_ifc.py", "parametrus_model.py", "parametrus_profiles.py" }.OrderBy(x => x).ToArray(), files);
            Directory.Delete(dir, true);
        }

        [Fact]
        public void ObjectReferencesParseAndFormat()
        {
            var o = FcObject.Parse("Doc#Structure001");
            Assert.Equal("Doc", o.Doc);
            Assert.Equal("Structure001", o.Name);
            Assert.Equal("Doc#Structure001", o.Key);
            Assert.True(ValueConverter.TryConvert("Doc#Box", typeof(FcObject), out var c));
            Assert.Equal("Box", ((FcObject)c).Name);
        }

        [Fact]
        public void NotConnectedGivesAClearError()
        {
            var g = new NodeGraph();
            var saved = FreeCadContext.Client;
            try
            {
                // unused port: nothing listens
                FreeCadContext.Client = new Parametrus.Bridge.BridgeClient("127.0.0.1", 1) { ConnectTimeoutMs = 300 };
                var b = g.Add(new FcBeamNode());
                b.Inputs[0].PersistentData = DataTree.FromItem(new Point3(0, 0, 0));
                b.Inputs[1].PersistentData = DataTree.FromItem(new Point3(1, 0, 0));
                g.Solve();
                Assert.Contains(b.Messages, m => m.Text.Contains("Not connected to FreeCAD"));
                Assert.NotNull(b.PreviewGeometry.FirstOrDefault());   // preview still works offline
            }
            finally { FreeCadContext.Client = saved; }
        }
    }
}
