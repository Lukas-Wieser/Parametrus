// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Parametrus.Core.Graph;
using Parametrus.Core.Nodes;

namespace Parametrus.Core.Hosting
{
    /// <summary>
    /// One bake node (Beam, Column, Plate, ...) for several host programs at once. It holds the node of every active host
    /// (same ports, see <see cref="HostNodes"/>), gives each of them the same inputs and lets the hosts work at the same
    /// time. Every host keeps its own object tracking. The target hosts are chosen per node (default: every connected host).
    /// The object output carries a <see cref="HostObjects"/> with one object per host.
    /// </summary>
    public sealed class MultiHostNode : Node, INodeCommands, IPreviewSource, Modeling.IOwnsModelObjects
    {
        [ThreadStatic] private static HostNodes.MultiGroup _pending;

        internal static Node Create(HostNodes.MultiGroup group)
        {
            _pending = group;
            try { return new MultiHostNode(); }
            finally { _pending = null; }
        }

        private readonly HostNodes.MultiGroup _group;
        private readonly Dictionary<string, Node> _inner = new Dictionary<string, Node>();      // by host prefix
        private readonly Dictionary<string, string> _foreign = new Dictionary<string, string>(); // saved state of hosts not active now
        private HashSet<string> _targets;             // null = every connected host
        private List<string> _running = new List<string>();
        private Dictionary<string, Lane> _lanes = new Dictionary<string, Lane>();
        private int _outputCount;

        private MultiHostNode()
        {
            _group = _pending;
            Info = NodeRegistry.Find(_group.Id) ?? Info;
        }

        /// <summary>The node id the file was saved with (to give old single-host state to the right host).</summary>
        public string LoadedAs
        {
            get => _loadedAs;
            set
            {
                _loadedAs = value;
                // file saved with the node of one host (not a multi node) and several hosts active now: only that host's button is on
                var h = value == null || value.StartsWith("multi.", StringComparison.OrdinalIgnoreCase) ? null : Hosts.ForId(value);
                if (h != null && Hosts.Active.Count > 1 && _group.MemberFor(h) != null) _targets = new HashSet<string>(new[] { h.NodeIdPrefix }, StringComparer.OrdinalIgnoreCase);
            }
        }
        private string _loadedAs;

        public bool IncludeInRunAll => true;

        protected override void DefinePorts()
        {
            var group = _pending;
            var template = group.Members.Where(m => NodeRegistry.Find(m) != null)
                .OrderBy(m => Hosts.ForId(m) == null ? 1 : Hosts.Active.ToList().IndexOf(Hosts.ForId(m)))
                .Select(NodeRegistry.Create).FirstOrDefault();
            if (template == null) return;
            foreach (var p in template.Inputs)
            {
                var c = CreateInput(p.DataType, p.Name, p.NickName, p.Description, p.Access, p.DefaultValue, p.Optional);
                c.IsSetting = p.IsSetting;
                Inputs.Add(c);
            }
            for (int i = 0; i < template.Outputs.Count; i++)
            {
                var p = template.Outputs[i];
                AddOutput(i == 0 ? typeof(object) : p.DataType, p.Name, p.NickName, i == 0 ? p.Description.Replace(" objects", "") + " objects of every target host" : p.Description, p.Access);
            }
            _outputCount = Outputs.Count;
        }

        // ------------------------------------------------------------------ targets

        /// <summary>Hosts of this node's group that are active (a node of the host exists), in priority order.</summary>
        public IReadOnlyList<IHostAdapter> AvailableHosts =>
            Hosts.Active.Where(h => _group.MemberFor(h) != null).ToList();

        /// <summary>The chosen target prefixes, or null = every connected host.</summary>
        public IReadOnlyCollection<string> Targets => _targets;

        public void SetTargets(IEnumerable<string> prefixes)
        {
            _targets = prefixes == null ? null : new HashSet<string>(prefixes, StringComparer.OrdinalIgnoreCase);
            ExpireAndRequestSolve();
        }

        public bool IsTarget(IHostAdapter h) => _targets == null || _targets.Contains(h.NodeIdPrefix);

        /// <summary>State of the host buttons: no node for the host / host not active (grey), off, on.</summary>
        public enum ToggleState { Unavailable, Off, On }

