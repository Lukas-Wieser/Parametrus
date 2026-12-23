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
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Parametrus.Bridge;
using Parametrus.Core.Geometry;

namespace Parametrus.DetailCraft
{
    /// <summary>
    /// What a node remembers about a member it made. DetailCraft has no hidden field for an owner tag and reuses ids in
    /// every new model, so the key holds the member's type and line: only a member that still matches is changed or deleted.
    /// Key: "type:x,y,z:x,y,z:hash#m3".
    /// </summary>
    public sealed class DcKey
    {
        public string Id { get; private set; }
        public string Type { get; private set; }
        public double[] Start { get; private set; }
        public double[] End { get; private set; }
        public string Hash { get; private set; }

        public static string Format(string id, string type, Point3 start, Point3 end, string hash) =>
            string.Join(":", type, Join(start.X, start.Y, start.Z), Join(end.X, end.Y, end.Z), hash) + "#" + id;

        private static string Join(params double[] v) => string.Join(",", v.Select(d => d.ToString("0.###", CultureInfo.InvariantCulture)));

        public static DcKey Parse(string key)
        {
            var hashAt = key?.IndexOf('#') ?? -1;
            if (hashAt < 0) return null;
            var f = key.Substring(0, hashAt).Split(':');
            if (f.Length != 4) return null;
            try
            {
                double[] P(string s) => s.Split(',').Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToArray();
                return new DcKey { Id = key.Substring(hashAt + 1), Type = f[0], Start = P(f[1]), End = P(f[2]), Hash = f[3] };
            }
            catch (FormatException) { return null; }
        }

        /// <summary>True when the member DetailCraft describes is still the one this key was written for.</summary>
        public bool Matches(JsonNode member)
        {
            bool Same(JsonNode p, double[] mine) => p is JsonArray a && a.Count == 3 && mine.Length == 3 && Enumerable.Range(0, 3).All(i => Math.Abs(a[i].GetValue<double>() - mine[i]) < 0.5);
            return member != null && (string)member["type"] == Type && Same(member["start"], Start) && Same(member["end"], End);
        }
    }

    /// <summary>
    /// Speaks the bridge commands of the shared bake nodes (beam, column, delete) and turns them into DetailCraft's
    /// member tools (a poly beam is one beam per segment, a contour plate one or more flat plates). Every change is one undo step in DetailCraft.
    /// </summary>
    public sealed class DetailCraftClient : BridgeClient
    {
        private const string Hint = " Open DetailCraft in CadCraft Studio and switch on Settings > DetailCraft > Assistants > \"Let AI assistants and scripts use DetailCraft\" with \"Edit\".";

        public DetailCraftClient(StudioClient studio = null) : base("127.0.0.1", 0, "DetailCraft") => Studio = studio ?? new StudioClient();

        public StudioClient Studio { get; }

        public override JsonNode Call(string cmd, JsonObject args = null, JsonObject progress = null)
        {
            lock (Studio)
                switch (cmd)
                {
                    case "ping": return Tool("detail_app_info", new JsonObject());
                    case "beam": return Member("beam", args);
                    case "column": return Member("column", args);
                    case "polybeam": return PolyBeam(args);
                    case "plate": return Plate(args);
                    case "delete": return Delete(args);
                    case "doc.recompute": return null;
                    default: throw new BridgeException($"'{cmd}' is not supported for DetailCraft yet.");
                }
        }

        private JsonNode Tool(string name, JsonObject args)
        {
            try { return Studio.CallTool(name, args); }
            catch (BridgeException ex) when (ex.Message.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0) { throw new BridgeException(ex.Message + Hint); }
        }

