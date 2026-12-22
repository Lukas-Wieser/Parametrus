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
using Parametrus.Core.Data;
using Parametrus.Core.Geometry;
using Parametrus.Core.Graph;
using Parametrus.Core.Hosting;
using static Parametrus.Bridge.BridgeJson;

namespace Parametrus.Bridge
{
    // Node logic shared by all bridge hosts (FreeCAD, Blender, ...). A host only declares sealed subclasses with
    // its [Node] attribute and binding, e.g. [Node("freecad.bim.beam", ...)] class FcBeamNode : BridgeBeamNode<FcObject, FreeCadBinding> { }.
    // Both Python bridges implement the same commands (beam, column, plate, solid, boolean, list, details, ...).

    internal static class CommonInputs
    {
        public static void Define(Node n, Func<Type, string, string, string, Access, object, bool, InputPort> add, string material)
        {
            add(typeof(string), "Material", "Mat", "Material name (created if missing)", Access.Item, material, true);
            add(typeof(string), "Color", "Col", "Colour as #RRGGBB or R,G,B (0-255)", Access.Item, null, true);
            add(typeof(string), "Label", "L", "Name in the host's object tree (empty = automatic)", Access.Item, null, true);
        }

        public static void Apply(SolveAccess da, JsonObject a)
        {
            if (da.TryGet<string>("Material", out var m) && !string.IsNullOrWhiteSpace(m)) a["material"] = m;
            if (da.TryGet<string>("Color", out var c) && !string.IsNullOrWhiteSpace(c))
            {
                var rgb = ParseColor(c) ?? throw new SkipIterationException($"Colour '{c}' not understood (#RRGGBB or R,G,B).");
                a["color"] = new JsonArray(rgb[0], rgb[1], rgb[2]);
            }
            if (da.TryGet<string>("Label", out var l) && !string.IsNullOrWhiteSpace(l)) a["label"] = l;
        }

