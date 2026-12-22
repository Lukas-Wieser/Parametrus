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
using Parametrus.Core.Serialization;
using Parametrus.Bridge;

namespace Parametrus.FreeCAD
{
    /// <summary>Reference to a document object in FreeCAD ("Document#Name"). The internal Name is unique and stable, the Label is what the user sees.</summary>
    public sealed class FcObject : IEquatable<FcObject>
    {
        public FcObject(string doc, string name, string label = null, string typeId = null, string ifcType = null)
        {
            Doc = doc ?? ""; Name = name ?? ""; Label = label ?? name; TypeId = typeId ?? ""; IfcType = ifcType ?? "";
        }

        public string Doc { get; }
        public string Name { get; }
        public string Label { get; }
        public string TypeId { get; }
        public string IfcType { get; }

        /// <summary>"Doc#Name" – what the bridge understands as object reference.</summary>
        public string Key => string.IsNullOrEmpty(Doc) ? Name : Doc + "#" + Name;

        public static FcObject FromJson(JsonNode n)
        {
            if (!(n is JsonObject o)) return null;
            if (o["$obj"] is JsonObject inner) o = inner;
            return new FcObject((string)o["doc"], (string)o["name"], (string)o["label"], (string)o["type"], (string)o["ifc"]);
        }

        public static FcObject Parse(string key)
        {
            if (string.IsNullOrWhiteSpace(key)) return null;
            key = key.Trim();
            var i = key.IndexOf('#');
            return i > 0 ? new FcObject(key.Substring(0, i), key.Substring(i + 1)) : new FcObject("", key);
        }

        public bool Equals(FcObject other) => other != null && string.Equals(Key, other.Key, StringComparison.Ordinal);
        public override bool Equals(object obj) => Equals(obj as FcObject);
        public override int GetHashCode() => Key.GetHashCode();

        public override string ToString()
        {
            var kind = !string.IsNullOrEmpty(IfcType) ? IfcType : TypeId.Contains("::") ? TypeId.Substring(TypeId.IndexOf("::", StringComparison.Ordinal) + 2) : TypeId;
            return Label != Name ? $"{kind} '{Label}' [{Name}]" : $"{kind} [{Name}]";
        }
    }

    /// <summary>Registers conversions and preview formatting for FreeCAD objects.</summary>
    public sealed class FreeCadLibrary : INodeLibrary
    {
        public string Name => "FreeCAD";

        public void Initialize()
        {
            Parametrus.Bridge.PartValueConversion.EnsureRegistered();
            ValueConverter.Register(Convert);
            DisplayFormatter.Register(o => o is FcObject f ? f.ToString() : null);
            ValueSerializer.Register("fcobj", o => o is FcObject, o => ((FcObject)o).Key, FcObject.Parse);
        }

        private static bool Convert(object value, Type target, out object result)
        {
            result = null;
            if (target == typeof(FcObject))
            {
                if (value is string s) { result = FcObject.Parse(s); return result != null; }
                return false;
            }
            if (target == typeof(string) && value is FcObject f) { result = f.Key; return true; }
            return false;
        }
    }

    /// <summary>Access to the running FreeCAD (via the ParametrusBridge addon).</summary>
    public static class FreeCadContext
    {
        public const int DefaultPort = 47800;

        public static readonly BridgeConnection Connection = new BridgeConnection("FreeCAD",
            () => new BridgeClient(Parametrus.Core.Compat.LegacyNames.Env("PARAMETRUS_FREECAD_HOST") ?? "127.0.0.1",
                                   BridgeClient.PortFromEnvironment("PARAMETRUS_FREECAD_PORT", DefaultPort), "FreeCAD"),
            "Start FreeCAD (Solution > FreeCAD > Start FreeCAD); Parametrus installs the ParametrusBridge addon at its start.");

        public static BridgeClient Client { get => Connection.Client; set => Connection.Client = value; }
        public static JsonNode LastPing => Connection.LastPing;
        public static string LastError => Connection.LastError;
        public static bool IsConnected => Connection.IsConnected;
        public static void EnsureConnected() => Connection.EnsureConnected();
        public static JsonNode Call(string cmd, JsonObject args = null) => Connection.Call(cmd, args);

        public static JsonArray J(Point3 p) => BridgeJson.J(p);
        public static JsonArray J(Vector3 v) => BridgeJson.J(v);
        public static JsonObject J(Plane3 p) => BridgeJson.J(p);
        public static JsonArray J(IEnumerable<Point3> pts) => BridgeJson.J(pts);
        public static Plane3 Pl(JsonNode n) => BridgeJson.Pl(n);
        public static double D(JsonNode n) => BridgeJson.D(n);

        public static JsonNode ToJson(object v) => BridgeJson.ToJson(v, o => o is FcObject f ? new JsonObject { ["$obj"] = new JsonObject { ["doc"] = f.Doc, ["name"] = f.Name } } : null);
        public static object FromJson(JsonNode n) => BridgeJson.FromJson(n, FcObject.FromJson);
    }

    /// <summary>FreeCAD side of the shared bridge nodes.</summary>
    public sealed class FreeCadBinding : IBridgeBinding<FcObject>
    {
        public BridgeConnection Connection => FreeCadContext.Connection;
        public FcObject Parse(JsonNode n) => FcObject.FromJson(n);
        public FcObject FromKey(string key) => FcObject.Parse(key);
        public string KeyOf(FcObject obj) => obj.Key;
        public string LabelOf(FcObject obj) => obj.Label;
        public string PythonTemplate => "# x, y: inputs; doc: active document; App, Part\nresult = len(doc.Objects)";
        public string Describe(JsonNode p) => $"FreeCAD {(string)p?["freecad"]}, bridge {(string)p?["bridge"]}{((bool?)p?["gui"] == false ? " (console)" : "")}";
    }
}
