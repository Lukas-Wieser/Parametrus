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
using TSM = Tekla.Structures.Model;

namespace Parametrus.Tekla
{
    /// <summary>
    /// Remembers which Tekla objects a node created, per iteration. On the next solution the same objects
    /// are modified instead of inserted again; surplus objects are deleted.
    /// </summary>
    public sealed class ObjectTracker
    {
        private readonly List<Guid> _ids = new List<Guid>();
        private List<Guid> _current = new List<Guid>();
        private int _cursor;

        public IReadOnlyList<Guid> Ids => _ids;

        public void Begin()
        {
            _cursor = 0;
            _current = new List<Guid>();
        }

        /// <summary>The object created in the same iteration of the previous solution (or Guid.Empty).</summary>
        public Guid Previous => _cursor < _ids.Count ? _ids[_cursor] : Guid.Empty;

        public void Record(Guid id)
        {
            _current.Add(id);
            _cursor++;
        }

        /// <summary>Ends the solution. Returns ids that are no longer produced.</summary>
        public List<Guid> End()
        {
            var stale = _ids.Skip(_cursor).Where(g => g != Guid.Empty && !_current.Contains(g)).ToList();
            _ids.Clear();
            _ids.AddRange(_current);
            return stale;
        }

        /// <summary>Keeps the previous list (used when the node did not run).</summary>
        public void Cancel() { _cursor = 0; _current = new List<Guid>(); }

        public void Clear() { _ids.Clear(); _current.Clear(); _cursor = 0; }

        public string Serialize() => string.Join(";", _ids);

        public void Deserialize(string s)
        {
            _ids.Clear();
            if (string.IsNullOrWhiteSpace(s)) return;
            foreach (var p in s.Split(';')) _ids.Add(Guid.TryParse(p, out var g) ? g : Guid.Empty);
        }
    }

    /// <summary>
    /// User attribute that marks an object as made by a graph, also when that graph is not open: the direct model tools of an
    /// agent leave such objects alone. The value is the object's own GUID, so a copy made in Tekla (which takes the attribute
    /// along) does not count as made by the graph.
    /// </summary>
    internal static class GraphMarker
    {
        public const string Name = "PRMTRS_GRAPH";

        public static void Set(TSM.ModelObject o)
        {
            if (!IsSet(o)) o.SetUserProperty(Name, o.Identifier.GUID.ToString());
        }

        public static void Clear(TSM.ModelObject o)
        {
            if (o != null && IsSet(o)) o.SetUserProperty(Name, "");
        }

        public static bool IsSet(TSM.ModelObject o)
        {
            var v = "";
            return o.GetUserProperty(Name, ref v) && Guid.TryParse(v, out var g) && g == o.Identifier.GUID;
        }
    }

    /// <summary>
    /// Base class for nodes that create Tekla model objects ("live" objects that follow the graph).
    /// A trailing "Run" input disables changes; while false, previously created objects stay untouched.
    /// </summary>
    public abstract class TeklaBakeNode<T> : Node, INodeCommands, Parametrus.Core.Nodes.IPreviewSource, Parametrus.Core.Hosting.IHostBakeNode, Parametrus.Core.Modeling.IOwnsModelObjects where T : TSM.ModelObject
    {
        protected readonly ObjectTracker Tracker = new ObjectTracker();
        private int _runIndex;
        private bool _ranAny;
        private bool _changed;
        private IDisposable _cs;

        /// <summary>Delete created objects when the node is removed from the graph.</summary>
        public bool DeleteOnRemove { get; set; } = true;

        protected sealed override void DefinePorts()
        {
            DefineInputs();
            _runIndex = Inputs.Count;
            AddInput<bool>("Run", "Run", "Create/update objects in Tekla (false = keep existing objects unchanged)", Access.Item, true);
            AddOutput<T>(OutputName, "O", "Tekla objects");
            DefineExtraOutputs();
        }

        protected virtual string OutputName => "Object";
        protected abstract void DefineInputs();
        protected virtual void DefineExtraOutputs() { }

        /// <summary>Creates a new object or fills <paramref name="existing"/> (never inserted/modified here).</summary>
        protected abstract T Build(SolveAccess da, T existing);

        /// <summary>Run = false deletes the object of this iteration instead of keeping it (e.g. bolt groups).</summary>
        protected virtual bool DeleteWhenOff => false;

        /// <summary>
        /// Work plane for <see cref="Build"/> and insert/modify (null = global coordinates). Called in global coordinates;
        /// needed where Tekla takes a direction from the work plane, e.g. the bolt axis of a bolt group.
        /// </summary>
        protected virtual TSM.TransformationPlane WorkPlane(SolveAccess da) => null;

        /// <summary>Called after insert/modify, e.g. to set user attributes or extra outputs.</summary>
        protected virtual void AfterWrite(SolveAccess da, T obj) { }

        private readonly List<object> _preview = new List<object>();
        public IEnumerable<object> PreviewGeometry => _preview;

