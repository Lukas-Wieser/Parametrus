// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Parametrus.Editor.Avalonia.Tests
{
    /// <summary>Windows on small screens (laptops at 150 / 200 %).</summary>
    public class ScreenFitTests
    {
        [Fact]
        public void Client_area_is_the_working_area_without_scaling_and_frame()
        {
            // 1920x1080 at 200 %, task bar 80 px
            Assert.Equal(new Size(960, 468), ScreenFit.ClientArea(new PixelRect(0, 0, 1920, 1000), 2, new Size(0, 32)));
        }

        [Fact]
        public void A_window_is_moved_back_inside_and_keeps_its_title_bar_visible()
        {
            var area = new PixelRect(0, 0, 1920, 1000);
            Assert.Equal(new PixelPoint(100, 100), ScreenFit.Inside(area, new PixelSize(800, 600), new PixelPoint(100, 100)));
            Assert.Equal(new PixelPoint(1120, 400), ScreenFit.Inside(area, new PixelSize(800, 600), new PixelPoint(1500, 700)));
            Assert.Equal(new PixelPoint(0, 0), ScreenFit.Inside(area, new PixelSize(2000, 1200), new PixelPoint(-40, -90)));
        }

        [AvaloniaFact]
        public void The_connect_dialog_scrolls_and_keeps_its_close_button_on_a_small_screen()
        {
            var view = new McpInstallView();
            var win = new DialogWindow("Connect AI agent (MCP)", view, new[] { "Close" });
            ScreenFit.Limit(win, new Size(683, 352));                        // 1366x768 at 200 %
            win.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                Assert.True(win.ClientSize.Width <= 683 && win.ClientSize.Height <= 352, "window " + win.ClientSize);
                var close = win.GetVisualDescendants().OfType<Button>().Single(b => (b.Content as string) == "Close");
                var bottom = close.TranslatePoint(new Point(0, close.Bounds.Height), win);
                Assert.True(bottom.HasValue && bottom.Value.Y <= win.ClientSize.Height, "Close button at " + bottom);
                var scroll = view.GetVisualAncestors().OfType<ScrollViewer>().First();
                Assert.True(scroll.Extent.Height > scroll.Viewport.Height);
            }
            finally { win.Close(); }
        }
    }
}