        public static int[] ParseColor(string s)
        {
            s = s.Trim();
            if (s.StartsWith("#") && s.Length == 7 && int.TryParse(s.Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex))
                return new[] { (hex >> 16) & 255, (hex >> 8) & 255, hex & 255 };
            var parts = s.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 3 && parts.All(p => int.TryParse(p, out _))) return parts.Select(p => Math.Max(0, Math.Min(255, int.Parse(p)))).ToArray();
            return null;
        }
    }

    // ------------------------------------------------------------------ parts (same ports and result as the Tekla nodes)

    /// <summary>
    /// Inputs of Beam, Column, Poly Beam and Contour Plate. Order, names and defaults are those of the Tekla nodes, so a
    /// .prmtrs file gives the same parts in every host (see Parametrus.Core.Hosting.HostNodes). Placement rules (Plane, Rotation,
    /// Depth and offsets) are implemented once in the shared section table (profiles.py, member_frame / plate_outline).
    /// </summary>
    internal static class PartInputs
    {
        public static void Define(Node n, Func<Type, string, string, string, Access, object, bool, InputPort> add, string profile, bool position = true)
        {
            add(typeof(string), "Profile", "Pr", "Profile, e.g. HEA300, PL20*200", Access.Item, profile, false);
            add(typeof(string), "Material", "Mat", "Material grade", Access.Item, "S355JR", false);
            add(typeof(string), "Class", "Cl", "Class (color)", Access.Item, "3", true);
            add(typeof(string), "Name", "N", "Part name", Access.Item, null, true);
            add(typeof(string), "Part Prefix", "PP", "Part numbering prefix", Access.Item, null, true);
            add(typeof(string), "Assembly Prefix", "AP", "Assembly numbering prefix", Access.Item, null, true);
            add(typeof(string), "Finish", "F", "Finish", Access.Item, null, true);
            if (position)
            {
                add(typeof(PartPlane), "Position Plane", "PlP", "LEFT, MIDDLE, RIGHT", Access.Item, "MIDDLE", true);
                add(typeof(double), "Plane Offset", "PlO", "Offset of the plane position", Access.Item, 0.0, true);
                add(typeof(PartRotation), "Rotation", "Rot", "FRONT, TOP, BACK, BELOW", Access.Item, "TOP", true);
                add(typeof(double), "Rotation Offset", "RotO", "Additional rotation in degrees", Access.Item, 0.0, true);
                add(typeof(PartDepth), "Position Depth", "DeP", "MIDDLE, FRONT, BEHIND", Access.Item, "MIDDLE", true);
                add(typeof(double), "Depth Offset", "DeO", "Offset of the depth position", Access.Item, 0.0, true);
            }
        }

        public static void Apply(SolveAccess da, JsonObject a, bool position = true)
        {
            a["profile"] = da.Get<string>("Profile");
            var mat = da.Get<string>("Material");
            if (!string.IsNullOrWhiteSpace(mat)) a["material"] = mat;
            var props = new JsonObject();
            if (da.TryGet<string>("Class", out var c) && !string.IsNullOrWhiteSpace(c))
            {
                props["Class"] = c;
                var rgb = HostNodes.ClassColor(c);
                if (rgb != null) a["color"] = new JsonArray(rgb[0], rgb[1], rgb[2]);
            }
            if (da.TryGet<string>("Name", out var n) && !string.IsNullOrWhiteSpace(n)) { props["PartName"] = n; a["label"] = n; }
            if (da.TryGet<string>("Part Prefix", out var pp) && !string.IsNullOrWhiteSpace(pp)) props["PartPrefix"] = pp;
            if (da.TryGet<string>("Assembly Prefix", out var ap) && !string.IsNullOrWhiteSpace(ap)) props["AssemblyPrefix"] = ap;
            if (da.TryGet<string>("Finish", out var f) && !string.IsNullOrWhiteSpace(f)) props["Finish"] = f;
            if (props.Count > 0) a["props"] = props;
            if (position)
            {
                a["plane"] = (da.TryGet<PartPlane>("Position Plane", out var pl) ? pl : PartPlane.MIDDLE).ToString();
                a["plane_offset"] = da.GetOrDefault("Plane Offset", 0.0);
                a["rotation"] = (da.TryGet<PartRotation>("Rotation", out var r) ? r : PartRotation.TOP).ToString();
                a["rotation_offset"] = da.GetOrDefault("Rotation Offset", 0.0);
            }
            a["depth"] = (da.TryGet<PartDepth>("Position Depth", out var d) ? d : PartDepth.MIDDLE).ToString();
            a["depth_offset"] = da.GetOrDefault("Depth Offset", 0.0);
        }
    }

    public abstract class BridgeBeamNode<TObj, TB> : BridgeBakeNode<TObj, TB> where TObj : class where TB : IBridgeBinding<TObj>, new()
    {
        protected override string Command => "beam";
        protected override string OutputName => "Beam";
        protected override void DefineInputs()
        {
            AddInput<Point3>("Start", "S", "Start point");
            AddInput<Point3>("End", "E", "End point");
            PartInputs.Define(this, AddInput, "HEA300");
        }
        protected override object PreviewOf(SolveAccess da) => da.TryGet<Point3>(0, out var a) && da.TryGet<Point3>(1, out var b) ? new Line3(a, b) : null;
        protected override JsonObject BuildArgs(SolveAccess da)
        {
            var o = new JsonObject { ["start"] = J(da.Get<Point3>(0)), ["end"] = J(da.Get<Point3>(1)) };
            PartInputs.Apply(da, o);
            return o;
        }
    }

    public abstract class BridgeColumnNode<TObj, TB> : BridgeBakeNode<TObj, TB> where TObj : class where TB : IBridgeBinding<TObj>, new()
    {
        protected override string Command => "column";
        protected override string OutputName => "Column";
        protected override void DefineInputs()
        {
            AddInput<Point3>("Base", "B", "Base point");
            AddInput<double>("Height", "H", "Column height (along global Z)", Access.Item, 3000.0);
            PartInputs.Define(this, AddInput, "HEB300");
        }
        protected override object PreviewOf(SolveAccess da) =>
            da.TryGet<Point3>(0, out var p) ? new Line3(p, new Point3(p.X, p.Y, p.Z + da.GetOrDefault(1, 3000.0))) : null;
        protected override JsonObject BuildArgs(SolveAccess da)
        {
            var p = da.Get<Point3>(0);
            var h = da.Get<double>(1);
            if (Math.Abs(h) < 1e-9) throw new SkipIterationException("Height is 0.");
            var o = new JsonObject { ["start"] = J(p), ["end"] = J(new Point3(p.X, p.Y, p.Z + h)) };
            PartInputs.Apply(da, o);
            return o;
        }
    }

    public abstract class BridgePolyBeamNode<TObj, TB> : BridgeBakeNode<TObj, TB> where TObj : class where TB : IBridgeBinding<TObj>, new()
    {
        protected override string Command => "polybeam";
        protected override string OutputName => "PolyBeam";
        protected override void DefineInputs()
        {
            AddInput<Point3>("Points", "P", "Polybeam points", Access.List);
            AddInput<double>("Chamfer Radius", "R", "Arc radius at the inner points (0 = none)", Access.Item, 0.0, optional: true);
            PartInputs.Define(this, AddInput, "HEA300");
        }
        protected override object PreviewOf(SolveAccess da) { var p = da.GetList<Point3>(0); return p.Count > 1 ? new Polyline3(p) : null; }
        protected override JsonObject BuildArgs(SolveAccess da)
        {
            var pts = da.GetList<Point3>(0);
            if (pts.Count < 2) throw new SkipIterationException("At least 2 points required.");
            var o = new JsonObject { ["points"] = J(pts), ["radius"] = da.GetOrDefault(1, 0.0) };
            PartInputs.Apply(da, o);
            return o;
        }
    }

    public abstract class BridgePlateNode<TObj, TB> : BridgeBakeNode<TObj, TB> where TObj : class where TB : IBridgeBinding<TObj>, new()
    {
        protected override string Command => "plate";
        protected override string OutputName => "Plate";
        protected override void DefineInputs()
        {
            AddInput<Point3>("Outline", "P", "Corner points (or polyline vertices)", Access.List);
            AddInput<double>("Chamfer", "C", "Chamfer size per corner (list repeats, 0 = none)", Access.List, 0.0, optional: true);
            PartInputs.Define(this, AddInput, "PL20", position: false);
            AddInput<PartDepth>("Position Depth", "DeP", "MIDDLE, FRONT, BEHIND", Access.Item, "MIDDLE", true);
            AddInput<double>("Depth Offset", "DeO", "Offset of the depth position", Access.Item, 0.0, true);
        }
        protected override object PreviewOf(SolveAccess da)
        {
            var pts = da.GetList<Point3>(0);
            return pts.Count > 2 ? new Polyline3(pts.Concat(new[] { pts[0] })) : null;
        }
        protected override JsonObject BuildArgs(SolveAccess da)
        {
            var pts = da.GetList<Point3>(0);
            if (pts.Count > 3 && pts[0].EpsilonEquals(pts[pts.Count - 1])) pts.RemoveAt(pts.Count - 1);
            if (pts.Count < 3) throw new SkipIterationException("At least 3 points required.");
            var a = new JsonObject { ["points"] = J(pts), ["chamfers"] = new JsonArray(da.GetList<double>(1).Select(c => (JsonNode)c).ToArray()) };
            PartInputs.Apply(da, a, position: false);
            return a;
        }
    }

    // ------------------------------------------------------------------ position pickers (same as the Tekla presets)

    public abstract class BridgePresetNode : Parametrus.Core.Nodes.ValuePickerNode
    {
        public override bool FixedItems => true;
        protected void FromEnum<T>(string defaultValue) where T : struct
        {
            var names = Enum.GetNames(typeof(T));
            SetItems(names.Select(n => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(n.ToLowerInvariant()) + "=" + n).ToArray());
            SelectedIndex = Math.Max(0, Array.IndexOf(names, defaultValue));
        }
    }

    public abstract class BridgePlanePreset : BridgePresetNode { protected BridgePlanePreset() => FromEnum<PartPlane>("MIDDLE"); }
    public abstract class BridgeRotationPreset : BridgePresetNode { protected BridgeRotationPreset() => FromEnum<PartRotation>("TOP"); }
    public abstract class BridgeDepthPreset : BridgePresetNode { protected BridgeDepthPreset() => FromEnum<PartDepth>("MIDDLE"); }

    public abstract class BridgeClassPreset : BridgePresetNode
    {
        protected BridgeClassPreset()
        {
            SetItems("1 Grey=1", "2 Red=2", "3 Green=3", "4 Blue=4", "5 Cyan=5", "6 Yellow=6", "7 Magenta=7",
                     "8 Brown=8", "9 Dark green=9", "10 Dark blue=10", "11 Forest green=11", "12 Orange=12", "13 Light grey=13", "14 Dark grey=14",
                     "99 Invisible=99");
            SelectedIndex = 2;
        }
    }

    public abstract class BridgePartPositionNode : Node
    {
        protected override void DefinePorts()
        {
            AddInput<PartPlane>("Plane", "Pl", "LEFT, MIDDLE, RIGHT", Access.Item, "MIDDLE", true);
            AddInput<double>("Plane Offset", "PlO", "Offset of the plane position", Access.Item, 0.0, true);
            AddInput<PartRotation>("Rotation", "Rot", "FRONT, TOP, BACK, BELOW", Access.Item, "TOP", true);
            AddInput<double>("Rotation Offset", "RotO", "Additional rotation in degrees", Access.Item, 0.0, true);
            AddInput<PartDepth>("Depth", "De", "MIDDLE, FRONT, BEHIND", Access.Item, "MIDDLE", true);
            AddInput<double>("Depth Offset", "DeO", "Offset of the depth position", Access.Item, 0.0, true);
            AddOutput<PartPlane>("Position Plane", "PlP", "To 'Position Plane'");
            AddOutput<double>("Plane Offset", "PlO", "To 'Plane Offset'");
            AddOutput<PartRotation>("Rotation", "Rot", "To 'Rotation'");
            AddOutput<double>("Rotation Offset", "RotO", "To 'Rotation Offset'");
            AddOutput<PartDepth>("Position Depth", "DeP", "To 'Position Depth'");
            AddOutput<double>("Depth Offset", "DeO", "To 'Depth Offset'");
        }

        protected override void Solve(SolveAccess da)
        {
            da.Set(0, da.Get<PartPlane>(0));
            da.Set(1, da.GetOrDefault(1, 0.0));
            da.Set(2, da.Get<PartRotation>(2));
            da.Set(3, da.GetOrDefault(3, 0.0));
            da.Set(4, da.Get<PartDepth>(4));
            da.Set(5, da.GetOrDefault(5, 0.0));
        }
    }

    // ------------------------------------------------------------------ bundled attributes / position (same as the Tekla nodes)

    /// <summary>Bundled part attributes (host neutral counterpart of the Tekla 'Part Attributes' value).</summary>
    public sealed class BridgePartAttributes
    {
        public string Name, Profile, Material, Finish, Class;
        public int Phase;
        public List<string> UserAttributes = new List<string>();
        public override string ToString() => $"Part Attributes ({Name ?? "-"}, {Profile ?? "-"}, {Material ?? "-"}, Class {Class ?? "-"})";
    }

    /// <summary>Bundled part position (plane, rotation, depth and offsets).</summary>
    public sealed class BridgePartPositionValue
    {
        public PartPlane Plane = PartPlane.MIDDLE;
        public PartRotation Rotation = PartRotation.TOP;
        public PartDepth Depth = PartDepth.MIDDLE;
        public double PlaneOffset, RotationOffset, DepthOffset;
        public override string ToString() => $"Position ({Plane} {PlaneOffset:0.#}, {Rotation} {RotationOffset:0.#}°, {Depth} {DepthOffset:0.#})";
    }

    public abstract class BridgePartAttributesNode : Node
    {
        protected override void DefinePorts()
        {
            AddInput<string>("Name", "N", "Part name", Access.Item, null, optional: true);
            AddInput<string>("Profile", "Pr", "Profile", Access.Item, null, optional: true);
            AddInput<string>("Material", "Mat", "Material", Access.Item, null, optional: true);
            AddInput<string>("Finish", "F", "Finish", Access.Item, null, optional: true);
            AddInput<string>("Class", "Cl", "Class", Access.Item, null, optional: true);
            AddInput<int>("Phase", "Ph", "Phase number (0 = do not change)", Access.Item, 0, optional: true);
            AddInput<string>("User Attributes", "UDA", "NAME=VALUE per item", Access.List, null, optional: true);
            AddOutput<BridgePartAttributes>("Attributes", "A", "Part attributes");
        }

        protected override void Solve(SolveAccess da)
        {
            var a = new BridgePartAttributes();
            if (da.TryGet<string>(0, out var n)) a.Name = n;
            if (da.TryGet<string>(1, out var p)) a.Profile = p;
            if (da.TryGet<string>(2, out var m)) a.Material = m;
            if (da.TryGet<string>(3, out var f)) a.Finish = f;
            if (da.TryGet<string>(4, out var c)) a.Class = c;
            a.Phase = da.GetOrDefault(5, 0);
            foreach (var u in da.GetList<string>(6)) if (!string.IsNullOrWhiteSpace(u)) a.UserAttributes.Add(u);
            da.Set(0, a);
        }
    }

    public abstract class BridgePositionSettingsNode : Node
    {
        protected override void DefinePorts()
        {
            AddInput<PartPlane>("Plane", "Pl", "LEFT, MIDDLE, RIGHT", Access.Item, "MIDDLE", true);
            AddInput<double>("Plane Offset", "PlO", "Offset in mm", Access.Item, 0.0, true);
            AddInput<PartRotation>("Rotation", "Rot", "FRONT, TOP, BACK, BELOW", Access.Item, "TOP", true);
            AddInput<double>("Rotation Offset", "RotO", "Additional rotation in degrees", Access.Item, 0.0, true);
            AddInput<PartDepth>("Depth", "De", "MIDDLE, FRONT, BEHIND", Access.Item, "MIDDLE", true);
            AddInput<double>("Depth Offset", "DeO", "Offset in mm", Access.Item, 0.0, true);
            AddOutput<BridgePartPositionValue>("Position", "P", "Position settings");
        }

        protected override void Solve(SolveAccess da)
        {
            var p = new BridgePartPositionValue();
            if (da.TryGet<PartPlane>(0, out var pl)) p.Plane = pl;
            p.PlaneOffset = da.GetOrDefault(1, 0.0);
            if (da.TryGet<PartRotation>(2, out var r)) p.Rotation = r;
            p.RotationOffset = da.GetOrDefault(3, 0.0);
            if (da.TryGet<PartDepth>(4, out var d)) p.Depth = d;
            p.DepthOffset = da.GetOrDefault(5, 0.0);
            da.Set(0, p);
        }
    }

    /// <summary>Beam along a line with bundled attributes and position (same ports and result as the Tekla node).</summary>
    public abstract class BridgeBeamFromLineNode<TObj, TB> : BridgeBakeNode<TObj, TB> where TObj : class where TB : IBridgeBinding<TObj>, new()
    {
        protected override string Command => "beam";
        protected override string OutputName => "Beam";
        protected override void DefineInputs()
        {
            AddInput<Line3>("Line", "L", "Beam axis (start → end)");
            AddInput<string>("Profile", "Pr", "Profile (overrides the attributes)", Access.Item, null, optional: true);
            AddInput<BridgePartAttributes>("Attributes", "A", "From 'Part Attributes'", Access.Item, null, optional: true);
            AddInput<BridgePartPositionValue>("Position", "P", "From 'Position Settings'", Access.Item, null, optional: true);
        }
        protected override object PreviewOf(SolveAccess da) => da.TryGet<Line3>(0, out var l) ? l : null;
        protected override JsonObject BuildArgs(SolveAccess da)
        {
            var l = da.Get<Line3>(0);
            da.TryGet<BridgePartAttributes>(2, out var a);
            var profile = da.TryGet<string>(1, out var pr) && !string.IsNullOrEmpty(pr) ? pr : a?.Profile;
            var o = new JsonObject
            {
                ["start"] = J(l.Start), ["end"] = J(l.End),
                ["profile"] = string.IsNullOrEmpty(profile) ? "HEA300" : profile,
                ["material"] = string.IsNullOrEmpty(a?.Material) ? "S355JR" : a.Material,
            };
            var props = new JsonObject();
            if (!string.IsNullOrWhiteSpace(a?.Class))
            {
                props["Class"] = a.Class;
                var rgb = HostNodes.ClassColor(a.Class);
                if (rgb != null) o["color"] = new JsonArray(rgb[0], rgb[1], rgb[2]);
            }
            if (!string.IsNullOrWhiteSpace(a?.Name)) { props["PartName"] = a.Name; o["label"] = a.Name; }
            if (!string.IsNullOrWhiteSpace(a?.Finish)) props["Finish"] = a.Finish;
            if (a != null && a.Phase > 0) props["Phase"] = a.Phase.ToString(CultureInfo.InvariantCulture);
            if (a != null)
                foreach (var u in a.UserAttributes)
                {
                    var i = u.IndexOf('=');
                    if (i > 0) props[u.Substring(0, i).Trim()] = u.Substring(i + 1).Trim();
                }
            if (props.Count > 0) o["props"] = props;
            var p = da.TryGet<BridgePartPositionValue>(3, out var pv) && pv != null ? pv : new BridgePartPositionValue();
            o["plane"] = p.Plane.ToString(); o["plane_offset"] = p.PlaneOffset;
            o["rotation"] = p.Rotation.ToString(); o["rotation_offset"] = p.RotationOffset;
            o["depth"] = p.Depth.ToString(); o["depth_offset"] = p.DepthOffset;
            return o;
        }
    }

    // ------------------------------------------------------------------ solids

    public abstract class BridgeSolidNode<TObj, TB> : BridgeBakeNode<TObj, TB> where TObj : class where TB : IBridgeBinding<TObj>, new()
    {
        protected override string Command => "solid";
        protected abstract string Kind { get; }
        protected abstract void Fill(SolveAccess da, JsonObject a);
        protected void AddCommon() => CommonInputs.Define(this, AddInput, null);

        protected override JsonObject BuildArgs(SolveAccess da)
        {
            var a = new JsonObject { ["kind"] = Kind };
            Fill(da, a);
            CommonInputs.Apply(da, a);
            return a;
        }
    }

    public abstract class BridgeBoxNode<TObj, TB> : BridgeSolidNode<TObj, TB> where TObj : class where TB : IBridgeBinding<TObj>, new()
    {
        protected override string Kind => "box";
        protected override string OutputName => "Box";
        protected override void DefineInputs()
        {
            AddInput<Plane3>("Plane", "Pl", "Corner and orientation", Access.Item, Plane3.WorldXY);
            AddInput<double>("X", "X", "Size in plane X", Access.Item, 1000.0);
            AddInput<double>("Y", "Y", "Size in plane Y", Access.Item, 1000.0);
            AddInput<double>("Z", "Z", "Size in plane Z", Access.Item, 1000.0);
            AddCommon();
        }
        protected override void Fill(SolveAccess da, JsonObject a)
        {
            a["plane"] = J(da.Get<Plane3>(0)); a["x"] = da.Get<double>(1); a["y"] = da.Get<double>(2); a["z"] = da.Get<double>(3);
        }
    }

    public abstract class BridgeCylinderNode<TObj, TB> : BridgeSolidNode<TObj, TB> where TObj : class where TB : IBridgeBinding<TObj>, new()
    {
        protected override string Kind => "cylinder";
        protected override string OutputName => "Cylinder";
        protected override void DefineInputs()
        {
            AddInput<Plane3>("Plane", "Pl", "Centre of the base and orientation (height along plane Z)", Access.Item, Plane3.WorldXY);
            AddInput<double>("Radius", "R", "Radius", Access.Item, 100.0);
            AddInput<double>("Height", "H", "Height", Access.Item, 1000.0);
            AddCommon();
        }
        protected override void Fill(SolveAccess da, JsonObject a)
        {
            a["plane"] = J(da.Get<Plane3>(0)); a["radius"] = da.Get<double>(1); a["height"] = da.Get<double>(2);
        }
    }

    public abstract class BridgeSphereNode<TObj, TB> : BridgeSolidNode<TObj, TB> where TObj : class where TB : IBridgeBinding<TObj>, new()
    {
        protected override string Kind => "sphere";
        protected override string OutputName => "Sphere";
        protected override void DefineInputs()
        {
            AddInput<Point3>("Center", "C", "Centre", Access.Item, Point3.Origin);
            AddInput<double>("Radius", "R", "Radius", Access.Item, 100.0);
            AddCommon();
        }
        protected override void Fill(SolveAccess da, JsonObject a)
        {
            a["plane"] = J(new Plane3(da.Get<Point3>(0), Vector3.XAxis, Vector3.YAxis)); a["radius"] = da.Get<double>(1);
        }
    }

    public abstract class BridgeExtrudeNode<TObj, TB> : BridgeSolidNode<TObj, TB> where TObj : class where TB : IBridgeBinding<TObj>, new()
    {
        protected override string Kind => "extrude";
        protected override string OutputName => "Solid";
        protected override void DefineInputs()
        {
            AddInput<Point3>("Points", "P", "Outline points (planar, at least 3)", Access.List);
            AddInput<Vector3>("Direction", "D", "Extrusion vector (direction and length)", Access.Item, new Vector3(0, 0, 1000));
            AddCommon();
        }
        protected override object PreviewOf(SolveAccess da)
        {
            var pts = da.GetList<Point3>(0);
            return pts.Count > 2 ? new Polyline3(pts.Concat(new[] { pts[0] })) : null;
        }
        protected override void Fill(SolveAccess da, JsonObject a)
        {
            var pts = da.GetList<Point3>(0);
            if (pts.Count < 3) throw new SkipIterationException("At least 3 points required.");
            a["points"] = J(pts); a["direction"] = J(da.Get<Vector3>(1));
        }
    }

    public abstract class BridgePolylineNode<TObj, TB> : BridgeSolidNode<TObj, TB> where TObj : class where TB : IBridgeBinding<TObj>, new()
    {
        protected override string Kind => "polyline";
        protected override string OutputName => "Curve";
        protected override void DefineInputs()
        {
            AddInput<Point3>("Points", "P", "Points (at least 2)", Access.List);
            AddInput<string>("Label", "L", "Name in the host's object tree", Access.Item, null, optional: true);
        }
        protected override object PreviewOf(SolveAccess da) { var p = da.GetList<Point3>(0); return p.Count > 1 ? new Polyline3(p) : null; }
        protected override void Fill(SolveAccess da, JsonObject a)
        {
            var pts = da.GetList<Point3>(0);
            if (pts.Count < 2) throw new SkipIterationException("At least 2 points required.");
            a["points"] = J(pts);
        }
        protected override JsonObject BuildArgs(SolveAccess da)
        {
            var a = new JsonObject { ["kind"] = Kind };
            Fill(da, a);
            if (da.TryGet<string>(1, out var l) && !string.IsNullOrWhiteSpace(l)) a["label"] = l;
            return a;
        }
    }

    public enum BooleanOperation { Cut, Fuse, Common }

    public abstract class BridgeBooleanNode<TObj, TB> : BridgeBakeNode<TObj, TB> where TObj : class where TB : IBridgeBinding<TObj>, new()
    {
        protected override string Command => "boolean";
        protected override string OutputName => "Result";
        protected override void DefineInputs()
        {
            AddInput<TObj>("A", "A", "Base object");
            AddInput<TObj>("B", "B", "Tool object");
            AddInput<BooleanOperation>("Operation", "Op", "Cut (A minus B), Fuse, Common", Access.Item, "Cut");
            AddInput<string>("Label", "L", "Name in the host's object tree", Access.Item, null, optional: true);
        }
        protected override JsonObject BuildArgs(SolveAccess da)
        {
            var a = new JsonObject { ["a"] = KeyOf(da.Get<TObj>(0)), ["b"] = KeyOf(da.Get<TObj>(1)), ["op"] = da.GetOrDefault(2, BooleanOperation.Cut).ToString().ToLowerInvariant() };
            if (da.TryGet<string>(3, out var l) && !string.IsNullOrWhiteSpace(l)) a["label"] = l;
            return a;
        }
    }

    // ------------------------------------------------------------------ query / modify

    public abstract class BridgeNode<TObj, TB> : Node where TObj : class where TB : IBridgeBinding<TObj>, new()
    {
        protected static readonly TB Binding = new TB();
        protected static BridgeConnection Connection => Binding.Connection;
        /// <summary>
        /// False (with a warning, no error) when the host program is not reachable: the rest of the graph still solves and
        /// shows its preview. An outdated bridge addon stays an error.
        /// </summary>
        protected static bool Require(SolveAccess da)
        {
            if (!Connection.IsConnected) { da.Warn($"Not connected to {Connection.AppName} – skipped. {Connection.LastError}"); return false; }
            if (Connection.VersionProblem is string vp) { da.Error(vp); return false; }
            return true;
        }
        protected static JsonNode Call(string cmd, JsonObject args = null) => Connection.Call(cmd, args);
        protected static List<TObj> Objects(JsonNode n) => (n as JsonArray)?.Select(Binding.Parse).Where(o => o != null).ToList() ?? new List<TObj>();
        protected static JsonArray Keys(IEnumerable<TObj> objs) => new JsonArray(objs.Where(o => o != null).Select(o => (JsonNode)Binding.KeyOf(o)).ToArray());
        protected static JsonNode ToJson(object v) => BridgeJson.ToJson(v, o => o is TObj t ? new JsonObject { ["$obj"] = new JsonObject { ["name"] = Binding.KeyOf(t) } } : null);
        protected static object FromJson(JsonNode n) => BridgeJson.FromJson(n, o => Binding.Parse(o));
    }

    public abstract class BridgeDocumentNode<TObj, TB> : BridgeNode<TObj, TB> where TObj : class where TB : IBridgeBinding<TObj>, new()
    {
        protected override void DefinePorts()
        {
            AddInput<bool>("Refresh", "R", "Any change re-reads", Access.Item, null, optional: true);
            AddOutput<bool>("Connected", "C", "Bridge reachable");
            AddOutput<string>("Name", "N", "Active document / scene");
            AddOutput<string>("File", "F", "File path (empty if not saved)");
            AddOutput<int>("Objects", "O", "Number of objects");
            AddOutput<string>("Version", "V", "Application and bridge version");
        }

        protected override void Solve(SolveAccess da)
        {
            if (!Connection.IsConnected) { da.Set(0, false); da.Warn("Not connected: " + Connection.LastError); return; }
            var p = Connection.LastPing;
            da.Set(0, true);
            da.Set(4, Binding.Describe(p));
            if (!(p?["doc"] is JsonObject d)) { da.Remark("No document open – the first created object opens a new one."); return; }
            da.Set(1, (string)d["label"] ?? (string)d["name"]);
            da.Set(2, (string)d["file"]);
            da.Set(3, (int)D(d["objects"]));
        }
    }

    public abstract class BridgeObjectsNode<TObj, TB> : BridgeNode<TObj, TB> where TObj : class where TB : IBridgeBinding<TObj>, new()
    {
        protected override void DefinePorts()
        {
            AddInput<string>("Type", "T", "Type or kind filter with wildcards (Beam, Column, Plate, Box, host types); empty = all", Access.Item, null, optional: true);
            AddInput<string>("Label", "L", "Name filter with wildcards (*, ?)", Access.Item, null, optional: true);
            AddInput<bool>("Refresh", "R", "Any change re-reads", Access.Item, null, optional: true);
            AddOutput<TObj>("Objects", "O", "Matching objects", Access.List);
        }

        protected override void Solve(SolveAccess da)
        {
            if (!Require(da)) return;
            var a = new JsonObject();
            if (da.TryGet<string>(0, out var t) && !string.IsNullOrWhiteSpace(t)) a["type"] = t;
            if (da.TryGet<string>(1, out var l) && !string.IsNullOrWhiteSpace(l)) a["label"] = l;
            da.SetList(0, Objects(Call("list", a)));
        }
    }

    public abstract class BridgeSelectedNode<TObj, TB> : BridgeNode<TObj, TB> where TObj : class where TB : IBridgeBinding<TObj>, new()
    {
        protected override void DefinePorts()
        {
            AddInput<bool>("Refresh", "R", "Any change re-reads the selection", Access.Item, null, optional: true);
            AddOutput<TObj>("Objects", "O", "Selected objects", Access.List);
        }

        protected override void Solve(SolveAccess da)
        {
            if (!Require(da)) return;
            da.SetList(0, Objects(Call("selection")));
        }
    }

    public abstract class BridgeObjectInfoNode<TObj, TB> : BridgeNode<TObj, TB> where TObj : class where TB : IBridgeBinding<TObj>, new()
    {
        protected override void DefinePorts()
        {
            AddInput<TObj>("Object", "O", "Objects", Access.List);
            AddOutput<string>("Name", "N", "Internal name", Access.List);
            AddOutput<string>("Label", "L", "Label", Access.List);
            AddOutput<string>("Type", "T", "Host type", Access.List);
            AddOutput<string>("Kind", "K", "Beam, Column, Plate, ... (IFC type in FreeCAD)", Access.List);
            AddOutput<Plane3>("Placement", "Pl", "Placement as plane", Access.List);
            AddOutput<Point3>("Min", "Min", "Bounding box min", Access.List);
            AddOutput<Point3>("Max", "Max", "Bounding box max", Access.List);
            AddOutput<double>("Volume", "V", "Volume (mm³)", Access.List);
            AddOutput<string>("Profile", "Pr", "Profile (members)", Access.List);
            AddOutput<string>("Material", "Mat", "Material", Access.List);
        }

        protected override void Solve(SolveAccess da)
        {
            if (!Require(da)) return;
            var objs = da.GetList<TObj>(0).Where(o => o != null).ToList();
            var res = Call("details", new JsonObject { ["names"] = Keys(objs) }) as JsonArray ?? new JsonArray();
            var cols = Enumerable.Range(0, 10).Select(_ => new List<object>()).ToArray();
            foreach (var n in res)
            {
                if (!(n is JsonObject r)) { foreach (var c in cols) c.Add(null); continue; }
                var bb = r["bbox"] as JsonArray;
                cols[0].Add((string)r["name"]); cols[1].Add((string)r["label"]); cols[2].Add((string)r["type"]); cols[3].Add((string)r["kind"]);
                cols[4].Add(r["placement"] != null ? Pl(r["placement"]) : null);
                cols[5].Add(bb != null ? (object)new Point3(D(bb[0]), D(bb[1]), D(bb[2])) : null);
                cols[6].Add(bb != null ? (object)new Point3(D(bb[3]), D(bb[4]), D(bb[5])) : null);
                cols[7].Add(r["volume"] != null ? (object)D(r["volume"]) : null);
                cols[8].Add((string)r["profile"]); cols[9].Add((string)r["material"]);
            }
            for (int i = 0; i < cols.Length; i++) da.SetList(i, cols[i]);
        }
    }

    // Get/Set Property have the ports of Tekla's Get/Set User Attribute (HostNodes): the same .prmtrs file works in every host.
    public abstract class BridgeGetPropertyNode<TObj, TB> : BridgeNode<TObj, TB>, Parametrus.Core.Hosting.IHostBakeNode, Parametrus.Core.Hosting.IHostReadsFirst where TObj : class where TB : IBridgeBinding<TObj>, new()
    {
        protected override void DefinePorts()
        {
            AddInput<TObj>("Object", "O", "Object");
            AddInput<string>("Name", "N", "Property name (case sensitive; Blender: also paths like data.name or custom properties)", Access.Item, "comment");
            AddInput<PropertyKind>("Kind", "K", "Text, Number, Integer (placements, vectors and lists are returned as they are)", Access.Item, "Text");
            AddOutput<object>("Value", "V", "Value (lengths in mm, placements as plane, vectors as point)");
            AddOutput<bool>("Found", "F", "Property has a value");
        }

        protected override void Solve(SolveAccess da)
        {
            if (!Require(da)) return;
            var o = da.Get<TObj>(0);
            var p = da.Get<string>(1);
            var r = Call("props.get", new JsonObject { ["name"] = Binding.KeyOf(o), ["props"] = new JsonArray(p) }) as JsonObject;
            var v = r?[p];
            if (v == null) { da.Set(1, false); return; }
            var val = Convert(FromJson(v), da.Get<PropertyKind>(2));
            if (val == null) { da.Set(1, false); return; }
            da.Set(0, val);
            da.Set(1, true);
        }

        /// <summary>Value as the requested kind; null if it cannot be converted (as Tekla: attribute not found).</summary>
        internal static object Convert(object v, PropertyKind kind)
        {
            var simple = v is string || v is bool || v is double || v is float || v is int || v is long || v is decimal;
            if (!simple) return v;
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            switch (kind)
            {
                case PropertyKind.Number:
                    if (v is bool b0) return b0 ? 1.0 : 0.0;
                    return double.TryParse(System.Convert.ToString(v, inv), System.Globalization.NumberStyles.Float, inv, out var d) ? (object)d : null;
                case PropertyKind.Integer:
                    if (v is bool b1) return b1 ? 1 : 0;
                    return double.TryParse(System.Convert.ToString(v, inv), System.Globalization.NumberStyles.Float, inv, out var n) ? (object)(int)Math.Round(n) : null;
                default:
                    return v is string ? v : DisplayFormatter.Format(v);
            }
        }
    }

    public abstract class BridgeSetPropertyNode<TObj, TB> : BridgeNode<TObj, TB>, Parametrus.Core.Hosting.IHostBakeNode where TObj : class where TB : IBridgeBinding<TObj>, new()
    {
        protected override void DefinePorts()
        {
            AddInput<TObj>("Object", "O", "Object");
            AddInput<string>("Name", "N", "Property name (a missing property is created, type from the value)", Access.Item, "comment");
            AddInput<object>("Value", "V", "Value (int, number, text, ...)");
            AddInput<bool>("Run", "Run", "Write when true", Access.Item, false);
            AddOutput<TObj>("Object", "O", "Changed object");
            AddOutput<bool>("Success", "S", "Value written");
        }

        protected override void Solve(SolveAccess da)
        {
            var o = da.Get<TObj>(0);
            da.Set(0, o);
            if (!da.GetOrDefault(3, false)) return;
            if (!Require(da)) return;
            var raw = da.GetRaw(2);
            // a missing property is created (type from the value, group "Parametrus")
            var a = new JsonObject { ["name"] = Binding.KeyOf(o), ["prop"] = da.Get<string>(1), ["value"] = ToJson(raw), ["type"] = TypeHint(raw), ["create"] = true };
            try { da.Set(0, Binding.Parse(Call("props.set", a))); da.Set(1, true); }
            catch (BridgeException ex) { da.Set(1, false); da.Error(Connection.AppName + ": " + ex.Message); }
        }

        /// <summary>Property type for a new property, from the Parametrus value: Bool, Integer, Float, String, Vector, Placement, Link or StringList.</summary>
        internal static string TypeHint(object v)
        {
            switch (v)
            {
                case bool _: return "Bool";
                case int _: case long _: case short _: return "Integer";
                case double _: case float _: case decimal _: return "Float";
                case Point3 _: case Vector3 _: return "Vector";
                case Plane3 _: return "Placement";
                case TObj _: return "Link";
                case string _: return "String";
                case System.Collections.IEnumerable e:
                    var items = e.Cast<object>().ToList();
                    if (items.Count > 0 && items.All(x => x is TObj)) return "LinkList";
                    return "StringList";
            }
            return "String";
        }

        protected override void AfterSolve()
        {
            try { if (Connection.IsConnected) Connection.Recompute(); } catch { }
        }
    }

    public abstract class BridgeDeleteNode<TObj, TB> : BridgeNode<TObj, TB> where TObj : class where TB : IBridgeBinding<TObj>, new()
    {
        protected override void DefinePorts()
        {
            AddInput<TObj>("Objects", "O", "Objects to delete", Access.List);
            AddInput<bool>("Run", "Run", "Deletes when true", Access.Item, false);
            AddOutput<int>("Deleted", "N", "Number of deleted objects");
        }

        protected override void Solve(SolveAccess da)
        {
            if (!da.GetOrDefault(1, false)) { da.Set(0, 0); return; }
            if (!Require(da)) return;
            var n = Call("delete", new JsonObject { ["names"] = Keys(da.GetList<TObj>(0)) });
            Connection.Recompute();
            da.Set(0, (int)D(n));
        }
    }

    public abstract class BridgePythonNode<TObj, TB> : BridgeNode<TObj, TB> where TObj : class where TB : IBridgeBinding<TObj>, new()
    {
        protected override void DefinePorts()
        {
            AddInput<string>("Code", "C", "Python code", Access.Item, Binding.PythonTemplate);
            AddInput<object>("x", "x", "Variable x", Access.Item, null, optional: true);
            AddInput<object>("y", "y", "Variable y", Access.Item, null, optional: true);
            AddInput<bool>("Run", "Run", "Run the code", Access.Item, true);
            AddOutput<object>("Result", "R", "Value of 'result' (a Python list becomes a list)", Access.List);
        }

        protected override void Solve(SolveAccess da)
        {
            if (!da.GetOrDefault(3, true)) return;
            if (!Require(da)) return;
            var vars = new JsonObject { ["x"] = ToJson(da.GetRaw(1)), ["y"] = ToJson(da.GetRaw(2)) };
            try
            {
                var r = FromJson(Call("python", new JsonObject { ["code"] = da.Get<string>(0), ["vars"] = vars }));
                da.SetList(0, r is System.Collections.IList list ? list : r == null ? new object[0] : new[] { r });
            }
            catch (BridgeException ex) { da.Error("Python: " + ex.Message); }
        }
    }

    public abstract class BridgeRecomputeNode<TObj, TB> : BridgeNode<TObj, TB> where TObj : class where TB : IBridgeBinding<TObj>, new()
    {
        protected override void DefinePorts()
        {
            AddInput<object>("After", "A", "Runs after these values are computed (connect created objects)", Access.Tree, null, optional: true);
            AddInput<bool>("Fit", "F", "Zoom to all", Access.Item, false, optional: true);
            AddOutput<int>("Count", "N", "Recomputed / updated objects");
        }

        protected override void Solve(SolveAccess da)
        {
            if (!Require(da)) return;
            da.Set(0, (int)D(Call("doc.recompute", new JsonObject { ["fit"] = da.GetOrDefault(1, false) })));
        }
    }

    public abstract class BridgeSaveNode<TObj, TB> : BridgeNode<TObj, TB> where TObj : class where TB : IBridgeBinding<TObj>, new()
    {
        protected override void DefinePorts()
        {
            AddInput<string>("File", "F", "Target file (empty = current file)", Access.Item, null, optional: true);
            AddInput<bool>("Run", "Run", "Saves when true", Access.Item, false);
            AddOutput<string>("File", "F", "Saved file");
        }

        protected override void Solve(SolveAccess da)
        {
            if (!da.GetOrDefault(1, false)) return;
            if (!Require(da)) return;
            var a = new JsonObject();
            if (da.TryGet<string>(0, out var f) && !string.IsNullOrWhiteSpace(f)) a["file"] = f;
            try { da.Set(0, (string)(Call("doc.save", a) as JsonObject)?["file"]); }
            catch (BridgeException ex) { da.Error(Connection.AppName + ": " + ex.Message); }
        }
    }
}