        /// <summary>Geometry shown in the 3D preview for the current iteration (also when Run is off or Tekla is not connected).</summary>
        protected virtual object PreviewOf(SolveAccess da) => null;

        protected override void BeforeSolve()
        {
            _preview.Clear();
            Tracker.Begin();
            _ranAny = false;
            _changed = false;
            if (TeklaContext.IsConnected) _cs = TeklaContext.GlobalCoordinates();
        }

        protected override void Solve(SolveAccess da)
        {
            try { var pg = PreviewOf(da); if (pg != null) _preview.Add(pg); } catch { /* preview only */ }
            if (!TeklaContext.IsConnected) throw new InvalidOperationException("Not connected to Tekla Structures.");
            var prevId = Tracker.Previous;
            T existing = prevId == Guid.Empty ? null : TeklaContext.Select(prevId) as T;

            if (!da.GetOrDefault(_runIndex, true))
            {
                if (DeleteWhenOff)
                {
                    // e.g. bolt groups: switched off = gone (with their holes)
                    if (existing != null) { existing.Delete(); _changed = true; }
                    Tracker.Record(Guid.Empty);
                    _ranAny = true;
                    return;
                }
                Tracker.Record(existing?.Identifier.GUID ?? prevId);
                if (existing != null) da.Set(0, existing);
                return;
            }

            _ranAny = true;
            T obj;
            bool ok;
            IDisposable plane = null;
            try
            {
                try
                {
                    var wp = WorkPlane(da);
                    if (wp != null) plane = TeklaContext.UsePlane(wp);
                    obj = Build(da, existing);
                }
                catch
                {
                    Tracker.Record(prevId); // keep tracking the old object
                    throw;
                }

                if (existing != null && ReferenceEquals(obj, existing)) ok = obj.Modify();
                else
                {
                    if (existing != null) existing.Delete();
                    ok = obj.Insert();
                }
            }
            finally { plane?.Dispose(); }
            if (!ok)
            {
                Tracker.Record(Guid.Empty);
                da.Error($"Tekla could not {(ReferenceEquals(obj, existing) ? "modify" : "insert")} the {typeof(T).Name}. Check profile/material/inputs.");
                return;
            }
            _changed = true;
            Tracker.Record(obj.Identifier.GUID);
            GraphMarker.Set(obj);
            AfterWrite(da, obj);
            da.Set(0, obj);
        }

        protected override void AfterSolve()
        {
            try
            {
                if (_ranAny)
                {
                    foreach (var g in Tracker.End())
                    {
                        TeklaContext.Select(g)?.Delete();
                        _changed = true;
                    }
                }
                else Tracker.Cancel();
                if (_changed) TeklaContext.Model.CommitChanges();
            }
            finally
            {
                _cs?.Dispose();
                _cs = null;
            }
        }

        /// <summary>Deletes every object created by this node.</summary>
        public void DeleteCreatedObjects()
        {
            if (!TeklaContext.IsConnected) return;
            foreach (var g in Tracker.Ids) TeklaContext.Select(g)?.Delete();
            Tracker.Clear();
            TeklaContext.Model.CommitChanges();
        }

        /// <summary>Forgets the created objects; they stay in the model and are no longer updated.</summary>
        public void ReleaseObjects()
        {
            var ids = Tracker.Ids.Where(g => g != Guid.Empty).ToList();
            Tracker.Clear();
            if (ids.Count == 0 || !TeklaContext.IsConnected) return;
            foreach (var g in ids) GraphMarker.Clear(TeklaContext.Select(g));
            TeklaContext.Model.CommitChanges();
        }

        public IEnumerable<KeyValuePair<string, string>> ModelObjects =>
            Tracker.Ids.Where(g => g != Guid.Empty).Select(g => new KeyValuePair<string, string>("Tekla", g.ToString()));

        public override void OnDuplicated() => Tracker.Clear();

        public IEnumerable<NodeCommand> GetCommands()
        {
            yield return new NodeCommand($"Delete created Tekla objects ({Tracker.Ids.Count})", DeleteCreatedObjects, "Deletes all objects this node created in the model.");
            yield return new NodeCommand("Release Tekla objects", ReleaseObjects, "Objects stay in the model but are no longer updated by this node.");
            yield return new NodeCommand(DeleteOnRemove ? "Keep objects when node is deleted" : "Delete objects when node is deleted", () => DeleteOnRemove = !DeleteOnRemove);
        }

        public override void OnRemoved(NodeGraph graph)
        {
            try { if (DeleteOnRemove) DeleteCreatedObjects(); else ReleaseObjects(); } catch { /* Tekla not available */ }
        }

        public override void WriteState(IDictionary<string, string> state)
        {
            state["objects"] = Tracker.Serialize();
            state["deleteOnRemove"] = DeleteOnRemove ? "1" : "0";
        }

        public override void ReadState(IReadOnlyDictionary<string, string> state)
        {
            if (state.TryGetValue("objects", out var s)) Tracker.Deserialize(s);
            if (state.TryGetValue("deleteOnRemove", out var d)) DeleteOnRemove = d == "1";
        }
    }
}
