// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.IO;
using Parametrus.Core.Mcp;
using Xunit;

namespace Parametrus.Core.Tests
{
    public class McpPresenceTests
    {
        private static string TempDir() => Path.Combine(Path.GetTempPath(), "prmtrs-mcp-" + Guid.NewGuid().ToString("N"));

        [Fact]
        public void FreshFileOfRunningProcessIsListed()
        {
            var dir = TempDir();
            try
            {
                McpPresence.Write(new McpSession { Pid = 4242, Client = "claude-ai 1.0", Mode = "propose", StartedUtc = DateTime.UtcNow }, dir);
                var l = McpPresence.List(dir, isRunning: pid => pid == 4242);
                Assert.Single(l);
                Assert.Equal("claude-ai 1.0", l[0].Client);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public void StaleFileOrDeadProcessIsIgnoredAndRemoveWorks()
        {
            var dir = TempDir();
            try
            {
                var path = McpPresence.Write(new McpSession { Pid = 1, StartedUtc = DateTime.UtcNow }, dir);
                Assert.Empty(McpPresence.List(dir, isRunning: _ => false));
                Assert.Empty(McpPresence.List(dir, DateTime.UtcNow.AddSeconds(McpPresence.StaleSeconds + 5), _ => true));
                McpPresence.Touch(path);
                Assert.Single(McpPresence.List(dir, isRunning: _ => true));
                McpPresence.Remove(path);
                Assert.Empty(McpPresence.List(dir, isRunning: _ => true));
            }
            finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        }

        [Fact]
        public void MissingFolderGivesEmptyList() => Assert.Empty(McpPresence.List(TempDir()));
    }
}