namespace Parametrus.Bridge
{
    /// <summary>Shows polylines as coloured tubes in the host program (results of an analysis, any other lines). One object per colour.</summary>
    public abstract class BridgeLinesNode<TObj, TB> : BridgeNode<TObj, TB> where TObj : class where TB : IBridgeBinding<TObj>, new()
    {
        protected override void DefinePorts()
        {
            AddInput<Polyline3>("Polylines", "P", "Polylines to show (mm)", Access.List);
            AddInput<string>("Colours", "C", "One colour per polyline: #RRGGBB (missing = grey)", Access.List, null, optional: true);
            AddInput<double>("Width", "W", "Tube diameter (mm)", Access.Item, 40.0);
            AddInput<string>("Name", "N", "Name of this set of lines; showing again replaces it", Access.Item, "Lines");
            AddInput<bool>("Run", "Run", "Show when true, remove when false", Access.Item, true);
            AddOutput<int>("Objects", "O", "Number of objects created");
        }

        protected override void Solve(SolveAccess da)
        {
            var lines = da.GetList<Polyline3>(0);
            if (lines.Count == 0) { da.Warn("No polylines."); return; }
            if (!Require(da)) return;
            var name = da.Get<string>(3);
            var owner = Id.ToString();
            try
            {
                if (!da.GetOrDefault(4, true)) { Call("lines.clear", new JsonObject { ["owner"] = owner, ["name"] = name }); return; }
                var pls = new JsonArray();
                foreach (var l in lines)
                    pls.Add(new JsonArray(l.Points.Select(p => (JsonNode)new JsonArray(p.X, p.Y, p.Z)).ToArray()));
                var cols = new JsonArray(da.GetList<string>(1).Select(c => (JsonNode)c).ToArray());
                var r = Call("lines.show", new JsonObject { ["owner"] = owner, ["name"] = name, ["polylines"] = pls, ["colors"] = cols, ["width"] = da.Get<double>(2) });
                da.Set(0, (int)(r?["objects"]?.GetValue<double>() ?? 0));
            }
            catch (BridgeException ex) { da.Error(Connection.AppName + ": " + ex.Message); }
        }

