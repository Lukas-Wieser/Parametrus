// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Parametrus.Core.Mcp;
using Xunit;

namespace Parametrus.Core.Tests
{
    public sealed class McpInstallerTests : IDisposable
    {
        private readonly string _home = Path.Combine(Path.GetTempPath(), "prmtrs-mcp-" + Guid.NewGuid().ToString("N"));

        public McpInstallerTests() { Directory.CreateDirectory(_home); }
        public void Dispose() { try { Directory.Delete(_home, true); } catch (IOException) { } }

        private McpInstaller.Paths P(bool windows = false, bool mac = false) =>
            new McpInstaller.Paths { Home = _home, AppData = Path.Combine(_home, "AppData"), LocalAppData = Path.Combine(_home, "Local"), Windows = windows, Mac = mac };

        private static McpLaunch Launch(string command = "/opt/parametrus/mcp/parametrus-mcp")
        {
            var l = new McpLaunch { Command = command };
            return l;
        }

        private McpClient Desktop() => McpInstaller.Clients(P()).Single(c => c.Id == "claude-desktop");

        [Fact]
        public void Install_merges_into_the_file_keeps_other_servers_and_makes_a_backup()
        {
            var c = Desktop();
            Directory.CreateDirectory(Path.GetDirectoryName(c.ConfigPath));
            File.WriteAllText(c.ConfigPath, "{ \"globalShortcut\": \"Ctrl+Space\", \"mcpServers\": { \"other\": { \"command\": \"x\" } } }");
            var r = McpInstaller.Install(c, Launch(), new McpSettings { Root = "/graphs", ApplyMode = "direct", ReadOnly = true });
            Assert.True(r.Ok, r.Message);
            Assert.True(File.Exists(r.BackupPath));
            Assert.Contains("globalShortcut", File.ReadAllText(r.BackupPath));
            var root = JsonNode.Parse(File.ReadAllText(c.ConfigPath));
            Assert.Equal("Ctrl+Space", (string)root["globalShortcut"]);
            Assert.Equal("x", (string)root["mcpServers"]["other"]["command"]);
            var e = root["mcpServers"]["parametrus"];
            Assert.Equal("/opt/parametrus/mcp/parametrus-mcp", (string)e["command"]);
            Assert.Equal(new[] { "--root", "/graphs", "--apply-mode", "direct", "--read-only" }, ((JsonArray)e["args"]).Select(a => (string)a).ToArray());
            Assert.Null(e["type"]);
        }

        [Fact]
        public void Install_creates_a_missing_file_and_folder_and_updates_an_existing_entry()
        {
            var c = Desktop();
            Assert.False(File.Exists(c.ConfigPath));
            var r = McpInstaller.Install(c, Launch(), new McpSettings { Root = "/a" });
            Assert.True(r.Ok, r.Message);
            Assert.Null(r.BackupPath);
            McpInstaller.Install(c, Launch("/new/parametrus-mcp"), new McpSettings { Root = "/b" });
            var servers = (JsonObject)JsonNode.Parse(File.ReadAllText(c.ConfigPath))["mcpServers"];
            Assert.Single(servers);
            Assert.Equal("/new/parametrus-mcp", (string)servers["parametrus"]["command"]);
            Assert.Equal("/b", (string)servers["parametrus"]["args"][1]);
        }

