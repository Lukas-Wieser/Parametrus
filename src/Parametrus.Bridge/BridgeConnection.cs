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
using Parametrus.Core.Geometry;
using Parametrus.Core.Graph;

namespace Parametrus.Bridge
{
    /// <summary>A host connection with cached connection state (many nodes ask during one solution).</summary>
    public sealed class BridgeConnection
    {
        private readonly Func<BridgeClient> _factory;
        private BridgeClient _client;
        private DateTime _checked = DateTime.MinValue;
        private bool _connected;

        public BridgeConnection(string appName, Func<BridgeClient> factory, string startHint)
        {
            AppName = appName; _factory = factory; StartHint = startHint;
            SolveControl.SolutionEnding += FlushRecompute;
        }

        private bool _recomputePending;

        /// <summary>
        /// Recomputes the host document ("doc.recompute"). During a solution only once, at its end: a recompute after every
        /// bake node made the host rebuild and redraw the model many times per solution. Commands that read shapes recompute
        /// touched objects themselves (bridge 0.8.0).
        /// </summary>
        public void Recompute()
        {
            if (SolveControl.IsSolving) { _recomputePending = true; return; }
            _recomputePending = false;
            Call("doc.recompute");
        }

        private void FlushRecompute()
        {
            if (!_recomputePending) return;
            _recomputePending = false;
            try { if (IsConnected) Call("doc.recompute"); }
            catch (SolveCancelledException) { _recomputePending = true; }   // cancelled: the next solution recomputes
            catch (Exception) { /* reported by the next host command */ }
        }

        public string AppName { get; }
        /// <summary>What the user has to do when there is no connection.</summary>
        public string StartHint { get; }

        public BridgeClient Client
        {
            get => _client ?? (_client = _factory());
            set { _client?.Dispose(); _client = value; _checked = DateTime.MinValue; }
        }

        public JsonNode LastPing { get; private set; }
        public string LastError { get; private set; }

        public bool IsConnected
        {
            get
            {
                if ((DateTime.UtcNow - _checked).TotalSeconds < (_connected ? 1 : 2.5)) return _connected;   // failed connects (up to ConnectTimeoutMs) less often
                JsonNode info = null; string err = null;
                // a missing host costs the connect timeout: wait like for any host command (the editor stays responsive)
                _connected = SolveControl.Run(() => Client.TryPing(out info, out err));
                LastPing = info; LastError = err;
                _checked = DateTime.UtcNow;
                return _connected;
            }
        }

        /// <summary>Bridge addon version this Parametrus needs (python: VERSION in parametrus_bridge.py / bridge.py). Raise it with every protocol change.</summary>
        public const string RequiredBridgeVersion = "0.8.16";

        /// <summary>Error text when the connected addon is older than <see cref="RequiredBridgeVersion"/>, else null.</summary>
        public string VersionProblem
        {
            get
            {
                var v = (string)LastPing?["bridge"];
                if (v == null || !Version.TryParse(v, out var have) || have >= Version.Parse(RequiredBridgeVersion)) return null;
                return $"The Parametrus bridge addon in {AppName} is outdated ({v}, needs {RequiredBridgeVersion}). " +
                       $"Restart Parametrus (it updates the addon), then restart {AppName}.";
            }
        }

        /// <summary>{"value", "max", "text"} for the host's progress bar; null outside a solution.</summary>
        public static JsonObject ProgressJson(SolveProgress p) => p == null ? null : new JsonObject
        {
            ["value"] = Math.Round(p.Done / p.Total * 1000), ["max"] = 1000, ["text"] = "Parametrus: " + p,
        };

        public void EnsureConnected()
        {
            if (!IsConnected) throw new InvalidOperationException($"No connection to {AppName}. {StartHint} {LastError}");
            if (VersionProblem is string vp) throw new InvalidOperationException(vp);
        }

        public JsonNode Call(string cmd, JsonObject args = null)
        {
            SolveControl.ThrowIfCancelled();
            var progress = ProgressJson(SolveControl.Progress);   // read here: the solution state is per thread
            try { return SolveControl.Run(() => Client.Call(cmd, args, progress)); }
            catch (System.IO.IOException) { _checked = DateTime.MinValue; throw; }
        }
    }

    /// <summary>Conversions between Parametrus values and the bridge JSON (shared by all Python bridges).</summary>
    public static class BridgeJson
    {
        public static JsonArray J(Point3 p) => new JsonArray(p.X, p.Y, p.Z);
        public static JsonArray J(Vector3 v) => new JsonArray(v.X, v.Y, v.Z);
        public static JsonObject J(Plane3 p) => new JsonObject { ["o"] = J(p.Origin), ["x"] = J(p.XAxis), ["y"] = J(p.YAxis) };
        public static JsonArray J(IEnumerable<Point3> pts) => new JsonArray(pts.Select(p => (JsonNode)J(p)).ToArray());

        public static Point3 P(JsonNode n) => n is JsonArray a && a.Count >= 3 ? new Point3(D(a[0]), D(a[1]), D(a[2])) : Point3.Origin;
        public static Vector3 Vec(JsonNode n) => n is JsonArray a && a.Count >= 3 ? new Vector3(D(a[0]), D(a[1]), D(a[2])) : new Vector3(0, 0, 0);
        public static Plane3 Pl(JsonNode n) => n is JsonObject o ? new Plane3(P(o["o"]), Vec(o["x"]), Vec(o["y"])) : null;
        public static double D(JsonNode n) => n == null ? 0 : n.GetValue<double>();

        /// <summary>Parametrus value to bridge JSON; <paramref name="obj"/> converts host object references (null = not one).</summary>
        public static JsonNode ToJson(object v, Func<object, JsonNode> obj = null)
        {
            var o = obj?.Invoke(v);
            if (o != null) return o;
            switch (v)
            {
                case null: return null;
                case bool b: return b;
                case int i: return i;
                case long l: return l;
                case double d: return d;
                case float f: return f;
                case string s: return s;
                case Point3 p: return new JsonObject { ["$v"] = J(p) };
                case Vector3 vec: return new JsonObject { ["$v"] = J(vec) };
                case Plane3 pl: return new JsonObject { ["$pl"] = J(pl) };
                case System.Collections.IEnumerable e: return new JsonArray(e.Cast<object>().Select(x => ToJson(x, obj)).ToArray());
            }
            return Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        /// <summary>Bridge JSON to Parametrus values; {"$obj": ...} is passed to <paramref name="obj"/>.</summary>
        public static object FromJson(JsonNode n, Func<JsonObject, object> obj)
        {
            switch (n)
            {
                case null: return null;
                case JsonObject o when o["$v"] != null: return P(o["$v"]);
                case JsonObject o when o["$pl"] != null: return Pl(o["$pl"]);
                case JsonObject o when o["$obj"] != null: return obj(o);
                case JsonArray a: return a.Select(x => FromJson(x, obj)).ToList();
                case JsonObject o: return o.ToJsonString();
                case JsonValue v:
                    if (v.TryGetValue<bool>(out var b)) return b;
                    if (v.TryGetValue<long>(out var l)) return l >= int.MinValue && l <= int.MaxValue ? (object)(int)l : (double)l;
                    if (v.TryGetValue<double>(out var d)) return d;
                    if (v.TryGetValue<string>(out var s)) return s;
                    return v.ToJsonString();
            }
            return n.ToJsonString();
        }
    }
}
