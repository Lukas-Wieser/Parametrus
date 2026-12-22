// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Generic;
using System.Linq;
using Parametrus.Core.Graph;
using Xunit;

namespace Parametrus.Core.Tests
{
    public class GraphLayoutTests
    {
        [Fact]
        public void Tall_columns_are_spread_to_the_right()
        {
            // eight big nodes, each with two feeders, all going into one result: one column each would be very tall
            var boxes = new List<LayoutBox>();
            var edges = new List<LayoutEdge>();
            LayoutBox Add() { var b = new LayoutBox { Id = boxes.Count.ToString(), W = 200, H = 250 }; boxes.Add(b); return b; }
            Add();
            for (int i = 0; i < 8; i++)
            {
                int part = boxes.Count;
                Add();
                edges.Add(new LayoutEdge(part, 0, 0, i));
                for (int k = 0; k < 2; k++) { edges.Add(new LayoutEdge(boxes.Count, part, 0, k)); Add(); }
            }

            var pos = GraphLayout.Arrange(boxes, edges);
            foreach (var b in boxes) (b.X, b.Y) = pos[b.Id];

            double width = boxes.Max(b => b.Right) - boxes.Min(b => b.X), height = boxes.Max(b => b.Bottom) - boxes.Min(b => b.Y);
            Assert.True(height < 16 * 250, $"height {height}");               // the 16 feeders are not in one column
            Assert.InRange(width / height, 0.8, 3.5);
            Assert.Empty(GraphLayout.Overlaps(boxes));
            Assert.All(edges, e => Assert.True(boxes[e.To].X >= boxes[e.From].Right));
        }
    }
}
