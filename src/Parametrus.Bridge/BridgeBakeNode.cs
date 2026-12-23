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
using Parametrus.Core.Graph;

namespace Parametrus.Bridge
{
    /// <summary>Remembers which host objects (keys such as "Doc#Name") a node created, per iteration (same idea as the Tekla tracker).</summary>
    public sealed class BridgeObjectTracker
    {
        private readonly List<string> _ids = new List<string>();
        private List<string> _current = new List<string>();
        private int _cursor;

        public IReadOnlyList<string> Ids => _ids;
        public void Begin() { _cursor = 0; _current = new List<string>(); }
        public string Previous => _cursor < _ids.Count ? _ids[_cursor] : null;
        public void Record(string id) { _current.Add(id); _cursor++; }

        /// <summary>True when an earlier item of the running solution already uses this object.</summary>
        public bool UsedNow(string id) =>
            !string.IsNullOrEmpty(id) && _current.Any(c => c == id || (c != null && NamePart(c) == NamePart(id)));

        // "Doc#Name" -> "Name" (saved keys may carry another document/scene name)
        private static string NamePart(string key) { var i = key.IndexOf('#'); return i < 0 ? key : key.Substring(i + 1); }

        public List<string> End()
        {
            // never delete an object an item of this solution uses (also when the saved key has another document name)
            var stale = _ids.Skip(_cursor).Where(g => !string.IsNullOrEmpty(g) && !UsedNow(g)).ToList();
            _ids.Clear();
            _ids.AddRange(_current);
            return stale;
        }

        public void Cancel() { _cursor = 0; _current = new List<string>(); }

        /// <summary>Solution stopped half way: keep what was recorded plus the not yet visited previous objects.</summary>
        public void Partial()
        {
            var keep = _current.Concat(_ids.Skip(_cursor)).ToList();
            _ids.Clear();
            _ids.AddRange(keep);
            _cursor = 0; _current = new List<string>();
        }
        public void Clear() { _ids.Clear(); _current.Clear(); _cursor = 0; }
        public string Serialize() => string.Join(";", _ids);

        public void Deserialize(string s)
        {
            _ids.Clear();
            if (string.IsNullOrWhiteSpace(s)) return;
            _ids.AddRange(s.Split(';'));
        }
    }

    /// <summary>
    /// Everything a generic bridge node needs to know about one host: its connection and its object references.
    /// One small class per host (FreeCAD, Blender); the node classes are shared.
    /// </summary>
    public interface IBridgeBinding<TObj> where TObj : class
    {
        BridgeConnection Connection { get; }
        /// <summary>Object from a bridge answer ({"doc","name",...} or {"$obj": {...}}).</summary>
        TObj Parse(JsonNode n);
        TObj FromKey(string key);
        string KeyOf(TObj obj);
        string LabelOf(TObj obj);
        /// <summary>Starting code of the Python node.</summary>
        string PythonTemplate { get; }
        /// <summary>Version text from a ping answer.</summary>
        string Describe(JsonNode ping);
    }

