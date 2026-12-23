// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Linq;
using Parametrus.Core.Graph;

namespace Parametrus.Core.Hosting
{
    /// <summary>On plane position of a part (same names and values as the Tekla API).</summary>
    public enum PartPlane { MIDDLE = 0, LEFT = 1, RIGHT = 2 }

    /// <summary>Rotation of a part around its axis in 90° steps (same names and values as the Tekla API).</summary>
    public enum PartRotation { FRONT = 0, TOP = 1, BACK = 2, BELOW = 3 }

    /// <summary>At depth position of a part (same names and values as the Tekla API).</summary>
    public enum PartDepth { MIDDLE = 0, FRONT = 1, BEHIND = 2 }

    /// <summary>Value type of a user attribute / property read by 'Get User Attribute' (every host).</summary>
    public enum PropertyKind { Text, Number, Integer }

    /// <summary>
    /// Nodes that exist in every host program with the same ports (same order, names, defaults) and the same result,
    /// e.g. Beam: tekla.model.beam / freecad.bim.beam / blender.struct.beam. A file saved with one host loads in the
    /// others: a node id that is not registered is replaced by the registered id of the same group.
    /// </summary>
    public static class HostNodes
    {
        private static readonly List<string[]> Groups = new List<string[]>
        {
            new[] { "tekla.model.beam", "freecad.bim.beam", "blender.struct.beam", "detailcraft.struct.beam" },
            new[] { "tekla.model.column", "freecad.bim.column", "blender.struct.column", "detailcraft.struct.column" },
            new[] { "tekla.model.polybeam", "freecad.bim.polybeam", "blender.struct.polybeam", "detailcraft.struct.polybeam" },
            new[] { "tekla.model.contourplate", "freecad.bim.plate", "blender.struct.plate", "detailcraft.struct.plate" },
            new[] { "tekla.preset.plane", "freecad.preset.plane", "blender.preset.plane", "detailcraft.preset.plane" },
            new[] { "tekla.preset.rotation", "freecad.preset.rotation", "blender.preset.rotation", "detailcraft.preset.rotation" },
            new[] { "tekla.preset.depth", "freecad.preset.depth", "blender.preset.depth", "detailcraft.preset.depth" },
            new[] { "tekla.preset.position", "freecad.preset.position", "blender.preset.position", "detailcraft.preset.position" },
            new[] { "tekla.preset.class", "freecad.preset.class", "blender.preset.class", "detailcraft.preset.class" },
            new[] { "tekla.model.beamfromline", "freecad.bim.beamfromline", "blender.struct.beamfromline", "detailcraft.struct.beamfromline" },
            new[] { "tekla.part.attributes", "freecad.part.attributes", "blender.part.attributes", "detailcraft.part.attributes" },
            new[] { "tekla.part.positionsettings", "freecad.part.positionsettings", "blender.part.positionsettings", "detailcraft.part.positionsettings" },
            new[] { "tekla.model.getuda", "freecad.model.getprop", "blender.object.getprop" },
            new[] { "tekla.model.setuda", "freecad.model.setprop", "blender.object.setprop" },
            new[] { "tekla.model.facebolts", "freecad.aet.bolts" },
            new[] { "tekla.model.cutplane", "freecad.model.cutplane" },
        };

        /// <summary>All ids that mean the same node as <paramref name="id"/> (including itself), or just the id.</summary>
        public static IReadOnlyList<string> Equivalents(string id)
        {
            var plain = Strip(id);
            return Groups.FirstOrDefault(g => g.Contains(plain, StringComparer.OrdinalIgnoreCase)) ?? new[] { id };
        }

        /// <summary>Ribbon tab of the nodes that create objects in the host programs (one node per function for all hosts).</summary>
        public const string ModelCategory = "Model";

        /// <summary>The host programs with their id prefix and button label, in button order.</summary>
        public static readonly IReadOnlyList<KeyValuePair<string, string>> KnownHosts = new[]
        {
            new KeyValuePair<string, string>("tekla.", "Tekla"), new KeyValuePair<string, string>("freecad.", "FreeCAD"), new KeyValuePair<string, string>("blender.", "Blender"),
            new KeyValuePair<string, string>("detailcraft.", "DetailCraft"),
        };

        private const string MultiPrefix = "multi.";
        private static string Strip(string id) => id != null && id.StartsWith(MultiPrefix, StringComparison.OrdinalIgnoreCase) ? id.Substring(MultiPrefix.Length) : id;

