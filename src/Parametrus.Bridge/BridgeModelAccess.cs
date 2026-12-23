// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Parametrus.Core.Modeling;

namespace Parametrus.Bridge
{
    /// <summary>
    /// Direct model access for FreeCAD and Blender: bridge commands model.info, model.list, model.get, model.select and
    /// model.apply (parametrus_model.py / model.py, same answers). The id of a part is its object name.
    /// </summary>
    public sealed class BridgeModelAccess : IModelAccess
    {
        private readonly BridgeConnection _connection;

        public BridgeModelAccess(BridgeConnection connection) { _connection = connection; }

        public string HostName => _connection.AppName;
        public bool HasClasses => false;

        private JsonNode Call(string command, JsonObject args = null)
        {
            try { return _connection.Call(command, args ?? new JsonObject()); }
            catch (BridgeException ex) { throw new ModelActionException(HostName + ": " + Regex.Replace(ex.Message, @"^ValueError: ", "")); }
        }

        public string ModelName() => (string)Call("model.info")?["name"] ?? "";

        public ModelList List(ModelQuery q)
        {
            var r = Call("model.list", new JsonObject
            {
                ["selected"] = q.SelectedOnly, ["type"] = q.Type, ["name"] = q.Name, ["profile"] = q.Profile,
                ["offset"] = q.Offset, ["limit"] = q.Limit,
            });
            return new ModelList { Total = (int)BridgeJson.D(r["total"]), Parts = ((JsonArray)r["parts"]).Select(Part).ToList() };
        }

        public IReadOnlyList<ModelPart> Get(IReadOnlyList<string> ids) =>
            ((JsonArray)Call("model.get", new JsonObject { ["ids"] = Strings(ids) })).Select(Part).ToList();

        public int Select(IReadOnlyList<string> ids) => (int)BridgeJson.D(Call("model.select", new JsonObject { ["ids"] = Strings(ids) }));

        public ModelApplyResult Apply(IReadOnlyList<ModelOp> ops, string label)
        {
            var r = Call("model.apply", new JsonObject { ["label"] = label, ["ops"] = new JsonArray(ops.Select(o => (JsonNode)Op(o)).ToArray()) });
            var result = new ModelApplyResult
            {
                Applied = (int)BridgeJson.D(r["applied"]), Error = (string)r["error"],
                RolledBack = r["rolled_back"] is JsonValue v && v.TryGetValue<bool>(out var b) && b,
            };
            if (r["created"] is JsonArray created) result.Created.AddRange(created.Select(x => (string)x));
            if (r["renamed"] is JsonObject renamed) foreach (var kv in renamed) result.Renamed[kv.Key] = (string)kv.Value;
            return result;
        }

        private static JsonArray Strings(IEnumerable<string> s) => new JsonArray(s.Select(x => (JsonNode)x).ToArray());
        private static JsonArray Numbers(double[] p) => new JsonArray(p.Select(x => (JsonNode)x).ToArray());

        private static JsonObject Op(ModelOp op)
        {
            switch (op.Kind)
            {
                case ModelOpKind.Set:
                    return new JsonObject { ["kind"] = "set", ["ids"] = Strings(op.Ids), ["profile"] = op.Profile, ["material"] = op.Material, ["name"] = op.Name };
                case ModelOpKind.SetProperty:
                    return new JsonObject { ["kind"] = "set_property", ["ids"] = Strings(op.Ids), ["name"] = op.Property, ["value"] = BridgeJson.ToJson(op.Value) };
                case ModelOpKind.Delete:
                    return new JsonObject { ["kind"] = "delete", ["ids"] = Strings(op.Ids) };
                case ModelOpKind.CreatePlate:
                    return new JsonObject
                    {
                        ["kind"] = "create_plate", ["outline"] = new JsonArray(op.Outline.Select(p => (JsonNode)Numbers(p)).ToArray()),
                        ["thickness"] = op.Thickness, ["material"] = op.Material, ["name"] = op.Name,
                    };
                default:
                    return new JsonObject
                    {
                        ["kind"] = op.Kind == ModelOpKind.CreateColumn ? "create_column" : "create_beam", ["start"] = Numbers(op.Start), ["end"] = Numbers(op.End),
                        ["profile"] = op.Profile, ["material"] = op.Material, ["name"] = op.Name,
                    };
            }
        }

        private static ModelPart Part(JsonNode n)
        {
            if (!(n is JsonObject o)) return null;
            double[] Point(JsonNode p) => p is JsonArray a ? a.Select(BridgeJson.D).ToArray() : null;
            return new ModelPart
            {
                Id = (string)o["id"], Type = (string)o["type"], Name = (string)o["name"], Profile = (string)o["profile"], Material = (string)o["material"],
                Start = Point(o["start"]), End = Point(o["end"]), Box = Point(o["box"]),
                Outline = (o["outline"] as JsonArray)?.Select(Point).ToList(),
                Origin = (string)o["origin"], CanChangeSection = o["fixed"] == null, SectionNote = (string)o["fixed"],
                Properties = (o["props"] as JsonObject)?.ToDictionary(k => k.Key, k => (string)k.Value),
            };
        }
    }
}
