// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Parametrus.Core.Graph;
using Parametrus.Core.Nodes;
using Parametrus.Core.Serialization;
using Xunit;

namespace Parametrus.Editor.Avalonia.Tests
{
    /// <summary>Number slider: apply while dragging or on release, typing the number, quick entry in the node search.</summary>
    public class SliderTests
    {
        private static (MainWindow Win, GraphCanvas Canvas, SliderNode Slider, Point Off) Setup()
        {
            var win = new MainWindow { Width = 1000, Height = 650 };
            win.Show();
            var canvas = win.GetVisualDescendants().OfType<GraphCanvas>().Single();
            var g = new NodeGraph();
            var slider = (SliderNode)g.Add(NodeRegistry.Create("core.input.slider"), 0, 0);
            g.Add(NodeRegistry.Create("std.math.add"), 200, 120);
            canvas.LoadGraph(g);
            canvas.ZoomToFit();
            win.UpdateLayout();
            canvas.ZoomToFit();
            var off = canvas.TranslatePoint(new Point(0, 0), win) ?? new Point(0, 0);
            return (win, canvas, slider, off);
        }

        private static void Click(Window win, Point p)
        {
            win.MouseDown(p, MouseButton.Left);
            win.MouseUp(p, MouseButton.Left);
        }

        private static void Shot(Window win, string name)
        {
            var dir = System.Environment.GetEnvironmentVariable("PARAMETRUS_SCREENSHOTS");
            if (string.IsNullOrEmpty(dir)) return;
            win.CaptureRenderedFrame();
            win.CaptureRenderedFrame()?.Save(Path.Combine(dir, name));
        }

        [AvaloniaFact]
        public void Drag_applies_while_dragging_or_on_release()
        {
            var (win, canvas, slider, off) = Setup();
            var number = canvas.WidgetScreenCenter(slider) + off;
            var button = canvas.SliderButtonScreenPosition(slider) + off;

            // live (default): the value follows the mouse, one undo step per drag
            win.MouseDown(number, MouseButton.Left);
            win.MouseMove(number + new Point(30, 0));
            var first = slider.Value;
            Assert.NotEqual(10, first);
            win.MouseMove(button + new Point(100, 0));
            Assert.Equal(100, slider.Value);
            win.MouseUp(button + new Point(100, 0), MouseButton.Left);
            canvas.Undo();
            slider = canvas.Graph.Nodes.OfType<SliderNode>().Single();
            Assert.Equal(10, slider.Value);

            Click(win, button);
            Assert.True(slider.ApplyOnRelease);
            win.MouseMove(number);
            win.MouseDown(number, MouseButton.Left);
            win.MouseMove(button + new Point(100, 0));
            Assert.Equal(10, slider.Value);
            Shot(win, "slider-release-drag.png");
            win.MouseUp(button + new Point(100, 0), MouseButton.Left);
            Assert.Equal(100, slider.Value);
            canvas.Undo();
            slider = canvas.Graph.Nodes.OfType<SliderNode>().Single();
            Assert.Equal(10, slider.Value);
            Assert.True(slider.ApplyOnRelease);

            // the mode is saved with the project; live sliders are saved as before
            var copy = GraphSerializer.Deserialize(GraphSerializer.Serialize(canvas.Graph));
            Assert.True(copy.Graph.Nodes.OfType<SliderNode>().Single().ApplyOnRelease);
            Click(win, canvas.SliderButtonScreenPosition(slider) + off);
            Assert.False(slider.ApplyOnRelease);
            Assert.DoesNotContain("onrelease", GraphSerializer.Serialize(canvas.Graph));
            canvas.IsDirty = false;
            win.Close();
        }

        [AvaloniaFact]
        public void Double_click_on_the_number_types_a_value()
        {
            var (win, canvas, slider, off) = Setup();
            var number = canvas.WidgetScreenCenter(slider) + off - new Point(canvas.SliderButtonScreenPosition(slider).X - canvas.WidgetScreenCenter(slider).X, 0) * 0.1;
            win.MouseMove(number);
            Click(win, number);
            Assert.Equal(10, slider.Value);     // a click on the number does not move the slider
            Click(win, number);
            Dispatcher.UIThread.RunJobs();
            var box = canvas.GetVisualDescendants().OfType<TextBox>().Single();
            Assert.Equal("10", box.Text);
            Assert.Equal("10", box.SelectedText);
            win.KeyTextInput("250,5");
            win.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.Equal(250.5, slider.Value);
            Assert.Equal(250.5, slider.Max);
            Assert.Equal(1, slider.Decimals);
            Shot(win, "slider-typed.png");
            canvas.IsDirty = false;
            win.Close();
        }

        [AvaloniaTheory]
        [InlineData("15", 15, 0, 100, 0)]
        [InlineData("5", 5, 0, 10, 0)]
        [InlineData("100", 100, 0, 1000, 0)]
        [InlineData("0", 0, 0, 10, 0)]
        [InlineData("2,50", 2.5, 0, 10, 2)]
        [InlineData("0.5", 0.5, 0, 1, 1)]
        [InlineData("-5", -5, -10, 10, 0)]
        [InlineData("0<15<50", 15, 0, 50, 0)]
        [InlineData("-1 < 0.25 < 1", 0.25, -1, 1, 2)]
        [InlineData("20..80", 20, 20, 80, 0)]
        public void Quick_entry_of_a_number_creates_a_slider(string text, double value, double min, double max, int decimals)
        {
            var q = QuickSlider.Parse(text);
            Assert.NotNull(q);
            var n = (SliderNode)NodeRegistry.Create(q.Info.Id);
            q.Apply(n);
            Assert.Equal(value, n.Value);
            Assert.Equal(min, n.Min);
            Assert.Equal(max, n.Max);
            Assert.Equal(decimals, n.Decimals);
        }

        [AvaloniaFact]
        public void Node_search_adds_the_slider_and_keeps_the_operators()
        {
            foreach (var text in new[] { "add", "*2", "1.", "5<1<9", "9..1", "//15", "" }) Assert.Null(QuickSlider.Parse(text));
            var (win, canvas, _, _) = Setup();
            var dialog = new AddNodeWindow(canvas, new Point(40, 200), null);
            dialog.Show();
            dialog.FindControl<TextBox>("Search").Text = "15";
            Dispatcher.UIThread.RunJobs();
            var list = dialog.FindControl<ListBox>("Results");
            Assert.Single(list.Items);
            Shot(dialog, "slider-quick-entry.png");
            dialog.FindControl<TextBox>("Search").Focus();
            dialog.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            var added = canvas.Graph.Nodes.OfType<SliderNode>().Last();
            Assert.Equal(15, added.Value);
            Assert.Equal(100, added.Max);

            // "-5" stays Subtract first, the slider is the second entry
            dialog = new AddNodeWindow(canvas, new Point(40, 300), null);
            dialog.Show();
            dialog.FindControl<TextBox>("Search").Text = "-5";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(new[] { "std.math.subtract", "core.input.slider" },
                dialog.FindControl<ListBox>("Results").Items.Cast<AddNodeEntry>().Select(e => e.Info.Id).ToArray());
            dialog.Close();
            canvas.IsDirty = false;
            win.Close();
        }
    }
}