        /// <summary>The registered id for <paramref name="id"/>: itself if registered, else a registered equivalent, else itself.</summary>
        public static string Resolve(string id)
        {
            if (id == null) return null;
            var all = Equivalents(id);
            if (all.Count == 1) return id;
            // several hosts at once: the node that bakes into all of them
            var multi = MultiPrefix + all[0];
            if (NodeRegistry.Find(multi) != null) return multi;
            if (id.StartsWith(MultiPrefix, StringComparison.OrdinalIgnoreCase)) id = all[0];
            // the node of the running host first (several host libraries can be loaded, e.g. in tests)
            var prefix = Host.Current?.NodeIdPrefix ?? "-";
            var own = all.FirstOrDefault(e => e.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && NodeRegistry.Find(e) != null);
            if (own != null) return own;
            if (NodeRegistry.Find(id) != null) return id;
            return all.FirstOrDefault(e => NodeRegistry.Find(e) != null) ?? id;
        }

        // ------------------------------------------------------------------ several hosts at once

        /// <summary>A group of equivalent bake nodes that exists once for all active hosts as a <see cref="MultiHostNode"/>.</summary>
        internal sealed class MultiGroup
        {
            public string Id;
            public string[] Members;
            /// <summary>The member node id of a host (registered), else null.</summary>
            public string MemberFor(IHostAdapter host) =>
                Members.FirstOrDefault(m => m.StartsWith(host.NodeIdPrefix, StringComparison.OrdinalIgnoreCase) && NodeRegistry.Find(m) != null);
            /// <summary>Id prefixes of the members ("tekla.", "freecad.", ...).</summary>
            public IEnumerable<string> Prefixes => Members.Select(m => m.Substring(0, m.IndexOf('.') + 1));
        }

        private static readonly Dictionary<string, bool> HiddenBefore = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Creates (several active hosts) or removes (fewer) the multi-host node of every group of bake nodes. With one host the
        /// host's own nodes are used. Called when the active hosts change and after node libraries were registered.
        /// </summary>
        public static void Rebuild()
        {
            lock (HiddenBefore)
                foreach (var g in Groups)
                {
                    var multiId = MultiPrefix + g[0];
                    var infos = g.Select(NodeRegistry.Find).Where(i => i != null).ToList();
                    bool bake = infos.Count > 0 && infos.All(i => typeof(IHostBakeNode).IsAssignableFrom(i.Type));
                    bool want = bake;     // one node per function for every host program, also with a single host (targets: buttons at the node)
                    var exists = NodeRegistry.Find(multiId) != null;
                    if (want)
                    {
                        var shown = infos.First();
                        if (!exists)
                        {
                            var group = new MultiGroup { Id = multiId, Members = g };
                            var info = new NodeInfo
                            {
                                Id = multiId, Name = shown.Name, Category = ModelCategory, Subcategory = shown.Subcategory == "BIM" || shown.Subcategory == "Structure" ? "Parts" : shown.Subcategory, Keywords = shown.Keywords,
                                Description = shown.Description + " Creates the objects in the host programs chosen with the buttons at the bottom of the node (default: every connected host).",
                                Type = typeof(MultiHostNode), Library = "Parametrus.Core",
                            };
                            NodeRegistry.RegisterFactory(info, () => MultiHostNode.Create(group));
                        }
                        foreach (var i in infos) { if (!HiddenBefore.ContainsKey(i.Id)) HiddenBefore[i.Id] = i.Hidden; i.Hidden = true; }
                    }
                    else
                    {
                        if (exists) NodeRegistry.Unregister(multiId);
                        foreach (var i in infos) if (HiddenBefore.TryGetValue(i.Id, out var was)) { i.Hidden = was; HiddenBefore.Remove(i.Id); }
                    }
                }
        }

        /// <summary>All groups of equivalent node ids (for tests and tools).</summary>
        public static IReadOnlyList<IReadOnlyList<string>> AllGroups => Groups.Cast<IReadOnlyList<string>>().ToList();

        /// <summary>Registers an extra group (for plugins).</summary>
        public static void AddGroup(params string[] ids) { if (ids != null && ids.Length > 1) Groups.Add(ids); }

        /// <summary>Default colour (R, G, B) of a Tekla class number, used by the other hosts for 'Class'.</summary>
        public static int[] ClassColor(string cls)
        {
            int.TryParse((cls ?? "").Trim(), out var c);
            switch (c)
            {
                case 1: return new[] { 160, 160, 160 };
                case 2: return new[] { 220, 40, 40 };
                case 3: return new[] { 40, 180, 60 };
                case 4: return new[] { 40, 80, 220 };
                case 5: return new[] { 40, 200, 200 };
                case 6: return new[] { 230, 210, 40 };
                case 7: return new[] { 210, 50, 210 };
                case 8: return new[] { 140, 90, 40 };
                case 9: return new[] { 20, 110, 40 };
                case 10: return new[] { 20, 40, 130 };
                case 11: return new[] { 60, 130, 60 };
                case 12: return new[] { 240, 140, 30 };
                case 13: return new[] { 200, 200, 200 };
                case 14: return new[] { 90, 90, 90 };
                default: return null;
            }
        }
    }
}