        public override void OnRemoved(NodeGraph graph)
        {
            try { if (Connection.IsConnected) Call("lines.clear", new JsonObject { ["owner"] = Id.ToString() }); } catch { }
        }

        protected override void AfterSolve()
        {
            try { if (Connection.IsConnected) Connection.Recompute(); } catch { }
        }
    }

    /// <summary>Shows members with their real cross sections along given centre lines (e.g. deformed analysis members), one object per member.</summary>
    public abstract class BridgeMembersNode<TObj, TB> : BridgeNode<TObj, TB> where TObj : class where TB : IBridgeBinding<TObj>, new()
    {
        protected override void DefinePorts()
        {
            AddInput<Polyline3>("Axes", "A", "Centre line of each member (mm), e.g. the deformed shape", Access.List);
            AddInput<string>("Profiles", "P", "Profile of each member (HEA200, CFRHS140x140x6, ...)", Access.List);
            AddInput<Vector3>("Width Directions", "Y", "Direction of the section width per member (global); the height follows from the axis", Access.List);
            AddInput<string>("Colours", "C", "One colour per member: #RRGGBB (missing = grey)", Access.List, null, optional: true);
            AddInput<bool>("Wire", "W", "Draw as wireframe (e.g. the undeformed state)", Access.Item, false);
            AddInput<string>("Name", "N", "Name of this set; showing again replaces it", Access.Item, "Members");
            AddInput<bool>("Run", "Run", "Show when true, remove when false", Access.Item, true);
            AddOutput<int>("Objects", "O", "Number of objects created");
        }

