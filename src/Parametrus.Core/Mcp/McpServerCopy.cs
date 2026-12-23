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
using System.Text;
using System.Text.Json.Nodes;
using Parametrus.Core.Compat;

namespace Parametrus.Core.Mcp
{
    /// <summary>What the clients should start, and why not if something is wrong.</summary>
    public sealed class McpPrepared
    {
        /// <summary>Not <see cref="McpLaunch.Found"/> when there is no server that starts.</summary>
        public McpLaunch Launch { get; set; }
        /// <summary>null = the server passed the start test.</summary>
        public string Problem { get; set; }
    }

    /// <summary>
    /// A server built from source is not started from its build folder (a build, a branch switch or a cancelled build would
    /// break it there, and a running server locks the files). The clients start a copy in %LocalAppData%\Parametrus\mcp-server,
    /// which is only replaced by a build that passes the start test. A released server (one program next to Parametrus) is used
    /// as it is.
    /// </summary>
    public static class McpServerCopy
    {
        /// <summary>Client name of the start test, so that the editor does not count it as a connected agent.</summary>
        public const string SelfTestClient = "parametrus-selftest";
        private const string Dll = "parametrus-mcp.dll";
        private const string StampFile = "copy.stamp";

        // DoNotVerify: without it the path is empty (and the copy relative to the current folder) while the folder does not exist
        public static string DefaultDir => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
            LegacyNames.AppFolder, "mcp-server");

        /// <summary>
        /// The server dll of a build output, started as "dotnet …\parametrus-mcp.dll" or by the program next to that dll;
        /// null for a released server, which is one file.
        /// </summary>
        public static string BuildDll(McpLaunch l)
        {
            if (l == null || !l.Found) return null;
            if (l.Command == "dotnet")
                return l.Args.Count > 0 && l.Args[0].EndsWith(Dll, StringComparison.OrdinalIgnoreCase) ? l.Args[0] : null;
            var next = Path.Combine(Path.GetDirectoryName(l.Command) ?? "", Dll);
            return Path.IsPathRooted(l.Command) && File.Exists(next) ? next : null;
        }

        private static McpLaunch DotNet(string dll)
        {
            var l = new McpLaunch { Command = "dotnet" };
            l.Args.Add(dll);
            return l;
        }

        /// <summary>The start command the clients should have (no side effects, the copy may not exist yet).</summary>
        public static McpLaunch Expected(McpLaunch source, string dir = null)
        {
            dir = dir ?? DefaultDir;
            var copy = Path.Combine(dir, Dll);
            if (source != null && source.Found) return BuildDll(source) != null ? DotNet(copy) : source;
            return File.Exists(copy) ? DotNet(copy) : new McpLaunch();
        }

        /// <summary>Tests the server and, for a build output, refreshes the copy. Never throws; takes a few seconds.</summary>
        public static McpPrepared Prepare(McpLaunch source, string dir = null, Func<McpLaunch, string> selfTest = null)
        {
            // the editor start and the connect dialog must not copy at the same time
            lock (Gate) return PrepareLocked(source, dir, selfTest);
        }

        private static readonly object Gate = new object();

