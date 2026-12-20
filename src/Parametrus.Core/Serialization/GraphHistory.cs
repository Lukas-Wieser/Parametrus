// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Parametrus.Core.Serialization
{
    /// <summary>One saved version of a .prmtrs file.</summary>
    public sealed class HistoryEntry
    {
        /// <summary>Sortable id (UTC time, yyyyMMdd-HHmmssfff, with a -n suffix on clashes).</summary>
        public string Id { get; set; }
        public DateTime Time { get; set; }
        /// <summary>Why the snapshot exists: "save", "autosave", "agent: before ...", "restore", ...</summary>
        public string Reason { get; set; }
        /// <summary>Pinned entries are never removed by the retention rules.</summary>
        public bool Pinned { get; set; }
        public string Hash { get; set; }
        public long Size { get; set; }
    }

    /// <summary>
    /// Version history of .prmtrs files: a snapshot (gzip) at every save and before every change by an agent, so any
    /// change can be taken back. Nothing here changes the graph file itself; restoring writes an old version as a new one.
    /// Storage: the folder "&lt;file&gt;.prmtrs-history" next to the file, or - when the environment variable
    /// PARAMETRUS_HISTORY_DIR is set - a sub folder of that central folder (named after the file and a hash of its full path).
    /// </summary>
    public static class GraphHistory
    {
        public const string CentralDirVariable = "PARAMETRUS_HISTORY_DIR";
        public const int DefaultKeep = 50;
        public const int DefaultDays = 30;
        private const string IndexName = "index.json";

        public static string HistoryDir(string file)
        {
            var full = Path.GetFullPath(file);
            var central = Parametrus.Core.Compat.LegacyNames.Env(CentralDirVariable);
            if (!string.IsNullOrWhiteSpace(central))
                return Path.Combine(central, Path.GetFileNameWithoutExtension(full) + "-" + Hash(Encoding.UTF8.GetBytes(full.ToLowerInvariant())).Substring(0, 8));
            return full + "-history";
        }

        /// <summary>Stores the current content of <paramref name="file"/> as a new version. Returns null when it equals the latest version.</summary>
        public static HistoryEntry Snapshot(string file, string reason, int keep = DefaultKeep, int days = DefaultDays)
        {
            if (!File.Exists(file)) return null;
            return SnapshotBytes(file, File.ReadAllBytes(file), reason, keep, days);
        }

        /// <summary>Stores <paramref name="text"/> as a new version of <paramref name="file"/> (for a graph that is open in the editor and differs from the file on disk).</summary>
        public static HistoryEntry SnapshotText(string file, string text, string reason, int keep = DefaultKeep, int days = DefaultDays) =>
            SnapshotBytes(file, new UTF8Encoding(false).GetBytes(text ?? ""), reason, keep, days);

        private static HistoryEntry SnapshotBytes(string file, byte[] bytes, string reason, int keep, int days)
        {
            var hash = Hash(bytes);
            var dir = HistoryDir(file);
            var list = Load(dir);
            if (list.Count > 0 && list[list.Count - 1].Hash == hash)
            {
                // same content: keep the more informative label of an unlabeled save, but add nothing
                return null;
            }
            Directory.CreateDirectory(dir);
            var now = DateTime.UtcNow;
            var id = now.ToString("yyyyMMdd-HHmmssfff");
            for (int n = 2; File.Exists(Path.Combine(dir, id + ".prmtrs.gz")); n++) id = now.ToString("yyyyMMdd-HHmmssfff") + "-" + n;
            using (var fs = File.Create(Path.Combine(dir, id + ".prmtrs.gz")))
            using (var gz = new GZipStream(fs, CompressionLevel.Optimal))
                gz.Write(bytes, 0, bytes.Length);
            var e = new HistoryEntry { Id = id, Time = now, Reason = reason ?? "save", Hash = hash, Size = bytes.Length };
            list.Add(e);
            Prune(dir, list, keep, days);
            Store(dir, list);
            return e;
        }

        /// <summary>All versions, oldest first.</summary>
        public static IReadOnlyList<HistoryEntry> List(string file) => Load(HistoryDir(file));

        public static string ReadText(string file, string id)
        {
            var dir = HistoryDir(file);
            var e = Find(Load(dir), id);
            var path = Path.Combine(dir, e.Id + ".prmtrs.gz");
            if (!File.Exists(path)) throw new FileNotFoundException($"Version {e.Id} is missing in {dir}.");
            using (var fs = File.OpenRead(path))
            using (var gz = new GZipStream(fs, CompressionMode.Decompress))
            using (var sr = new StreamReader(gz, new UTF8Encoding(false)))
                return sr.ReadToEnd();
        }

        /// <summary>Writes an old version back as the current file. The current state is stored first, so a restore can be undone.</summary>
        public static HistoryEntry Restore(string file, string id)
        {
            var text = ReadText(file, id);
            Snapshot(file, "before restore of " + id);
            File.WriteAllText(file, text, new UTF8Encoding(false));
            return Snapshot(file, "restore of " + id);
        }

        public static void Pin(string file, string id, bool pinned)
        {
            var dir = HistoryDir(file);
            var list = Load(dir);
            Find(list, id).Pinned = pinned;
            Store(dir, list);
        }

        // ---------------- internals

        private static HistoryEntry Find(List<HistoryEntry> list, string id)
        {
            var e = list.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase)) ??
                    (id != null && id.Length >= 6 ? list.FirstOrDefault(x => x.Id.StartsWith(id, StringComparison.OrdinalIgnoreCase)) : null);
            if (e == null) throw new ArgumentException($"No version '{id}'.");
            return e;
        }

        private static void Prune(string dir, List<HistoryEntry> list, int keep, int days)
        {
            var limit = DateTime.UtcNow.AddDays(-days);
            var removable = list.Where(e => !e.Pinned).ToList();
            var drop = new HashSet<HistoryEntry>(removable.Where(e => e.Time < limit));
            int extra = removable.Count - drop.Count - keep;
            foreach (var e in removable.Where(e => !drop.Contains(e)).Take(Math.Max(0, extra))) drop.Add(e);
            // the newest version is never dropped
            if (list.Count > 0) drop.Remove(list[list.Count - 1]);
            foreach (var e in drop)
            {
                try { File.Delete(Path.Combine(dir, e.Id + ".prmtrs.gz")); } catch (IOException) { }
                list.Remove(e);
            }
        }

        private static List<HistoryEntry> Load(string dir)
        {
            var list = new List<HistoryEntry>();
            var index = Path.Combine(dir, IndexName);
            if (!File.Exists(index)) return list;
            try
            {
                if (!(JsonNode.Parse(File.ReadAllText(index)) is JsonObject root) || !(root["versions"] is JsonArray arr)) return list;
                foreach (var n in arr.OfType<JsonObject>())
                    list.Add(new HistoryEntry
                    {
                        Id = (string)n["id"], Time = DateTime.Parse((string)n["time"], null, System.Globalization.DateTimeStyles.RoundtripKind),
                        Reason = (string)n["reason"], Pinned = n["pinned"] != null && (bool)n["pinned"], Hash = (string)n["hash"],
                        Size = n["size"] == null ? 0 : (long)n["size"],
                    });
            }
            catch (Exception) { /* damaged index: start a new one, the gz files stay */ }
            return list.OrderBy(e => e.Id, StringComparer.Ordinal).ToList();
        }

        private static void Store(string dir, List<HistoryEntry> list)
        {
            var arr = new JsonArray();
            foreach (var e in list)
                arr.Add(new JsonObject
                {
                    ["id"] = e.Id, ["time"] = e.Time.ToString("o"), ["reason"] = e.Reason, ["pinned"] = e.Pinned, ["hash"] = e.Hash, ["size"] = e.Size,
                });
            var root = new JsonObject { ["format"] = "parametrus-history", ["version"] = 1, ["versions"] = arr };
            var tmp = Path.Combine(dir, IndexName + ".tmp");
            File.WriteAllText(tmp, root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            var target = Path.Combine(dir, IndexName);
            if (File.Exists(target)) File.Delete(target);
            File.Move(tmp, target);
        }

        private static string Hash(byte[] bytes)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }
    }
}