        protected override void Solve(SolveAccess da)
        {
            var axes = da.GetList<Polyline3>(0);
            var profiles = da.GetList<string>(1);
            var dirs = da.GetList<Vector3>(2);
            if (axes.Count == 0) { da.Warn("No axes."); return; }
            if (profiles.Count != axes.Count || dirs.Count != axes.Count) { da.Error($"{axes.Count} axes, {profiles.Count} profiles and {dirs.Count} width directions: the counts must match."); return; }
            if (!Require(da)) return;
            var name = da.Get<string>(5);
            var owner = Id.ToString();
            try
            {
                if (!da.GetOrDefault(6, true)) { Call("lines.clear", new JsonObject { ["owner"] = owner, ["name"] = name }); return; }
                var cols = da.GetList<string>(3);
                var ms = new JsonArray();
                for (int i = 0; i < axes.Count; i++)
                {
                    var m = new JsonObject
                    {
                        ["profile"] = profiles[i],
                        ["points"] = new JsonArray(axes[i].Points.Select(p => (JsonNode)new JsonArray(p.X, p.Y, p.Z)).ToArray()),
                        ["ey"] = new JsonArray(dirs[i].X, dirs[i].Y, dirs[i].Z),
                    };
                    if (i < cols.Count) m["color"] = cols[i];
                    ms.Add(m);
                }
                var r = Call("members.show", new JsonObject { ["owner"] = owner, ["name"] = name, ["members"] = ms, ["wire"] = da.Get<bool>(4) });
                da.Set(0, (int)(r?["objects"]?.GetValue<double>() ?? 0));
            }
            catch (BridgeException ex) { da.Error(Connection.AppName + ": " + ex.Message); }
        }

