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

namespace Parametrus.Core.Modeling
{
    /// <summary>One part of the open host model, as the direct model tools see it. Lengths in mm, global coordinates.</summary>
    public sealed class ModelPart
    {
        /// <summary>Id in the host: Tekla GUID, FreeCAD / Blender object name.</summary>
        public string Id { get; set; }
        /// <summary>beam, column, polybeam, plate, bolts, component or another lower case host type.</summary>
        public string Type { get; set; }
        public string Name { get; set; }
        public string Profile { get; set; }
        public string Material { get; set; }
        /// <summary>Tekla class (colour number); null for other hosts.</summary>
        public string Class { get; set; }
        public double[] Start { get; set; }
        public double[] End { get; set; }
        /// <summary>Corner points of a contour plate.</summary>
        public List<double[]> Outline { get; set; }
        /// <summary>xmin, ymin, zmin, xmax, ymax, zmax.</summary>
        public double[] Box { get; set; }
        /// <summary>User attributes (Tekla UDAs, custom properties).</summary>
        public Dictionary<string, string> Properties { get; set; }
        /// <summary>Set when a graph node made this part (marker in the model); such parts are changed in the graph only.</summary>
        public string Origin { get; set; }
        /// <summary>Id of the Tekla component that made this part (it makes the part again when it is updated); else null.</summary>
        public string Component { get; set; }
        /// <summary>Profile and material can be changed in place.</summary>
        public bool CanChangeSection { get; set; }
        /// <summary>Why <see cref="CanChangeSection"/> is false.</summary>
        public string SectionNote { get; set; }

        public string Label => (string.IsNullOrEmpty(Type) ? "part" : Type)
            + (string.IsNullOrEmpty(Profile) ? "" : " " + Profile)
            + (string.IsNullOrEmpty(Name) ? "" : " '" + Name + "'") + " [" + Id + "]";

        public JsonObject ToJson()
        {
            var o = new JsonObject { ["id"] = Id, ["type"] = Type };
            if (!string.IsNullOrEmpty(Name)) o["name"] = Name;
            if (!string.IsNullOrEmpty(Profile)) o["profile"] = Profile;
            if (!string.IsNullOrEmpty(Material)) o["material"] = Material;
            if (!string.IsNullOrEmpty(Class)) o["class"] = Class;
            if (Start != null) o["start"] = Numbers(Start);
            if (End != null) o["end"] = Numbers(End);
            if (Outline != null) o["outline"] = new JsonArray(Outline.Select(p => (JsonNode)Numbers(p)).ToArray());
            if (Box != null) o["box"] = Numbers(Box);
            if (Properties != null && Properties.Count > 0)
            {
                var p = new JsonObject();
                foreach (var kv in Properties.OrderBy(k => k.Key, StringComparer.Ordinal)) p[kv.Key] = kv.Value;
                o["properties"] = p;
            }
            if (!string.IsNullOrEmpty(Component)) o["component"] = Component;
            if (!string.IsNullOrEmpty(Origin)) o["from_graph"] = true;
            if (!CanChangeSection) o["section_fixed"] = SectionNote ?? "profile and material cannot be changed";
            return o;
        }

        private static JsonArray Numbers(double[] v) => new JsonArray(v.Select(x => (JsonNode)Math.Round(x, 2)).ToArray());
    }

    /// <summary>Which parts to list.</summary>
    public sealed class ModelQuery
    {
        /// <summary>Only the parts selected in the host.</summary>
        public bool SelectedOnly { get; set; }
        /// <summary>Filters (null = any); name and profile accept * and ?, matching ignores case.</summary>
        public string Type { get; set; }
        public string Name { get; set; }
        public string Profile { get; set; }
        public int Offset { get; set; }
        public int Limit { get; set; } = 50;

        public bool Matches(ModelPart p) =>
            (Type == null || string.Equals(p.Type, Type, StringComparison.OrdinalIgnoreCase))
            && Wildcard(Name, p.Name) && Wildcard(Profile, p.Profile);