        private JsonNode Write(string tool, JsonObject args, DcProfile profile)
        {
            try { return Tool(tool, args); }
            catch (BridgeException ex) when (profile.Custom != null && ex.Message.IndexOf(profile.Name, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                throw new BridgeException($"{ex.Message} DetailCraft has no {profile.Name}: add it there once as a custom profile named {profile.Name} ({profile.Custom}).");
            }
        }

        /// <summary>The member with this id as DetailCraft describes it (no change, no undo step), or null.</summary>
        private JsonNode Read(string id)
        {
            try { return Tool("detail_member_set", new JsonObject { ["id"] = id, ["preview"] = true })?["would"]; }
            catch (BridgeException ex) when (ex.Message.StartsWith("No member", StringComparison.Ordinal)) { return null; }
        }

        private JsonNode Member(string type, JsonObject a)
        {
            var profile = ProfileOf(a);
            DcPlacement p;
            try
            {
                p = DcPlacement.Of(P(a["start"]), P(a["end"]), profile,
                    (string)a["rotation"], D(a["rotation_offset"]), (string)a["plane"], D(a["plane_offset"]), (string)a["depth"], D(a["depth_offset"]));
            }
            catch (ArgumentException ex) { throw new BridgeException(ex.Message); }
            return Place(type, a, profile, p, (string)a["name"]);
        }

        /// <summary>One straight beam per segment; the key of the node's object is the keys of all of them.</summary>
        private JsonNode PolyBeam(JsonObject a)
        {
            var profile = ProfileOf(a);
            List<DcPlacement> segments;
            try
            {
                segments = DcPlacement.Polyline((a["points"] as JsonArray ?? new JsonArray()).Select(P).ToList(), profile,
                    (string)a["rotation"], D(a["rotation_offset"]), (string)a["plane"], D(a["plane_offset"]), (string)a["depth"], D(a["depth_offset"]));
            }
            catch (ArgumentException ex) { throw new BridgeException(ex.Message); }

            var answer = Many("beam", "polybeam", a, segments.Select(p => (profile, p)).ToList());
            if (D(a["radius"]) > 0 && segments.Count > 1)
                answer["warning"] = ((string)answer["warning"] + " The poly beam is made of straight beams, the arc radius is not applied.").Trim();
            return answer;
        }

        /// <summary>A rectangle is one plate member, a right-angled outline several (see <see cref="DetailCraftPlates"/>).</summary>
        private JsonNode Plate(JsonObject a)
        {
            List<(DcProfile, DcPlacement)> parts;
            try
            {
                parts = DetailCraftPlates.Of((a["points"] as JsonArray ?? new JsonArray()).Select(P).ToList(), (string)a["profile"],
                    (string)a["depth"], D(a["depth_offset"]));
            }
            catch (ArgumentException ex) { throw new BridgeException(ex.Message); }

            var answer = Many("plate", "plate", a, parts);
            if ((a["chamfers"] as JsonArray)?.Any(c => D(c) > 0) == true)
                answer["warning"] = ((string)answer["warning"] + " Plate chamfers are not applied in DetailCraft.").Trim();
            return answer;
        }

        /// <summary>One node object made of several members: the key is the keys of all of them.</summary>
        private JsonObject Many(string memberType, string objectType, JsonObject a, List<(DcProfile Profile, DcPlacement Placement)> parts)
        {
            var previous = ((string)a["name"])?.Split('|') ?? new string[0];
            var made = new List<JsonNode>();
            try
            {
                for (int i = 0; i < parts.Count; i++)
                    made.Add(Place(memberType, a, parts[i].Profile, parts[i].Placement, i < previous.Length ? previous[i] : null));
            }
            catch
            {
                // members added by this call would be remembered nowhere: take them away again
                try { Delete(new JsonObject { ["names"] = new JsonArray(made.Select(m => (string)m["key"]).Where(k => !previous.Any(q => DcKey.Parse(q)?.Id == DcKey.Parse(k).Id)).Select(k => (JsonNode)k).ToArray()) }); }
                catch (Exception) { /* the first error is the one to report */ }
                throw;
            }
            if (previous.Length > parts.Count)
                Delete(new JsonObject { ["names"] = new JsonArray(previous.Skip(parts.Count).Select(k => (JsonNode)k).ToArray()) });

            var warnings = made.Select(m => (string)m["warning"]).Where(w => w.Length > 0).ToList();
            return new JsonObject
            {
                ["id"] = string.Join(",", made.Select(m => (string)m["id"])), ["key"] = string.Join("|", made.Select(m => (string)m["key"])),
                ["type"] = objectType, ["mark"] = string.Join(",", made.Select(m => (string)m["mark"]).Distinct()), ["warning"] = string.Join(" ", warnings),
            };
        }

        private static DcProfile ProfileOf(JsonObject a)
        {
            var name = (string)a["profile"];
            return DetailCraftProfiles.Find(name)
                ?? throw new BridgeException($"Profile '{name}' is not available in DetailCraft (IPE, HEA, HEB, UPN, equal angles, CHS, SHS/RHS, PL; UPE and HEM as custom profiles).");
        }

        private JsonNode Place(string type, JsonObject a, DcProfile profile, DcPlacement p, string previousKey)
        {
            var name = (string)a["label"] ?? "";
            var fields = new JsonObject
            {
                ["start"] = BridgeJson.J(p.Start), ["end"] = BridgeJson.J(p.End), ["profile"] = profile.Name,
                ["rotation"] = p.Rotation, ["position"] = p.Position, ["name"] = name.Length > 40 ? name.Substring(0, 40) : name,
            };
            var material = (string)a["material"];
            if (!string.IsNullOrWhiteSpace(material)) fields["material"] = material;
            if (int.TryParse((string)a["props"]?["Phase"], out var phase) && phase >= 1) fields["phase"] = phase;
            var hash = Hash(fields.ToJsonString());

            var warning = "";
            var previous = DcKey.Parse(previousKey);
            if (previous != null)
            {
                var now = Read(previous.Id);
                if (previous.Type == type && previous.Matches(now))
                {
                    if (previous.Hash != hash || (string)now["profile"] != profile.Name)
                    {
                        var set = (JsonObject)fields.DeepClone();
                        set["id"] = previous.Id;
                        Write("detail_member_set", set, profile);
                    }
                    return Answer(previous.Id, type, p, hash, (string)now["mark"], warning);
                }
                if (now != null) warning = $"DetailCraft member {previous.Id} is not the one this node made (moved there, or another model): left as it is, a new one was created.";
            }
            var add = (JsonObject)fields.DeepClone();
            add["type"] = type;
            var made = Write("detail_member_add", add, profile);
            return Answer((string)made["id"], type, p, hash, (string)made["mark"], warning);
        }

        private static JsonObject Answer(string id, string type, DcPlacement p, string hash, string mark, string warning) => new JsonObject
        {
            ["id"] = id, ["key"] = DcKey.Format(id, type, p.Start, p.End, hash), ["type"] = type, ["mark"] = mark, ["warning"] = warning,
        };

        private JsonNode Delete(JsonObject a)
        {
            var ids = new List<string>();
            foreach (var key in (a?["names"] as JsonArray ?? new JsonArray()).SelectMany(n => ((string)n ?? "").Split('|')))
            {
                var k = DcKey.Parse(key);
                if (k != null && !ids.Contains(k.Id) && k.Matches(Read(k.Id))) ids.Add(k.Id);
            }
            // member_delete takes at most 1000 ids
            for (int i = 0; i < ids.Count; i += 1000)
                Tool("detail_member_delete", new JsonObject { ["ids"] = new JsonArray(ids.Skip(i).Take(1000).Select(x => (JsonNode)x).ToArray()) });
            return ids.Count;
        }

        private static Point3 P(JsonNode n) => BridgeJson.P(n);
        private static double D(JsonNode n) => BridgeJson.D(n);

        private static string Hash(string s)
        {
            using (var sha = SHA256.Create())
                return string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(s)).Take(4).Select(b => b.ToString("x2")));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Studio.Dispose();
            base.Dispose(disposing);
        }
    }
}