        public override void OnRemoved(NodeGraph graph)
        {
            try { if (Connection.IsConnected) Call("lines.clear", new JsonObject { ["owner"] = Id.ToString() }); } catch { }
        }

        protected override void AfterSolve()
        {
            try { if (Connection.IsConnected) Connection.Recompute(); } catch { }
        }
    }

    /// <summary>Force arrows (loads, reactions) in the host program; switchable with Run.</summary>
    public abstract class BridgeArrowsNode<TObj, TB> : BridgeNode<TObj, TB> where TObj : class where TB : IBridgeBinding<TObj>, new()
    {
        protected override void DefinePorts()
        {
            AddInput<Point3>("Points", "P", "Points of application (mm)", Access.List);
            AddInput<Vector3>("Vectors", "V", "Force vectors (any unit)", Access.List);
            AddInput<double>("Scale", "S", "Millimetres per unit of the vector; 0 = the longest arrow gets 'Length'", Access.Item, 0.0);
            AddInput<double>("Length", "L", "Length of the longest arrow (mm) when Scale is 0", Access.Item, 1000.0);
            AddInput<double>("Width", "W", "Shaft diameter (mm)", Access.Item, 40.0);
            AddInput<string>("Colour", "C", "#RRGGBB", Access.Item, "#D02020");
            AddInput<bool>("Tip At Point", "T", "The arrow ends at the point (reactions, loads); off: it starts there", Access.Item, true);
            AddInput<string>("Name", "N", "Name of this set; showing again replaces it", Access.Item, "Arrows");
            AddInput<bool>("Run", "Run", "Show when true, remove when false", Access.Item, true);
            AddOutput<int>("Objects", "O", "Number of objects created");
        }