        [Fact]
        public void A_file_that_is_not_valid_json_is_left_alone()
        {
            var c = Desktop();
            Directory.CreateDirectory(Path.GetDirectoryName(c.ConfigPath));
            File.WriteAllText(c.ConfigPath, "{ \"mcpServers\": { // comment\n }");
            var r = McpInstaller.Install(c, Launch(), new McpSettings());
            Assert.False(r.Ok);
            Assert.Contains("not valid JSON", r.Message);
            Assert.Equal("{ \"mcpServers\": { // comment\n }", File.ReadAllText(c.ConfigPath));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(c.ConfigPath), "*backup*"));
            Assert.Equal(McpStatus.Unreadable, McpInstaller.Status(c, Launch()));
        }

        [Fact]
        public void Remove_only_removes_the_parametrus_entry()
        {
            var c = Desktop();
            Directory.CreateDirectory(Path.GetDirectoryName(c.ConfigPath));
            File.WriteAllText(c.ConfigPath, "{ \"mcpServers\": { \"other\": { \"command\": \"x\" } } }");
            McpInstaller.Install(c, Launch(), new McpSettings());
            Assert.Equal(McpStatus.Installed, McpInstaller.Status(c, Launch()));
            Assert.True(McpInstaller.Remove(c).Ok);
            var servers = (JsonObject)JsonNode.Parse(File.ReadAllText(c.ConfigPath))["mcpServers"];
            Assert.Equal(new[] { "other" }, servers.Select(kv => kv.Key).ToArray());
            Assert.Equal(McpStatus.NotInstalled, McpInstaller.Status(c, Launch()));
            Assert.True(McpInstaller.Remove(c).Ok);   // nothing left to remove: fine
        }

        [Fact]
        public void Repair_points_an_outdated_entry_to_the_new_server_and_keeps_its_options()
        {
            var c = Desktop();
            McpInstaller.Install(c, Launch("/old/parametrus-mcp"), new McpSettings { Root = "/graphs", ApplyMode = "direct", ReadOnly = true });
            var r = McpInstaller.RepairAll(Launch("/new/parametrus-mcp"), P());
            Assert.Single(r);
            Assert.True(r[0].Ok);
            Assert.Equal(McpStatus.Installed, McpInstaller.Status(c, Launch("/new/parametrus-mcp")));
            var text = File.ReadAllText(c.ConfigPath);
            Assert.Contains("/graphs", text);
            Assert.Contains("direct", text);
            Assert.Contains("--read-only", text);
            Assert.Empty(McpInstaller.RepairAll(Launch("/new/parametrus-mcp"), P()));
        }

        [Fact]
        public void Repair_does_not_add_the_entry_to_a_client_without_one()
        {
            var c = Desktop();
            Assert.Empty(McpInstaller.RepairAll(Launch(), P()));
            Assert.False(File.Exists(c.ConfigPath));
        }

        [Fact]
        public void AutoConnect_connects_detected_clients_and_skips_missing_ones()
        {
            var c = Desktop();
            Directory.CreateDirectory(Path.GetDirectoryName(c.ConfigPath)); // Claude Desktop is "installed", the others are not
            var r = McpInstaller.AutoConnect(Launch(), new McpSettings { Root = "/graphs" }, P());
            Assert.Single(r);
            Assert.Equal(McpStatus.Installed, McpInstaller.Status(c, Launch()));
            Assert.Empty(McpInstaller.AutoConnect(Launch(), new McpSettings(), P())); // second start: nothing to do
        }

        [Fact]
        public void Status_reports_a_moved_program_as_outdated()
        {
            var c = Desktop();
            McpInstaller.Install(c, Launch("/old/parametrus-mcp"), new McpSettings());
            Assert.Equal(McpStatus.Outdated, McpInstaller.Status(c, Launch("/new/parametrus-mcp")));
        }

        [Fact]
        public void Backups_are_limited_to_the_latest_five()
        {
            var c = Desktop();
            for (int i = 0; i < 8; i++) McpInstaller.Install(c, Launch(), new McpSettings { Root = "/r" + i });
            Assert.Equal(5, Directory.GetFiles(Path.GetDirectoryName(c.ConfigPath), "*parametrus-backup*").Length);
        }

        [Fact]
        public void Claude_Code_entries_have_a_type_and_dotnet_launch_puts_the_dll_first()
        {
            var cc = McpInstaller.Clients(P()).Single(c => c.Id == "claude-code");
            var l = new McpLaunch { Command = "dotnet" };
            l.Args.Add("/x/parametrus-mcp.dll");
            Assert.True(McpInstaller.Install(cc, l, new McpSettings { Root = "/g", AllowScripts = true }).Ok);
            var e = JsonNode.Parse(File.ReadAllText(cc.ConfigPath))["mcpServers"]["parametrus"];
            Assert.Equal("stdio", (string)e["type"]);
            Assert.Equal("/x/parametrus-mcp.dll", (string)e["args"][0]);
            Assert.Contains("--allow-scripts", ((JsonArray)e["args"]).Select(a => (string)a));
            Assert.Equal(McpStatus.Installed, McpInstaller.Status(cc, l));
            Assert.StartsWith("claude mcp add --scope user parametrus -- dotnet /x/parametrus-mcp.dll --root /g", McpInstaller.ClaudeCodeCommand(l, new McpSettings { Root = "/g" }));
        }

        [Fact]
        public void Client_locations_follow_the_platform_and_detect_installed_programs()
        {
            Assert.EndsWith(Path.Combine("AppData", "Claude", "claude_desktop_config.json"), McpInstaller.Clients(P(windows: true)).First().ConfigPath);
            Assert.EndsWith(Path.Combine("Library", "Application Support", "Claude", "claude_desktop_config.json"), McpInstaller.Clients(P(mac: true)).First().ConfigPath);
            Assert.EndsWith(Path.Combine(".config", "Claude", "claude_desktop_config.json"), McpInstaller.Clients(P()).First().ConfigPath);
            Assert.DoesNotContain(McpInstaller.Clients(P()), c => c.Detected);
            Directory.CreateDirectory(Path.Combine(_home, ".cursor"));
            Assert.Equal("cursor", McpInstaller.Clients(P()).Single(c => c.Detected).Id);
            // Microsoft Store version of Claude Desktop
            Directory.CreateDirectory(Path.Combine(_home, "Local", "Packages", "Claude_abc123", "LocalCache", "Roaming", "Claude"));
            Assert.Contains("Claude_abc123", McpInstaller.Clients(P(windows: true)).First().ConfigPath);
        }

        [Fact]
        public void Locate_finds_the_release_folder_and_the_dll_in_a_checkout()
        {
            var app = Path.Combine(_home, "app");
            Directory.CreateDirectory(Path.Combine(app, "mcp"));
            Assert.False(McpInstaller.Locate(app, windows: true).Found);
            File.WriteAllText(Path.Combine(app, "mcp", "parametrus-mcp.exe"), "");
            Assert.Equal(Path.Combine(app, "mcp", "parametrus-mcp.exe"), McpInstaller.Locate(app, windows: true).Command);
            var dev = Path.Combine(_home, "repo", "src", "Parametrus.Mcp", "bin", "Debug", "net8.0");
            Directory.CreateDirectory(dev);
            File.WriteAllText(Path.Combine(dev, "parametrus-mcp.dll"), "");
            var l = McpInstaller.Locate(Path.Combine(_home, "repo", "tests", "x", "bin"), windows: false);
            Assert.Equal("dotnet", l.Command);
            Assert.Equal(Path.Combine(dev, "parametrus-mcp.dll"), l.Args.Single());
        }

        [Fact]
        public void Locate_skips_an_apphost_without_its_dll()
        {
            // a build copies exe and runtimeconfig of the referenced MCP project next to the editor, but not the dll
            var app = Path.Combine(_home, "repo", "src", "Parametrus", "bin", "Debug", "net48");
            var dev = Path.Combine(_home, "repo", "src", "Parametrus.Mcp", "bin", "Debug", "net8.0");
            Directory.CreateDirectory(app);
            Directory.CreateDirectory(dev);
            File.WriteAllText(Path.Combine(app, "parametrus-mcp.exe"), "");
            File.WriteAllText(Path.Combine(app, "parametrus-mcp.runtimeconfig.json"), "{}");
            File.WriteAllText(Path.Combine(dev, "parametrus-mcp.dll"), "");
            var l = McpInstaller.Locate(app, windows: true);
            Assert.Equal("dotnet", l.Command);
            Assert.Equal(Path.Combine(dev, "parametrus-mcp.dll"), l.Args.Single());
        }

        [Fact]
        public void AutoConnect_leaves_a_working_entry_alone_and_repairs_one_that_cannot_start()
        {
            var c = Desktop();
            var old = Path.Combine(_home, "old", "parametrus-mcp.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(old));
            File.WriteAllText(old, "");
            McpInstaller.Install(c, Launch(old), new McpSettings { Root = "/graphs" });
            Assert.Null(McpInstaller.Broken(c));
            Assert.Empty(McpInstaller.AutoConnect(Launch("/new/parametrus-mcp"), new McpSettings(), P()));
            File.Delete(old);
            Assert.Contains("parametrus-mcp.exe", McpInstaller.Broken(c));
            Assert.Single(McpInstaller.AutoConnect(Launch("/new/parametrus-mcp"), new McpSettings(), P()));
            Assert.Equal(McpStatus.Installed, McpInstaller.Status(c, Launch("/new/parametrus-mcp")));
        }

        private McpLaunch Build(string content)
        {
            var dir = Path.Combine(_home, "build");
            Directory.CreateDirectory(Path.Combine(dir, "hosts"));
            File.WriteAllText(Path.Combine(dir, "parametrus-mcp.dll"), content);
            File.WriteAllText(Path.Combine(dir, "hosts", "a.dll"), content);
            var l = new McpLaunch { Command = "dotnet" };
            l.Args.Add(Path.Combine(dir, "parametrus-mcp.dll"));
            return l;
        }

        [Fact]
        public void The_server_copy_is_replaced_only_by_a_build_that_starts()
        {
            var copy = Path.Combine(_home, "copy");
            var dll = Path.Combine(copy, "parametrus-mcp.dll");

            var broken = McpServerCopy.Prepare(Build("1"), copy, l => "boom");
            Assert.False(broken.Launch.Found);
            Assert.Contains("boom", broken.Problem);
            Assert.False(File.Exists(dll));

            var first = McpServerCopy.Prepare(Build("one"), copy, l => null);
            Assert.Null(first.Problem);
            Assert.Equal(dll, first.Launch.Args.Single());
            Assert.Equal("one", File.ReadAllText(Path.Combine(copy, "hosts", "a.dll")));

            var bad = McpServerCopy.Prepare(Build("two!"), copy, l => l.Args[0] == dll ? null : "boom");
            Assert.Equal(dll, bad.Launch.Args.Single());
            Assert.Contains("boom", bad.Problem);
            Assert.Equal("one", File.ReadAllText(dll));

            Assert.Null(McpServerCopy.Prepare(Build("three"), copy, l => null).Problem);
            Assert.Equal("three", File.ReadAllText(dll));
            Assert.Equal(dll, McpServerCopy.Expected(Build("three"), copy).Args.Single());
        }

        [Fact]
        public void A_released_server_is_not_copied_and_the_self_test_names_the_reason()
        {
            var copy = Path.Combine(_home, "copy");
            var p = McpServerCopy.Prepare(Launch(Path.Combine(_home, "missing-server")), copy);
            Assert.Contains("could not be started", p.Problem);
            Assert.False(Directory.Exists(copy));
        }

        [Fact]
        public void Snippet_is_the_entry_for_clients_that_are_not_supported()
        {
            var s = McpInstaller.Snippet(Launch(), new McpSettings { Root = "/g" });
            var o = JsonNode.Parse(s);
            Assert.Equal("/g", (string)o["mcpServers"]["parametrus"]["args"][1]);
            Assert.Throws<ArgumentException>(() => McpInstaller.Snippet(new McpLaunch(), new McpSettings()));
        }

        [Fact]
        public void Several_folders_become_one_root_option_each()
        {
            var c = Desktop();
            var st = new McpSettings();
            st.Roots.AddRange(new[] { "/a", "/b", "/A", "/c d" });   // duplicate (case) is written once
            Assert.True(McpInstaller.Install(c, Launch(), st).Ok);
            var args = ((JsonArray)JsonNode.Parse(File.ReadAllText(c.ConfigPath))["mcpServers"]["parametrus"]["args"]).Select(a => (string)a).ToArray();
            Assert.Equal(new[] { "--root", "/a", "--root", "/b", "--root", "/c d", "--apply-mode", "propose" }, args);
            Assert.Equal(new[] { "/a", "/b" }, McpSettings.SplitRoots(McpSettings.JoinRoots(new[] { "/a", "", "/b", "/A" })).ToArray());
        }

        [Fact]
        public void Repair_keeps_all_folders()
        {
            var c = Desktop();
            var st = new McpSettings();
            st.Roots.AddRange(new[] { "/a", "/b" });
            McpInstaller.Install(c, Launch("/old/parametrus-mcp"), st);
            Assert.True(McpInstaller.Repair(c, Launch("/new/parametrus-mcp")).Ok);
            var args = ((JsonArray)JsonNode.Parse(File.ReadAllText(c.ConfigPath))["mcpServers"]["parametrus"]["args"]).Select(a => (string)a).ToArray();
            Assert.Equal(new[] { "--root", "/a", "--root", "/b", "--apply-mode", "propose" }, args);
        }

        [Fact]
        public void Claude_desktop_store_reads_Claude_Data()
        {
            Assert.DoesNotContain(McpInstaller.Clients(P()), c => c.Id == "claude-desktop-store");   // Windows only
            Assert.False(McpInstaller.Clients(P(windows: true)).Single(c => c.Id == "claude-desktop-store").Detected);
            var data = Path.Combine(_home, "Local", "Claude-Data", "claude_abc123");
            Directory.CreateDirectory(data);
            var c2 = McpInstaller.Clients(P(windows: true)).Single(c => c.Id == "claude-desktop-store");
            Assert.True(c2.Detected);
            Assert.Equal(Path.Combine(data, "claude_desktop_config.json"), c2.ConfigPath);
            Assert.True(McpInstaller.Install(c2, Launch(), new McpSettings()).Ok);
            Assert.Equal(McpStatus.Installed, McpInstaller.Status(c2, Launch()));
        }
    }
}