        public static bool Wildcard(string pattern, string value)
        {
            if (string.IsNullOrEmpty(pattern)) return true;
            var rx = "^" + System.Text.RegularExpressions.Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$";
            return System.Text.RegularExpressions.Regex.IsMatch(value ?? "", rx, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }
    }

    public sealed class ModelList
    {
        public int Total { get; set; }
        public List<ModelPart> Parts { get; set; } = new List<ModelPart>();
    }

    public enum ModelOpKind { Set, SetProperty, CreateBeam, CreateColumn, CreatePlate, Delete }

    /// <summary>One change of the model. Set, SetProperty and Delete name existing parts in <see cref="Ids"/>.</summary>
    public sealed class ModelOp
    {
        public ModelOpKind Kind { get; set; }
        public List<string> Ids { get; set; } = new List<string>();
        public string Profile { get; set; }
        public string Material { get; set; }
        public string Name { get; set; }
        public string Class { get; set; }
        /// <summary>SetProperty: attribute name and value (string, double or bool).</summary>
        public string Property { get; set; }
        public object Value { get; set; }
        public double[] Start { get; set; }
        public double[] End { get; set; }
        public List<double[]> Outline { get; set; }
        public double Thickness { get; set; }

        public bool Creates => Kind == ModelOpKind.CreateBeam || Kind == ModelOpKind.CreateColumn || Kind == ModelOpKind.CreatePlate;
    }

    public sealed class ModelApplyResult
    {
        /// <summary>Ops carried out (all of them unless <see cref="Error"/> is set).</summary>
        public int Applied { get; set; }
        public List<string> Created { get; } = new List<string>();
        /// <summary>Old id -> new id, where a change of the name changed the id (Blender).</summary>
        public Dictionary<string, string> Renamed { get; } = new Dictionary<string, string>();
        /// <summary>Why an op failed; null when everything worked.</summary>
        public string Error { get; set; }
        /// <summary>The failure left nothing changed (nothing was written yet, or the host rolled the step back).</summary>
        public bool RolledBack { get; set; }
    }

    /// <summary>Direct access to the parts of the model that is open in one host program.</summary>
    public interface IModelAccess
    {
        /// <summary>"Tekla", "FreeCAD", "Blender".</summary>
        string HostName { get; }
        /// <summary>Only Tekla has part classes.</summary>
        bool HasClasses { get; }
        /// <summary>Identifies the open model/document; a proposal is only applied to the model it was made for.</summary>
        string ModelName();
        ModelList List(ModelQuery query);
        /// <summary>The parts with these ids, in the same order; null for an id that does not exist.</summary>
        IReadOnlyList<ModelPart> Get(IReadOnlyList<string> ids);
        /// <summary>Selects the parts in the host; returns how many were found.</summary>
        int Select(IReadOnlyList<string> ids);
        /// <summary>Carries out the ops as one undo step named <paramref name="label"/>.</summary>
        ModelApplyResult Apply(IReadOnlyList<ModelOp> ops, string label);
    }

    /// <summary>A host adapter that offers direct model access.</summary>
    public interface IModelHost
    {
        IModelAccess Model { get; }
    }

    /// <summary>A node that owns parts in a host model (it updates them on the next solution).</summary>
    public interface IOwnsModelObjects
    {
        /// <summary>(host name, part id) of every object the node manages.</summary>
        IEnumerable<KeyValuePair<string, string>> ModelObjects { get; }
    }

    public static class ModelOwnership
    {
        /// <summary>Ids of all parts in the host that nodes of the graph manage, custom nodes included.</summary>
        public static HashSet<string> Of(Graph.NodeGraph graph, string hostName)
        {
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Walk(Graph.NodeGraph g)
            {
                if (g == null) return;
                foreach (var n in g.Nodes)
                {
                    if (n is IOwnsModelObjects o)
                        foreach (var kv in o.ModelObjects)
                            if (string.Equals(kv.Key, hostName, StringComparison.OrdinalIgnoreCase)) ids.Add(kv.Value);
                    if (n is Nodes.ComponentNode c) Walk(c.InnerGraph);
                }
            }
            Walk(graph);
            return ids;
        }
    }
}
