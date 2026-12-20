// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Parametrus.Agent;
using Parametrus.Core.Mcp;

namespace Parametrus.Mcp
{
    public static class Program
    {
        private const string Usage = @"parametrus-mcp - Model Context Protocol server (stdio) for Parametrus graphs

  parametrus-mcp [--root <folder>]... [--file <graph.prmtrs>] [--apply-mode propose|direct]
            [--read-only] [--allow-scripts] [--no-live]

  --root <folder>      folder whose .prmtrs files the agent may read and write (repeatable: give every folder you share; default: current folder)
  --no-live            do not use the project open in a running Parametrus editor (default: use it when the editor allows it)
  --file <graph.prmtrs> graph used when a tool call gives no file (its folder is allowed too)
  --apply-mode         propose (default): graph_patch needs a preview and its proposal token before it writes
                       direct: graph_patch with apply=true writes at once (a version is saved first either way)
  --read-only          no tool changes files
  --allow-scripts      allow solving graphs with C#/Python script nodes (runs their code in this process)

Connect it to AI programs (merges into their configuration file, keeps other servers, makes a backup first):
  parametrus-mcp install   [--client claude-desktop|claude-desktop-store|claude-code|cursor|lm-studio|windsurf|all-detected]... [--root <folder>]...
                           [--apply-mode propose|direct] [--read-only] [--allow-scripts]
  parametrus-mcp uninstall [--client ...]
  parametrus-mcp status
  parametrus-mcp config    [same options as install]    print the JSON entry for other clients

Client configuration (Claude Desktop, claude_desktop_config.json):
  { ""mcpServers"": { ""parametrus"": { ""command"": ""dotnet"", ""args"": [""<path>/parametrus-mcp.dll"", ""--root"", ""<your folder>""] } } }";

        public static int Main(string[] args)
        {
            Parametrus.Core.Compat.LegacyNames.MigrateAppData();
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            if (args.Length > 0 && (args[0] == "install" || args[0] == "uninstall" || args[0] == "status" || args[0] == "config"))
                return McpSetup.Run(args, Usage);
            var opt = new AgentOptions();
            bool noLive = false;
            try
            {
                for (int i = 0; i < args.Length; i++)
                    switch (args[i])
                    {
                        case "-h": case "--help": Console.Error.WriteLine(Usage); return 0;
                        case "--root": opt.Roots.Add(Path.GetFullPath(Next(args, ref i))); break;
                        case "--file":
                            opt.DefaultFile = Path.GetFullPath(Next(args, ref i));
                            opt.Roots.Add(Path.GetDirectoryName(opt.DefaultFile));
                            break;
                        case "--apply-mode":
                            var m = Next(args, ref i).ToLowerInvariant();
                            if (m != "propose" && m != "direct") throw new ArgumentException("--apply-mode must be propose or direct.");
                            opt.Mode = m == "direct" ? ApplyMode.Direct : ApplyMode.Propose;
                            break;
                        case "--read-only": opt.ReadOnly = true; break;
                        case "--allow-scripts": opt.AllowScripts = true; break;
                        case "--no-live": noLive = true; break;
                        default: throw new ArgumentException($"Unknown option '{args[i]}'.");
                    }
            }
            catch (ArgumentException ex)
            {
                Console.Error.WriteLine(ex.Message + "\n\n" + Usage);
                return 2;
            }
            if (!noLive) opt.Live = new LiveEditorLink();
            var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
            var tools = new AgentTools(opt);
            Console.Error.WriteLine($"parametrus-mcp: ready ({opt.Mode.ToString().ToLowerInvariant()} mode{(opt.ReadOnly ? ", read-only" : "")}); folders: {string.Join("; ", opt.Roots.Count == 0 ? new System.Collections.Generic.List<string> { Directory.GetCurrentDirectory() } : opt.Roots)}");
            var server = new McpServer(tools, stdin, stdout, Console.Error);
            // presence file: the editor shows "AI agent connected" in its status bar while this process runs
            var session = new McpSession
            {
                Pid = System.Diagnostics.Process.GetCurrentProcess().Id,
                Roots = (opt.Roots.Count == 0 ? new System.Collections.Generic.List<string> { Directory.GetCurrentDirectory() } : opt.Roots).ToArray(),
                Mode = opt.ReadOnly ? "read-only" : opt.Mode.ToString().ToLowerInvariant(),
                StartedUtc = DateTime.UtcNow,
            };
            var presence = McpPresence.Write(session);
            server.ClientIdentified += c => { session.Client = c; presence = McpPresence.Write(session) ?? presence; };
            using (var beat = new System.Threading.Timer(_ => McpPresence.Touch(presence), null,
                       TimeSpan.FromSeconds(McpPresence.HeartbeatSeconds), TimeSpan.FromSeconds(McpPresence.HeartbeatSeconds)))
            {
                AppDomain.CurrentDomain.ProcessExit += (s, e) => McpPresence.Remove(presence);
                server.Run();
            }
            McpPresence.Remove(presence);
            return 0;
        }

        private static string Next(string[] a, ref int i)
        {
            if (i + 1 >= a.Length) throw new ArgumentException($"{a[i]} needs a value.");
            return a[++i];
        }
    }
}