        /// <summary>One button per known host program (Tekla, FreeCAD, Blender), in a fixed order.</summary>
        public IReadOnlyList<(string Prefix, string Name, ToggleState State, string Tip)> HostToggles()
        {
            var list = new List<(string, string, ToggleState, string)>();
            var all = HostNodes.KnownHosts.ToList();
            foreach (var h in Hosts.Active)       // hosts of plugins / tests that are not one of the three standard hosts
                if (!all.Any(k => string.Equals(k.Key, h.NodeIdPrefix, StringComparison.OrdinalIgnoreCase))) all.Add(new KeyValuePair<string, string>(h.NodeIdPrefix, h.Name));
            foreach (var pre in _group.Prefixes)
                if (!all.Any(k => string.Equals(k.Key, pre, StringComparison.OrdinalIgnoreCase))) all.Add(new KeyValuePair<string, string>(pre, pre.TrimEnd('.')));
            foreach (var kv in all)
            {
                bool inGroup = _group.Members.Any(m => m.StartsWith(kv.Key, StringComparison.OrdinalIgnoreCase));
                var host = AvailableHosts.FirstOrDefault(h => string.Equals(h.NodeIdPrefix, kv.Key, StringComparison.OrdinalIgnoreCase));
                if (!inGroup) list.Add((kv.Key, kv.Value, ToggleState.Unavailable, kv.Value + " does not have this node."));
                else if (host == null) list.Add((kv.Key, kv.Value, ToggleState.Unavailable, kv.Value + " is not active (Solution > Host programs)."));
                else list.Add((kv.Key, kv.Value, IsTarget(host) ? ToggleState.On : ToggleState.Off, (IsTarget(host) ? "Creating objects in " : "Not creating objects in ") + kv.Value + " (click to switch)."));
            }
            return list;
        }

        /// <summary>Switches one host button; false when the host is not available for this node.</summary>
        public bool ToggleHost(string prefix)
        {
            var host = AvailableHosts.FirstOrDefault(h => string.Equals(h.NodeIdPrefix, prefix, StringComparison.OrdinalIgnoreCase));
            if (host == null) return false;
            var set = new HashSet<string>(AvailableHosts.Where(IsTarget).Select(x => x.NodeIdPrefix), StringComparer.OrdinalIgnoreCase);
            if (!set.Remove(host.NodeIdPrefix)) set.Add(host.NodeIdPrefix);
            SetTargets(set);
            return true;
        }

        private Node InnerFor(IHostAdapter host)
        {
            if (_inner.TryGetValue(host.NodeIdPrefix, out var n)) return n;
            var id = _group.MemberFor(host);
            if (id == null) return null;
            n = NodeRegistry.Create(id);
            n.Id = Id;                    // the owner tag of the objects: one per host program, so the same id is fine
            n.Graph = Graph;
            n.Label = Label;
            if (_foreign.TryGetValue(host.NodeIdPrefix, out _) || _foreign.Keys.Any(k => k.StartsWith(host.NodeIdPrefix + "\n", StringComparison.Ordinal)))
            {
                var st = new Dictionary<string, string>();
                foreach (var kv in _foreign.Where(k => k.Key.StartsWith(host.NodeIdPrefix + "\n", StringComparison.Ordinal)).ToList())
                {
                    st[kv.Key.Substring(host.NodeIdPrefix.Length + 1)] = kv.Value;
                    _foreign.Remove(kv.Key);
                }
                try { n.ReadState(st); } catch { /* state of an older version */ }
            }
            // wire the persistent values of the inputs (inner nodes only read the values passed in the solve access)
            _inner[host.NodeIdPrefix] = n;
            return n;
        }

        private List<IHostAdapter> ChooseTargets()
        {
            var avail = AvailableHosts;
            var chosen = avail.Where(h => IsTarget(h)).ToList();
            if (_targets == null)
            {
                var connected = chosen.Where(h => { try { return h.CheckConnection(out _); } catch { return false; } }).ToList();
                if (connected.Count == 0) { AddMessage(MessageLevel.Warning, "No host program is connected – preview only, nothing created."); return chosen.Take(1).ToList(); }
                return connected;
            }
            if (chosen.Count == 0) AddMessage(MessageLevel.Warning, "No target host selected (right click > Targets).");
            return chosen;
        }

        // ------------------------------------------------------------------ solving

        private sealed class Lane : IDisposable
        {
            private readonly BlockingCollection<Action> _q = new BlockingCollection<Action>();
            private readonly Thread _t;
            public Lane(SolveControl.Fork fork, string name)
            {
                _t = new Thread(() =>
                {
                    using (SolveControl.Adopt(fork))
                        foreach (var a in _q.GetConsumingEnumerable()) a();
                }) { IsBackground = true, Name = "Parametrus host " + name };
                _t.Start();
            }
            public Task Post(Action a)
            {
                var tcs = new TaskCompletionSource<bool>();
                _q.Add(() => { try { a(); tcs.SetResult(true); } catch (Exception ex) { tcs.SetException(ex); } });
                return tcs.Task;
            }
            public void Dispose() { _q.CompleteAdding(); }
        }