        private static McpPrepared PrepareLocked(McpLaunch source, string dir, Func<McpLaunch, string> selfTest)
        {
            dir = dir ?? DefaultDir;
            selfTest = selfTest ?? (l => SelfTest(l));
            var copy = Path.Combine(dir, Dll);
            var last = File.Exists(copy) ? DotNet(copy) : new McpLaunch();
            if (source == null || !source.Found)
                return new McpPrepared { Launch = last, Problem = last.Found ? selfTest(last) : "The MCP server (parametrus-mcp) was not found. Build src/Parametrus.Mcp." };
            var built = BuildDll(source);
            if (built == null) return new McpPrepared { Launch = source, Problem = selfTest(source) };

            var from = Path.GetDirectoryName(Path.GetFullPath(built));
            try
            {
                if (!string.Equals(from, Path.GetFullPath(dir), StringComparison.OrdinalIgnoreCase))
                {
                    var stamp = Stamp(from);
                    var stampPath = Path.Combine(dir, StampFile);
                    if (!last.Found || !File.Exists(stampPath) || File.ReadAllText(stampPath) != stamp)
                    {
                        var broken = selfTest(source);
                        if (broken != null)
                            return new McpPrepared
                            {
                                Launch = last,
                                Problem = "The new build does not start" + (last.Found ? " (the last working one stays in use)" : "") + ": " + broken,
                            };
                        Copy(from, dir);
                        File.WriteAllText(stampPath, stamp);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return new McpPrepared { Launch = new McpLaunch(), Problem = "The server could not be copied to " + dir + ": " + ex.Message };
            }
            var expected = DotNet(copy);
            var problem = selfTest(expected);
            return new McpPrepared { Launch = problem == null ? expected : new McpLaunch(), Problem = problem };
        }

        private static IEnumerable<string> Files(string dir) =>
            Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Where(f => Path.GetFileName(f).IndexOf(".old-", StringComparison.Ordinal) < 0);

        private static string Relative(string dir, string file) => file.Substring(dir.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        private static string Stamp(string dir)
        {
            var s = new StringBuilder(dir).Append('\n');
            foreach (var f in Files(dir).OrderBy(f => f, StringComparer.Ordinal))
            {
                var i = new FileInfo(f);
                s.Append(Relative(dir, f)).Append('|').Append(i.Length).Append('|').Append(i.LastWriteTimeUtc.Ticks).Append('\n');
            }
            return s.ToString();
        }

        /// <summary>Copies the build output; files a running server holds are renamed out of the way (and deleted later).</summary>
        private static void Copy(string from, string to)
        {
            Directory.CreateDirectory(to);
            // a copy that stops half way must be repeated
            File.Delete(Path.Combine(to, StampFile));
            foreach (var old in Directory.GetFiles(to, "*.old-*", SearchOption.AllDirectories)) TryDelete(old);
            var aside = ".old-" + DateTime.UtcNow.Ticks;
            foreach (var f in Files(from))
            {
                var target = Path.Combine(to, Relative(from, f));
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                if (File.Exists(target))
                {
                    var a = new FileInfo(f);
                    var b = new FileInfo(target);
                    if (a.Length == b.Length && a.LastWriteTimeUtc == b.LastWriteTimeUtc) continue;
                    if (!TryDelete(target)) File.Move(target, target + aside);
                }
                File.Copy(f, target);
            }
        }

        private static bool TryDelete(string file)
        {
            try { File.Delete(file); return true; }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return false; }
        }

        /// <summary>Starts the server like a client does and calls one tool. null = it answers; otherwise the reason. Never throws.</summary>
        public static string SelfTest(McpLaunch launch, int timeoutMs = 30000)
        {
            try
            {
                var psi = new ProcessStartInfo(launch.Command)
                {
                    Arguments = string.Join(" ", launch.Args.Concat(new[] { "--no-live" }).Select(a => "\"" + a + "\"")),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = new UTF8Encoding(false),
                    WorkingDirectory = Path.GetTempPath(),
                };
                using (var p = Process.Start(psi))
                {
                    var output = p.StandardOutput.ReadToEndAsync();
                    var error = p.StandardError.ReadToEndAsync();
                    var request = Encoding.UTF8.GetBytes(
                        "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\",\"capabilities\":{},\"clientInfo\":{\"name\":\"" + SelfTestClient + "\",\"version\":\"1\"}}}\n" +
                        "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"catalog_search\",\"arguments\":{\"query\":\"beam\"}}}\n");
                    try
                    {
                        p.StandardInput.BaseStream.Write(request, 0, request.Length);
                        p.StandardInput.Close();
                    }
                    catch (IOException) { } // it ended at once; the error output says why
                    if (!p.WaitForExit(timeoutMs))
                    {
                        p.Kill();
                        return $"no answer within {timeoutMs / 1000} s";
                    }
                    var answers = output.Result.Split('\n').Select(Parse).Where(x => x != null).ToList();
                    var tool = answers.FirstOrDefault(x => (string)x["id"]?.ToString() == "2");
                    if (tool?["result"] != null && tool["result"]["isError"]?.ToString() != "true") return null;
                    if (tool != null) return "the test call failed: " + tool.ToJsonString();
                    var lines = error.Result.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
                    return lines.Count > 0 ? string.Join(" ", lines.Take(4)) : "it ended with exit code " + p.ExitCode;
                }
            }
            catch (Exception ex)
            {
                return launch.Command + " could not be started: " + ex.Message;
            }
        }

        private static JsonObject Parse(string line)
        {
            try { return JsonNode.Parse(line) as JsonObject; }
            catch (System.Text.Json.JsonException) { return null; }
        }
    }
}
