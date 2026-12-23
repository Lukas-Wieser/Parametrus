// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Linq;
using System.Collections.Generic;
using System.Text;
using System.Text.Json.Nodes;
using Parametrus.Bridge;
using Parametrus.Core.Data;
using Parametrus.Core.Graph;
using Parametrus.Core.Hosting;
using Parametrus.Core.Serialization;

namespace Parametrus.DetailCraft
{
    /// <summary>Reference to a DetailCraft member.</summary>
    public sealed class DcMember : IEquatable<DcMember>
    {
        public DcMember(string id, string key = null, string type = null, string mark = null) { Id = id ?? ""; Key = key ?? Id; Type = type ?? ""; Mark = mark ?? ""; }

        public string Id { get; }
        /// <summary>What the node that made it remembers (see <see cref="DcKey"/>).</summary>
        public string Key { get; }
        public string Type { get; }
        /// <summary>Part mark, e.g. "b1".</summary>
        public string Mark { get; }

        public static DcMember FromKey(string key)
        {
            var parts = (key ?? "").Split('|').Select(DcKey.Parse).ToList();
            if (parts.Any(k => k == null)) return new DcMember(key);
            return new DcMember(string.Join(",", parts.Select(k => k.Id)), key, parts.Count > 1 && parts[0].Type == "beam" ? "polybeam" : parts[0].Type);
        }

        public bool Equals(DcMember other) => other != null && other.Id == Id;
        public override bool Equals(object obj) => Equals(obj as DcMember);
        public override int GetHashCode() => Id.GetHashCode();
        public override string ToString() => (Type.Length > 0 ? char.ToUpperInvariant(Type[0]) + Type.Substring(1) : "Member") + $" '{(Mark.Length > 0 ? Mark : Id)}'";
    }

    public sealed class DetailCraftLibrary : INodeLibrary
    {
        public string Name => "DetailCraft";

        public void Initialize()
        {
            Parametrus.Bridge.PartValueConversion.EnsureRegistered();
            ValueConverter.Register((object value, Type target, out object result) =>
            {
                result = null;
                if (target == typeof(string) && value is DcMember m) { result = m.Id; return true; }
                return false;
            });
            DisplayFormatter.Register(o => o is DcMember m ? m.ToString() : null);
            ValueSerializer.Register("dcobj", o => o is DcMember, o => ((DcMember)o).Key, s => DcMember.FromKey(s));
        }
    }

    public static class DetailCraftContext
    {
        public static readonly BridgeConnection Connection = new BridgeConnection("DetailCraft",
            () => new DetailCraftClient(),
            "Open DetailCraft in CadCraft Studio and allow assistants to edit (Settings > DetailCraft > Assistants).");
    }

    /// <summary>DetailCraft side of the shared bridge nodes.</summary>
    public sealed class DetailCraftBinding : IBridgeBinding<DcMember>
    {
        public BridgeConnection Connection => DetailCraftContext.Connection;
        public DcMember Parse(JsonNode n) => n is JsonObject o ? new DcMember((string)o["id"], (string)o["key"], (string)o["type"], (string)o["mark"]) : null;
        public DcMember FromKey(string key) => DcMember.FromKey(key);
        public string KeyOf(DcMember obj) => obj.Key;
        public string LabelOf(DcMember obj) => obj.Id;
        public string PythonTemplate => "";
        public string Describe(JsonNode p) => "DetailCraft";
    }

    /// <summary>Host adapter of Parametrus.</summary>
    public sealed class DetailCraftHost : HostAdapterBase
    {
        public override string Name => "DetailCraft";
        public override string NodeIdPrefix => "detailcraft.";

        public override bool CheckConnection(out string detail)
        {
            var c = DetailCraftContext.Connection;
            var ok = c.IsConnected;
            detail = ok ? $"DetailCraft connected (model {(string)c.LastPing?["name"]})" : c.LastError;
            return ok;
        }

        public override string Diagnostics()
        {
            var c = DetailCraftContext.Connection;
            var sb = new StringBuilder();
            sb.AppendLine($"CadCraft Studio address file: {(c.Client as DetailCraftClient)?.Studio.ConnectFile} (env CADCRAFT_CONNECT_FILE)");
            sb.AppendLine(c.IsConnected ? "DetailCraft answers: " + c.LastPing?.ToJsonString() : "DetailCraft not reachable: " + c.LastError);
            return sb.ToString();
        }
    }
}
