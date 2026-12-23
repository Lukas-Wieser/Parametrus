// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Media;
using Parametrus.Core.Graph;
using Parametrus.Core.Nodes;

namespace Parametrus.Editor.Avalonia
{
    /// <summary>
    /// Colours of the 3D preview, stored in Parametrus/user-settings.json under "PreviewColors" ({ key: "#RRGGBB" }).
    /// Order of precedence for a node's geometry: colour set on the node (<see cref="Node.PreviewColor"/>), then the colour of
    /// a custom node around it (if set there), then the category colour from these settings, then the built-in category colour.
    /// </summary>
    public static class PreviewColors
    {
        public const string SelectionKey = "Selection", ModelKey = "Model", OtherKey = "Other";
        public const string DefaultSelection = "#FFB030";

        /// <summary>Rows of the settings dialog: key, label, category used for the built-in default.</summary>
        public static readonly (string Key, string Label, string Category)[] Keys =
        {
            ("Params", "Params", "Params"), ("Math", "Math", "Math"), ("Logic", "Logic", "Logic"), ("Lists", "Lists", "Lists"),
            ("Sets", "Sets", "Sets"), ("Trees", "Trees", "Trees"), ("Text", "Text", "Text"), ("Geometry", "Geometry", "Geometry"),
            (ModelKey, "Model (Tekla / FreeCAD / Blender)", "Tekla Model"), ("Script", "Script", "Script"), (OtherKey, "Other", ""),
        };

        private static Dictionary<string, string> _map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public static event Action Changed;

        private static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Parametrus", "user-settings.json");

        static PreviewColors()
        {
            try
            {
                if (File.Exists(FilePath) && JsonNode.Parse(File.ReadAllText(FilePath)) is JsonObject j && j["PreviewColors"] is JsonObject pc)
                    foreach (var kv in pc)
                        if (kv.Value is JsonValue v && v.TryGetValue<string>(out var s) && EditorTheme.TryColor(s, out _)) _map[kv.Key] = s.Trim();
            }
            catch { }
        }

        /// <summary>Settings key of a node category.</summary>
        public static string KeyOf(string category)
        {
            switch (category ?? "")
            {
                case "Logic & Sets": return "Logic";
                case "Tekla Model":
                case "FreeCAD":
                case "Blender":
                case "DetailCraft": return ModelKey;
                default: return Keys.Any(k => k.Key == category && k.Key != OtherKey) ? category : OtherKey;
            }
        }

        /// <summary>Built-in colour of a key (shown as watermark, used when the key is not set).</summary>
        public static string DefaultHex(string key) =>
            key == SelectionKey ? DefaultSelection : ColorPalette.Hex(EditorTheme.Accent(Keys.FirstOrDefault(k => k.Key == key).Category));

        /// <summary>Stored value of a key; null = built-in.</summary>
        public static string Get(string key) => _map.TryGetValue(key, out var s) ? s : null;

        public static Color Category(string category) => Resolve(KeyOf(category));
        public static Color Selection => Resolve(SelectionKey);

        private static Color Resolve(string key) =>
            _map.TryGetValue(key, out var s) && EditorTheme.TryColor(s, out var c) ? c : Color.Parse(DefaultHex(key));

        /// <summary>Colour of a node's own geometry: its own preview colour, else the category colour.</summary>
        public static Color Of(Node n) => EditorTheme.TryColor(n.PreviewColor, out var c) ? c : Category(n.Info?.Category);

        /// <summary>Geometry a node shows in the preview with its colour. Custom nodes without own colour hand down the colours of
        /// the nodes inside (recursively); with own colour all their content gets that colour.</summary>
        public static IEnumerable<(object Geometry, Color Color)> GeometryOf(Node n, Color? forced = null)
        {
            if (forced == null && n is ComponentNode cn && !EditorTheme.TryColor(cn.PreviewColor, out _) && cn.InnerGraph != null)
            {
                foreach (var inner in cn.InnerGraph.Nodes.ToList())
                {
                    if (!inner.Enabled || !inner.Preview || inner is ComponentInputNode || inner is ComponentOutputNode) continue;
                    foreach (var g in GeometryOf(inner)) yield return g;
                }
                yield break;
            }
            var color = forced ?? Of(n);
            if (n is IColoredPreviewSource cps)
            {
                // the node colours its geometry itself, unless the custom node around it forces one colour
                foreach (var kv in cps.ColoredPreviewGeometry ?? Enumerable.Empty<KeyValuePair<object, uint>>())
                    yield return (kv.Key, forced ?? Color.FromUInt32(kv.Value));
                yield break;
            }
            if (n is IPreviewSource ps)
            {
                // custom node with own colour, bake nodes: their outputs are model objects
                foreach (var g in ps.PreviewGeometry ?? Enumerable.Empty<object>()) yield return (g, color);
                yield break;
            }
            foreach (var o in n.Outputs)
            {
                int count = 0;
                foreach (var d in o.Data.AllData())
                {
                    if (++count > 20000) break;
                    yield return (d, color);
                }
            }
        }

        /// <summary>Applies colours right away without saving them (dialog open; Cancel restores with another preview).</summary>
        public static void Preview(IDictionary<string, string> map) => Set(map, false);

        public static void Set(IDictionary<string, string> map) => Set(map, true);

        private static void Set(IDictionary<string, string> map, bool save)
        {
            _map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in map) if (EditorTheme.TryColor(kv.Value, out _)) _map[kv.Key] = kv.Value.Trim();
            if (save) try
            {
                var j = (File.Exists(FilePath) ? JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject : null) ?? new JsonObject();
                var pc = new JsonObject();
                foreach (var kv in _map) pc[kv.Key] = kv.Value;
                j["PreviewColors"] = pc;
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                File.WriteAllText(FilePath, j.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
            Changed?.Invoke();
        }

        public static Dictionary<string, string> Snapshot() => new Dictionary<string, string>(_map, StringComparer.OrdinalIgnoreCase);
    }
}