        /// <summary>Runs one action per running host, each on that host's own thread (all at the same time), and waits.</summary>
        private Dictionary<string, Exception> RunOnLanes(Action<string, Node> action)
        {
            var errors = new Dictionary<string, Exception>();
            var prefixes = _running.ToList();
            if (prefixes.Count == 1 && !_lanes.ContainsKey(prefixes[0]))
            {
                try { action(prefixes[0], _inner[prefixes[0]]); } catch (SolveCancelledException) { throw; } catch (Exception ex) { errors[prefixes[0]] = ex; }
                return errors;
            }
            var tasks = prefixes.ToDictionary(p => p, p => _lanes[p].Post(() => action(p, _inner[p])));
            SolveControl.Run(() => { try { Task.WaitAll(tasks.Values.ToArray()); } catch (AggregateException) { } return 0; });
            foreach (var kv in tasks)
                if (kv.Value.IsFaulted) errors[kv.Key] = kv.Value.Exception.InnerException;
            var cancelled = errors.Values.OfType<SolveCancelledException>().FirstOrDefault();
            if (cancelled != null) throw cancelled;
            return errors;
        }

        private void Report(string prefix, Exception ex)
        {
            if (ex is SkipIterationException) return;
            AddMessage(MessageLevel.Error, HostName(prefix) + ": " + ex.Message);
        }

        private static string HostName(string prefix) => Hosts.ByPrefix(prefix)?.Name ?? prefix.TrimEnd('.');

        private void CollectMessages()
        {
            foreach (var kv in _inner.Where(k => _running.Contains(k.Key)))
            {
                foreach (var m in kv.Value.Messages) AddMessage(m.Level, HostName(kv.Key) + ": " + m.Text);
                kv.Value.ClearMessages();
            }
        }

        protected override void BeforeSolve()
        {
            DisposeLanes();
            _running = new List<string>();
            foreach (var h in ChooseTargets())
            {
                var n = InnerFor(h);
                if (n == null || n.Inputs.Count != Inputs.Count) { AddMessage(MessageLevel.Error, h.Name + ": the node does not have the same ports."); continue; }
                n.Graph = Graph; n.Label = Label; n.ClearMessages();
                _running.Add(h.NodeIdPrefix);
            }
            if (_running.Count > 1)
            {
                var fork = SolveControl.Capture();
                foreach (var p in _running) _lanes[p] = new Lane(fork, p);
            }
            var errors = RunOnLanes((p, n) => n.InvokeBeforeSolve());
            foreach (var kv in errors) { Report(kv.Key, kv.Value); _running.Remove(kv.Key); }
        }

        protected override void Solve(SolveAccess da)
        {
            if (_running.Count == 0) throw new SkipIterationException("No target host.", MessageLevel.Warning);
            var results = new Dictionary<string, SolveAccess>();
            foreach (var p in _running)
            {
                var ida = new SolveAccess(_inner[p]) { Iteration = da.Iteration, ItemIteration = da.ItemIteration, Path = da.Path };
                Array.Copy(da.InputValues, ida.InputValues, Math.Min(da.InputValues.Length, ida.InputValues.Length));
                results[p] = ida;
            }
            var errors = RunOnLanes((p, n) => n.InvokeSolve(results[p]));
            CollectMessages();
            foreach (var kv in errors) Report(kv.Key, kv.Value);
            if (errors.Count == _running.Count && errors.Values.All(e => e is SkipIterationException))
                throw errors.Values.First();

            var objects = new List<KeyValuePair<string, object>>();
            bool readsFirst = _running.All(p => _inner[p] is IHostReadsFirst);
            foreach (var p in _running.Where(p => !errors.ContainsKey(p)))
                if (results[p].OutputSet[0] && results[p].OutputValues[0] != null)
                    objects.Add(new KeyValuePair<string, object>(p, results[p].OutputValues[0]));
            if (objects.Count > 0) da.Set(0, readsFirst ? objects[0].Value : new HostObjects(objects));
            for (int o = 1; o < _outputCount && o < da.OutputValues.Length; o++)
            {
                var src = _running.Where(p => !errors.ContainsKey(p)).Select(p => results[p]).FirstOrDefault(r => o < r.OutputSet.Length && r.OutputSet[o]);
                if (src != null) da.Set(o, src.OutputValues[o]);
            }
        }

        protected override void AfterSolve()
        {
            try
            {
                var errors = RunOnLanes((p, n) => n.InvokeAfterSolve());
                CollectMessages();
                foreach (var kv in errors) Report(kv.Key, kv.Value);
            }
            finally { DisposeLanes(); }
        }

