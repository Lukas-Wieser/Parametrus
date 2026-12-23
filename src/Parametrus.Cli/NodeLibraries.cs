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
using System.Reflection;
using Parametrus.Core.Graph;

namespace Parametrus.Cli
{
    /// <summary>Registers every node library (core, standard, script, Tekla, FreeCAD, Blender) without a host program.</summary>
    public static class NodeLibraries
    {
        private static bool _done;
        private static readonly object _lock = new object();

        /// <summary>Host program of a node library (null = available in every host).</summary>
        public static string HostOf(NodeInfo info)
        {
            switch (info?.Library)
            {
                case "Parametrus.Tekla": return "tekla";
                case "Parametrus.FreeCAD": return "freecad";
                case "Parametrus.Blender": return "blender";
                case "Parametrus.DetailCraft": return "detailcraft";
                default: return null;
            }
        }

        public static readonly string[] Hosts = { "tekla", "freecad", "blender", "detailcraft" };

        /// <summary>Problems while loading (e.g. Parametrus.Tekla.dll not found).</summary>
        public static List<string> Problems { get; } = new List<string>();

        public static void RegisterAll()
        {
            lock (_lock)
            {
                if (_done) return;
                _done = true;
                NodeRegistry.Register(typeof(Node).Assembly);
                NodeRegistry.Register(typeof(Parametrus.Nodes.Standard.AddNode).Assembly);
                NodeRegistry.Register(typeof(Parametrus.Scripting.ScriptNode).Assembly);
                NodeRegistry.Register(typeof(Parametrus.FreeCAD.FreeCadLibrary).Assembly);
                NodeRegistry.Register(typeof(Parametrus.Blender.BlenderLibrary).Assembly);
                NodeRegistry.Register(typeof(Parametrus.DetailCraft.DetailCraftLibrary).Assembly);
                RegisterTekla();
            }
        }

        /// <summary>Parametrus.Tekla.dll is built for .NET Framework 4.8; it is loaded here for its port definitions only.</summary>
        private static void RegisterTekla()
        {
            var file = FindTeklaNodes();
            if (file == null)
            {
                Problems.Add("Parametrus.Tekla.dll not found: Tekla nodes are not checked (build src/Parametrus.Tekla or src/Parametrus.Cli).");
                return;
            }
            try
            {
                var asm = Assembly.LoadFrom(file);
                NodeRegistry.Register(asm);
                if (!NodeRegistry.All.Any(i => i.Library == "Parametrus.Tekla")) Problems.Add($"{file}: no Tekla nodes found ({string.Join("; ", NodeRegistry.LoadErrors)}).");
            }
            catch (Exception ex) { Problems.Add($"{file}: {ex.Message}"); }
        }

        private static string FindTeklaNodes()
        {
            var here = Path.GetDirectoryName(typeof(NodeLibraries).Assembly.Location) ?? AppContext.BaseDirectory;
            foreach (var dir in new[] { Path.Combine(here, "hosts"), Path.Combine(AppContext.BaseDirectory, "hosts") })
            {
                var f = Path.Combine(dir, "Parametrus.Tekla.dll");
                if (File.Exists(f)) return f;
            }
            // tests and other tools: the build output in the repository
            for (var d = new DirectoryInfo(here); d != null; d = d.Parent)
            {
                if (!File.Exists(Path.Combine(d.FullName, "Parametrus.sln"))) continue;
                var bin = Path.Combine(d.FullName, "src", "Parametrus.Tekla", "bin");
                return Directory.Exists(bin)
                    ? Directory.GetFiles(bin, "Parametrus.Tekla.dll", SearchOption.AllDirectories).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
                    : null;
            }
            return null;
        }
    }
}

namespace Parametrus.Cli
{
    public static class Json
    {
        /// <summary>Indented, without escaping of '+', '<', umlauts etc. (files are read by people and agents).</summary>
        public static readonly System.Text.Json.JsonSerializerOptions Pretty = new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        private static readonly System.Text.Json.JsonSerializerOptions OneLine = new System.Text.Json.JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        /// <summary>Indented JSON where every object/array that fits in <paramref name="width"/> characters stays on one line
        /// (a port per line: short files that are easy to read and to search line by line).</summary>
        public static string Compact(System.Text.Json.Nodes.JsonNode node, int width = 250)
        {
            var sb = new System.Text.StringBuilder();
            Write(sb, node, 0, width);
            return sb.ToString();
        }

        private static string Flat(System.Text.Json.Nodes.JsonNode node)
        {
            switch (node)
            {
                case null: return "null";
                case System.Text.Json.Nodes.JsonObject o:
                    return "{" + string.Join(", ", o.Select(kv => System.Text.Json.JsonSerializer.Serialize(kv.Key, OneLine) + ": " + Flat(kv.Value))) + "}";
                case System.Text.Json.Nodes.JsonArray a:
                    return "[" + string.Join(", ", a.Select(Flat)) + "]";
                default:
                    return node.ToJsonString(OneLine);
            }
        }

        private static void Write(System.Text.StringBuilder sb, System.Text.Json.Nodes.JsonNode node, int depth, int width)
        {
            var flat = Flat(node);
            if (!(node is System.Text.Json.Nodes.JsonObject) && !(node is System.Text.Json.Nodes.JsonArray) || flat.Length + depth * 2 <= width && depth > 0)
            {
                sb.Append(flat);
                return;
            }
            var pad = new string(' ', (depth + 1) * 2);
            if (node is System.Text.Json.Nodes.JsonObject o)
            {
                sb.Append("{\n");
                int i = 0;
                foreach (var kv in o)
                {
                    sb.Append(pad).Append(System.Text.Json.JsonSerializer.Serialize(kv.Key, OneLine)).Append(": ");
                    Write(sb, kv.Value, depth + 1, width);
                    sb.Append(++i < o.Count ? ",\n" : "\n");
                }
                sb.Append(' ', depth * 2).Append('}');
            }
            else
            {
                var a = (System.Text.Json.Nodes.JsonArray)node;
                sb.Append("[\n");
                for (int i = 0; i < a.Count; i++)
                {
                    sb.Append(pad);
                    Write(sb, a[i], depth + 1, width);
                    sb.Append(i + 1 < a.Count ? ",\n" : "\n");
                }
                sb.Append(' ', depth * 2).Append(']');
            }
        }
    }
}
