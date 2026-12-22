// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

namespace Parametrus.Core.Graph
{
    /// <summary>Declares the identity of a node type. The <see cref="Id"/> is stored in files and must never change.</summary>
    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public sealed class NodeAttribute : Attribute
    {
        public NodeAttribute(string id, string name, string category, string subcategory = "")
        {
            Id = id; Name = name; Category = category; Subcategory = subcategory;
        }

        public string Id { get; }
        public string Name { get; }
        public string Category { get; }
        public string Subcategory { get; }
        public string Description { get; set; } = "";
        /// <summary>Additional search keywords, separated by spaces.</summary>
        public string Keywords { get; set; } = "";
        /// <summary>Hide from the library (obsolete nodes kept for loading old files).</summary>
        public bool Hidden { get; set; }
    }

    public sealed class NodeInfo
    {
        public string Id { get; internal set; }
        public string Name { get; internal set; }
        public string Category { get; internal set; }
        public string Subcategory { get; internal set; }
        public string Description { get; internal set; }
        public string Keywords { get; internal set; }
        public bool Hidden { get; internal set; }
        public Type Type { get; internal set; }
        public string Library { get; internal set; }

        public bool Matches(string search)
        {
            if (string.IsNullOrWhiteSpace(search)) return true;
            var hay = $"{Name} {Category} {Subcategory} {Keywords} {Id}".ToLowerInvariant();
            return search.ToLowerInvariant().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).All(hay.Contains);
        }