        private void DisposeLanes()
        {
            foreach (var l in _lanes.Values) l.Dispose();
            _lanes = new Dictionary<string, Lane>();
        }

        // ------------------------------------------------------------------ preview, commands, state

        public IEnumerable<object> PreviewGeometry =>
            _inner.Where(k => _running.Contains(k.Key)).Select(k => k.Value).OfType<IPreviewSource>().Select(p => p.PreviewGeometry).FirstOrDefault(g => g != null) ?? Enumerable.Empty<object>();

        public IEnumerable<NodeCommand> GetCommands()
        {
            foreach (var h in AvailableHosts)
            {
                var host = h;
                var on = IsTarget(host);
                yield return new NodeCommand((on ? "✓ " : "   ") + "Target: " + host.Name, () =>
                {
                    var set = new HashSet<string>(_targets ?? (IEnumerable<string>)AvailableHosts.Where(x => HostConnected(x)).Select(x => x.NodeIdPrefix));
                    if (!set.Remove(host.NodeIdPrefix)) set.Add(host.NodeIdPrefix);
                    SetTargets(set);
                }, "Create/update this node's objects in " + host.Name + ".");
            }
            if (_targets != null)
                yield return new NodeCommand("Targets: all connected hosts", () => SetTargets(null), "Default: every host that is connected when the solution runs.");
            foreach (var h in AvailableHosts)
                if (InnerFor(h) is INodeCommands c)
                    foreach (var cmd in c.GetCommands())
                    {
                        var inner = InnerFor(h);
                        var command = cmd;
                        yield return new NodeCommand(h.Name + ": " + command.Name, () => { command.Execute(); Expire(); }, command.Description);
                    }
        }

        public IEnumerable<KeyValuePair<string, string>> ModelObjects =>
            _inner.Values.OfType<Modeling.IOwnsModelObjects>().SelectMany(n => n.ModelObjects);

        private static bool HostConnected(IHostAdapter h) { try { return h.CheckConnection(out _); } catch { return false; } }

        public override void OnAdded(NodeGraph graph) { foreach (var n in _inner.Values) n.Graph = graph; }

        public override void OnRemoved(NodeGraph graph)
        {
            foreach (var n in _inner.Values) { try { n.OnRemoved(graph); } catch { /* host not available */ } }
        }

        public override void OnDuplicated() { foreach (var n in _inner.Values) n.OnDuplicated(); _foreign.Clear(); }

        public override void WriteState(IDictionary<string, string> state)
        {
            if (_targets != null) state["targets"] = string.Join(",", _targets);
            foreach (var kv in _inner)
            {
                var st = new Dictionary<string, string>();
                kv.Value.WriteState(st);
                foreach (var s in st) state["h." + kv.Key + "|" + s.Key] = s.Value;
            }
            foreach (var kv in _foreign)
            {
                var i = kv.Key.IndexOf('\n');
                if (i > 0) state["h." + kv.Key.Substring(0, i) + "|" + kv.Key.Substring(i + 1)] = kv.Value;
            }
        }

        public override void ReadState(IReadOnlyDictionary<string, string> state)
        {
            if (state.TryGetValue("targets", out var t)) _targets = new HashSet<string>(t.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);
            var perHost = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            // state of a file saved with one host only: it belongs to the host of the saved node id
            var legacyHost = LoadedAs == null ? null : Hosts.ForId(LoadedAs)?.NodeIdPrefix ?? _group.Prefixes.FirstOrDefault(p => LoadedAs.StartsWith(p, StringComparison.OrdinalIgnoreCase));
            foreach (var kv in state)
            {
                if (kv.Key == "targets") continue;
                string prefix, key;
                if (kv.Key.StartsWith("h.", StringComparison.Ordinal) && kv.Key.IndexOf('|') > 2)
                {
                    var bar = kv.Key.IndexOf('|');
                    prefix = kv.Key.Substring(2, bar - 2); key = kv.Key.Substring(bar + 1);
                }
                else { prefix = legacyHost; key = kv.Key; }
                if (prefix == null) continue;
                if (!perHost.TryGetValue(prefix, out var d)) perHost[prefix] = d = new Dictionary<string, string>();
                d[key] = kv.Value;
            }
            foreach (var kv in perHost)
            {
                var host = Hosts.ByPrefix(kv.Key);
                var node = host == null ? null : InnerFor(host);
                if (node != null) { try { node.ReadState(kv.Value); } catch { /* state of an older version */ } }
                else foreach (var s in kv.Value) _foreign[kv.Key + "\n" + s.Key] = s.Value;     // keep for a session with that host
            }
        }
    }
}