    /// <summary>
    /// Base class for nodes that create host objects which follow the graph: on the next solution the same objects
    /// are updated (by key) instead of created again, surplus objects are deleted. A trailing "Run" input disables changes.
    /// The bridge command gets the previous key as "name" and answers with the object; "delete" takes {"names": [...]},
    /// "doc.recompute" refreshes the host after a solution.
    /// </summary>
    public abstract class BridgeBakeNode<TObj, TB> : Node, INodeCommands, Parametrus.Core.Nodes.IPreviewSource, Parametrus.Core.Hosting.IHostBakeNode
        where TObj : class where TB : IBridgeBinding<TObj>, new()
    {
        protected static readonly TB Binding = new TB();
        protected BridgeConnection Connection => Binding.Connection;
        protected TObj ParseObject(JsonNode answer) => Binding.Parse(answer);
        protected TObj ObjectFromKey(string key) => Binding.FromKey(key);
        protected string KeyOf(TObj obj) => Binding.KeyOf(obj);

        protected readonly BridgeObjectTracker Tracker = new BridgeObjectTracker();
        private int _runIndex;
        private bool _ranAny, _changed;
        private bool _offlineIsError;
        private string _offline;     // null = not checked in this solution, "" = connected, else the reason
        private readonly List<object> _preview = new List<object>();

        public bool DeleteOnRemove { get; set; } = true;
        public IEnumerable<object> PreviewGeometry => _preview;

        protected virtual string OutputName => "Object";

        /// <summary>Run = false deletes the objects of this node (e.g. bolt groups switched off) instead of keeping them.</summary>
        protected virtual bool DeleteWhenOff => false;

        /// <summary>Bridge command, e.g. "beam", "plate", "solid".</summary>
        protected abstract string Command { get; }
        protected abstract void DefineInputs();

        /// <summary>Arguments for the bridge command of this iteration; "name" (object to update) is added by the base class.</summary>
        protected abstract JsonObject BuildArgs(SolveAccess da);

        protected virtual object PreviewOf(SolveAccess da) => null;

        /// <summary>Outputs after the object output (index 1, 2, ...).</summary>
        protected virtual void DefineOutputs() { }

        /// <summary>The bridge answer of this iteration (for the extra outputs and warnings).</summary>
        protected virtual void Answered(SolveAccess da, JsonNode answer) { }

        /// <summary>
        /// Share identical parts (App::Link / shared mesh) for this node: null = setting of the Solution menu. Parts that
        /// get bolt holes must not be shared (one master shape for all links).
        /// </summary>
        public bool? Share { get; set; }

        protected sealed override void DefinePorts()
        {
            DefineInputs();
            _runIndex = Inputs.Count;
            AddInput<bool>("Run", "Run", DeleteWhenOff ? "Create/update objects (false = delete the objects of this node)" : "Create/update objects in FreeCAD (false = keep existing objects unchanged)", Access.Item, true);
            AddOutput<TObj>(OutputName, "O", Connection.AppName + " objects");
            DefineOutputs();
        }

        protected override void BeforeSolve()
        {
            _preview.Clear();
            Tracker.Begin();
            _ranAny = _changed = false;
            _offline = null;
        }

        protected override void Solve(SolveAccess da)
        {
            try { var pg = PreviewOf(da); if (pg != null) _preview.Add(pg); } catch { /* preview only */ }
            var prev = Tracker.Previous;
            if (!da.GetOrDefault(_runIndex, true))
            {
                if (DeleteWhenOff && !string.IsNullOrEmpty(prev) && Connection.IsConnected)
                {
                    // not recorded: AfterSolve deletes the object of this item
                    _ranAny = true;
                    return;
                }
                Tracker.Record(prev);
                if (!string.IsNullOrEmpty(prev)) da.Set(0, ObjectFromKey(prev));
                return;
            }
            // checked once per solution: an unreachable host costs a connect timeout per check
            if (_offline == null)
            {
                _offlineIsError = Connection.IsConnected;
                _offline = !_offlineIsError ? $"Not connected to {Connection.AppName} – preview only, nothing created. {Connection.LastError}"
                    : Connection.VersionProblem ?? "";
            }
            if (_offline.Length > 0)
            {
                // keep the remembered objects and go on with the next item, so the preview shows all of them
                Tracker.Record(prev);
                if (_offlineIsError) da.Error(_offline); else da.Warn(_offline);
                return;
            }
            _ranAny = true;
            JsonObject args;
            try { args = BuildArgs(da); }
            catch { Tracker.Record(prev); throw; }
            // the host reuses names: the object made for an earlier item may carry the name remembered for this one
            if (!string.IsNullOrEmpty(prev) && !Tracker.UsedNow(prev)) args["name"] = prev;
            args["owner"] = Owner;
            args["group"] = Graph?.Host != null ? Graph.Host.DisplayName + " – " + DisplayName : DisplayName;     // folder of this node's parts in the model tree
            if (!args.ContainsKey("share")) args["share"] = Share ?? BridgeSettings.ShareIdentical;
            TObj obj;
            JsonNode answer;
            try { answer = Connection.Call(Command, args); obj = ParseObject(answer); }
            catch (BridgeException ex)
            {
                Tracker.Record(prev);
                da.Error(Connection.AppName + ": " + ex.Message);
                return;
            }
            _changed = true;
            Tracker.Record(KeyOf(obj));
            da.Set(0, obj);
            Answered(da, answer);
        }

        protected override void AfterSolve()
        {
            if (!_ranAny) { Tracker.Cancel(); return; }
            if (SolveControl.CancelRequested) { Tracker.Partial(); return; }   // no deleting: the rest was not visited
            var stale = Tracker.End();
            try
            {
                if (stale.Count > 0) { Delete(stale); _changed = true; }
                if (_changed) Connection.Recompute();
            }
            catch (Exception) { /* reported by the next solution */ }
        }

        private void Delete(IEnumerable<string> keys) =>
            Connection.Call("delete", new JsonObject { ["names"] = new JsonArray(keys.Select(k => (JsonNode)k).ToArray()), ["owner"] = Owner });

        /// <summary>
        /// Tag of this node on its host objects. The host reuses object names (and a saved graph remembers the names of
        /// another session's document), so the bridge only updates or deletes a remembered object carrying this tag.
        /// Inside a custom node the ids of the enclosing instances are added: the inner nodes of every instance of the same
        /// definition have the same ids, but each instance owns its own objects.
        /// </summary>
        protected string Owner
        {
            get
            {
                var s = Id.ToString("N");
                for (var host = Graph?.Host; host != null; host = host.Graph?.Host) s += "." + host.Id.ToString("N").Substring(0, 12);
                return s;
            }
        }

        public void DeleteCreatedObjects()
        {
            if (!Connection.IsConnected) return;
            if (Tracker.Ids.Count > 0) Delete(Tracker.Ids.Where(i => !string.IsNullOrEmpty(i)));
            Tracker.Clear();
            Connection.Recompute();
        }

        /// <summary>The objects stay, but no longer belong to this node: neither it nor the lock for agents counts them as made by the graph.</summary>
        public void ReleaseObjects()
        {
            var names = Tracker.Ids.Where(i => !string.IsNullOrEmpty(i)).ToList();
            Tracker.Clear();
            try
            {
                if (names.Count > 0 && Connection.IsConnected)
                    Connection.Call("model.release", new JsonObject { ["names"] = new JsonArray(names.Select(k => (JsonNode)k).ToArray()), ["owner"] = Owner });
            }
            catch (BridgeException) { /* document closed or older bridge: the objects keep their tag */ }
        }
        public override void OnDuplicated() => Tracker.Clear();

        public IEnumerable<NodeCommand> GetCommands()
        {
            var app = Connection.AppName;
            yield return new NodeCommand($"Delete created {app} objects ({Tracker.Ids.Count})", DeleteCreatedObjects, $"Deletes all objects this node created in {app}.");
            yield return new NodeCommand($"Release {app} objects", ReleaseObjects, "Objects stay but are no longer updated by this node.");
            yield return new NodeCommand(DeleteOnRemove ? "Keep objects when node is deleted" : "Delete objects when node is deleted", () => DeleteOnRemove = !DeleteOnRemove);
            yield return new NodeCommand(Share == null ? "Share identical parts: as in Solution menu (click: never)" : Share == false ? "Share identical parts: never (click: always)" : "Share identical parts: always (click: as in Solution menu)",
                () => { Share = Share == null ? false : Share == false ? (bool?)true : null; ExpireAndRequestSolve(); },
                "Identical parts of this node use one shared shape. Switch off for parts that get bolt holes.");
        }

        public override void OnRemoved(NodeGraph graph)
        {
            try { if (DeleteOnRemove) DeleteCreatedObjects(); else ReleaseObjects(); } catch { /* host not available */ }
        }

        public override void WriteState(IDictionary<string, string> state)
        {
            state["objects"] = Tracker.Serialize();
            state["deleteOnRemove"] = DeleteOnRemove ? "1" : "0";
            if (Share != null) state["share"] = Share.Value ? "1" : "0";
        }

        public override void ReadState(IReadOnlyDictionary<string, string> state)
        {
            if (state.TryGetValue("objects", out var s)) Tracker.Deserialize(s);
            if (state.TryGetValue("deleteOnRemove", out var d)) DeleteOnRemove = d == "1";
            Share = state.TryGetValue("share", out var sh) ? sh == "1" : (bool?)null;
        }
    }
}