        public override string ToString() => $"{Category}/{Subcategory}/{Name}";
    }

    /// <summary>Entry point of a node library assembly. Called once when the assembly is registered.</summary>
    public interface INodeLibrary
    {
        string Name { get; }
        /// <summary>Register converters, formatters, ...</summary>
        void Initialize();
    }

    /// <summary>
    /// Optional part of an <see cref="INodeLibrary"/>: icons of its nodes, so plugins ship their symbols themselves.
    /// Node id -> definition on a 16x16 grid: "s:path" (stroked), "f:path" (filled), "sf:stroke|fill" or "t:text".
    /// </summary>
    public interface INodeIconProvider
    {
        IReadOnlyDictionary<string, string> Icons { get; }
    }

    public static class NodeRegistry
    {
        private static readonly ConcurrentDictionary<string, string> _icons = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Icon definition contributed by a library, or null (see <see cref="INodeIconProvider"/>).</summary>
        public static string IconOf(string id) => id != null && _icons.TryGetValue(id, out var d) ? d : null;

        private static readonly ConcurrentDictionary<Type, NodeInfo> _byType = new ConcurrentDictionary<Type, NodeInfo>();
        private static readonly ConcurrentDictionary<string, NodeInfo> _byId = new ConcurrentDictionary<string, NodeInfo>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<Assembly> _assemblies = new HashSet<Assembly>();
        private static readonly List<string> _loadErrors = new List<string>();

        private static readonly List<IProjectSettingsProvider> _settingsProviders = new List<IProjectSettingsProvider>();
        /// <summary>Libraries that contribute a project settings dialog.</summary>
        public static IReadOnlyList<IProjectSettingsProvider> SettingsProviders { get { lock (_settingsProviders) return _settingsProviders.ToList(); } }

        public static IReadOnlyCollection<NodeInfo> All => _byId.Values.ToList();
        public static IReadOnlyList<string> LoadErrors => _loadErrors;

        public static NodeInfo InfoFor(Type t)
        {
            return _byType.GetOrAdd(t, type =>
            {
                var a = type.GetCustomAttribute<NodeAttribute>();
                return a == null
                    ? new NodeInfo { Id = type.FullName, Name = type.Name, Category = "Misc", Subcategory = "", Description = "", Keywords = "", Type = type, Library = type.Assembly.GetName().Name }
                    : new NodeInfo { Id = a.Id, Name = a.Name, Category = a.Category, Subcategory = a.Subcategory, Description = a.Description, Keywords = a.Keywords, Hidden = a.Hidden, Type = type, Library = type.Assembly.GetName().Name };
            });
        }

        /// <summary>Registers all node types and libraries of an assembly.</summary>
        public static void Register(Assembly assembly)
        {
            lock (_assemblies)
            {
                if (!_assemblies.Add(assembly)) return;
            }
            Type[] types;
            try { types = assembly.GetTypes(); }
            catch (ReflectionTypeLoadException ex)
            {
                types = ex.Types.Where(t => t != null).ToArray();
                lock (_loadErrors) _loadErrors.Add($"{assembly.GetName().Name}: {ex.LoaderExceptions.FirstOrDefault()?.Message}");
            }

            foreach (var t in types.Where(t => typeof(INodeLibrary).IsAssignableFrom(t) && !t.IsAbstract && t.GetConstructor(Type.EmptyTypes) != null))
            {
                try
                {
                    var lib = (INodeLibrary)Activator.CreateInstance(t);
                    lib.Initialize();
                    if (lib is IProjectSettingsProvider sp) lock (_settingsProviders) _settingsProviders.Add(sp);
                    if (lib is INodeIconProvider ip)
                        foreach (var kv in ip.Icons) _icons[kv.Key] = kv.Value;
                }
                catch (Exception ex) { lock (_loadErrors) _loadErrors.Add($"{t.FullName}: {ex.Message}"); }
            }

            foreach (var t in types.Where(t => typeof(Node).IsAssignableFrom(t) && !t.IsAbstract && t.GetCustomAttribute<NodeAttribute>() != null))
            {
                var info = InfoFor(t);
                if (_byId.TryGetValue(info.Id, out var existing) && existing.Type != t)
                {
                    lock (_loadErrors) _loadErrors.Add($"Duplicate node id '{info.Id}' ({existing.Type.FullName} / {t.FullName}).");
                    continue;
                }
                _byId[info.Id] = info;
            }
            Parametrus.Core.Hosting.HostNodes.Rebuild();     // several hosts: multi-host nodes for the newly registered ones
        }

        /// <summary>Loads and registers every assembly in <paramref name="directory"/> matching the pattern.</summary>
        public static void LoadFrom(string directory, string pattern = "Parametrus.*.dll")
        {
            if (!Directory.Exists(directory)) return;
            foreach (var file in Directory.GetFiles(directory, pattern))
            {
                try { Register(Assembly.LoadFrom(file)); }
                catch (Exception ex) { lock (_loadErrors) _loadErrors.Add($"{Path.GetFileName(file)}: {ex.Message}"); }
            }
        }

        private static readonly ConcurrentDictionary<string, Func<Node>> _factories = new ConcurrentDictionary<string, Func<Node>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Registers a node that is created by a factory instead of its own type (e.g. user components).</summary>
        public static void RegisterFactory(NodeInfo info, Func<Node> factory)
        {
            _byId[info.Id] = info;
            _factories[info.Id] = factory;
            Changed?.Invoke(null, EventArgs.Empty);
        }

        public static void Unregister(string id)
        {
            _byId.TryRemove(id, out _);
            _factories.TryRemove(id, out _);
            Changed?.Invoke(null, EventArgs.Empty);
        }

        /// <summary>Raised when factory nodes were added or removed.</summary>
        public static event EventHandler Changed;

        public static NodeInfo Find(string id) => id != null && _byId.TryGetValue(id, out var i) ? i : null;

        public static Node Create(string id)
        {
            var info = Find(id) ?? throw new KeyNotFoundException($"Unknown node type '{id}'.");
            if (_factories.TryGetValue(info.Id, out var f)) return f();
            return (Node)Activator.CreateInstance(info.Type);
        }

        public static IEnumerable<NodeInfo> Search(string text) =>
            All.Where(i => !i.Hidden && i.Matches(text)).OrderBy(i => i.Category).ThenBy(i => i.Subcategory).ThenBy(i => i.Name);
    }
}
