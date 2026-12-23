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
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Parametrus.Core.Mcp
{
    /// <summary>An AI client whose configuration file can list MCP servers (key "mcpServers" in a JSON file).</summary>
    public sealed class McpClient
    {
        public string Id { get; set; }
        public string Name { get; set; }
        /// <summary>The configuration file (it may not exist yet).</summary>
        public string ConfigPath { get; set; }
        /// <summary>The client's program or settings folder exists, so it is probably installed.</summary>
        public bool Detected { get; set; }
        /// <summary>Entries need "type": "stdio" (Claude Code).</summary>
        public bool TypedEntry { get; set; }
        public string Note { get; set; }
        public override string ToString() => Name;
    }

    /// <summary>How the MCP server is started: a program, or "dotnet" with the server's dll as first argument.</summary>
    public sealed class McpLaunch
    {
        public string Command { get; set; }
        public List<string> Args { get; } = new List<string>();
        public bool Found => !string.IsNullOrEmpty(Command);
    }

    /// <summary>What the user chooses in the dialog (or on the command line).</summary>
    public sealed class McpSettings
    {
        /// <summary>Folders whose graph files the agent may read and write (one "--root" each).</summary>
        public List<string> Roots { get; } = new List<string>();
        /// <summary>The first folder (compatibility with code that used a single folder); setting replaces all folders.</summary>
        public string Root
        {
            get => Roots.FirstOrDefault();
            set { Roots.Clear(); if (!string.IsNullOrWhiteSpace(value)) Roots.Add(value); }
        }
        /// <summary>Joins folders for storing them in one setting (the character | cannot be part of a Windows path).</summary>
        public static string JoinRoots(IEnumerable<string> roots) => string.Join("|", roots.Where(r => !string.IsNullOrWhiteSpace(r)));
        public static List<string> SplitRoots(string text) =>
            (text ?? "").Split('|').Select(r => r.Trim()).Where(r => r.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        /// <summary>"propose" (default: preview and proposal token before writing) or "direct".</summary>
        public string ApplyMode { get; set; } = "propose";
        public bool ReadOnly { get; set; }
        /// <summary>Allow solving graphs with C#/Python script nodes (their code runs inside the server).</summary>
        public bool AllowScripts { get; set; }
    }

    public enum McpStatus { NotInstalled, Installed, Outdated, Unreadable }

    public sealed class McpResult
    {
        public bool Ok { get; set; }
        public string Message { get; set; }
        public string BackupPath { get; set; }
    }

    /// <summary>
    /// Connects the Parametrus MCP server (parametrus-mcp) to AI clients: adds (or removes) the "parametrus" entry in the client's
    /// MCP configuration file. The file is merged, never replaced: other servers and settings stay, the old file is copied to a
    /// backup first, a file that is not valid JSON is left alone. Claude Desktop, Claude Code, Cursor, LM Studio and Windsurf have
    /// the same "mcpServers" layout.
    /// </summary>
    public static class McpInstaller
    {
        public const string ServerName = "parametrus";
        public const string ServersKey = "mcpServers";
        private const int KeepBackups = 5;

        private static readonly JsonSerializerOptions Pretty = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        /// <summary>Folders the client locations depend on (replaceable for tests).</summary>
        public sealed class Paths
        {
            public string Home { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            public string AppData { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            public string LocalAppData { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            public bool Windows { get; set; } = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
            public bool Mac { get; set; } = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
        }

        /// <summary>The supported clients with their configuration files on this computer.</summary>
        public static IReadOnlyList<McpClient> Clients(Paths p = null)
        {
            p = p ?? new Paths();
            var list = new List<McpClient>();

            string desktopDir;
            if (p.Windows) desktopDir = Path.Combine(p.AppData, "Claude");
            else if (p.Mac) desktopDir = Path.Combine(p.Home, "Library", "Application Support", "Claude");
            else desktopDir = Path.Combine(p.Home, ".config", "Claude");
            string note = null;
            if (p.Windows)
            {
                // the Microsoft Store version of Claude Desktop keeps its configuration in a package folder
                try
                {
                    var pk = Path.Combine(p.LocalAppData, "Packages");
                    var store = Directory.Exists(pk) ? Directory.GetDirectories(pk, "Claude_*").Select(d => Path.Combine(d, "LocalCache", "Roaming", "Claude")).FirstOrDefault(Directory.Exists) : null;
                    if (store != null) { desktopDir = store; note = "Store version"; }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            list.Add(new McpClient { Id = "claude-desktop", Name = "Claude Desktop", ConfigPath = Path.Combine(desktopDir, "claude_desktop_config.json"), Detected = Directory.Exists(desktopDir), Note = note ?? "Restart Claude Desktop afterwards." });

            var claudeJson = Path.Combine(p.Home, ".claude.json");
            // newer Claude Desktop (Store) versions read %LOCALAPPDATA%\Claude-Data\claude_*\claude_desktop_config.json
            if (p.Windows)
            {
                string dataDir = null, cfg = null;
                bool found = false;
                try
                {
                    var root = Path.Combine(p.LocalAppData, "Claude-Data");
                    if (Directory.Exists(root))
                    {
                        var dirs = Directory.GetDirectories(root, "claude_*").OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToList();
                        // the one that has the file; else the most recently used one
                        dataDir = dirs.FirstOrDefault(d => File.Exists(Path.Combine(d, "claude_desktop_config.json"))) ??
                                  dirs.OrderByDescending(d => Directory.GetLastWriteTimeUtc(d)).FirstOrDefault();
                        found = dataDir != null;
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                cfg = Path.Combine(dataDir ?? Path.Combine(p.LocalAppData, "Claude-Data", "claude_"), "claude_desktop_config.json");
                list.Add(new McpClient { Id = "claude-desktop-store", Name = "Claude Desktop (Store, Claude-Data)", ConfigPath = cfg, Detected = found, Note = "Restart Claude Desktop afterwards." });
            }

            list.Add(new McpClient { Id = "claude-code", Name = "Claude Code (all projects)", ConfigPath = claudeJson, Detected = File.Exists(claudeJson) || Directory.Exists(Path.Combine(p.Home, ".claude")), TypedEntry = true, Note = "User scope. Alternative: the command below." });

            var cursorDir = Path.Combine(p.Home, ".cursor");
            list.Add(new McpClient { Id = "cursor", Name = "Cursor", ConfigPath = Path.Combine(cursorDir, "mcp.json"), Detected = Directory.Exists(cursorDir) });

            var lmDir = Path.Combine(p.Home, ".lmstudio");
            list.Add(new McpClient { Id = "lm-studio", Name = "LM Studio (local models)", ConfigPath = Path.Combine(lmDir, "mcp.json"), Detected = Directory.Exists(lmDir) });

            var wsDir = Path.Combine(p.Home, ".codeium", "windsurf");
            list.Add(new McpClient { Id = "windsurf", Name = "Windsurf", ConfigPath = Path.Combine(wsDir, "mcp_config.json"), Detected = Directory.Exists(wsDir) });
            return list;
        }

        /// <summary>Finds the MCP server next to the program (release: the folder "mcp"), or the build output in a source checkout.</summary>
        public static McpLaunch Locate(string appDir, bool? windows = null)
        {
            bool win = windows ?? RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
            var launch = new McpLaunch();
            var exe = win ? "parametrus-mcp.exe" : "parametrus-mcp";
            foreach (var dir in new[] { Path.Combine(appDir, "mcp"), appDir })
            {
                var f = Path.Combine(dir, exe);
                // a build copies the bare apphost of a referenced program next to the editor; without its dll it cannot start
                bool stub = File.Exists(Path.Combine(dir, "parametrus-mcp.runtimeconfig.json")) && !File.Exists(Path.Combine(dir, "parametrus-mcp.dll"));
                if (File.Exists(f) && !stub) { launch.Command = f; return launch; }
                var dll = Path.Combine(dir, "parametrus-mcp.dll");
                if (File.Exists(dll)) { launch.Command = "dotnet"; launch.Args.Add(dll); return launch; }
            }
            // source checkout: src/Parametrus.Mcp/bin/<configuration>/net8.0, the one built last
            for (var d = new DirectoryInfo(appDir); d != null; d = d.Parent)
            {
                var proj = Path.Combine(d.FullName, "src", "Parametrus.Mcp", "bin");
                if (!Directory.Exists(proj)) continue;
                var built = new[] { "Release", "Debug" }.Select(cfg => Path.Combine(proj, cfg, "net8.0", "parametrus-mcp.dll"))
                    .Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
                if (built != null) { launch.Command = "dotnet"; launch.Args.Add(built); return launch; }
            }
            return launch;
        }

        /// <summary>The entry written to the client's configuration.</summary>
        public static JsonObject Entry(McpLaunch launch, McpSettings s, bool typed = false)
        {
            if (launch == null || !launch.Found) throw new ArgumentException("The MCP server (parametrus-mcp) was not found.");
            var args = new JsonArray();
            foreach (var a in launch.Args) args.Add(a);
            foreach (var r in (s?.Roots ?? new List<string>()).Where(r => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.OrdinalIgnoreCase)) { args.Add("--root"); args.Add(r); }
            args.Add("--apply-mode"); args.Add(string.Equals(s?.ApplyMode, "direct", StringComparison.OrdinalIgnoreCase) ? "direct" : "propose");
            if (s?.ReadOnly == true) args.Add("--read-only");
            if (s?.AllowScripts == true) args.Add("--allow-scripts");
            var o = new JsonObject();
            if (typed) o["type"] = "stdio";
            o["command"] = launch.Command;
            o["args"] = args;
            return o;
        }

        /// <summary>The JSON a client needs (also for clients that are not supported here: paste it into their MCP settings).</summary>
        public static string Snippet(McpLaunch launch, McpSettings s) =>
            new JsonObject { [ServersKey] = new JsonObject { [ServerName] = Entry(launch, s) } }.ToJsonString(Pretty);

        /// <summary>Command line for Claude Code (alternative to editing its file).</summary>
        public static string ClaudeCodeCommand(McpLaunch launch, McpSettings s)
        {
            var e = Entry(launch, s);
            string Q(string x) => x.IndexOfAny(new[] { ' ', '"' }) >= 0 ? "\"" + x.Replace("\"", "\\\"") + "\"" : x;
            var parts = new List<string> { "claude mcp add --scope user", ServerName, "--", Q(launch.Command) };
            parts.AddRange(((JsonArray)e["args"]).Select(a => Q((string)a)));
            return string.Join(" ", parts);
        }

        /// <summary>Installed = an entry exists and starts this server (the options root/apply mode are the user's choice and not compared); Outdated = it starts another file.</summary>
        public static McpStatus Status(McpClient client, McpLaunch launch)
        {
            if (!File.Exists(client.ConfigPath)) return McpStatus.NotInstalled;
            JsonObject root;
            try { root = Read(client.ConfigPath, out var _); }
            catch (JsonException) { return McpStatus.Unreadable; }
            var entry = (root?[ServersKey] as JsonObject)?[ServerName] as JsonObject;
            if (entry == null) return McpStatus.NotInstalled;
            if (launch == null || !launch.Found) return McpStatus.Installed;
            var args = (entry["args"] as JsonArray)?.Select(a => (string)a).ToList() ?? new List<string>();
            bool same = (string)entry["command"] == launch.Command && args.Take(launch.Args.Count).SequenceEqual(launch.Args);
            return same ? McpStatus.Installed : McpStatus.Outdated;
        }

        /// <summary>Why the client's "parametrus" entry cannot start the server (a file is missing), or null.</summary>
        public static string Broken(McpClient client)
        {
            if (!File.Exists(client.ConfigPath)) return null;
            JsonObject root;
            try { root = Read(client.ConfigPath, out var _); }
            catch (JsonException) { return null; }
            var entry = (root?[ServersKey] as JsonObject)?[ServerName] as JsonObject;
            if (entry == null) return null;
            var command = (string)entry["command"];
            if (string.IsNullOrEmpty(command)) return "no command";
            if (command == "dotnet")
            {
                var dll = (entry["args"] as JsonArray)?.Select(a => (string)a).FirstOrDefault();
                return dll == null || File.Exists(dll) || !Path.IsPathRooted(dll) ? null : "missing file " + dll;
            }
            if (!Path.IsPathRooted(command)) return null;
            if (!File.Exists(command)) return "missing file " + command;
            var dir = Path.GetDirectoryName(command);
            var name = Path.GetFileNameWithoutExtension(command);
            return File.Exists(Path.Combine(dir, name + ".runtimeconfig.json")) && !File.Exists(Path.Combine(dir, name + ".dll"))
                ? "missing file " + Path.Combine(dir, name + ".dll") : null;
        }

        /// <summary>Whether any client has a "parametrus" entry.</summary>
        public static bool AnyEntry(Paths p = null) =>
            Clients(p).Any(c => { var s = Status(c, null); return s == McpStatus.Installed; });

        /// <summary>Adds or updates the "parametrus" entry; everything else in the file is kept.</summary>
        public static McpResult Install(McpClient client, McpLaunch launch, McpSettings s)
        {
            JsonObject entry;
            try { entry = Entry(launch, s, client.TypedEntry); }
            catch (ArgumentException ex) { return Fail(ex.Message); }
            return Edit(client, root =>
            {
                if (!(root[ServersKey] is JsonObject servers)) root[ServersKey] = servers = new JsonObject();
                servers[ServerName] = entry;
                return true;
            }, "Parametrus connected to " + client.Name + ".");
        }

        /// <summary>
        /// Automatic reconnect: when the client's "parametrus" entry starts another file than this installation's server (the program
        /// was updated or moved, so the client could no longer start it), the start command is replaced. The options (folder,
        /// apply mode, read-only, scripts) of the entry stay as they are. A client without an entry is left alone (removed on purpose).
        /// </summary>
        public static McpResult Repair(McpClient client, McpLaunch launch)
        {
            if (launch == null || !launch.Found) return Fail("The MCP server (parametrus-mcp) was not found.");
            if (Status(client, launch) != McpStatus.Outdated) return new McpResult { Ok = true, Message = client.Name + ": already up to date." };
            return Edit(client, root =>
            {
                var entry = (root[ServersKey] as JsonObject)?[ServerName] as JsonObject;
                if (entry == null) return false;
                var old = (entry["args"] as JsonArray)?.Select(a => (string)a).ToList() ?? new List<string>();
                // the start arguments (a dll path) come before the first option
                var options = old.SkipWhile(a => a == null || !a.StartsWith("--", StringComparison.Ordinal)).ToList();
                var args = new JsonArray();
                foreach (var a in launch.Args) args.Add(a);
                foreach (var a in options) args.Add(a);
                entry["command"] = launch.Command;
                entry["args"] = args;
                return true;
            }, "Parametrus reconnected in " + client.Name + " (restart it to use the new server).");
        }

        /// <summary>Repairs every client with an outdated entry; returns the results of the clients that were changed or failed.</summary>
        public static IReadOnlyList<McpResult> RepairAll(McpLaunch launch, Paths p = null) =>
            Clients(p).Where(c => Status(c, launch) == McpStatus.Outdated).Select(c => Repair(c, launch)).ToList();

        /// <summary>
        /// Automatic connect on startup: every detected client without an entry is connected with <paramref name="s"/>, every client whose
        /// entry cannot start any more is repaired (options kept). An entry that works is never changed, also if it starts another
        /// server. Clients that are not installed or have an unreadable file are skipped.
        /// Returns the results of the clients that were changed or failed.
        /// </summary>
        public static IReadOnlyList<McpResult> AutoConnect(McpLaunch launch, McpSettings s, Paths p = null)
        {
            var results = new List<McpResult>();
            if (launch == null || !launch.Found) return results;
            foreach (var c in Clients(p))
            {
                var st = Status(c, launch);
                if (st == McpStatus.Outdated && Broken(c) != null) results.Add(Repair(c, launch));
                else if (st == McpStatus.NotInstalled && c.Detected) results.Add(Install(c, launch, s));
            }
            return results;
        }

        /// <summary>Removes the "parametrus" entry.</summary>
        public static McpResult Remove(McpClient client)
        {
            if (!File.Exists(client.ConfigPath)) return new McpResult { Ok = true, Message = client.Name + ": nothing to remove." };
            return Edit(client, root =>
            {
                if (!(root[ServersKey] is JsonObject servers) || !servers.ContainsKey(ServerName)) return false;
                servers.Remove(ServerName);
                return true;
            }, "Parametrus removed from " + client.Name + ".");
        }

        private static McpResult Edit(McpClient client, Func<JsonObject, bool> change, string done)
        {
            try
            {
                var path = client.ConfigPath;
                JsonObject root = new JsonObject();
                bool existed = File.Exists(path);
                if (existed)
                {
                    try { root = Read(path, out _) ?? new JsonObject(); }
                    catch (JsonException ex)
                    {
                        return Fail($"{path} is not valid JSON ({ex.Message}). Nothing was changed - fix the file, or add the entry by hand (the JSON snippet shows what to add).");
                    }
                }
                if (!change(root)) return new McpResult { Ok = true, Message = client.Name + ": already up to date." };
                string backup = null;
                if (existed) backup = Backup(path);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                var tmp = path + ".parametrus-tmp";
                File.WriteAllText(tmp, root.ToJsonString(Pretty) + "\n", new UTF8Encoding(false));
                if (existed) File.Replace(tmp, path, null); else File.Move(tmp, path);
                return new McpResult { Ok = true, Message = done + (backup != null ? " Backup: " + backup : ""), BackupPath = backup };
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return Fail(client.Name + ": " + ex.Message);
            }
        }

        private static McpResult Fail(string message) => new McpResult { Ok = false, Message = message };

        /// <summary>Reads a JSON object file; an empty file counts as {}. Throws JsonException for anything else that is not an object.</summary>
        private static JsonObject Read(string path, out string text)
        {
            text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text)) return new JsonObject();
            var node = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow });
            if (node is JsonObject o) return o;
            throw new JsonException("the top level must be an object");
        }

        private static string Backup(string path)
        {
            var b = path + ".parametrus-backup-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
            for (int n = 2; File.Exists(b); n++) b = path + ".parametrus-backup-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + n;
            File.Copy(path, b);
            try
            {
                var dir = Path.GetDirectoryName(path);
                var old = Directory.GetFiles(dir, Path.GetFileName(path) + ".parametrus-backup-*").OrderByDescending(x => x, StringComparer.Ordinal).Skip(KeepBackups);
                foreach (var f in old) File.Delete(f);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return b;
        }
    }
}
