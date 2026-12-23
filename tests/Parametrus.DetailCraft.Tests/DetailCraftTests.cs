// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Parametrus.Core.Data;
using Parametrus.Core.Geometry;
using Parametrus.Core.Graph;
using Parametrus.Core.Hosting;
using Parametrus.DetailCraft;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Parametrus.DetailCraft.Tests
{
    /// <summary>Stand-in for CadCraft Studio's local MCP server with the member tools the client uses.</summary>
    public sealed class FakeStudio : IDisposable
    {
        private readonly HttpListener _http = new HttpListener();
        public readonly Dictionary<string, JsonObject> Members = new Dictionary<string, JsonObject>();
        public readonly List<string> Calls = new List<string>();
        public string Token = "secret", Session = "s1";
        public string ConnectFile { get; } = Path.Combine(Path.GetTempPath(), "parametrus-dc-" + Guid.NewGuid().ToString("N") + ".json");
        private int _next;
        public readonly HashSet<string> Unknown = new HashSet<string>();
        /// <summary>The permission "Press buttons and take pictures of the window".</summary>
        public bool Window;
        private string _thickness, _points;

        public FakeStudio()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            var port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            _http.Prefixes.Add($"http://127.0.0.1:{port}/");
            _http.Start();
            File.WriteAllText(ConnectFile, new JsonObject { ["url"] = $"http://127.0.0.1:{port}/mcp", ["token"] = Token }.ToJsonString());
            Task.Run(Serve);
        }

        private async Task Serve()
        {
            while (_http.IsListening)
            {
                HttpListenerContext c;
                try { c = await _http.GetContextAsync(); } catch { return; }
                var req = JsonNode.Parse(new StreamReader(c.Request.InputStream).ReadToEnd());
                var method = (string)req["method"];
                JsonObject answer;
                if (c.Request.Headers["Authorization"] != "Bearer " + Token) { c.Response.StatusCode = 401; answer = new JsonObject(); }
                else if (method == "initialize") { c.Response.Headers["Mcp-Session-Id"] = Session; answer = new JsonObject { ["result"] = new JsonObject() }; }
                else if (c.Request.Headers["Mcp-Session-Id"] != Session) { c.Response.StatusCode = 404; answer = new JsonObject { ["error"] = new JsonObject { ["message"] = "This session has ended" } }; }
                else if (method == "tools/list") answer = new JsonObject { ["result"] = new JsonObject { ["tools"] = new JsonArray((Window ? new[] { "detail_member_add", "detail_ui_run" } : new[] { "detail_member_add" })
                    .Select(t => (JsonNode)new JsonObject { ["name"] = t }).ToArray()) } };
                else answer = new JsonObject { ["result"] = Tool((string)req["params"]["name"], (JsonObject)req["params"]["arguments"]) };
                var bytes = Encoding.UTF8.GetBytes(answer.ToJsonString());
                c.Response.ContentType = "application/json";
                c.Response.OutputStream.Write(bytes, 0, bytes.Length);
                c.Response.Close();
            }
        }

        private JsonObject Tool(string name, JsonObject a)
        {
            var preview = a["preview"]?.GetValue<bool>() == true;
            Calls.Add(name + (preview ? "?" : ""));
            JsonObject Ok(JsonNode data) => new JsonObject { ["structuredContent"] = data };
            JsonObject Fail(string message) => new JsonObject { ["isError"] = true, ["structuredContent"] = new JsonObject { ["error"] = new JsonObject { ["message"] = message } } };
            switch (name)
            {
                case "detail_app_info": return Ok(new JsonObject { ["name"] = "Untitled" });
                case "detail_member_add":
                    var profile = (string)a["profile"];
                    if (Unknown.Contains(profile)) return Fail($"Unknown profile \"{profile}\".");
                    var id = "m" + ++_next;
                    Members[id] = (JsonObject)a.DeepClone();
                    return Ok(new JsonObject { ["id"] = id, ["mark"] = "b" + _next });
                case "detail_member_set":
                    var key = (string)a["id"];
                    if (!Members.TryGetValue(key, out var m)) return Fail($"No member \"{key}\".");
                    if (!preview) foreach (var kv in a) if (kv.Key != "id") m[kv.Key] = kv.Value.DeepClone();
                    var d = new JsonObject { ["id"] = key, ["mark"] = "b" + key.Substring(1), ["type"] = m["type"].DeepClone(), ["profile"] = m["profile"].DeepClone(), ["start"] = m["start"].DeepClone(), ["end"] = m["end"].DeepClone() };
                    return Ok(preview ? new JsonObject { ["preview"] = true, ["would"] = d } : d);
                case "detail_parts_list":
                    var ids = Members.Where(x => (string)x.Value["type"] == "plate").Select(x => (JsonNode)x.Key).ToArray();
                    return Ok(new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["ids"] = new JsonArray(ids) }) });
                case "detail_ui_run":
                    if (!Window) return Fail("Switched off.");
                    return Ok(new JsonObject());
                case "detail_ui_type":
                    if ((string)a["id"] == "#dc-shape-t") _thickness = (string)a["text"];
                    if ((string)a["id"] == "#dc-shape-type") _points = (string)a["text"];
                    return Ok(new JsonObject());
                case "detail_ui_list":
                    return Ok(new JsonObject
                    {
                        ["controls"] = new JsonArray(new[] { "#dc-shape-t", "#dc-shape-plane", "#dc-shape-step", "button:Platte erzeugen", "button:Remove last point", "#dc-shape-type", "button:Punkte" }
                            .Select(c => (JsonNode)new JsonObject { ["id"] = c }).ToArray()),
                    });
                case "detail_ui_press":
                    if ((string)a["id"] == "button:Platte erzeugen")
                    {
                        // the drawn plate lies on the level, its line along X through the middle of the outline's box
                        var pts = _points.Split(';').Select(x => x.Split(',').Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToArray()).ToList();
                        double x0 = pts.Min(x => x[0]), x1 = pts.Max(x => x[0]), y0 = pts.Min(x => x[1]), y1 = pts.Max(x => x[1]);
                        Members["m" + ++_next] = new JsonObject
                        {
                            ["type"] = "plate", ["profile"] = "PL" + _thickness + "x" + (y1 - y0).ToString(CultureInfo.InvariantCulture),
                            ["start"] = new JsonArray(x0, (y0 + y1) / 2, 0.0), ["end"] = new JsonArray(x1, (y0 + y1) / 2, 0.0),
                        };
                    }
                    return Ok(new JsonObject());
                case "detail_member_delete":
                    foreach (var i in (JsonArray)a["ids"]) Members.Remove((string)i);
                    return Ok(new JsonObject());
            }
            return Fail("Unknown tool " + name);
        }

        public void Dispose()
        {
            _http.Close();
            try { File.Delete(ConnectFile); } catch { }
        }
    }

    public sealed class DetailCraftTests : IDisposable
    {
        private readonly FakeStudio _studio = new FakeStudio();

        static DetailCraftTests()
        {
            NodeRegistry.Register(typeof(Node).Assembly);
            NodeRegistry.Register(typeof(DetailCraftLibrary).Assembly);
        }

        public DetailCraftTests() => Use(_studio.ConnectFile);

        private static void Use(string connectFile) => DetailCraftContext.Connection.Client = new DetailCraftClient(new StudioClient(connectFile));

        public void Dispose() => _studio.Dispose();

        private static void Set(Node n, string input, object value) => n.Inputs.First(i => i.Name == input).PersistentData = DataTree.FromItem(value);
        private static string Messages(Node n) => string.Join(" | ", n.Messages.Select(m => m.ToString()));

        private static List<(DcProfile Profile, DcPlacement Placement)> Of(Point3[] points, string thickness, string depth = "MIDDLE") =>
            DetailCraftPlates.Rectangles(DetailCraftPlates.Shape(points, thickness, depth));

        private static (NodeGraph, Node) BeamGraph()
        {
            var g = new NodeGraph();
            var n = g.Add(new DcBeamNode());
            Set(n, "Start", new Point3(0, 0, 3000));
            Set(n, "End", new Point3(5000, 0, 3000));
            Set(n, "Profile", "IPE300");
            return (g, n);
        }

        private static void Solve(NodeGraph g, Node n) { n.ExpireAndRequestSolve(); g.Solve(); }

        [Fact]
        public void Beam_IsCreatedOnce_ThenOnlyChangedWhenItsInputsChange()
        {
            var (g, n) = BeamGraph();
            g.Solve();
            var m = Assert.Single(_studio.Members).Value;
            Assert.Equal("beam", (string)m["type"]);
            Assert.Equal("IPE300", (string)m["profile"]);
            Assert.Equal("S355JR", (string)m["material"]);
            Assert.Equal("Beam 'b1'", n.Outputs[0].Data.AllData().Single().ToString());

            Solve(g, n);
            Assert.Single(_studio.Members);
            Assert.DoesNotContain("detail_member_set", _studio.Calls);

            Set(n, "Profile", "HEA200");
            Solve(g, n);
            Assert.Equal("HEA200", (string)Assert.Single(_studio.Members).Value["profile"]);
            Assert.Contains("detail_member_set", _studio.Calls);
        }

        [Fact]
        public void AMemberThatNoLongerMatches_IsNeitherChangedNorDeleted()
        {
            var (g, n) = BeamGraph();
            g.Solve();
            var theirs = _studio.Members["m1"];
            theirs["start"] = new JsonArray(0.0, 100.0, 3000.0);     // moved in DetailCraft, or another model

            Set(n, "Profile", "HEA200");
            Solve(g, n);
            Assert.Equal(2, _studio.Members.Count);
            Assert.Equal("IPE300", (string)theirs["profile"]);
            Assert.Contains("left as it is", Messages(n));

            _studio.Members["m2"]["end"] = new JsonArray(1.0, 2.0, 3.0);
            ((INodeCommands)n).GetCommands().First(c => c.Name.StartsWith("Delete created")).Execute();
            Assert.Equal(2, _studio.Members.Count);
        }

        [Fact]
        public void DeleteCreatedObjects_RemovesThem_AlsoAfterSaveAndLoad()
        {
            var (g, n) = BeamGraph();
            g.Solve();
            var state = new Dictionary<string, string>();
            n.WriteState(state);
            Assert.DoesNotContain(";", state["objects"]);
            var loaded = (DcBeamNode)g.Add(new DcBeamNode());
            loaded.ReadState(state);
            _studio.Session = "s2";                                  // Studio restarted: the client signs in again
            ((INodeCommands)loaded).GetCommands().First(c => c.Name.StartsWith("Delete created")).Execute();
            // the owner is remembered in the key, not in DetailCraft, so the loaded node deletes exactly that member
            Assert.Empty(_studio.Members);
        }

        [Fact]
        public void Column_UnknownProfile_AndNoStudio_AreReported()
        {
            var g = new NodeGraph();
            var c = g.Add(new DcColumnNode());
            Set(c, "Base", new Point3(0, 0, 0));
            Set(c, "Profile", "C200x70x20x2");
            g.Solve();
            Assert.Empty(_studio.Members);
            Assert.Contains("not available in DetailCraft", Messages(c));

            Set(c, "Profile", "HEB300");
            Solve(g, c);
            var m = Assert.Single(_studio.Members).Value;
            Assert.Equal("column", (string)m["type"]);
            Assert.Equal(180.0, (double)m["rotation"]);              // same flange direction as Tekla

            Use(_studio.ConnectFile + ".missing");
            Solve(g, c);
            Assert.Contains("preview only", Messages(c));
        }

        [Fact]
        public void Upe_IsPassedThrough_AndSaysWhatToAddWhenDetailCraftLacksIt()
        {
            var (g, n) = BeamGraph();
            Set(n, "Profile", "UPE200");
            _studio.Unknown.Add("UPE200");
            g.Solve();
            Assert.Empty(_studio.Members);
            Assert.Contains("custom profile named UPE200 (type C, d=200, bf=80, tw=6.0, tf=11.0)", Messages(n));

            _studio.Unknown.Clear();                                 // the user added it
            Solve(g, n);
            var m = Assert.Single(_studio.Members).Value;
            Assert.Equal("UPE200", (string)m["profile"]);
            Assert.Equal(180.0, (double)m["rotation"]);
        }

        [Fact]
        public void PolyBeam_IsOneBeamPerSegment_UpdatedShortenedAndDeletedTogether()
        {
            var g = new NodeGraph();
            var n = g.Add(new DcPolyBeamNode());
            List<object> Points(params double[] xz) => Enumerable.Range(0, xz.Length / 2).Select(i => (object)new Point3(xz[2 * i], 0, xz[2 * i + 1])).ToList();
            void SetPoints(params double[] xz) => n.Inputs.First(i => i.Name == "Points").PersistentData = DataTree.FromList(Points(xz));
            SetPoints(0, 0, 0, 1000, 1000, 2000, 2000, 2000);        // vertical, raked, horizontal (a stringer)
            Set(n, "Profile", "UPN200");
            g.Solve();
            Assert.Equal(3, _studio.Members.Count);
            Assert.All(_studio.Members.Values, m => Assert.Equal("beam", (string)m["type"]));
            Assert.Equal("Polybeam 'b1,b2,b3'", n.Outputs[0].Data.AllData().Single().ToString());

            SetPoints(0, 0, 0, 1000, 1000, 2000);
            Solve(g, n);
            Assert.Equal(new[] { "m1", "m2" }, _studio.Members.Keys.OrderBy(k => k));

            var state = new Dictionary<string, string>();
            n.WriteState(state);
            var loaded = (DcPolyBeamNode)g.Add(new DcPolyBeamNode());
            loaded.ReadState(state);
            ((INodeCommands)loaded).GetCommands().First(c => c.Name.StartsWith("Delete created")).Execute();
            Assert.Empty(_studio.Members);
        }

        // the section is carried over the bends: a stringer (level, raked, level) keeps its web on the same side
        [Fact]
        public void PolyBeam_SectionFollowsTheBends()
        {
            var upn = DetailCraftProfiles.Find("UPN200");
            var p = DcPlacement.Polyline(new[] { new Point3(0, 0, 0), new Point3(3000, 0, 0), new Point3(5000, 0, 2000), new Point3(7000, 0, 2000) }, upn);
            Assert.All(p, m => Assert.Equal(180, m.Rotation, 3));
            var beam = DcPlacement.Of(new Point3(0, 0, 0), new Point3(3000, 0, 0), upn);
            Assert.Equal(beam.Rotation, p[0].Rotation, 3);
        }

        [Fact]
        public void Plate_WithoutWindowControl_RectangleIsOneMember_NotchedSeveral_SlantedRefused()
        {
            var g = new NodeGraph();
            var n = g.Add(new DcPlateNode());
            void Outline(params double[] xy) => n.Inputs.First(i => i.Name == "Outline").PersistentData =
                DataTree.FromList(Enumerable.Range(0, xy.Length / 2).Select(i => (object)new Point3(xy[2 * i], xy[2 * i + 1], 1000)).ToList());
            Outline(0, 0, 1000, 0, 1000, 300, 0, 300);
            g.Solve();
            var m = Assert.Single(_studio.Members).Value;
            Assert.Equal("plate", (string)m["type"]);
            Assert.Equal("PL20x300", (string)m["profile"]);
            Assert.Equal(new[] { 0.0, 150, 1000 }, ((JsonArray)m["start"]).Select(v => (double)v));
            Assert.Equal(new[] { 1000.0, 150, 1000 }, ((JsonArray)m["end"]).Select(v => (double)v));
            Assert.Equal(0.0, (double)m["rotation"]);

            Outline(0, 0, 1000, 0, 1000, 300, 600, 300, 600, 500, 0, 500);        // L-shaped landing
            Solve(g, n);
            Assert.Equal(2, _studio.Members.Count);
            Assert.Equal("Plate 'b1,b2'", n.Outputs[0].Data.AllData().Single().ToString());

            _studio.Members.Clear();
            Outline(0, 0, 1000, 0, 700, 300, 0, 300);                             // gusset
            Solve(g, n);
            Assert.Contains("only rectangles and right-angled outlines", Messages(n));
        }

        [Fact]
        public void Plate_WithWindowControl_IsDrawnOnceThenMoved()
        {
            _studio.Window = true;
            var g = new NodeGraph();
            var n = g.Add(new DcPlateNode());
            void Outline(double z, params double[] xy) => n.Inputs.First(i => i.Name == "Outline").PersistentData =
                DataTree.FromList(Enumerable.Range(0, xy.Length / 2).Select(i => (object)new Point3(xy[2 * i], xy[2 * i + 1], z)).ToList());
            double[] Line(string end) => ((JsonArray)_studio.Members.Single().Value[end]).Select(v => (double)v).ToArray();

            Outline(1000, 500, 0, 1500, 0, 1200, 300, 500, 300);                  // gusset
            g.Solve();
            var m = Assert.Single(_studio.Members);
            Assert.Equal("PL20x300", (string)m.Value["profile"]);
            Assert.Equal(new[] { 500.0, 150, 1000 }, Line("start"));
            Assert.Equal(new[] { 1500.0, 150, 1000 }, Line("end"));
            Assert.Equal(0.0, (double)m.Value["rotation"]);

            var drawn = _studio.Calls.Count(c => c == "detail_ui_press");
            Solve(g, n);
            Outline(2000, 500, 0, 1500, 0, 1200, 300, 500, 300);                  // the same shape, higher up
            Solve(g, n);
            Assert.Equal(m.Key, Assert.Single(_studio.Members).Key);
            Assert.Equal(new[] { 500.0, 150, 2000 }, Line("start"));
            Assert.Equal(drawn, _studio.Calls.Count(c => c == "detail_ui_press"));

            Outline(2000, 500, 0, 1500, 0, 1100, 300, 500, 300);                  // another shape: drawn anew
            Solve(g, n);
            Assert.NotEqual(m.Key, Assert.Single(_studio.Members).Key);

            Outline(2000, 0, 0, 1000, 0, 1000, 300, 0, 300);                      // a rectangle needs no drawing
            Solve(g, n);
            Assert.Equal("b" + _studio.Members.Single().Key.Substring(1), n.Outputs[0].Data.AllData().Single().ToString().Split('\'')[1]);
            Assert.DoesNotContain("left as it is", Messages(n));
        }

        [Fact]
        public void Plates_CoverTheOutline_AlsoInclined()
        {
            var parts = Of(new[] { new Point3(0, 0, 0), new Point3(2000, 0, 1500), new Point3(2000, 200, 1500), new Point3(0, 200, 0) }, "PL10*200", "FRONT");
            var (profile, p) = Assert.Single(parts);
            Assert.Equal("PL10x200", profile.Name);
            Assert.Equal(2500, (p.End - p.Start).Length, 2);
            Assert.True(p.Start.Z > 0 && p.Start.X < 0);                            // FRONT: half the thickness along the upward normal

            // a U shape (as a notched landing): the plate areas add up to the outline's
            var u = Of(new[] { new Point3(0, 0, 0), new Point3(3000, 0, 0), new Point3(3000, 1000, 0), new Point3(2000, 1000, 0),
                new Point3(2000, 400, 0), new Point3(1000, 400, 0), new Point3(1000, 1000, 0), new Point3(0, 1000, 0) }, "PL5");
            Assert.Equal(3, u.Count);
            Assert.Equal(2400000, u.Sum(x => (x.Placement.End - x.Placement.Start).Length * x.Profile.B), 0);
        }

        [Fact]
        public void TekLaFilesLoadTheDetailCraftNodes() =>
            Assert.Contains("detailcraft.struct.beam", HostNodes.Equivalents("tekla.model.beam"));

        // expected values: the sections checked against DetailCraft's own geometry and profiles.py member_frame
        [Theory]
        [InlineData("IPE300", 0, 0, 3000, 5000, 0, 3000, "TOP", "MIDDLE", "BEHIND", 0, "top", 0)]
        [InlineData("HEB300", 0, 0, 0, 0, 0, 3000, "TOP", "MIDDLE", "MIDDLE", 180, "middle", 0)]
        [InlineData("HEA200", 0, 0, 0, 0, 0, 3000, "FRONT", "LEFT", "MIDDLE", 270, "top", 0)]
        [InlineData("UPN200", 0, 0, 0, 4000, 3000, 0, "TOP", "MIDDLE", "MIDDLE", 180, "middle", 0)]
        [InlineData("L100x10", 0, 0, 0, 3000, 0, 0, "TOP", "MIDDLE", "MIDDLE", 90, "middle", 0)]
        public void Placement(string profile, double x0, double y0, double z0, double x1, double y1, double z1,
            string rotation, string plane, string depth, double angle, string position, double shift)
        {
            var p = DcPlacement.Of(new Point3(x0, y0, z0), new Point3(x1, y1, z1), DetailCraftProfiles.Find(profile), rotation, 0, plane, 0, depth, 0);
            Assert.Equal(angle, p.Rotation, 3);
            Assert.Equal(position, p.Position);
            Assert.Equal(z0 + shift, p.Start.Z, 3);
        }

        [Theory]
        [InlineData("HE300A", "HEA300")]
        [InlineData("HE300M", "HEM300")]
        [InlineData("U200", "UPN200")]
        [InlineData("l 100x10", "EA100x100x10.0")]
        [InlineData("CHS114.3x5", "CHS114.3x5.0")]
        [InlineData("HFRHS100x5", "SHS100x100x5.0")]
        [InlineData("CFRHS100x50x4", "CFRHS100x50x4.0")]
        [InlineData("PL20*200", "PL20x200")]
        public void ProfileNames(string parametrus, string detailCraft) => Assert.Equal(detailCraft, DetailCraftProfiles.Find(parametrus)?.Name);

        [Fact]
        public void ProfileSizes_AreThoseOfTheSharedTable()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (!File.Exists(Path.Combine(dir.FullName, "Parametrus.sln"))) dir = dir.Parent;
            var py = File.ReadAllText(Path.Combine(dir.FullName, "blender", "parametrus_bridge", "profiles.py"));
            foreach (var series in new[] { "IPE", "HEA", "HEB", "UPN", "UPE", "HEM" })
            {
                var block = Regex.Match(py, "\"" + series + "\": \"\"\"(.*?)\"\"\"", RegexOptions.Singleline).Groups[1].Value;
                var rows = Regex.Matches(block, @"^ +(\d+) +([\d.]+) +([\d.]+) ", RegexOptions.Multiline).Cast<Match>()
                    .Select(r => (size: r.Groups[1].Value, h: double.Parse(r.Groups[2].Value, CultureInfo.InvariantCulture), b: double.Parse(r.Groups[3].Value, CultureInfo.InvariantCulture))).ToList();
                Assert.NotEmpty(rows);
                foreach (var (size, h, b) in rows)
                {
                    var p = DetailCraftProfiles.Find(series + size);
                    Assert.True(p != null && p.H == h && p.B == b, series + size);
                }
            }
        }

        /// <summary>
        /// Needs CADCRAFT_CONNECT_FILE with "Press buttons" allowed too. Reads the corners back from DetailCraft's window and
        /// compares them in space with the points given to the node.
        /// </summary>
        [Fact]
        public void Live_OutlinePlates()
        {
            var file = Environment.GetEnvironmentVariable("CADCRAFT_CONNECT_FILE");
            if (string.IsNullOrEmpty(file) || !File.Exists(file)) return;
            Use(file);
            var studio = new StudioClient(file);
            if (!studio.HasTool("detail_ui_run")) return;

            Point3[] In(Point3 o, Vector3 a, Vector3 b, params double[] xy) =>
                Enumerable.Range(0, xy.Length / 2).Select(i => o + a * xy[2 * i] + b * xy[2 * i + 1]).ToArray();
            var x = new Vector3(1, 0, 0); var y = new Vector3(0, 1, 0); var z = new Vector3(0, 0, 1);
            var skewA = new Vector3(0.709406, 0.409576, 0.573576); var skewB = new Vector3(-0.5, 0.866025, 0);
            var shapes = new[]
            {
                In(new Point3(5000, 3000, 1500), skewA, skewB, 0, 0, 900, 0, 900, 200, 650, 450, 250, 450, 0, 200),     // skew gusset
                In(new Point3(8000, 100, 500), y, z, 0, 0, 250, 0, 600, 350, 600, 500, 0, 500),                         // upright, facing x
                In(new Point3(9000, 3000, 0), x, z, 300, 0, 500, 0, 800, 400, 0, 400),                                  // longest edge on top
                In(new Point3(0, 9000, 3000), x, y, 0, 0, 1200, 0, 1200, 900, 800, 900, 800, 400, 0, 400),              // notched landing
                In(new Point3(3000, 9000, 0), y, x, 0, 0, 700, 100, 200, 650),                                          // triangle, listed clockwise
            };

            var g = new NodeGraph();
            var nodes = shapes.Select(pts =>
            {
                var n = g.Add(new DcPlateNode());
                n.Inputs.First(i => i.Name == "Outline").PersistentData = DataTree.FromList(pts.Cast<object>().ToList());
                return (Node)n;
            }).ToList();
            g.Solve();
            for (int i = 0; i < nodes.Count; i++)
            {
                Assert.True(nodes[i].Outputs[0].Data.DataCount == 1, Messages(nodes[i]));
                SameCorners(studio, ((DcMember)nodes[i].Outputs[0].Data.AllData().Single()).Id, shapes[i]);
            }

            // moved: the same member, in its new place
            var id = ((DcMember)nodes[0].Outputs[0].Data.AllData().Single()).Id;
            var turned = In(new Point3(2000, -2000, 0), y, z, 0, 0, 900, 0, 900, 200, 650, 450, 250, 450, 0, 200);
            nodes[0].Inputs.First(i => i.Name == "Outline").PersistentData = DataTree.FromList(turned.Cast<object>().ToList());
            Solve(g, nodes[0]);
            Assert.DoesNotContain("left as it is", Messages(nodes[0]));
            Assert.Equal(id, ((DcMember)nodes[0].Outputs[0].Data.AllData().Single()).Id);
            SameCorners(studio, id, turned);

            foreach (var n in nodes)
            {
                ((INodeCommands)n).GetCommands().First(c => c.Name.StartsWith("Delete created")).Execute();
                Assert.Null(DetailCraftContext.Connection.LastError);
            }
        }

        private static void SameCorners(StudioClient studio, string id, Point3[] expected)
        {
            studio.CallTool("detail_selection_set", new JsonObject { ["refs"] = new JsonArray(new JsonObject { ["kind"] = "member", ["id"] = id }), ["mode"] = "replace" });
            var controls = ((JsonArray)studio.CallTool("detail_ui_list", new JsonObject { ["limit"] = 300 })["controls"]).ToList();
            double V(string control) => double.Parse((string)controls.First(c => (string)c["id"] == control)["value"], CultureInfo.InvariantCulture);
            var rotation = double.Parse((string)controls.First(c => (string)c["label"] == "Rotation (°)")["value"], CultureInfo.InvariantCulture);
            var start = new Point3(V("#dc-start0"), V("#dc-start1"), V("#dc-start2"));
            var end = new Point3(V("#dc-end0"), V("#dc-end1"), V("#dc-end2"));
            var corners = new List<(double x, double y)>();
            for (int i = 1; controls.Any(c => (string)c["id"] == $"#dc-pt-{i}x"); i++) corners.Add((V($"#dc-pt-{i}x"), V($"#dc-pt-{i}y")));

            // DetailCraft's frame (geom.js): v up (or X for an upright member), u = v × x, turned about x
            var d = end - start; var ax = d * (1.0 / d.Length);
            var v = Math.Abs(ax.Z) > 0.999999 ? new Vector3(1, 0, 0) : new Vector3(-ax.X * ax.Z, -ax.Y * ax.Z, 1 - ax.Z * ax.Z);
            v = v * (1.0 / v.Length);
            var u = new Vector3(v.Y * ax.Z - v.Z * ax.Y, v.Z * ax.X - v.X * ax.Z, v.X * ax.Y - v.Y * ax.X);
            var across = u * Math.Cos(rotation * Math.PI / 180) + v * Math.Sin(rotation * Math.PI / 180);
            var width = corners.Max(c => c.y);
            var world = corners.Select(c => start + ax * c.x + across * (c.y - width / 2)).ToList();

            Assert.Equal(expected.Length, world.Count);
            foreach (var p in expected)
                Assert.True(world.Min(q => (q - p).Length) < 1, $"{id}: no corner at {p.X:0},{p.Y:0},{p.Z:0}; DetailCraft has " + string.Join("  ", world.Select(q => $"{q.X:0},{q.Y:0},{q.Z:0}")));
        }

        /// <summary>Only when CadCraft Studio runs with DetailCraft open and editing allowed (CADCRAFT_CONNECT_FILE).</summary>
        [Fact]
        public void Live_AllMemberNodes()
        {
            var file = Environment.GetEnvironmentVariable("CADCRAFT_CONNECT_FILE");
            if (string.IsNullOrEmpty(file) || !File.Exists(file)) return;
            Use(file);
            var (g, beam) = BeamGraph();
            var column = g.Add(new DcColumnNode());
            Set(column, "Base", new Point3(0, 0, 0));
            var plate = g.Add(new DcPlateNode());                    // inclined, to see that DetailCraft keeps the line
            plate.Inputs.First(i => i.Name == "Outline").PersistentData = DataTree.FromList(new List<object>
                { new Point3(0, 2000, 0), new Point3(1000, 2000, 750), new Point3(1000, 2300, 750), new Point3(0, 2300, 0) });
            var poly = g.Add(new DcPolyBeamNode());
            poly.Inputs.First(i => i.Name == "Points").PersistentData = DataTree.FromList(new List<object>
                { new Point3(0, 3000, 0), new Point3(0, 3000, 1000), new Point3(1500, 3000, 2000), new Point3(2500, 3000, 2000) });
            g.Solve();
            var made = new[] { plate, (Node)poly }.Select(n => ((DcMember)n.Outputs[0].Data.AllData().Single()).Id).ToList();   // ids: marks are renumbered
            foreach (var n in new[] { plate, (Node)poly })
            {
                Set(n, "Material", "S235JR");
                Solve(g, n);
                Assert.DoesNotContain("left as it is", Messages(n));
            }
            Assert.Equal(made, new[] { plate, (Node)poly }.Select(n => ((DcMember)n.Outputs[0].Data.AllData().Single()).Id));
            Assert.True(beam.Outputs[0].Data.DataCount == 1, Messages(beam));
            Assert.True(column.Outputs[0].Data.DataCount == 1, Messages(column));
            var id = ((DcMember)beam.Outputs[0].Data.AllData().Single()).Id;

            Set(beam, "Profile", "HEA200");
            Set(beam, "Position Depth", PartDepth.BEHIND);
            Solve(g, beam);
            Assert.Equal(id, ((DcMember)beam.Outputs[0].Data.AllData().Single()).Id);
            Assert.DoesNotContain("left as it is", Messages(beam));

            foreach (var n in new[] { beam, column, plate, (Node)poly })
            {
                ((INodeCommands)n).GetCommands().First(c => c.Name.StartsWith("Delete created")).Execute();
                Assert.Null(DetailCraftContext.Connection.LastError);
            }
        }
    }
}