        protected override void Solve(SolveAccess da)
        {
            var pts = da.GetList<Point3>(0);
            var vecs = da.GetList<Vector3>(1);
            if (pts.Count == 0) { da.Warn("No points."); return; }
            if (vecs.Count != pts.Count) { da.Error($"{pts.Count} points but {vecs.Count} vectors."); return; }
            if (!Require(da)) return;
            var name = da.Get<string>(7);
            var owner = Id.ToString();
            try
            {
                if (!da.GetOrDefault(8, true)) { Call("lines.clear", new JsonObject { ["owner"] = owner, ["name"] = name }); return; }
                var items = new JsonArray();
                for (int i = 0; i < pts.Count; i++)
                    items.Add(new JsonObject { ["point"] = new JsonArray(pts[i].X, pts[i].Y, pts[i].Z), ["vector"] = new JsonArray(vecs[i].X, vecs[i].Y, vecs[i].Z) });
                var r = Call("arrows.show", new JsonObject
                {
                    ["owner"] = owner, ["name"] = name, ["items"] = items, ["scale"] = da.Get<double>(2), ["length"] = da.Get<double>(3),
                    ["width"] = da.Get<double>(4), ["color"] = da.Get<string>(5), ["tip"] = da.Get<bool>(6),
                });
                da.Set(0, (int)(r?["objects"]?.GetValue<double>() ?? 0));
            }
            catch (BridgeException ex) { da.Error(Connection.AppName + ": " + ex.Message); }
        }

