// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using Parametrus.Core.Compat;

namespace Parametrus.Core.Mcp
{
    /// <summary>One running parametrus-mcp process as the editor sees it.</summary>
    public sealed class McpSession
    {
        public int Pid { get; set; }
        public string Client { get; set; }
        public string[] Roots { get; set; } = new string[0];
        public string Mode { get; set; }
        public DateTime StartedUtc { get; set; }
    }

    /// <summary>
    /// Presence files: every parametrus-mcp process writes %AppData%\Parametrus\mcp\&lt;pid&gt;.json and touches it every few
    /// seconds; the editor lists the files that are fresh and whose process still runs (a crashed server leaves a stale file).
    /// </summary>
    public static class McpPresence
    {
        /// <summary>A file older than this is ignored (the server touches it every <see cref="HeartbeatSeconds"/>).</summary>
        public const int StaleSeconds = 20;
        public const int HeartbeatSeconds = 5;

        public static string DefaultDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), LegacyNames.AppFolder, "mcp");

        /// <summary>Writes (or rewrites) the presence file of this process. Never throws.</summary>
        public static string Write(McpSession s, string dir = null)
        {
            try
            {
                dir = dir ?? DefaultDir;
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, s.Pid + ".json");
                File.WriteAllText(path, JsonSerializer.Serialize(s));
                return path;
            }
            catch (Exception) { return null; }
        }

        public static void Touch(string path)
        {
            try { if (path != null) File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch (Exception) { }
        }

        public static void Remove(string path)
        {
            try { if (path != null) File.Delete(path); } catch (Exception) { }
        }

        /// <summary>Live servers. Never throws.</summary>
        public static List<McpSession> List(string dir = null, DateTime? nowUtc = null, Func<int, bool> isRunning = null)
        {
            var result = new List<McpSession>();
            try
            {
                dir = dir ?? DefaultDir;
                if (!Directory.Exists(dir)) return result;
                var now = nowUtc ?? DateTime.UtcNow;
                isRunning = isRunning ?? IsRunning;
                foreach (var f in Directory.GetFiles(dir, "*.json"))
                {
                    try
                    {
                        if ((now - File.GetLastWriteTimeUtc(f)).TotalSeconds > StaleSeconds) continue;
                        var s = JsonSerializer.Deserialize<McpSession>(File.ReadAllText(f));
                        if (s != null && isRunning(s.Pid) && s.Client?.StartsWith(McpServerCopy.SelfTestClient, StringComparison.Ordinal) != true) result.Add(s);
                    }
                    catch (Exception) { }
                }
            }
            catch (Exception) { }
            return result.OrderBy(s => s.StartedUtc).ToList();
        }

        private static bool IsRunning(int pid)
        {
            try { using (var p = Process.GetProcessById(pid)) return !p.HasExited; }
            catch (Exception) { return false; }
        }
    }
}
