// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Linq;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Parametrus.Core.Mcp;
using Parametrus.Core.Serialization;
using Xunit;

namespace Parametrus.Editor.Avalonia.Tests
{
    public class LiveAgentTests
    {
        [AvaloniaFact]
        public void A_change_by_an_agent_replaces_the_graph_and_can_be_undone()
        {
            var win = new MainWindow();
            win.Show();
            try
            {
                var canvas = win.GetVisualDescendants().OfType<GraphCanvas>().Single();
                var before = GraphSerializer.Serialize(canvas.Graph);
                var doc = System.Text.Json.Nodes.JsonNode.Parse(before) as System.Text.Json.Nodes.JsonObject;
                ((System.Text.Json.Nodes.JsonArray)doc["nodes"]).Add(System.Text.Json.Nodes.JsonNode.Parse(
                    "{\"id\":\"00000000-0000-0000-0000-000000000001\",\"type\":\"std.math.add\",\"x\":0,\"y\":0}"));

                var stale = win.ApplyFromAgent(doc.ToJsonString(), "test", "not-the-hash");
                Assert.False(stale.Ok);                                    // the user changed the graph meanwhile
                Assert.Empty(canvas.Graph.Nodes);

                var r = win.ApplyFromAgent(doc.ToJsonString(), "test", LiveEditor.Hash(before));
                Assert.True(r.Ok, r.Error);
                Assert.Single(canvas.Graph.Nodes);
                Assert.True(canvas.IsDirty);
                canvas.Undo();
                Assert.Empty(canvas.Graph.Nodes);
            }
            finally
            {
                // a dirty graph opens the "save changes?" dialog on Close, which nobody answers in a headless test
                win.GetVisualDescendants().OfType<GraphCanvas>().Single().IsDirty = false;
                win.Close();
            }
        }
    }
}