        public override void OnRemoved(NodeGraph graph)
        {
            try { if (Connection.IsConnected) Call("lines.clear", new JsonObject { ["owner"] = Id.ToString() }); } catch { }
        }

        protected override void AfterSolve()
        {
            try { if (Connection.IsConnected) Connection.Recompute(); } catch { }
        }
    }

    /// <summary>Support symbols in the host program; switchable with Run.</summary>
    public abstract class BridgeSupportsNode<TObj, TB> : BridgeNode<TObj, TB> where TObj : class where TB : IBridgeBinding<TObj>, new()
    {
        protected override void DefinePorts()
        {
            AddInput<Point3>("Points", "P", "Support points (mm)", Access.List);
            AddInput<string>("Types", "T", "Fixed, Pinned, Roller (others: small box); one per point", Access.List);
            AddInput<double>("Size", "S", "Symbol size (mm)", Access.Item, 300.0);
            AddInput<string>("Colour", "C", "#RRGGBB", Access.Item, "#2060C0");
            AddInput<string>("Name", "N", "Name of this set; showing again replaces it", Access.Item, "Supports");
            AddInput<bool>("Run", "Run", "Show when true, remove when false", Access.Item, true);
            AddOutput<int>("Objects", "O", "Number of objects created");
        }

        protected override void Solve(SolveAccess da)
        {
            var pts = da.GetList<Point3>(0);
            var types = da.GetList<string>(1);
            if (pts.Count == 0) { da.Warn("No points."); return; }
            if (types.Count != pts.Count) { da.Error($"{pts.Count} points but {types.Count} types."); return; }
            if (!Require(da)) return;
            var name = da.Get<string>(4);
            var owner = Id.ToString();
            try
            {
                if (!da.GetOrDefault(5, true)) { Call("lines.clear", new JsonObject { ["owner"] = owner, ["name"] = name }); return; }
                var items = new JsonArray();
                for (int i = 0; i < pts.Count; i++)
                    items.Add(new JsonObject { ["point"] = new JsonArray(pts[i].X, pts[i].Y, pts[i].Z), ["type"] = types[i] });
                var r = Call("supports.show", new JsonObject { ["owner"] = owner, ["name"] = name, ["items"] = items, ["size"] = da.Get<double>(2), ["color"] = da.Get<string>(3) });
                da.Set(0, (int)(r?["objects"]?.GetValue<double>() ?? 0));
            }
            catch (BridgeException ex) { da.Error(Connection.AppName + ": " + ex.Message); }
        }

        public override void OnRemoved(NodeGraph graph)
        {
            try { if (Connection.IsConnected) Call("lines.clear", new JsonObject { ["owner"] = Id.ToString() }); } catch { }
        }

        protected override void AfterSolve()
        {
            try { if (Connection.IsConnected) Connection.Recompute(); } catch { }
        }
    }

    /// <summary>Filled diagrams between base lines and curves (e.g. internal forces) with value labels; switchable with Run.</summary>
    public abstract class BridgeDiagramsNode<TObj, TB> : BridgeNode<TObj, TB> where TObj : class where TB : IBridgeBinding<TObj>, new()
    {
        protected override void DefinePorts()
        {
            AddInput<Polyline3>("Base", "B", "Base lines (mm), e.g. parts of member axes", Access.List);
            AddInput<Polyline3>("Curves", "D", "Diagram curve per base line, with the same number of points", Access.List);
            AddInput<string>("Colours", "C", "One colour per base line: #RRGGBB (missing = grey)", Access.List, null, optional: true);
            AddInput<Point3>("Label Points", "LP", "Positions of the value labels (mm)", Access.List, null, optional: true);
            AddInput<string>("Labels", "L", "Label texts, one per label point", Access.List, null, optional: true);
            AddInput<double>("Text Size", "TS", "Height of the label text (mm)", Access.Item, 150.0);
            AddInput<string>("Name", "N", "Name of this set; showing again replaces it", Access.Item, "Diagrams");
            AddInput<bool>("Run", "Run", "Show when true, remove when false", Access.Item, true);
            AddOutput<int>("Objects", "O", "Number of objects created (without labels)");
        }

        protected override void Solve(SolveAccess da)
        {
            var bases = da.GetList<Polyline3>(0);
            var curves = da.GetList<Polyline3>(1);
            if (curves.Count != bases.Count) { da.Error($"{bases.Count} base lines but {curves.Count} curves."); return; }
            var labelPts = da.GetList<Point3>(3);
            var labels = da.GetList<string>(4);
            if (labelPts.Count != labels.Count) { da.Error($"{labelPts.Count} label points but {labels.Count} labels."); return; }
            if (!Require(da)) return;
            var name = da.Get<string>(6);
            var owner = Id.ToString();
            try
            {
                // nothing to draw (e.g. a force that is zero everywhere) clears the earlier picture
                if (!da.GetOrDefault(7, true) || bases.Count == 0) { Call("lines.clear", new JsonObject { ["owner"] = owner, ["name"] = name }); da.Set(0, 0); return; }
                var cols = da.GetList<string>(2);
                JsonArray Pts(Polyline3 l) => new JsonArray(l.Points.Select(p => (JsonNode)new JsonArray(p.X, p.Y, p.Z)).ToArray());
                var items = new JsonArray();
                for (int i = 0; i < bases.Count; i++)
                {
                    var it = new JsonObject { ["base"] = Pts(bases[i]), ["curve"] = Pts(curves[i]) };
                    if (i < cols.Count) it["color"] = cols[i];
                    items.Add(it);
                }
                var labs = new JsonArray();
                for (int i = 0; i < labelPts.Count; i++)
                    labs.Add(new JsonObject { ["point"] = new JsonArray(labelPts[i].X, labelPts[i].Y, labelPts[i].Z), ["text"] = labels[i] });
                var r = Call("diagrams.show", new JsonObject { ["owner"] = owner, ["name"] = name, ["items"] = items, ["labels"] = labs, ["text_size"] = da.Get<double>(5) });
                da.Set(0, (int)(r?["objects"]?.GetValue<double>() ?? 0));
            }
            catch (BridgeException ex) { da.Error(Connection.AppName + ": " + ex.Message); }
        }

        public override void OnRemoved(NodeGraph graph)
        {
            try { if (Connection.IsConnected) Call("lines.clear", new JsonObject { ["owner"] = Id.ToString() }); } catch { }
        }

        protected override void AfterSolve()
        {
            try { if (Connection.IsConnected) Connection.Recompute(); } catch { }
        }
    }
}
