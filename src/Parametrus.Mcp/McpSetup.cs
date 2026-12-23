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
using Parametrus.Core.Mcp;

namespace Parametrus.Mcp
{
    /// <summary>parametrus-mcp install / uninstall / status / config: the same code as the editor's "Connect AI agent" dialog (used by the installer too).</summary>
    internal static class McpSetup
    {
        public static int Run(string[] args, string usage)
        {
            var cmd = args[0];
            var clients = new List<string>();
            var settings = new McpSettings();
            try
            {
                for (int i = 1; i < args.Length; i++)
                    switch (args[i])
                    {
                        case "--client": clients.Add(Next(args, ref i).ToLowerInvariant()); break;
                        case "--root": settings.Roots.Add(Path.GetFullPath(Next(args, ref i))); break;
                        case "--apply-mode":
                            settings.ApplyMode = Next(args, ref i).ToLowerInvariant();
                            if (settings.ApplyMode != "propose" && settings.ApplyMode != "direct") throw new ArgumentException("--apply-mode must be propose or direct.");
                            break;
                        case "--read-only": settings.ReadOnly = true; break;
                        case "--allow-scripts": settings.AllowScripts = true; break;
                        default: throw new ArgumentException($"Unknown option '{args[i]}'.");
                    }
            }
            catch (ArgumentException ex)
            {
                Console.Error.WriteLine(ex.Message + "\n\n" + usage);
                return 2;
            }

            var launch = McpInstaller.Locate(AppContext.BaseDirectory);
            // the server running this command is the one to connect
            if (!launch.Found)
            {
                var self = Environment.ProcessPath;
                if (self != null && Path.GetFileNameWithoutExtension(self).Equals("parametrus-mcp", StringComparison.OrdinalIgnoreCase)) launch.Command = self;
            }
            // a build from source is tested and copied out of the build folder before anything points to it
            if (cmd == "install" && launch.Found)
            {
                var prepared = McpServerCopy.Prepare(launch);
                if (prepared.Problem != null) Console.Error.WriteLine(prepared.Problem);
                if (!prepared.Launch.Found) return 1;
                launch = prepared.Launch;
            }
            else launch = McpServerCopy.Expected(launch);
            var all = McpInstaller.Clients();
            if (cmd == "config")
            {
                if (!launch.Found) { Console.Error.WriteLine("parametrus-mcp was not found."); return 1; }
                Console.WriteLine(McpInstaller.Snippet(launch, settings));
                return 0;
            }

            if (cmd == "status")
            {
                foreach (var c in all)
                    Console.WriteLine($"{c.Id,-15} {McpInstaller.Status(c, launch).ToString().ToLowerInvariant(),-13} {(c.Detected ? "found" : "not found")}  {c.ConfigPath}");
                return 0;
            }

            var chosen = new List<McpClient>();
            if (clients.Count == 0 || clients.Contains("all-detected")) chosen.AddRange(all.Where(c => c.Detected));
            foreach (var id in clients.Where(x => x != "all-detected"))
            {
                var c = all.FirstOrDefault(x => x.Id == id);
                if (c == null) { Console.Error.WriteLine($"Unknown client '{id}'. Known: {string.Join(", ", all.Select(x => x.Id))}"); return 2; }
                if (!chosen.Contains(c)) chosen.Add(c);
            }
            if (chosen.Count == 0) { Console.Error.WriteLine("No supported AI program found. Name one with --client, or use 'config' and paste the JSON."); return 1; }
            if (cmd == "install" && !launch.Found) { Console.Error.WriteLine("parametrus-mcp was not found next to this program."); return 1; }

            int failed = 0;
            foreach (var c in chosen)
            {
                // only for the Store version: its folder must exist (otherwise a settings file would be created that nothing reads)
                if (c.Id == "claude-desktop-store" && !c.Detected) { Console.WriteLine("skipped  " + c.Name + ": not found on this computer."); continue; }
                var r = cmd == "install" ? McpInstaller.Install(c, launch, settings) : McpInstaller.Remove(c);
                Console.WriteLine((r.Ok ? "ok      " : "FAILED  ") + r.Message);
                if (!r.Ok) failed++;
            }
            return failed == 0 ? 0 : 1;
        }

        private static string Next(string[] a, ref int i)
        {
            if (i + 1 >= a.Length) throw new ArgumentException($"{a[i]} needs a value.");
            return a[++i];
        }
    }
}
