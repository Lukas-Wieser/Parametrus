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
    public sealed class LiveEditorTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "prmtrs-live-" + Guid.NewGuid().ToString("N"));
        public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

        private sealed class FakeHost : ILiveEditorHost
        {
            public string Text = "{\"a\":1}";
            public bool Enabled = true;
            public LiveDocInfo GetInfo() => new LiveDocInfo { Enabled = Enabled, File = "/x/a.prmtrs", Dirty = true };
            public string GetText() => Text;
            public LiveApplyResult Apply(string text, string reason, string expectHash)
            {
                if (expectHash != null && expectHash != LiveEditor.Hash(Text)) return new LiveApplyResult { Error = "changed" };
                Text = text;
                return new LiveApplyResult { Ok = true, Note = "solved " + reason };
            }
            public JsonObject Layout(JsonObject request) => new JsonObject { ["sizes"] = new JsonObject() };
            public JsonObject Image(JsonObject request) => new JsonObject { ["png"] = "AAAA", ["asked"] = (string)request["text"] };
            public JsonObject Model(JsonObject request) => (string)request["action"] == "get" ? new JsonObject { ["total"] = 1 } : throw new InvalidOperationException("refused by the user");
        }

        [Fact]
        public void Request_without_the_token_is_refused()
        {
            using (var s = new LiveEditorServer(new FakeHost(), _dir))
            {
                Assert.False((bool)s.Handle("{\"op\":\"get\"}")["ok"]);
                Assert.False((bool)s.Handle("{\"op\":\"get\",\"token\":\"x\"}")["ok"]);
            }
        }

        [Fact]
        public void Agent_reads_and_changes_the_open_graph_through_the_pipe()
        {
            var host = new FakeHost();
            using (var s = new LiveEditorServer(host, _dir))
            {
                s.Start();
                var e = LiveEditor.Discover(_dir).Single();
                var info = LiveEditor.Call(e, new JsonObject { ["op"] = "info" });
                Assert.Equal("/x/a.prmtrs", (string)info["file"]);
                var get = LiveEditor.Call(e, new JsonObject { ["op"] = "get" });
                Assert.Equal("{\"a\":1}", (string)get["text"]);
                var set = LiveEditor.Call(e, new JsonObject { ["op"] = "set", ["text"] = "{\"b\":2}", ["reason"] = "r", ["expect_hash"] = (string)get["hash"] });
                Assert.True((bool)set["ok"]);
                Assert.Equal("{\"b\":2}", host.Text);
                var stale = LiveEditor.Call(e, new JsonObject { ["op"] = "set", ["text"] = "{}", ["expect_hash"] = (string)get["hash"] });
                Assert.False((bool)stale["ok"]);
                var model = LiveEditor.Call(e, new JsonObject { ["op"] = "model", ["request"] = new JsonObject { ["action"] = "get" } });
                Assert.Equal(1, (int)model["result"]["total"]);
                var refused = LiveEditor.Call(e, new JsonObject { ["op"] = "model", ["request"] = new JsonObject { ["action"] = "patch" } });
                Assert.Equal("refused by the user", (string)refused["error"]);
                host.Enabled = false;
                Assert.False((bool)LiveEditor.Call(e, new JsonObject { ["op"] = "model" })["ok"]);
                Assert.False((bool)LiveEditor.Call(e, new JsonObject { ["op"] = "get" })["ok"]);
            }
            Assert.Empty(LiveEditor.Discover(_dir));   // the presence file is removed
        }
    }
}
